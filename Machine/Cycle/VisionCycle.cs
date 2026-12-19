using Communication.Camera;
using Communication.Plc;
using HalconDotNet;
using Machine.Fov;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Vision.Core;
using Vision.Runtime;

namespace Machine.Cycle
{
    public enum CycleState
    {
        Stopped,        // chưa bật tự động
        Waiting,        // đã bật, chờ camera có ảnh (hardware trigger)
        Processing      // đang xử lý một ảnh
    }

    /// <summary>Kết quả xử lý một ảnh, VisionCycle dùng để báo PLC.</summary>
    public readonly record struct FrameResult(RunVerdict Verdict, QrState Qr);

    /// <summary>
    /// Xử lý một ảnh: chạy đồ thị theo FOV (tạm thời gồm cả ghi độ bù, bằng code cũ).
    /// NHẬN QUYỀN SỞ HỮU ảnh: hàm này phải Dispose image, kể cả khi lỗi.
    /// </summary>
    public delegate Task<FrameResult> FrameProcessor(int fov, string camera, HImage image, CancellationToken ct);

    /// <summary>
    /// Chu kỳ vision tự động, hardware trigger, bắt tay qua bit chụp:
    ///   PLC bật bit chụp (M310) = 1 rồi bắn trigger → app chờ ảnh (tối đa ImageWaitMs) → hạ bit chụp = 0 →
    ///   đọc FOV (D600) → xử lý theo bảng FOV (kể cả ghi độ bù) → bật Bit OK hoặc Bit NG RIÊNG của FOV đó.
    ///   Bit OK / NG là tín hiệu "xong" cho PLC (không còn Done); PLC tự hạ OK / NG. Lỗi xử lý → NG.
    ///   Không có ảnh / FOV sai: hạ bit chụp, hiện thông báo (Notice), KHÔNG ghi kết quả.
    ///   Ảnh về khi không có bit chụp: bỏ qua.
    /// Không dùng WPF: sự kiện bắn ra từ luồng nền, ViewModel tự chuyển về luồng giao diện.
    /// </summary>
    public sealed class VisionCycle
    {
        // [B5] Lượt đang chạy được tối đa bao lâu để chạy nốt khi tắt, trước khi bị hủy
        private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);
        // [B5] Chu kỳ kiểm tra camera còn đang lấy ảnh không
        private static readonly TimeSpan WatchdogPeriod = TimeSpan.FromSeconds(1);

        private readonly IPlcDriver _plc;
        private readonly IReadOnlyList<(string Name, ICameraDriver Camera)> _cameras;
        private readonly AutoSettings _settings;
        private readonly FovTable _fovTable;
        private readonly FrameProcessor _process;
        private readonly Action<string> _log;

        private readonly object _gate = new();
        private CycleState _state = CycleState.Stopped;
        public int DroppedFrames => Volatile.Read(ref _dropped);
        /// <summary>[B7] Một lượt tổng quá số ms này thì log cảnh báo chậm (trigger cách nhau ~1 s).</summary>
        public int SlowWarnMs { get; init; } = 800;
        // [B5] Những gì đã làm lúc bật, để tắt thì trả lại đúng như cũ
        private sealed class Armed
        {
            public required string Name;
            public required ICameraDriver Camera;
            public required string PreviousTrigger;
            public EventHandler<HObject>? Handler;
        }
        private readonly List<Armed> _armed = new();

        private CancellationTokenSource? _cts;               // hủy vòng đọc bit chụp / lượt đang chạy khi tắt
        private Task? _loop;                                 // vòng đọc bit chụp (chạy từng lượt nối tiếp nhau)
        private volatile bool _accepting;                    // false = không nhận ảnh mới (lúc tắt / đã tắt)
        private int _dropped;
        private Timer? _watchdog;                            // [B5]
        private bool _stopping;                              // [B5] đang trong StopAsync: không nhận Start / Stop lần hai

        // Ảnh chờ: camera bắn ảnh vào đây, vòng bit chụp lấy ra. Chỉ giữ MỘT ảnh.
        private readonly object _frameGate = new();
        private (string Camera, HImage Image, long Tick)? _pending;
        private readonly SemaphoreSlim _frameSignal = new(0);

        /// <summary>Tạo vòng chụp tự động: PLC, các camera, cài đặt tự động, bảng FOV, hàm xử lý ảnh và các hàm báo log / thông báo.</summary>
        public VisionCycle(
            IPlcDriver plc,
            IReadOnlyList<(string Name, ICameraDriver Camera)> cameras,
            AutoSettings settings,
            FovTable fovTable,
            FrameProcessor process,
            Action<string> log)
        {
            _plc = plc ?? throw new ArgumentNullException(nameof(plc));
            _cameras = cameras ?? throw new ArgumentNullException(nameof(cameras));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _fovTable = fovTable ?? throw new ArgumentNullException(nameof(fovTable));
            _process = process ?? throw new ArgumentNullException(nameof(process));
            _log = log ?? (_ => { });
        }

        public CycleState State
        {
            get { lock (_gate) return _state; }
        }

        /// <summary>Đổi trạng thái. Bắn từ luồng nền: ViewModel phải tự Dispatcher về giao diện.</summary>
        public event Action<CycleState>? StateChanged;

        /// <summary>[B5] Tự động bị tắt vì lỗi (camera ngừng lấy ảnh, mất PLC...). Kèm lý do.</summary>
        public event Action<string>? Faulted;

        /// <summary>
        /// Thông báo cần người vận hành thấy nhưng KHÔNG tắt tự động: bit chụp = 1 mà không có ảnh, FOV sai...
        /// (những lượt này không ghi kết quả cho PLC). Bắn từ luồng nền.
        /// </summary>
        public event Action<string>? Notice;

        /// <summary>Thời gian giữ một ảnh về TRƯỚC khi thấy bit chụp = 1 (bit và trigger gần như cùng lúc, đọc bit có độ trễ).</summary>
        private int EarlyFrameMs => Math.Max(200, _settings.PollMs * 5);

        /// <summary>Bật tự động. Trả về lý do nếu chưa bật được (có thể nhiều dòng), null nếu đã bật.</summary>
        public string? Start()
        {
            lock (_gate)
            {
                if (_stopping) return "Đang tắt tự động, chờ một chút.";
                if (_state != CycleState.Stopped) return "Đang chạy tự động rồi.";
            }
            // [B6] Lượt của lần chạy trước (bị treo khi tắt) vẫn chưa xong thì chưa cho bật lại
            if (_loop is { IsCompleted: false }) return "Lượt xử lý của lần chạy trước vẫn chưa kết thúc, chờ một chút.";

            var problems = CheckReady();
            if (problems.Count > 0) return string.Join(Environment.NewLine, problems);

            // [B5] Bật từng camera. Hỏng ở camera nào thì trả lại hết những camera đã bật trước đó.
            try
            {
                foreach (var (name, camera) in _cameras)
                {
                    var armed = new Armed { Name = name, Camera = camera, PreviousTrigger = camera.TriggerMode };

                    if (!camera.SetTriggerMode(CameraTriggerModes.Hardware))
                    {
                        Disarm();
                        return $"Không chuyển được camera {name} sang Hardware trigger: {camera.LastError}";
                    }
                    _armed.Add(armed);                       // từ đây trở đi, Disarm sẽ trả lại trigger cũ

                    string cameraName = name;                // biến riêng cho lambda, không dùng biến vòng lặp
                    armed.Handler = (_, frame) => OnFrame(cameraName, frame);
                    camera.OnImageGrabbed += armed.Handler;

                    camera.StartGrabbing();
                    if (!camera.IsGrabbing)
                    {
                        Disarm();
                        return $"Camera {name} không bật được acquisition: {camera.LastError}";
                    }
                }
            }
            catch (Exception ex)
            {
                Disarm();
                return $"Lỗi khi bật camera: {ex.Message}";
            }

            _cts = new CancellationTokenSource();
            _watchdog = new Timer(_ => CheckCameras(), null, WatchdogPeriod, WatchdogPeriod);

            Interlocked.Exchange(ref _dropped, 0);
            ClearPending();
            _accepting = true;      // [B6] từ đây mới nhận ảnh
            SetState(CycleState.Waiting);
            var token = _cts.Token;
            _loop = Task.Run(() => LoopAsync(token));

            string lines = string.Join(", ", _cameras.Select(c => $"{c.Name}: {c.Camera.HardwareLine}"));
            _log($"[tự động] Bật. PLC {_settings.PlcName}. Chờ bit chụp {_settings.CaptureBit} = 1 rồi hardware trigger – {lines}.");
            return null;
        }

        /// <summary>
        /// [B5] Tắt tự động: ngừng nhận ảnh mới → cho lượt đang chạy chạy NỐT (tối đa StopGrace) → hủy nếu quá giờ
        /// → dừng acquisition → trả trigger cũ.
        /// </summary>
        public async Task StopAsync()
        {
            lock (_gate)
            {
                if (_state == CycleState.Stopped || _stopping) return;
                _stopping = true;
            }

            try
            {
                _watchdog?.Dispose();
                _watchdog = null;

                // 1. Ngừng nhận ảnh: cờ trước, gỡ handler sau. Vòng bit chụp tự thoát sau lượt đang chạy.
                _accepting = false;
                foreach (var a in _armed)
                    if (a.Handler != null) a.Camera.OnImageGrabbed -= a.Handler;
                _frameSignal.Release();                                          // đánh thức lượt đang chờ ảnh

                // 2. Chờ lượt đang chạy xong
                var loop = _loop;
                if (loop != null)
                {
                    bool done = await Task.WhenAny(loop, Task.Delay(StopGrace)).ConfigureAwait(false) == loop;
                    if (!done)
                    {
                        _log($"[tự động] Lượt đang chạy quá {StopGrace.TotalSeconds:0} s, hủy.");
                        _cts?.Cancel();
                        done = await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false) == loop;
                        if (!done) _log("[tự động] ⚠ Lượt vẫn chưa dừng sau khi hủy (có thể đang kẹt chờ PLC). Vẫn tắt camera.");
                    }
                }
                _cts?.Cancel();

                // 3. Dừng acquisition, trả trigger cũ, bỏ ảnh còn chờ
                Disarm();
                ClearPending();
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                lock (_gate) _stopping = false;
                SetState(CycleState.Stopped);
                _log("[tự động] Tắt.");
            }
        }

        // ---------- [B5] Camera ----------

        /// <summary>Gỡ handler, dừng acquisition, trả trigger mode cũ cho mọi camera đã bật. Không ném lỗi.</summary>
        private void Disarm()
        {
            foreach (var a in _armed)
            {
                try
                {
                    if (a.Handler != null) a.Camera.OnImageGrabbed -= a.Handler;   // gỡ lại cũng không sao
                    a.Camera.StopGrabbing();
                    if (!a.Camera.SetTriggerMode(a.PreviousTrigger))
                        _log($"[tự động] Không trả được camera {a.Name} về '{a.PreviousTrigger}': {a.Camera.LastError}");
                }
                catch (Exception ex)
                {
                    _log($"[tự động] Lỗi khi tắt camera {a.Name}: {ex.Message}");
                }
            }
            _armed.Clear();
        }

        /// <summary>
        /// Mỗi giây: camera nào ngừng lấy ảnh (mất kết nối, có người bấm "Dừng xem", chỉnh tham số...)
        /// thì tắt tự động và báo lỗi. Không kiểm tra thì trigger bị mất mà không ai biết.
        /// </summary>
        private void CheckCameras()
        {
            if (State == CycleState.Stopped) return;

            foreach (var a in _armed.ToList())
            {
                string? reason =
                    !a.Camera.IsConnected ? "mất kết nối" :
                    !a.Camera.IsGrabbing ? "ngừng lấy ảnh (có thể do bấm Dừng xem hoặc chỉnh tham số)" :
                    a.Camera.TriggerMode != CameraTriggerModes.Hardware ? $"bị đổi trigger sang '{a.Camera.TriggerMode}'" :
                    null;

                if (reason != null)
                {
                    Fault($"Camera {a.Name} {reason}. Đã tắt tự động.");
                    return;
                }
            }
        }

        /// <summary>Tắt tự động vì lỗi, báo cho giao diện.</summary>
        private void Fault(string reason)
        {
            _log("[tự động] LỖI: " + reason);
            _ = Task.Run(async () =>
            {
                await StopAsync().ConfigureAwait(false);
                Faulted?.Invoke(reason);
            });
        }

        /// <summary>Thông báo cho người vận hành (không tắt tự động).</summary>
        private void Notify(string text)
        {
            _log("[tự động] ⚠ " + text);
            Notice?.Invoke(text);
        }

        // ---------- Ảnh về ----------

        /// <summary>
        /// Có ảnh từ một camera. Chạy trên LUỒNG LẤY ẢNH của camera: chỉ cất ảnh vào chỗ chờ rồi trả về ngay.
        /// Đã có ảnh đang chờ (chưa được lấy) thì bỏ ảnh mới.
        /// </summary>
        private void OnFrame(string camera, HObject frame)
        {
            try
            {
                if (!_accepting) return;

                lock (_frameGate)
                {
                    if (_pending != null)
                    {
                        int n = Interlocked.Increment(ref _dropped);
                        _log($"[tự động] ⚠ BỎ ẢNH từ camera {camera}: đang có ảnh khác chờ xử lý (lần thứ {n}). " +
                             "Kiểm tra trigger / chương trình PLC có bắn đúp không.");
                        return;
                    }
                    _pending = (camera, new HImage(frame), Environment.TickCount64);
                }
                _frameSignal.Release();
            }
            catch (Exception ex)
            {
                _log($"[tự động] Không đọc được ảnh từ camera {camera}: {ex.Message}");
            }
            finally
            {
                frame.Dispose();          // HImage đã có bản riêng, frame gốc giải phóng ngay
            }
        }

        /// <summary>Lấy ảnh đang chờ (nhận quyền sở hữu), hoặc null.</summary>
        private (string Camera, HImage Image, long Tick)? TakePending()
        {
            lock (_frameGate)
            {
                var p = _pending;
                _pending = null;
                return p;
            }
        }

        /// <summary>Bỏ ảnh đang chờ xử lý (nếu có) và giải phóng bộ nhớ ảnh.</summary>
        private void ClearPending() => TakePending()?.Image.Dispose();

        /// <summary>Bit chụp = 0: ảnh về đã lâu mà không có bit chụp thì bỏ (ảnh lạ / nhiễu trigger).</summary>
        private void DropStrayFrame()
        {
            lock (_frameGate)
            {
                if (_pending is not { } p || Environment.TickCount64 - p.Tick <= EarlyFrameMs) return;
                _pending = null;
                p.Image.Dispose();
                _log($"[tự động] ⚠ Ảnh từ camera {p.Camera} về khi bit chụp {_settings.CaptureBit} = 0: bỏ qua.");
            }
        }

        /// <summary>
        /// Chờ ảnh tối đa ImageWaitMs (nhận quyền sở hữu ảnh). Ảnh về sớm hơn lúc thấy bit chụp quá EarlyFrameMs coi là ảnh cũ, bỏ.
        /// null = hết giờ, hoặc đang tắt.
        /// </summary>
        private async Task<(string Camera, HImage Image)?> WaitFrameAsync(CancellationToken ct)
        {
            long seenAt = Environment.TickCount64;
            long deadline = seenAt + _settings.ImageWaitMs;
            while (_accepting)
            {
                var p = TakePending();
                if (p is { } frame)
                {
                    if (seenAt - frame.Tick <= EarlyFrameMs) return (frame.Camera, frame.Image);
                    frame.Image.Dispose();
                    _log($"[tự động] ⚠ Bỏ ảnh cũ từ camera {frame.Camera} (về trước bit chụp quá {EarlyFrameMs} ms).");
                    continue;
                }
                long left = deadline - Environment.TickCount64;
                if (left <= 0) return null;
                await _frameSignal.WaitAsync(TimeSpan.FromMilliseconds(left), ct).ConfigureAwait(false);
            }
            return null;
        }

        // =====================================================================
        //  Vòng bit chụp: đọc bit chụp mỗi PollMs; = 1 thì chạy MỘT lượt, xong rồi đọc tiếp.
        //  Lỗi đọc / ghi PLC → tắt tự động.
        // =====================================================================
        private async Task LoopAsync(CancellationToken ct)
        {
            bool waitRelease = false;
            while (_accepting && !ct.IsCancellationRequested)
            {
                bool capture;
                try
                {// đọc bit chụp từ plc 
                    capture = await _plc.ReadBitAsync(_settings.CaptureBit, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Fault($"Không đọc được bit chụp {_settings.CaptureBit} trên PLC {_settings.PlcName}: {ex.Message}");
                    break;
                }

                if (!capture) waitRelease = false;

                if (!capture||waitRelease)
                {
                    DropStrayFrame();//bỏ các frame ảnh còn trong bộ nhớ lúc chưa có tín hiệu chụp
                    try { await Task.Delay(_settings.PollMs, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                string? fatal = await RunOneAsync(ct).ConfigureAwait(false);// chụp và chạy 
                waitRelease = true;
                if (fatal != null)
                {
                    Fault(fatal);
                    break;
                }
            }
        }

        /// <summary>
        /// MỘT lượt (bit chụp đã = 1). Trả về lý do khi không đọc / ghi được PLC (phải tắt tự động), null nếu ổn.
        /// </summary>
        private async Task<string?> RunOneAsync(CancellationToken ct)
        {
            SetState(CycleState.Processing);

            //tạo bộ đếm xử lý thời gian chạy vision
            var total = Stopwatch.StartNew();
            var sw = new Stopwatch();
            long msWait = 0, msFov = 0, msProcess = 0, msReport = 0;

            int fov = -1;
            FovEntry? entry = null;
            HImage? image = null;
            bool imageHandedOver = false;     // đã giao ảnh cho _process thì _process lo Dispose

            try
            {
                // ---- 1. Chờ ảnh (trigger cứng sau bit chụp) ----
                sw.Restart();
                var frame = await WaitFrameAsync(ct).ConfigureAwait(false);
                msWait = sw.ElapsedMilliseconds;
                image = frame?.Image;

                // ---- 2.  ----
               // await _plc.WriteBitAsync(_settings.CaptureBit, false, ct).ConfigureAwait(false);

                if (frame is not { } f)
                {
                    if (_accepting)
                        Notify($"Bit chụp {_settings.CaptureBit} = 1 nhưng quá {_settings.ImageWaitMs} ms không có ảnh. " +
                               "Không ghi kết quả. Kiểm tra trigger / dây camera.");
                    return null;
                }
                string camera = f.Camera;

                // ---- 3. Đọc FOV (PLC đã ghi trước khi bật bit chụp) và kiểm tra ----
                sw.Restart();
                fov = await _plc.ReadWordAsync(_settings.FovRegister, ct).ConfigureAwait(false);
                string? fovError = CheckFov(fov, camera, out entry);
                msFov = sw.ElapsedMilliseconds;
                if (fovError != null)
                {

                    Notify(fovError + " Không ghi kết quả."); await _plc.WriteBitAsync(entry!.NgBit,true, ct).ConfigureAwait(false); _log($"[tự động] Đã báo NG ({entry.NgBit}) cho PLC.");// lam them
                    return null;
                }

                // ---- 4. Xử lý ảnh, ghi độ bù. Lỗi → NG ----
                sw.Restart();
                var result = new FrameResult(RunVerdict.Error, QrState.None);
                imageHandedOver = true;
                try
                {
                    result = await _process(fov, camera, f.Image, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;                                   // bị hủy khi tắt: xử lý ở catch ngoài
                }
                catch (Exception ex)
                {
                    _log($"[tự động] LỖI xử lý ảnh FOV {fov}: {ex.Message}");
                }
                msProcess = sw.ElapsedMilliseconds;

                // ---- 5. Bit OK hoặc NG của FOV = tín hiệu xong ----
                sw.Restart();
                bool ok = result.Verdict == RunVerdict.Ok;
                await _plc.WriteBitAsync(ok ? entry!.OkBit : entry!.NgBit, true, ct).ConfigureAwait(false);
                msReport = sw.ElapsedMilliseconds;

                long ms = total.ElapsedMilliseconds;
                string verdict = ok ? $"OK ({entry.OkBit})" : $"NG ({entry.NgBit})" + (result.Verdict == RunVerdict.Error ? " – do lỗi" : "");
                _log($"[tự động] FOV {fov}, {camera}: chờ ảnh {msWait} ms · đọc FOV {msFov} ms · xử lý {msProcess} ms · " +
                     $"báo PLC {msReport} ms · tổng {ms} ms → {verdict}");
                if (ms > SlowWarnMs)
                    _log($"[tự động] ⚠ Lượt chậm: {ms} ms (ngưỡng {SlowWarnMs} ms).");
                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Bị hủy vì tắt tự động mà lượt kẹt quá lâu: FOV đã biết thì cố báo NG để PLC không chờ mãi
                _log($"[tự động] Lượt FOV {fov} bị hủy khi tắt tự động.");
                if (entry != null) await TryReportNgAsync(entry).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                // Lỗi đọc / ghi PLC giữa chừng: FOV đã biết thì thử báo NG một lần; vẫn phải tắt tự động
                _log($"[tự động] LỖI giao tiếp PLC trong lượt FOV {fov}: {ex.Message}");
                if (entry != null) await TryReportNgAsync(entry).ConfigureAwait(false);
                return $"Lỗi đọc / ghi PLC {_settings.PlcName}: {ex.Message}";
            }
            finally
            {
                if (!imageHandedOver) image?.Dispose();
                if (_accepting) SetState(CycleState.Waiting);
            }
        }

        /// <summary>
        /// FOV có trong bảng, đang bật, đúng camera vừa chụp, có Bit OK / NG hợp lệ không. null = hợp lệ (entry = dòng FOV).
        /// </summary>
        private string? CheckFov(int fov, string camera, out FovEntry? entry)
        {
            entry = _fovTable.Find(fov);
            string reg = _settings.FovRegister;
            if (entry == null) return $"FOV {fov} (đọc từ {reg}) không có trong bảng FOV.";
            if (!entry.Enabled) return $"FOV {fov} (đọc từ {reg}) đang tắt trong bảng FOV.";

            string expected = (entry.Camera ?? "").Trim();
            if (expected.Length > 0 && !string.Equals(expected, camera.Trim(), StringComparison.OrdinalIgnoreCase))
                return $"FOV {fov} gán cho camera '{expected}' nhưng ảnh đến từ camera '{camera}'.";

            var errors = new List<string>();
            AutoSettings.Check(errors, $"Bit OK của FOV {fov}", (entry.OkBit ?? "").Trim(), DeviceClass.Bit);
            AutoSettings.Check(errors, $"Bit NG của FOV {fov}", (entry.NgBit ?? "").Trim(), DeviceClass.Bit);
            return errors.Count > 0 ? string.Join(" ", errors) : null;
        }

        /// <summary>Cố bật bit NG của FOV (khi lượt hỏng giữa chừng). Không dùng token của lượt; tối đa 3 s.</summary>
        private async Task TryReportNgAsync(FovEntry entry)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await _plc.WriteBitAsync(entry.NgBit, true, timeout.Token).ConfigureAwait(false);
                _log($"[tự động] Đã báo NG ({entry.NgBit}) cho PLC.");
            }
            catch (Exception ex)
            {
                _log($"[tự động] Không báo được NG cho PLC: {ex.Message}");
            }
        }

        // ---------- Điều kiện bật tự động ----------

        /// <summary>Kiểm tra đủ điều kiện bật tự động (cài đặt hợp lệ, PLC đã nối, có camera...). Trả danh sách lỗi; rỗng là được chạy.</summary>
        private List<string> CheckReady()
        {
            var problems = new List<string>(_settings.Validate());

            if (!_plc.IsConnected)
                problems.Add($"PLC {_settings.PlcName} chưa kết nối.");

            if (_cameras.Count == 0)
                problems.Add("Không có camera nào để chạy tự động.");
            foreach (var (name, camera) in _cameras)
            {
                if (!camera.IsConnected) problems.Add($"Camera {name} chưa kết nối.");
                else if (camera.IsGrabbing) problems.Add($"Camera {name} đang xem live: tắt xem trước khi bật tự động.");   // [B5]
            }

            if (_fovTable.LoadError != null)
            {
                problems.Add($"Bảng FOV lỗi, không chạy được: {_fovTable.LoadError}");
            }
            else
            {
                var enabled = _fovTable.Entries.Where(e => e.Enabled).ToList();
                if (enabled.Count == 0) problems.Add("Bảng FOV chưa có FOV nào đang bật.");

                string? tableError = FovTable.Validate(enabled);
                if (tableError != null) problems.Add("Bảng FOV: " + tableError);

                string? captureKey = PlcAddress.TryParse(_settings.CaptureBit, out var captureAddress, out _) ? captureAddress.ToString() : null;
                foreach (var entry in enabled)
                {
                    string cam = (entry.Camera ?? "").Trim();
                    if (cam.Length > 0 && !_cameras.Any(c => string.Equals(c.Name.Trim(), cam, StringComparison.OrdinalIgnoreCase)))
                        problems.Add($"FOV {entry.Fov} gán camera '{cam}' nhưng camera này không có hoặc chưa kết nối.");

                    // Mỗi FOV đang bật phải có Bit OK và Bit NG (cột trong bảng FOV), khác bit chụp
                    foreach (var (label, text) in new[] { ("OK", entry.OkBit), ("NG", entry.NgBit) })
                    {
                        string t = (text ?? "").Trim();
                        if (!AutoSettings.Check(problems, $"Bit {label} của FOV {entry.Fov} (bảng FOV)", t, DeviceClass.Bit)) continue;
                        if (captureKey != null && PlcAddress.TryParse(t, out var a, out _) && a.ToString() == captureKey)
                            problems.Add($"Bit {label} của FOV {entry.Fov} trùng bit chụp {_settings.CaptureBit}.");
                    }
                }
            }

            return problems;
        }

        /// <summary>Đổi trạng thái vòng tự động và báo ra ngoài (chỉ báo khi trạng thái thật sự đổi).</summary>
        private void SetState(CycleState state)
        {
            lock (_gate)
            {
                if (_state == state) return;
                _state = state;
            }
            StateChanged?.Invoke(state);
        }
    }
}
