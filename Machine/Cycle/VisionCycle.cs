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
    /// Chu kỳ vision tự động, CHỈ hardware trigger. Xem bảng luồng:
    /// ảnh về → đọc FOV → hạ kết quả cũ → xử lý → báo OK/NG/Err + QR → Done = 1 (PLC tự hạ Done trước khi trigger).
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

        private CancellationTokenSource? _cts;               // [B5] hủy lượt đang chạy khi tắt
        private readonly SemaphoreSlim _busy = new(1, 1);   // 1 = rảnh. Ai lấy được thì được chạy một lượt
        private volatile bool _accepting;                    // false = không nhận ảnh mới (lúc tắt / đã tắt)
        private int _dropped;
        private Timer? _watchdog;                            // [B5]
        private bool _stopping;                              // [B5] đang trong StopAsync: không nhận Start / Stop lần hai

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

        /// <summary>Bật tự động. Trả về lý do nếu chưa bật được (có thể nhiều dòng), null nếu đã bật.</summary>
        public string? Start(RunMode mode)
        {
            lock (_gate)
            {
                if (_stopping) return "Đang tắt tự động, chờ một chút.";
                if (_state != CycleState.Stopped) return "Đang chạy tự động rồi.";
            }
            // [B6] Lượt của lần chạy trước (bị treo khi tắt) vẫn chưa xong thì chưa cho bật lại
            if (_busy.CurrentCount == 0) return "Lượt xử lý của lần chạy trước vẫn chưa kết thúc, chờ một chút.";

            var problems = CheckReady(mode);
            if (problems.Count > 0) return string.Join(Environment.NewLine, problems);

            // [B5] Bật từng camera. Hỏng ở camera nào thì trả lại hết những camera đã bật trước đó.
            //try
            //{
            //    foreach (var (name, camera) in _cameras)
            //    {
            //        var armed = new Armed { Name = name, Camera = camera, PreviousTrigger = camera.TriggerMode };

            //        if (!camera.SetTriggerMode(CameraTriggerModes.Hardware))
            //        {
            //            Disarm();
            //            return $"Không chuyển được camera {name} sang Hardware trigger: {camera.LastError}";
            //        }
            //        _armed.Add(armed);                       // từ đây trở đi, Disarm sẽ trả lại trigger cũ

            //        string cameraName = name;                // biến riêng cho lambda, không dùng biến vòng lặp
            //        armed.Handler = (_, frame) => OnFrame(cameraName, frame);
            //        camera.OnImageGrabbed += armed.Handler;

            //        camera.StartGrabbing();
            //        if (!camera.IsGrabbing)
            //        {
            //            Disarm();
            //            return $"Camera {name} không bật được acquisition: {camera.LastError}";
            //        }
            //    }
            //}
            //catch (Exception ex)
            //{
            //    Disarm();
            //    return $"Lỗi khi bật camera: {ex.Message}";
            //}

            _cts = new CancellationTokenSource();
            _watchdog = new Timer(_ => CheckCameras(), null, WatchdogPeriod, WatchdogPeriod);

            Interlocked.Exchange(ref _dropped, 0);
            _accepting = true;      // [B6] từ đây mới nhận ảnh
            SetState(CycleState.Waiting);
            string lines = string.Join(", ", _cameras.Select(c => $"{c.Name}: {c.Camera.HardwareLine}"));
            _log($"[tự động] Bật. PLC {_settings.PlcName}. Chờ hardware trigger – {lines}."); return null;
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

                // 1. Ngừng nhận ảnh: cờ trước, gỡ handler sau
                _accepting = false;                                              // [B6]
                foreach (var a in _armed)
                    if (a.Handler != null) a.Camera.OnImageGrabbed -= a.Handler;

                // 2. [B6] Chờ lượt đang chạy xong = chờ lấy được _busy. Lấy được nghĩa là không còn lượt nào chạy.
                bool idle = await _busy.WaitAsync(StopGrace).ConfigureAwait(false);
                if (!idle)
                {
                    _log($"[tự động] Lượt đang chạy quá {StopGrace.TotalSeconds:0} s, hủy.");
                    _cts?.Cancel();
                    idle = await _busy.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    if (!idle) _log("[tự động] ⚠ Lượt vẫn chưa dừng sau khi hủy (có thể đang kẹt chờ PLC). Vẫn tắt camera.");
                }
                if (idle) _busy.Release();                                       // trả lại để lần bật sau dùng

                // 3. Dừng acquisition, trả trigger cũ
                Disarm();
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

        /// <summary>Có ảnh từ một camera. Bước 6 sẽ viết phần nhận ảnh; hiện chỉ giải phóng.</summary>
        /// <summary>
        /// [B6] Có ảnh từ một camera. Chạy trên LUỒNG LẤY ẢNH của camera: phải trả về thật nhanh,
        /// không được chờ xử lý ở đây (chặn luồng này thì camera không nhận được ảnh tiếp theo).
        /// </summary>
        private void OnFrame(string camera, HObject frame)
        {
            // Đang tắt / đã tắt: bỏ, không đụng gì tới PLC
            if (!_accepting)
            {
                frame.Dispose();
                return;
            }

            // Đang bận lượt trước: theo thiết kế không xảy ra → bỏ ảnh, KHÔNG đụng bit PLC (không làm hỏng lượt đang chạy)
            if (!_busy.Wait(0))
            {
                frame.Dispose();
                int n = Interlocked.Increment(ref _dropped);
                _log($"[tự động] ⚠ BỎ ẢNH từ camera {camera}: ảnh về khi lượt trước chưa xong (lần thứ {n}). " +
                     "Kiểm tra dây trigger / chương trình PLC có bắn đúp không.");
                return;
            }

            // Đã giữ _busy. Từ đây trở đi, RunOneAsync chịu trách nhiệm Release.
            HImage image;
            try
            {
                image = new HImage(frame);
            }
            catch (Exception ex)
            {
                _busy.Release();
                _log($"[tự động] Không đọc được ảnh từ camera {camera}: {ex.Message}");
                return;
            }
            finally
            {
                frame.Dispose();          // HImage đã có bản riêng, frame gốc giải phóng ngay
            }

            var ct = _cts?.Token ?? CancellationToken.None;
            _ = Task.Run(() => RunOneAsync(camera, image, ct));
        }

        /// <summary>
        /// [B6] Một lượt. Bước 7 sẽ viết phần đọc FOV / báo PLC theo bảng luồng.
        /// Quy tắc: NHẬN QUYỀN SỞ HỮU image, và LUÔN Release _busy khi xong.
        /// </summary>
        // =====================================================================
        //  [B7] MỘT LƯỢT — đúng thứ tự bảng luồng
        //  Quy tắc: ảnh đã nhận thì PHẢI kết thúc bằng Done = 1 (kể cả khi lỗi → báo Err).
        //  Chỉ khi không ghi nổi xuống PLC mới dừng tự động.
        // =====================================================================
        private async Task RunOneAsync(string camera, HImage image, CancellationToken ct)
        {
            SetState(CycleState.Processing);

            var total = Stopwatch.StartNew();
            var sw = new Stopwatch();
            long msFov = 0, msProcess = 0, msReport = 0;

            int fov = -1;
            var result = new FrameResult(RunVerdict.Error, QrState.None);
            bool imageHandedOver = false;     // đã giao ảnh cho _process thì _process lo Dispose
            string? fatal = null;             // khác null = không báo được PLC → dừng tự động

            try
            {
                // ---- Bước 1: PLC đã hạ Done trước khi trigger chưa ----
                sw.Restart();
                if (await _plc.ReadBitAsync(_settings.DoneBit, ct).ConfigureAwait(false))
                    _log($"[tự động] ⚠ Ảnh về nhưng Done ({_settings.DoneBit}) vẫn = 1: PLC chưa hạ Done trước khi trigger.");

                // ---- Bước 2: đọc FOV (PLC đã ghi trước khi trigger) và kiểm tra ----
                fov = await _plc.ReadWordAsync(_settings.FovRegister, ct).ConfigureAwait(false);
                string? fovError = CheckFov(fov, camera);
                msFov = sw.ElapsedMilliseconds;

                // ---- Bước 3: hạ kết quả cũ (Done do PLC hạ) ----
                // plc tự reset
              //  await ClearResultBitsAsync(ct).ConfigureAwait(false);

                // ---- Bước 4 (+5 tạm thời): xử lý ảnh, ghi độ bù ----
                if (fovError != null)
                {
                    _log($"[tự động] LỖI: {fovError}");
                    // result giữ Error
                }
                else
                {
                    sw.Restart();
                    imageHandedOver = true;
                    try
                    {
                        result = await _process(fov, camera, image, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;                                   // bị hủy khi tắt: xử lý ở catch ngoài
                    }
                    catch (Exception ex)
                    {
                        _log($"[tự động] LỖI xử lý ảnh FOV {fov}: {ex.Message}");
                        result = new FrameResult(RunVerdict.Error, QrState.None);
                    }
                    msProcess = sw.ElapsedMilliseconds;
                }

                // ---- Bước 6: báo kết quả, Done = 1 SAU CÙNG ----
                sw.Restart();
                await ReportAsync(result, ct).ConfigureAwait(false);
                msReport = sw.ElapsedMilliseconds;

                // ---- Thời gian từng chặng ----
                long ms = total.ElapsedMilliseconds;
                _log($"[tự động] FOV {fov}, {camera}: đọc FOV {msFov} ms · xử lý {msProcess} ms · báo PLC {msReport} ms · " +
                     $"tổng {ms} ms → {result.Verdict}{QrText(result.Qr)}");
                if (ms > SlowWarnMs)
                    _log($"[tự động] ⚠ Lượt chậm: {ms} ms (ngưỡng {SlowWarnMs} ms).");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Bị hủy vì tắt tự động mà lượt kẹt quá lâu: cố báo Err + Done để PLC không chờ mãi
                _log($"[tự động] Lượt FOV {fov} bị hủy khi tắt tự động.");
                await TryReportErrorAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Lỗi đọc / ghi PLC giữa chừng: thử báo Err + Done một lần; không được thì dừng tự động
                _log($"[tự động] LỖI giao tiếp PLC trong lượt FOV {fov}: {ex.Message}");
                if (!await TryReportErrorAsync().ConfigureAwait(false))
                    fatal = $"Không báo được kết quả về PLC {_settings.PlcName}: {ex.Message}";
            }
            finally
            {
                if (!imageHandedOver) image.Dispose();
                if (_accepting) SetState(CycleState.Waiting);
                _busy.Release();
            }

            if (fatal != null) Fault(fatal);        // gọi SAU khi Release: StopAsync cần lấy được _busy
        }

        /// <summary>[B7] FOV có trong bảng, đang bật, và đúng camera vừa chụp không. null = hợp lệ.</summary>
        private string? CheckFov(int fov, string camera)
        {
            var entry = _fovTable.Find(fov);
            if (entry == null) return $"FOV {fov} (đọc từ {_settings.FovRegister}) không có trong bảng FOV.";
            if (!entry.Enabled) return $"FOV {fov} đang tắt trong bảng FOV.";

            string expected = (entry.Camera ?? "").Trim();
            if (expected.Length > 0 && !string.Equals(expected, camera.Trim(), StringComparison.OrdinalIgnoreCase))
                return $"FOV {fov} gán cho camera '{expected}' nhưng ảnh đến từ camera '{camera}'.";

            return null;
        }

        /// <summary>[B7] Bước 3: hạ OK/NG/Err/QR về 0. KHÔNG đụng Done (PLC hạ).</summary>
        /// plc tự reset
        private async Task ClearResultBitsAsync(CancellationToken ct)
        {
            await _plc.WriteBitAsync(_settings.OkBit, false, ct).ConfigureAwait(false);
            await _plc.WriteBitAsync(_settings.NgBit, false, ct).ConfigureAwait(false);
            await _plc.WriteBitAsync(_settings.ErrBit, false, ct).ConfigureAwait(false);
            await _plc.WriteBitAsync(_settings.QrOkBit, false, ct).ConfigureAwait(false);
            await _plc.WriteBitAsync(_settings.QrFailBit, false, ct).ConfigureAwait(false);
        }

        /// <summary>[B7] Bước 6: ghi kết quả + QR, Done = 1 LÀ LỆNH CUỐI CÙNG.</summary>
        private async Task ReportAsync(FrameResult r, CancellationToken ct)
        {
            await _plc.WriteBitAsync(_settings.OkBit, r.Verdict == RunVerdict.Ok, ct).ConfigureAwait(false);
            await _plc.WriteBitAsync(_settings.NgBit, r.Verdict == RunVerdict.Ng, ct).ConfigureAwait(false);
            await _plc.WriteBitAsync(_settings.ErrBit, r.Verdict == RunVerdict.Error, ct).ConfigureAwait(false);
            await _plc.WriteBitAsync(_settings.QrOkBit, r.Qr == QrState.Read, ct).ConfigureAwait(false);
            await _plc.WriteBitAsync(_settings.QrFailBit, r.Qr == QrState.Failed, ct).ConfigureAwait(false);
            await _plc.WriteBitAsync(_settings.DoneBit, true, ct).ConfigureAwait(false);
        }

        /// <summary>[B7] Cố báo Err + Done (khi lượt hỏng giữa chừng). Không dùng token của lượt; tối đa 3 s. true = báo được.</summary>
        private async Task<bool> TryReportErrorAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await ReportAsync(new FrameResult(RunVerdict.Error, QrState.None), timeout.Token).ConfigureAwait(false);
                _log("[tự động] Đã báo Err + Done cho PLC.");
                return true;
            }
            catch (Exception ex)
            {
                _log($"[tự động] Không báo được Err cho PLC: {ex.Message}");
                return false;
            }
        }

        private static string QrText(QrState qr) => qr switch
        {
            QrState.Read => ", QR đọc được",
            QrState.Failed => ", QR KHÔNG đọc được",
            _ => ""
        };

        // ---------- Điều kiện bật tự động (bảng luồng) ----------

        private List<string> CheckReady(RunMode mode)
        {
            var problems = new List<string>(_settings.Validate());

            if (mode != RunMode.Live)
                problems.Add("Chỉ được bật tự động ở chế độ CHẠY THẬT. Chạy thử không ghi độ bù, PLC sẽ dùng độ bù cũ.");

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

                foreach (var entry in enabled)
                {
                    string cam = (entry.Camera ?? "").Trim();
                    if (cam.Length > 0 && !_cameras.Any(c => string.Equals(c.Name.Trim(), cam, StringComparison.OrdinalIgnoreCase)))
                        problems.Add($"FOV {entry.Fov} gán camera '{cam}' nhưng camera này không có hoặc chưa kết nối.");
                }
            }

            return problems;
        }

        private void 
            SetState(CycleState state)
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
