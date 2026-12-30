using Communication.Common;
using Communication.Common.Config;
using Communication.Fixtures;
using Communication.Plc;
using Machine.Signals;
using System.Globalization;

namespace Machine.Fixture
{
    /// <summary>
    /// Bắt tay robot ↔ khuôn test khi chạy tự động.
    ///   Bật: ghi 0 vào thanh ghi khuôn (D1001...) và hạ MỌI bit cho phép vào (M1161...), hỏi STATE (mở / đóng) và ASK (đang test / kết quả) từng khuôn.
    ///        KHÔNG đóng tất cả: khuôn đang mở giữ nguyên; chỉ khi một chồng có CẢ khuôn trên lẫn dưới cùng mở thì đóng khuôn trên.
    ///   Vòng chính (mỗi Hs.PollMs):
    ///     L1001 (Hs.PauseBit) = 1: mở cửa sửa khuôn → KHÔNG gửi lệnh đóng / mở nào, không bật bit cho phép vào mới; về 0 thì chạy tiếp.
    ///     M739 (Hs.PlacedBit) = 1: robot vừa BỎ HÀNG → đọc D642 → HẠ M739 → HẠ bit cho phép vào của khuôn đó → GẮN MÃ QR đầu hàng đợi ngay
    ///         → chờ robot lên Z > Hs.SafeZ → kiểm có hàng (M100x, và CHECKSENSOR nếu bật; khác nhau / không có hàng thì hỏi người,
    ///         trống thì BỎ mã) → ĐÓNG → chờ CLOSE OK → START. Đóng không được: mã giữ ở khuôn, Reset xong tự đóng lại + START.
    ///     M740 (Hs.PickedBit) = 1: robot vừa GẮP HÀNG RA → đọc D642 → HẠ M740 → HẠ bit cho phép vào → gỡ mã → chờ Z > Hs.SafeZ
    ///         → kiểm KHÔNG còn hàng (M100x, CHECKSENSOR nếu bật; còn hàng / khác nhau thì hỏi người) → ĐÓNG.
    ///     M741 (Hs.HoldingBit) = 1: robot ĐANG CẦM HÀNG (robot tự hạ) → mở MỌI khuôn trống mở được theo luật khuôn trên / dưới.
    ///     Khuôn test xong → mở (theo luật trên / dưới) → ghi MÃ KẾT QUẢ (2–5) vào D1001.
    ///     Bit cho phép vào (M1161 + số khuôn − 1): MỖI LÚC CHỈ 1 BIT = 1, chỉ bật cho khuôn đã mở xong.
    ///         M741 = 1 → khuôn trống hoặc khuôn đã test xong đang mở; M741 = 0 → chỉ khuôn đã test xong đang mở. Ưu tiên khuôn dưới.
    ///   D1001 chỉ là thông tin kết quả, KHÔNG phải điều kiện cho robot vào (robot vào theo bit cho phép vào):
    ///     0 (chưa có kết quả), 2–5 (kết quả), 6 (khuôn lỗi / mất kết nối). Không ghi mã EMPTY nữa.
    ///   Đóng không được sau vài lần → khuôn "lỗi chờ xử lý"; bấm Reset khuôn để dùng lại.
    /// Dừng chạy tự động khi mất liên lạc PLC (đọc / hạ bit / đọc số khuôn không được).
    /// Lệnh khuôn, đọc trạng thái khuôn, hộp thoại đi qua <c>onOwner</c> (luồng giao diện) để không chạy chồng.
    /// </summary>
    public sealed class FixtureHandshake : IDisposable
    {
        // Số lần thử ĐÓNG khuôn; hết số lần mà vẫn không đóng được thì khuôn thành 'lỗi chờ xử lý'
        private const int Attempts = 3;
        // Nghỉ giữa 2 lần thử đóng (ms)
        private const int RetryDelayMs = 1500;
        // Đọc bit lỗi liên tiếp quá số lần này thì coi như mất PLC → dừng bắt tay
        private const int MaxReadFailures = 5;

        // Cấu hình thiết bị: đọc các ô 'Bắt tay robot' (M739, M740, M741, D642, M1161, L1001, Z...)
        private readonly DeviceCatalog _catalog;
        // Bộ quản lý kết nối: lấy PLC chính và robot
        private readonly DeviceManager _manager;
        // Hàm lấy danh sách khuôn đang bật (gọi mỗi lần cần, vì danh sách có thể đổi)
        private readonly Func<IReadOnlyList<FixtureUnit>> _fixtures;
        // Hàng đợi mã QR và việc test đang chạy ở từng khuôn
        private readonly TestJobQueue _jobs;
        // Hàm chạy một việc trên luồng giao diện (mọi lệnh khuôn phải chạy ở đó để không chồng lệnh tay / tự động)
        private readonly Func<Func<Task>, Task> _onOwner;
        // Hàm hiện hộp thoại Có / Không
        private readonly Func<string, bool> _confirm;
        // Hàm ghi log
        private readonly Action<string> _log;
        // Dùng để dừng vòng bắt tay (Stop gọi Cancel)
        private CancellationTokenSource? _cts;

        // ---- Cấu hình đọc một lần khi Start ----
        // PLC chính và tên của nó (để ghi log khi mất liên lạc)
        private IPlcDriver _plc = null!;
        private string _plcName = "";
        // Bit robot bỏ hàng (M739), gắp ra (M740), đang cầm hàng (M741), mở cửa sửa khuôn (L1001); rỗng = không dùng
        private string _placedBit = "", _pickedBit = "", _holdingBit = "", _pauseBit = "";
        // Thanh ghi số khuôn robot vừa bỏ hàng / gắp ra (Hs.FixtureReg, D642)
        private string _reg = "";
        // Bit cho phép robot vào của khuôn 1 (Hs.EnableBaseBit, M1161); khuôn n = bit này + n − 1. null = không dùng
        private PlcAddress? _enableBase;
        // Chờ robot lên cao Z > _safeZ mới đóng khuôn
        private bool _useZ;
        private double _safeZ;
        // Kiểm CHECKSENSOR của khuôn cùng với bit có hàng PLC trước khi đóng
        private bool _useSensor;
        // Gửi STATE lúc bật tự động (Hs.UseState); tắt = khuôn chưa có lệnh STATE → đóng mọi khuôn chưa rõ / đang mở để biết trạng thái
        private bool _useState;
        // Trễ trước khi đóng (Hs.CloseDelayMs)
        private int _closeDelay;
        // Chu kỳ đọc bit (Hs.PollMs)
        private int _pollMs;

        // ---- Trạng thái khi chạy ----
        // Khuôn đang được bật bit cho phép vào (mỗi lúc chỉ 1 khuôn); null = không bit nào
        private int? _enabledNo;
        // Đang tạm dừng vì L1001 = 1
        private bool _paused;
        // Câu log đã ghi gần nhất theo từng khóa (LogOnce): cùng khóa, cùng câu thì không ghi lại
        private readonly Dictionary<string, string> _notes = new();

        // Bắn ra khi vòng bắt tay tự dừng vì lỗi (mất PLC...): vòng tự động nghe sự kiện này để dừng cả máy
        public event Action<string>? Stopped;
        // true = vòng bắt tay đang chạy
        public bool IsRunning { get; private set; }

        /// <param name="fixtures">Các khuôn đang bật. Chỉ gọi bên trong <paramref name="onOwner"/>.</param>
        /// <param name="onOwner">Chạy một việc trên luồng sở hữu các khuôn (luồng giao diện) và chờ nó xong.</param>
        /// <param name="confirm">Hỏi người dùng Có / Không (gọi trên luồng giao diện).</param>
        public FixtureHandshake(DeviceCatalog catalog, DeviceManager manager, Func<IReadOnlyList<FixtureUnit>> fixtures,
                                TestJobQueue jobs, Func<Func<Task>, Task> onOwner, Func<string, bool> confirm, Action<string> log)
        {
            _catalog = catalog;
            _manager = manager;
            _fixtures = fixtures;
            _jobs = jobs;
            _onOwner = onOwner;
            _confirm = confirm;
            _log = log;
        }

        /// <summary>Đọc ô cấu hình chung của Khuôn (vd "Hs.PlacedBit" → "M739"), bỏ dấu cách thừa. Ô trống thì lấy giá trị mặc định.</summary>
        private string Group(string key) => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, key).Trim();

        /// <summary>Đọc ô cấu hình chung của Khuôn dạng số nguyên, ép vào khoảng min..max; sai định dạng thì trả fallback.</summary>
        private int GroupInt(string key, int fallback, int min, int max)
            => int.TryParse(Group(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? Math.Clamp(v, min, max) : fallback;

        /// <summary>Bắt đầu. Trả về lỗi (chữ) nếu chưa đủ điều kiện; null nếu đã chạy. Chưa đặt bit bỏ hàng (M739) thì bỏ qua (trả về null, không chạy).</summary>
        public string? Start()
        {
            if (IsRunning) return null;
            string placed = Group("Hs.PlacedBit"), reg = Group("Hs.FixtureReg");
            // Chưa nhập bit robot bỏ hàng → không dùng bắt tay robot–khuôn (không báo lỗi)
            if (placed.Length == 0) return null;
            if (reg.Length == 0) return "Chưa đặt thanh ghi số khuôn đích (Hs.FixtureReg) cho bắt tay robot–khuôn.";
            if (MachinePlc.Find(_manager) is not { } main) return MachinePlc.MissingText(_manager) + " (cần cho bắt tay robot–khuôn)";
            var (cfg, plc) = main;

            // Bit cho phép vào của khuôn 1 (M1161): có thì phải là bit đúng định dạng
            PlcAddress? enableBase = null;
            string enable = Group("Hs.EnableBaseBit");
            if (enable.Length > 0)
            {
                if (!PlcAddress.TryParse(enable, out var a, out string? error)) return $"Bit cho phép robot vào (Hs.EnableBaseBit): {error}.";
                if (a.Class != DeviceClass.Bit) return $"Bit cho phép robot vào (Hs.EnableBaseBit): '{enable}' là thanh ghi, cần một bit (ví dụ M1161).";
                enableBase = a;
            }

            _plc = plc;
            _plcName = cfg.Name;
            _placedBit = placed;
            _pickedBit = Group("Hs.PickedBit");
            _holdingBit = Group("Hs.HoldingBit");
            _pauseBit = Group("Hs.PauseBit");
            _reg = reg;
            _enableBase = enableBase;
            _useZ = Group("Hs.UseSafeZ") != "false";
            _safeZ = GroupInt("Hs.SafeZ", 450, -100000, 100000);
            _useSensor = Group("Hs.UseCheckSensor") == "true";
            _useState = Group("Hs.UseState") == "true";
            _closeDelay = GroupInt("Hs.CloseDelayMs", 0, 0, 600000);
            _pollMs = GroupInt("Hs.PollMs", 50, 10, 1000);
            _enabledNo = null;
            _paused = false;
            _notes.Clear();

            if (_pickedBit.Length > 0 && string.Equals(_pickedBit, placed, StringComparison.OrdinalIgnoreCase))
                return $"Bit robot bỏ hàng (Hs.PlacedBit) và bit robot gắp ra (Hs.PickedBit) cùng là {placed}. Mặc định: bỏ hàng = M739, gắp ra = M740, cầm hàng = M741.";

            _cts = new CancellationTokenSource();
            IsRunning = true;
            var ct = _cts.Token;
            _ = Task.Run(() => LoopAsync(ct));

            _log($"[khuôn] Bắt tay robot: {placed}=1 bỏ hàng / {(_pickedBit.Length > 0 ? _pickedBit : "(chưa đặt)")}=1 gắp ra → đọc {reg}, hạ bit" +
                 $"; {(_holdingBit.Length > 0 ? _holdingBit : "(chưa đặt bit cầm hàng)")}=1 → mở các khuôn trống" +
                 $"; bit cho phép vào: {(_enableBase is { } b ? $"{b} + số khuôn − 1" : "KHÔNG dùng (chưa đặt Hs.EnableBaseBit)")}" +
                 $"; tạm dừng: {(_pauseBit.Length > 0 ? _pauseBit : "không dùng")}" +
                 $"; đóng khi Z > {(_useZ ? _safeZ.ToString(CultureInfo.InvariantCulture) : "(không kiểm Z)")}" +
                 $"; CHECKSENSOR: {(_useSensor ? "có" : "không")}.");
            return null;
        }

        /// <summary>Dừng vòng bắt tay robot – khuôn: báo hủy, vòng tự thoát ở lần chờ tiếp theo.</summary>
        public void Stop() => _cts?.Cancel();

        /// <summary>Vòng bắt tay chạy nền: khởi động, rồi lặp đọc L1001, M739, M740 và mở khuôn / bật bit cho phép vào.</summary>
        private async Task LoopAsync(CancellationToken ct)
        {
            string? stopReason = null;
            try
            {
                await StartupAsync(ct);
                int failures = 0;
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(_pollMs, ct);
                    bool place, picked;
                    try
                    {
                        // Đọc bit tạm dừng (L1001), bỏ hàng (M739), gắp ra (M740)
                        await UpdatePauseAsync(ct);
                        place = await _plc.ReadBitAsync(_placedBit, ct);
                        picked = _pickedBit.Length > 0 && await _plc.ReadBitAsync(_pickedBit, ct);
                        failures = 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (++failures >= MaxReadFailures) { stopReason = $"Mất liên lạc với {_plcName}: {ex.Message}"; break; }
                        continue;
                    }

                    // A: M739 = 1 → robot vừa bỏ hàng vào một khuôn
                    if (place)
                    {
                        stopReason = await HandlePlacedAsync(ct);
                        if (stopReason != null) break;
                    }
                    // B: M740 = 1 → robot vừa gắp hàng ra khỏi một khuôn
                    if (picked)
                    {
                        stopReason = await HandlePickedAsync(ct);
                        if (stopReason != null) break;
                    }
                    // Báo lỗi khuôn, mở khuôn test xong / khuôn trống (M741), bật bit cho phép vào
                    await AutoOpenAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { stopReason = ex.Message; }
            finally
            {
                // Dừng vì lý do gì cũng vậy: hạ mọi bit cho phép vào và ghi 0 vào thanh ghi khuôn → robot không vào khuôn nào
                await LowerAllEnableAsync("tắt tự động");
                await PublishAllClosedAsync("tắt tự động");
                IsRunning = false;
                _cts?.Dispose();
                _cts = null;
                if (stopReason != null) Stopped?.Invoke(stopReason);
            }
        }

        // =====================================================================
        //  Tạm dừng (L1001) và độ cao robot (Z)
        // =====================================================================

        /// <summary>Đọc bit mở cửa sửa khuôn (L1001); đổi trạng thái thì ghi log. Lỗi đọc ném ra (vòng chính đếm lỗi).</summary>
        private async Task UpdatePauseAsync(CancellationToken ct)
        {
            if (_pauseBit.Length == 0) return;
            bool paused = await _plc.ReadBitAsync(_pauseBit, ct);
            if (paused == _paused) return;
            _paused = paused;
            _log(paused
                ? $"[khuôn] {_pauseBit} = 1 (mở cửa sửa khuôn): TẠM DỪNG mọi lệnh đóng / mở khuôn."
                : $"[khuôn] {_pauseBit} = 0: chạy tiếp đóng / mở khuôn.");
        }

        /// <summary>
        /// Chờ chung (không giới hạn thời gian): gọi waitReason mỗi chu kỳ; null = đạt, thoát; khác null = câu lý do còn chờ
        /// (ghi log một lần cho tới khi câu đổi). Tắt tự động thì thoát (ném OperationCanceledException).
        /// </summary>
        private async Task WaitUntilAsync(string key, Func<Task<string?>> waitReason, CancellationToken ct)
        {
            try
            {
                while (await waitReason() is { } why)
                {
                    LogOnce(key, why);
                    await Task.Delay(Math.Max(_pollMs, 100), ct);
                }
            }
            finally { ClearNote(key); }
        }

        /// <summary>Chờ tới khi L1001 = 0 (không giới hạn thời gian). Đọc lỗi thì thử lại.</summary>
        private Task WaitUnpausedAsync(string what, CancellationToken ct)
        {
            if (_pauseBit.Length == 0) return Task.CompletedTask;
            return WaitUntilAsync("pause", async () =>
            {
                try { await UpdatePauseAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { return $"[khuôn - LỖI] {what}: đọc {_pauseBit} lỗi ({ex.Message}), thử lại."; }
                return _paused ? $"[khuôn] {what}: chờ {_pauseBit} về 0 mới đóng." : null;
            }, ct);
        }

        /// <summary>
        /// Chờ robot lên cao: Z hiện tại (đọc trực tiếp từ robot đang kết nối) > Hs.SafeZ. Không giới hạn thời gian;
        /// chưa kết nối robot / đọc lỗi thì chờ tiếp (ghi log một lần). Tắt tự động thì thoát.
        /// </summary>
        private Task WaitSafeZAsync(int no, CancellationToken ct) => WaitSafeZAsync($"Khuôn {no:00}", ct);

        /// <summary>Như trên; who = đối tượng ghi trong log (vd "Khuôn 03", "Bật tự động").</summary>
        private Task WaitSafeZAsync(string who, CancellationToken ct)
        {
            if (!_useZ) return Task.CompletedTask;
            return WaitUntilAsync("z", async () =>
            {
                var robot = _manager.ConnectedRobots().FirstOrDefault();
                if (robot.Driver == null) return $"[khuôn - LỖI] {who}: chưa có robot kết nối để đọc Z, chờ...";
                var p = await robot.Driver.GetCurrentPointAsync(ct);
                if (!p.Ok) return $"[khuôn - LỖI] {who}: không đọc được vị trí robot ({p.Error}), chờ...";
                return p.Point.Z > _safeZ ? null : $"[khuôn] {who}: chờ robot lên Z > {_safeZ} mới đóng.";
            }, ct);
        }

        // =====================================================================
        //  Bit cho phép robot vào (M1161 + số khuôn − 1)
        // =====================================================================

        /// <summary>Địa chỉ bit cho phép vào của khuôn số no; null nếu không dùng / ra ngoài giới hạn.</summary>
        private string? EnableAddress(int no)
            => _enableBase is { } b && no >= 1 && b.TryOffset(no - 1, out var a) ? a.ToString() : null;

        /// <summary>Ghi bit cho phép vào của khuôn no. null = ổn, ngược lại là lý do lỗi.</summary>
        private async Task<string?> WriteEnableAsync(int no, bool on, string why)
        {
            if (EnableAddress(no) is not { } address) return null;
            try
            {
                await _plc.WriteBitAsync(address, on);
                if (on) _enabledNo = no;
                else if (_enabledNo == no) _enabledNo = null;
                _log($"[khuôn] {(on ? "BẬT" : "HẠ")} bit cho phép vào khuôn {no:00}: {address} = {(on ? 1 : 0)} ({why}).");
                return null;
            }
            catch (Exception ex)
            {
                _log($"[khuôn - LỖI] Không ghi được bit cho phép vào khuôn {no:00} ({address} = {(on ? 1 : 0)}): {ex.Message}");
                return ex.Message;
            }
        }

        /// <summary>Hạ bit cho phép vào của mọi khuôn đang bật. Không ném lỗi.</summary>
        private async Task LowerAllEnableAsync(string why)
        {
            if (_enableBase == null) return;
            try
            {
                var numbers = await OnUiAsync(() => _fixtures().Select(d => d.FixtureNo).Distinct().ToList());
                foreach (int no in numbers)
                {
                    if (EnableAddress(no) is not { } address) continue;
                    try { await _plc.WriteBitAsync(address, false); }
                    catch (Exception ex) { _log($"[khuôn - LỖI] Không hạ được bit cho phép vào {address} ({why}): {ex.Message}"); }
                }
                _enabledNo = null;
                _log($"[khuôn] Đã hạ mọi bit cho phép vào ({why}).");
            }
            catch (Exception ex) { _log($"[khuôn - LỖI] Hạ bit cho phép vào ({why}): {ex.Message}"); }
        }

        /// <summary>
        /// Robot báo xong ở khuôn no (M739 / M740): hạ bit cho phép vào của khuôn đó (và bit đang bật nếu là khuôn khác).
        /// null = ổn; ngược lại là lý do dừng chạy tự động (không hạ được bit = mất liên lạc PLC).
        /// </summary>
        private async Task<string?> LowerEnableForAsync(int no, string why)
        {
            if (_enableBase == null) return null;
            if (_enabledNo is int other && other != no)
            {
                _log($"[khuôn - LỖI] Robot báo xong ở khuôn {no:00} nhưng bit cho phép vào đang bật cho khuôn {other:00}: hạ cả hai.");
                if (await WriteEnableAsync(other, false, why) is { } e1) return $"Không hạ được bit cho phép vào khuôn {other:00}: {e1}";
            }
            if (await WriteEnableAsync(no, false, why) is { } e2) return $"Không hạ được bit cho phép vào khuôn {no:00}: {e2}";
            return null;
        }

        // =====================================================================
        //  M739 / M740
        // =====================================================================

        /// <summary>
        /// Chung cho M739 (bỏ hàng) và M740 (gắp ra): đọc D642 (khuôn nào) → HẠ bit NGAY (báo robot app đã nhận) → tìm khuôn có số đó.
        /// Trả về (khuôn, null); (null, null) nếu không có khuôn số đó (đã log, bỏ qua lần này);
        /// (null, lý do) khi lỗi chung (không đọc được D642 / không hạ được bit) → dừng chạy tự động.
        /// </summary>
        private async Task<(FixtureUnit? Fixture, string? Stop)> TakeFixtureAsync(string bit, CancellationToken ct)
        {
            int no;
            try { no = await _plc.ReadWordAsync(_reg, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (null, $"Không đọc được thanh ghi số khuôn {_reg}: {ex.Message}"); }
            try { await _plc.WriteBitAsync(bit, false, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (null, $"Không hạ được bit {bit}: {ex.Message}"); }
            var fixture = await OnUiAsync(() => _fixtures().FirstOrDefault(d => d.FixtureNo == no));
            if (fixture == null)
                _log($"[khuôn - LỖI] {bit}=1 nhưng không có khuôn số {no:00} (đọc từ {_reg}) đang bật: đã hạ {bit}, bỏ qua. Kiểm tra lại khuôn này.");
            return (fixture, null);
        }

        /// <summary>
        /// M739 = 1: robot vừa BỎ HÀNG. Lấy khuôn (D642, hạ M739) → hạ bit cho phép vào → GẮN MÃ đầu hàng đợi ngay
        /// → chờ Z → kiểm có hàng → (chờ L1001 = 0) → đóng → START.
        /// Lỗi riêng của khuôn: đánh dấu lỗi chờ xử lý, các khuôn khác chạy tiếp. Trả về lý do dừng chạy tự động chỉ khi lỗi chung.
        /// </summary>
        private async Task<string?> HandlePlacedAsync(CancellationToken ct)
        {
            var (fixture, stop) = await TakeFixtureAsync(_placedBit, ct);
            if (fixture == null) return stop;
            int no = fixture.FixtureNo;

            // Robot đã ra: hạ bit cho phép vào của khuôn này TRƯỚC khi đóng
            if (await LowerEnableForAsync(no, "robot đã bỏ hàng vào") is { } enableError) return enableError;

            string? fault = await OnUiAsync(() => fixture.AutoFault);
            if (fault != null)
            {
                _log($"[khuôn - LỖI] {_placedBit}=1 → khuôn {no:00} đang lỗi chờ xử lý ({fault}): đã hạ {_placedBit}, không đóng. Xử lý xong bấm Reset khuôn.");
                return null;
            }
            _log($"[khuôn] {_placedBit}=1 → robot vừa bỏ hàng vào khuôn {no:00} ({fixture.Name}): đã hạ {_placedBit}.");
            await OnUiAsync(() => { fixture.MarkDoor(DoorSignal.Closed, "robot đã bỏ hàng vào"); return true; });

            // Gắn NGAY mã đầu hàng đợi vào khuôn (bước Placed): từ đây app biết khuôn có hàng, không coi là khuôn trống
            string? assignError = _jobs.OnPlaced(no);
            if (assignError != null) _log($"[khuôn - LỖI] {assignError}");

            await CloseAndStartAsync(fixture, "robot đã bỏ hàng vào", ct);
            return null;
        }

        /// <summary>
        /// Khuôn có hàng (vừa đặt, hoặc đã đặt mà chưa đóng được – vd sau Reset): chờ Z → kiểm có hàng → (chờ L1001 = 0) → đóng → START.
        /// Người xác nhận TRỐNG: BỎ mã vừa gắn, giữ khuôn mở làm khuôn trống. Đóng không được: khuôn lỗi chờ xử lý,
        /// mã giữ ở bước Placed (Reset xong vòng chính tự đóng lại và START).
        /// </summary>
        private async Task CloseAndStartAsync(FixtureUnit fixture, string what, CancellationToken ct)
        {
            int no = fixture.FixtureNo;

            // Chờ robot lên cao rồi mới kiểm hàng và đóng
            await WaitSafeZAsync(no, ct);
            if (_closeDelay > 0) await Task.Delay(_closeDelay, ct);

            // Kiểm có hàng: M100x (và CHECKSENSOR nếu bật); khác nhau / không có hàng thì hỏi người
            bool hasGoods = await CheckGoodsAsync(fixture, expectGoods: true);
            if (!hasGoods)
            {
                // Người dùng xác nhận TRỐNG: BỎ mã vừa gắn, giữ mở làm khuôn trống (vòng sau bật lại bit cho phép vào khi robot cầm hàng)
                _jobs.DropPlaced(no);
                _log($"[khuôn] Người dùng xác nhận khuôn {no:00} TRỐNG: bỏ mã vừa gắn, giữ mở, chờ robot bỏ hàng vào lại.");
                await OnUiAsync(() => { fixture.MarkDoor(DoorSignal.Empty, "người dùng xác nhận trống"); return true; });
                return;
            }

            // L1001 = 1 thì chờ về 0 rồi mới đóng
            await WaitUnpausedAsync($"Khuôn {no:00} có hàng", ct);
            if (!await CloseWithRetryAsync(fixture, automatic: true, what, ct)) return;
            // Đã đóng: dùng mã đã gắn (chưa có thì gắn mã đầu hàng đợi lúc này) và gửi START (lỗi chỉ ghi log)
            string? jobError = await _jobs.OnClosedAsync(no);
            if (jobError != null) _log($"[khuôn - LỖI] {jobError}");
        }

        /// <summary>
        /// Khuôn đã đặt hàng, có mã mà chưa START (bước Placed) và không còn lỗi (vd vừa Reset sau lỗi đóng, hoặc app bật lại):
        /// khuôn đang ĐÓNG → gửi START luôn; đang MỞ → chờ Z, kiểm có hàng, đóng rồi START. Chạy trong AutoOpenAsync (không tạm dừng).
        /// </summary>
        private async Task ResumePlacedAsync(CancellationToken ct)
        {
            var placed = await OnUiAsync(() => _fixtures()
                .Where(d => d.IsConnected && d.AutoFault == null && d.IsOpen != null && _jobs.IsPlaced(d.FixtureNo)).ToList());
            foreach (var d in placed)
            {
                ct.ThrowIfCancellationRequested();
                int no = d.FixtureNo;
                bool open = await OnUiAsync(() => d.IsOpen == true);
                if (!open)
                {
                    _log($"[khuôn] Khuôn {no:00} đã đóng, có mã chưa START: gửi START.");
                    string? jobError = await _jobs.OnClosedAsync(no);
                    if (jobError != null) _log($"[khuôn - LỖI] {jobError}");
                    continue;
                }
                _log($"[khuôn] Khuôn {no:00} đang mở, đã có hàng và mã nhưng chưa đóng (vd sau Reset): đóng và START.");
                await CloseAndStartAsync(d, "đóng lại khuôn đã đặt hàng", ct);
            }
        }

        /// <summary>
        /// M740 = 1: robot vừa GẮP HÀNG RA. Lấy khuôn (D642, hạ M740) → hạ bit cho phép vào → gỡ mã → chờ Z → kiểm KHÔNG còn hàng
        /// → (chờ L1001 = 0) → ĐÓNG. Còn hàng (người xác nhận) → khuôn lỗi chờ xử lý. Trả về lý do dừng chạy tự động chỉ khi lỗi chung.
        /// </summary>
        private async Task<string?> HandlePickedAsync(CancellationToken ct)
        {
            var (fixture, stop) = await TakeFixtureAsync(_pickedBit, ct);
            if (fixture == null) return stop;
            int no = fixture.FixtureNo;

            if (await LowerEnableForAsync(no, "robot đã gắp hàng ra") is { } enableError) return enableError;

            ClearNote(FixtureKey(no));
            // Gỡ bản ghi mã đã xong; khuôn thành khuôn trống
            _jobs.OnPickedOut(no);
            _log($"[khuôn] {_pickedBit}=1 → robot đã gắp hàng ra khỏi khuôn {no:00} ({fixture.Name}): đã hạ {_pickedBit}.");
            await OnUiAsync(() => { fixture.MarkDoor(DoorSignal.Closed, "robot đã gắp ra"); return true; });

            await WaitSafeZAsync(no, ct);
            if (_closeDelay > 0) await Task.Delay(_closeDelay, ct);

            // Kiểm KHÔNG còn hàng: M100x (và CHECKSENSOR nếu bật); còn hàng / khác nhau thì hỏi người
            bool stillHasGoods = await CheckGoodsAsync(fixture, expectGoods: false);
            if (stillHasGoods)
            {
                await FaultAsync(fixture, "robot đã gắp ra nhưng khuôn còn hàng (người dùng xác nhận). Lấy hàng ra");
                return null;
            }

            await WaitUnpausedAsync($"Khuôn {no:00} đã gắp ra", ct);
            // Khuôn trống: đóng như bấm tay (khóa an toàn chỉ cho đóng tự động khi có hàng)
            await CloseWithRetryAsync(fixture, automatic: false, "robot đã gắp ra", ct);
            return null;
        }

        /// <summary>
        /// Kiểm khuôn có hàng không: đọc bit có hàng PLC (M100x), thêm CHECKSENSOR nếu bật (Hs.UseCheckSensor).
        /// Tất cả cùng đúng như mong đợi (expectGoods) thì trả luôn; khác nhau, khác mong đợi hoặc đọc lỗi → hỏi người dùng.
        /// Trả về: true = có hàng, false = trống (theo PLC / cảm biến hoặc theo người dùng trả lời).
        /// </summary>
        private async Task<bool> CheckGoodsAsync(FixtureUnit fixture, bool expectGoods)
        {
            int no = fixture.FixtureNo;
            var (plcGoods, plcError) = await OnUiTaskAsync(() => fixture.ReadPlcGoodsAsync());
            bool? sensorGoods = null;
            string? sensorError = null;
            if (_useSensor) (sensorGoods, sensorError) = await OnUiTaskAsync(() => fixture.CheckSensorAsync());

            bool agree = plcGoods == expectGoods && (!_useSensor || sensorGoods == expectGoods);
            if (agree) return expectGoods;

            static string Text(bool? goods, string? error) => error != null ? $"không đọc được ({error})" : goods == true ? "CÓ hàng" : "TRỐNG";
            string detail = $"Bit có hàng PLC: {Text(plcGoods, plcError)}" + (_useSensor ? $"\nCHECKSENSOR: {Text(sensorGoods, sensorError)}" : "");
            _log($"[khuôn] Khuôn {no:00} ({fixture.Name}) {(expectGoods ? "robot vừa bỏ hàng" : "robot vừa gắp ra")}: " +
                 detail.Replace("\n", "; ") + ". Hỏi người dùng.");

            string question = expectGoods
                ? $"Robot vừa báo đã BỎ HÀNG vào khuôn {no:00} ({fixture.Name}).\n\n{detail}\n\nTrong khuôn CÓ HÀNG không?\n\n" +
                  "Có: đóng khuôn và chạy START.\nKhông: BỎ mã vừa gắn, giữ khuôn mở, chờ robot bỏ hàng vào."
                : $"Robot vừa báo đã GẮP HÀNG RA khỏi khuôn {no:00} ({fixture.Name}).\n\n{detail}\n\nTrong khuôn CÒN HÀNG không?\n\n" +
                  "Có (còn hàng): KHÔNG đóng, khuôn thành lỗi chờ xử lý; lấy hàng ra rồi bấm Reset khuôn.\nKhông (trống): đóng khuôn.";
            bool yes = await OnUiAsync(() => _confirm(question));
            await OnUiAsync(() => { fixture.SetGoodsByUser(yes); return true; });
            _log($"[khuôn] Người dùng trả lời khuôn {no:00}: {(yes ? "CÓ hàng" : "TRỐNG")}.");
            return yes;
        }

        /// <summary>
        /// Đóng khuôn, thử tối đa Attempts lần (nghỉ RetryDelayMs giữa các lần). automatic = true: qua khóa an toàn (phải có hàng);
        /// false: như bấm tay (dùng cho khuôn trống). RunCommandAsync tự ghi 0 vào D1001 trước khi gửi CLOSE.
        /// true = đã đóng; false = không đóng được → khuôn thành 'lỗi chờ xử lý'.
        /// </summary>
        private async Task<bool> CloseWithRetryAsync(FixtureUnit d, bool automatic, string what, CancellationToken ct)
        {
            int no = d.FixtureNo;
            string? last = null;
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                last = await OnUiTaskAsync(async () =>
                {
                    if (d.IsOpen == false) return (string?)null;
                    await d.WaitIdleAsync();
                    await d.RunCommandAsync(FixtureCommand.Close, automatic);
                    return d.IsOpen == false ? null : (string.IsNullOrWhiteSpace(d.Message) ? "khuôn không đổi trạng thái" : d.Message);
                });
                if (last == null) break;
                _log($"[khuôn - LỖI] ĐÓNG khuôn {no:00} ({what}) lần {attempt}/{Attempts}: {last}");
                if (attempt < Attempts) await Task.Delay(RetryDelayMs, ct);
            }
            if (last != null)
            {
                await FaultAsync(d, $"{what} nhưng không đóng được: {last}");
                return false;
            }
            _log($"[khuôn] Đã đóng khuôn {no:00} ({what}).");
            return true;
        }

        /// <summary>
        /// Khuôn bị lỗi / mất kết nối / chưa rõ mở-đóng (FixtureUnit.Abnormality) → ghi mã ERROR (mặc định 6) vào D1001 khuôn đó;
        /// hết lỗi → ghi lại 0. Ghi PLC lỗi thì lần sau thử lại. Chạy mỗi chu kỳ (đầu AutoOpenAsync).
        /// </summary>
        private async Task ReportFaultsAsync()
        {
            var units = await OnUiAsync(() => _fixtures().Select(u => (Unit: u, Why: u.Abnormality())).ToList());
            foreach (var (unit, why) in units)
            {
                int no = unit.FixtureNo;
                bool reported = _faultReported.TryGetValue(no, out string? lastWhy);
                if (why != null && !reported)
                {
                    string? error = await OnUiTaskAsync(() => unit.PublishDoorAsync(DoorSignal.Fault, why));
                    if (error == null)
                    {
                        _faultReported[no] = why;
                        _log($"[khuôn - LỖI] Khuôn {no:00} ({unit.Name}) {why}: đã báo PLC mã lỗi.");
                    }
                    else SkipLog(no, $"không báo được PLC khuôn lỗi ({why}): {error}");
                }
                else if (why == null && reported)
                {
                    bool stillFault = await OnUiAsync(() => unit.Door == DoorSignal.Fault);
                    string? error = stillFault ? await OnUiTaskAsync(() => unit.PublishDoorAsync(DoorSignal.Closed, "khuôn hết lỗi")) : null;
                    if (error == null)
                    {
                        _faultReported.Remove(no);
                        _log($"[khuôn] Khuôn {no:00} ({unit.Name}) hết lỗi ({lastWhy}): đã trả thanh ghi về 0.");
                    }
                    else SkipLog(no, $"không trả được thanh ghi về 0: {error}");
                }
            }
        }

        /// <summary>
        /// Khuôn lỗi riêng: hạ bit cho phép vào, báo PLC 0, đánh dấu lỗi chờ xử lý. Từ giờ app không tự mở / đóng / START khuôn này;
        /// các khuôn khác chạy bình thường. Bấm Reset khuôn (sau khi xử lý xong) để dùng lại.
        /// </summary>
        private async Task FaultAsync(FixtureUnit fixture, string reason)
        {
            await WriteEnableAsync(fixture.FixtureNo
                , false, "khuôn lỗi chờ xử lý");
            string? zero = await OnUiTaskAsync(() => fixture.PublishDoorAsync(DoorSignal.Closed, "khuôn lỗi chờ xử lý"));
            await OnUiAsync(() => { fixture.SetAutoFault(reason); return true; });
            _log($"[khuôn - LỖI] Khuôn {fixture.FixtureNo:00} ({fixture.Name}) LỖI CHỜ XỬ LÝ: {reason}." +
                 (zero != null ? $" Chú ý: chưa ghi được D1001 = 0 ({zero})." : "") +
                 " Các khuôn khác vẫn chạy. Xử lý xong bấm Reset khuôn này.");
        }

        // Lần chạy AutoOpen gần nhất (tối đa ~3 lần / giây)
        private DateTime _lastAutoOpen = DateTime.MinValue;
        // Khuôn vừa lỗi mở / báo PLC: không thử lại trước thời điểm này (nghỉ 30 giây)
        private readonly Dictionary<int, DateTime> _retryAt = new();
        // Khuôn đang được báo PLC mã ERROR: số khuôn → lý do đã báo
        private readonly Dictionary<int, string> _faultReported = new();

        /// <summary>Ghi log một lần theo khóa: cùng khóa mà câu không đổi thì không ghi lại (tránh log lặp mỗi chu kỳ).</summary>
        private void LogOnce(string key, string text)
        {
            if (_notes.TryGetValue(key, out var old) && old == text) return;
            _notes[key] = text;
            _log(text);
        }

        /// <summary>Xóa câu đã nhớ của khóa: lần sau cùng câu đó lại được ghi.</summary>
        private void ClearNote(string key) => _notes.Remove(key);

        /// <summary>Khóa LogOnce của một khuôn (lý do bỏ qua / chưa mở được).</summary>
        private static string FixtureKey(int no) => $"khuôn {no}";

        /// <summary>Ghi log một lần lý do bỏ qua của khuôn no.</summary>
        private void SkipLog(int no, string reason) => LogOnce(FixtureKey(no), $"[khuôn] Khuôn {no:00} {reason}");

        /// <summary>Khuôn TRỐNG = không có mã đang test và không chờ robot gắp ra.</summary>
        private bool IsEmpty(FixtureUnit d) => !_jobs.HasJob(d.FixtureNo) && !_jobs.NeedsPickOut(d.FixtureNo);

        /// <summary>Khuôn d có phải khuôn DƯỚI không (có khuôn khác ghi ô 'Dưới' = số khuôn d) — dùng để ưu tiên.</summary>
        private static bool IsLower(FixtureUnit d, IReadOnlyList<FixtureUnit> all)
            => all.Any(x => x != d && x.BelowNo > 0 && x.BelowNo == d.FixtureNo);

        /// <summary>
        /// Mỗi chu kỳ (tối đa 3 lần / giây):
        ///  0. Báo PLC khuôn lỗi / mất kết nối (mã ERROR), hết lỗi thì trả về 0.
        ///  1. Khuôn đã test xong: mở (theo luật trên / dưới) rồi ghi mã kết quả (2–5) vào D1001.
        ///  2. M741 = 1 (robot đang cầm hàng): mở MỌI khuôn trống đang đóng mở được theo luật trên / dưới (ưu tiên khuôn dưới).
        ///     Khuôn đang đóng, không có mã mà bit có hàng PLC = 1 thì không mở.
        ///  3. Bit cho phép vào: giữ / hạ bit đang bật; chưa có bit nào thì bật cho 1 khuôn (M741 = 1: khuôn trống hoặc test xong; = 0: khuôn test xong).
        /// L1001 = 1: bỏ bước 1, 2 (không mở) và không bật bit mới.
        /// </summary>
        private async Task AutoOpenAsync(CancellationToken ct)
        {
            if ((DateTime.Now - _lastAutoOpen).TotalMilliseconds < 300) return;
            _lastAutoOpen = DateTime.Now;

            await ReportFaultsAsync();

            // Khuôn đã đặt hàng, có mã mà chưa đóng / chưa START (vd vừa Reset sau lỗi đóng): đóng và START
            if (!_paused) await ResumePlacedAsync(ct);

            var (takeOut, closedEmpty) = await OnUiAsync(() =>
            {
                var enabled = _fixtures();
                var all = enabled.Where(d => d.IsConnected && d.AutoFault == null).OrderBy(d => d.FixtureNo).ToList();
                // Khuôn đã TEST XONG, chưa mở / chưa báo mã kết quả (ưu tiên khuôn dưới)
                var take = all.Where(d => _jobs.NeedsPickOut(d.FixtureNo) && !(d.IsOpen == true && d.Door == DoorSignal.Results))
                              .OrderByDescending(d => IsLower(d, enabled)).ThenBy(d => d.FixtureNo).ToList();
                // Khuôn đang ĐÓNG, trống (ưu tiên khuôn dưới)
                var closed = all.Where(d => d.IsOpen == false && IsEmpty(d))
                                .OrderByDescending(d => IsLower(d, enabled)).ThenBy(d => d.FixtureNo).ToList();
                return (take, closed);
            });

            // 1. Mở khuôn đã test xong rồi ghi MÃ KẾT QUẢ (2–5)
            if (!_paused)
            {
                foreach (var d in takeOut)
                {
                    ct.ThrowIfCancellationRequested();
                    bool isOpen = await OnUiAsync(() => d.IsOpen == true);
                    if (isOpen || await TryOpenAsync(d, "đã test xong, mở cho robot gắp ra"))
                        await PublishAsync(d, DoorSignal.Results, "đã test xong, robot gắp ra");
                }
            }

            // 2. Robot đang cầm hàng (M741)?
            bool holding = false;
            if (_holdingBit.Length > 0)
            {
                try { holding = await _plc.ReadBitAsync(_holdingBit, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    NoteHolding($"[khuôn - LỖI] Không đọc được bit robot cầm hàng {_holdingBit}: {ex.Message}");
                    return;
                }
            }
            if (holding && !_paused)
            {
                foreach (var d in closedEmpty)
                {
                    ct.ThrowIfCancellationRequested();
                    // Khuôn đóng, không có mã mà PLC báo CÓ hàng → bất thường, không mở
                    var (goods, _) = await OnUiTaskAsync(() => d.ReadPlcGoodsAsync());
                    if (goods == true)
                    {
                        SkipLog(d.FixtureNo, "đang đóng, không có mã nhưng bit có hàng PLC = 1: không mở làm khuôn trống, cần kiểm tra.");
                        continue;
                    }
                    // Mở được thì đánh dấu 'mở, trống' trên app (KHÔNG ghi mã EMPTY xuống D1001)
                    if (await TryOpenAsync(d, "trống, robot đang cầm hàng: mở cho robot bỏ hàng vào"))
                        await OnUiAsync(() => { d.MarkDoor(DoorSignal.Empty, "đã mở, trống"); return true; });
                }
            }

            // 3. Bit cho phép vào
            await UpdateEnableAsync(holding);
        }

        /// <summary>
        /// Bit cho phép vào (mỗi lúc chỉ 1 bit = 1):
        ///  - Đang bật cho một khuôn: khuôn đó không còn mở bình thường (đóng, lỗi, mất kết nối, lỗi chờ xử lý) → hạ; còn lại giữ nguyên.
        ///  - Chưa bật bit nào (và không tạm dừng): M741 = 1 → khuôn TRỐNG hoặc khuôn ĐÃ TEST XONG đang mở (robot 2 tay);
        ///    M741 = 0 → chỉ khuôn ĐÃ TEST XONG đang mở (đã ghi mã kết quả).
        ///    Ưu tiên khuôn dưới, rồi số khuôn nhỏ.
        /// </summary>
        private async Task UpdateEnableAsync(bool holding)
        {
            if (_enableBase == null) return;

            if (_enabledNo is int current)
            {
                string? invalid = await OnUiAsync(() =>
                {
                    var d = _fixtures().FirstOrDefault(x => x.FixtureNo == current);
                    if (d == null) return "khuôn không còn bật";
                    if (d.IsOpen != true) return "khuôn không còn mở";
                    return d.Abnormality();
                });
                if (invalid != null) await WriteEnableAsync(current, false, invalid);
                return;
            }
            if (_paused) return;

            var (candidate, isEmpty) = await OnUiAsync(() =>
            {
                var enabled = _fixtures();
                var ready = enabled.Where(d => d.IsOpen == true && d.Abnormality() == null).ToList();
                // Khuôn đã test xong (đã ghi mã kết quả): robot gắp ra – dùng cả khi M741 = 1 (robot 2 tay: gắp ra bằng tay kia)
                var pool = ready.Where(d => _jobs.NeedsPickOut(d.FixtureNo) && d.Door == DoorSignal.Results).ToList();
                // M741 = 1: thêm khuôn trống (robot thả hàng vào)
                if (holding) pool.AddRange(ready.Where(d => IsEmpty(d) && d.Door != DoorSignal.Results));
                var pick = pool.OrderByDescending(d => IsLower(d, enabled)).ThenBy(d => d.FixtureNo).FirstOrDefault();
                return (pick, pick != null && IsEmpty(pick));
            });

            if (candidate != null)
            {
                await WriteEnableAsync(candidate.FixtureNo, true, isEmpty ? "robot đang cầm hàng, khuôn trống đã mở" : "khuôn đã test xong, đã mở");
                ClearNote("holding");
            }
            else if (holding)
                NoteHolding($"[khuôn - LỖI] Robot đang cầm hàng ({_holdingBit} = 1) nhưng chưa có khuôn trống hay khuôn đã test xong nào mở được (xem lý do từng khuôn ở trên).");
        }

        /// <summary>Ghi log về bit robot cầm hàng một lần (không lặp lại mỗi chu kỳ).</summary>
        private void NoteHolding(string text) => LogOnce("holding", text);

        /// <summary>Ghi mã cửa khuôn cho PLC (D1001...). Lỗi: ghi nhật ký, cố báo 0, nghỉ 30 giây với khuôn này. true = đã báo.</summary>
        private async Task<bool> PublishAsync(FixtureUnit d, DoorSignal door, string why)
        {
            int no = d.FixtureNo;
            if (_retryAt.TryGetValue(no, out var until) && DateTime.Now < until) return false;
            string? error = await OnUiTaskAsync(() => d.PublishDoorAsync(door, why));
            if (error == null) { _retryAt.Remove(no); return true; }
            _retryAt[no] = DateTime.Now.AddSeconds(30);
            _log($"[khuôn - LỖI] Khuôn {no:00}: không báo được PLC ({error}), thử lại sau 30 giây.");
            await OnUiTaskAsync(() => d.PublishDoorAsync(DoorSignal.Closed, "báo PLC lỗi"));
            return false;
        }

        /// <summary>Thử mở một khuôn. Bị khóa an toàn chặn (luật trên / dưới...), hoặc đang chờ thử lại sau lỗi, thì không mở và trả false.</summary>
        private async Task<bool> TryOpenAsync(FixtureUnit d, string why)
        {
            int no = d.FixtureNo;
            if (_retryAt.TryGetValue(no, out var until) && DateTime.Now < until) return false;
            string? reason = await OnUiAsync(() => d.WhyCannotOpen());
            if (reason != null)
            {
                SkipLog(no, $"{why} nhưng chưa mở được: {reason}");
                return false;
            }
            ClearNote(FixtureKey(no));
            _log($"[khuôn] Khuôn {no:00} {why}.");
            string? error = await OnUiTaskAsync(async () =>
            {
                if (d.IsOpen == true) return (string?)null;
                await d.RunCommandAsync(FixtureCommand.Open, automatic: true);
                return d.IsOpen == true ? null : (string.IsNullOrWhiteSpace(d.Message) ? "khuôn không đổi trạng thái" : d.Message);
            });
            if (error != null)
            {
                _retryAt[no] = DateTime.Now.AddSeconds(30);
                _log($"[khuôn - LỖI] Mở khuôn {no:00}: {error} (thử lại sau 30 giây)");
                return false;
            }
            _retryAt.Remove(no);
            return true;
        }

        /// <summary>
        /// Khi bật tự động:
        ///  1. Hạ mọi bit cho phép vào (M1161...): robot không vào đâu cho tới khi app bật lại; ghi D1001 = 0 mọi khuôn (bỏ mã cũ).
        ///  2. Hỏi từng khuôn: STATE nếu bật Hs.UseState (OPENED / CLOSED → đang mở / đóng) rồi ASK (B / P / F... → mã đang test / kết quả cũ;
        ///     ghi kết quả xuống D1001 ngay, không xóa lỗi chờ xử lý).
        ///  3. Có STATE: KHÔNG đóng tất cả, chỉ sửa chỗ sai luật khuôn chồng (khuôn trên và khuôn dưới CÙNG mở → đóng khuôn trên).
        ///     Không dùng STATE (Hs.UseState tắt): chờ Z rồi đóng mọi khuôn chưa chắc đang đóng, để biết chắc trạng thái.
        ///     Sau đó vòng chính tự mở / bật bit theo luật.
        /// </summary>
        private async Task StartupAsync(CancellationToken ct)
        {
            await LowerAllEnableAsync("bật tự động");
            await PublishAllClosedAsync("bật tự động");
            try { await UpdatePauseAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log($"[khuôn - LỖI] Đọc {_pauseBit}: {ex.Message}"); }

            var list = await OnUiAsync(() => _fixtures().ToList());
            foreach (var d in list)
            {
                ct.ThrowIfCancellationRequested();
                if (!await OnUiAsync(() => d.IsConnected)) { _log($"[khuôn - LỖI] {d.Name} chưa kết nối, bỏ qua khi bật."); continue; }
                try { await OnUiTaskAsync(() => _jobs.ReconcileAsync(d, _useState)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log($"[khuôn - LỖI] Hỏi trạng thái {d.Name}: {ex.Message}"); }
            }

            // Không dùng STATE (khuôn chưa có lệnh này): chưa biết khuôn mở hay đóng → chờ robot lên Z rồi ĐÓNG mọi khuôn
            // chưa chắc là đang đóng (khuôn trả B ở ASK đã biết là đóng). Khuôn lỗi chờ xử lý / mất kết nối thì bỏ qua.
            if (!_useState)
            {
                var toClose = await OnUiAsync(() => list.Where(d => d.IsConnected && d.AutoFault == null && d.IsOpen != false).ToList());
                if (toClose.Count > 0)
                {
                    _log($"[khuôn] Không dùng STATE: đóng {toClose.Count} khuôn chưa rõ trạng thái để biết chắc đang đóng.");
                    await WaitSafeZAsync("Bật tự động", ct);
                    foreach (var d in toClose)
                    {
                        ct.ThrowIfCancellationRequested();
                        await WaitUnpausedAsync($"Khuôn {d.FixtureNo:00} cần đóng lúc bật", ct);
                        await CloseWithRetryAsync(d, automatic: false, "đóng lúc bật tự động (không dùng STATE)", ct);
                    }
                }
            }

            // Khuôn chồng cùng mở (sai luật) → đóng khuôn TRÊN
            foreach (var upper in list)
            {
                ct.ThrowIfCancellationRequested();
                var lower = await OnUiAsync(() => upper.BelowNo > 0 && upper.IsOpen == true && upper.IsConnected && upper.AutoFault == null
                    ? list.FirstOrDefault(x => x != upper && x.FixtureNo == upper.BelowNo && x.IsOpen == true && x.IsConnected)
                    : null);
                if (lower == null) continue;
                _log($"[khuôn] Khuôn trên {upper.FixtureNo:00} và khuôn dưới {lower.FixtureNo:00} cùng đang mở (sai luật khuôn chồng): đóng khuôn trên.");
                await WaitUnpausedAsync($"Khuôn {upper.FixtureNo:00} cần đóng", ct);
                await CloseWithRetryAsync(upper, automatic: false, "khuôn chồng cùng mở lúc bật tự động", ct);
            }

            foreach (var d in list)
            {
                var (no, open) = await OnUiAsync(() => (d.FixtureNo, d.IsOpen));
                _log($"[khuôn] Khuôn {no:00} lúc bật tự động: {(open == true ? "đang MỞ" : open == false ? "đang ĐÓNG" : "chưa rõ")}.");
            }
        }

        /// <summary>Ghi D1001 = 0 (chưa có kết quả) cho mọi khuôn đang bật. Không ném lỗi.</summary>
        private async Task PublishAllClosedAsync(string why)
        {
            try
            {
                var list = await OnUiAsync(() => _fixtures().ToList());
                foreach (var d in list)
                {
                    string? error = await OnUiTaskAsync(() => d.PublishDoorAsync(DoorSignal.Closed, why));
                    if (error != null) _log($"[khuôn - LỖI] {d.Name}: không ghi được D1001 = 0 ({why}): {error}");
                }
            }
            catch (Exception ex) { _log($"[khuôn - LỖI] Ghi D1001 = 0 ({why}): {ex.Message}"); }
        }

        // Chạy trên luồng sở hữu các khuôn (onOwner) và chờ kết quả
        private async Task<T> OnUiTaskAsync<T>(Func<Task<T>> f)
        {
            T result = default!;
            await _onOwner(async () => result = await f());
            return result;
        }

        /// <summary>Chạy một việc bất đồng bộ trên luồng giao diện (khuôn được quản lý ở luồng UI).</summary>
        private Task OnUiTaskAsync(Func<Task> f) => _onOwner(f);

        /// <summary>Chạy một hàm trên luồng giao diện và lấy kết quả.</summary>
        private Task<T> OnUiAsync<T>(Func<T> f) => OnUiTaskAsync(() => Task.FromResult(f()));

        /// <summary>Hủy: dừng vòng bắt tay.</summary>
        public void Dispose() => Stop();
    }
}
