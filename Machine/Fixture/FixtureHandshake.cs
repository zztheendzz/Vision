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
    ///   Bật: báo 0 cho mọi khuôn, hỏi STATE, ĐÓNG TẤT CẢ khuôn (trừ khuôn mất kết nối / lỗi chờ xử lý).
    ///        Khuôn lỗi / mất kết nối: báo PLC mã ERROR vào thanh ghi của khuôn đó (mỗi chu kỳ, hết lỗi thì trả về 0).
    ///   Vòng chính (mỗi Hs.PollMs):
    ///     M739 (Hs.PlacedBit) = 1: robot vừa BỎ HÀNG → đọc D642 (khuôn nào) → HẠ M739 → đọc M100x của khuôn đó:
    ///         = 1 → đóng → chờ CLOSE OK → gắn mã QR đầu hàng đợi → START;  = 0 → hỏi người (Có → đóng, START; Không → giữ mở, báo EMPTY).
    ///     M740 (Hs.PickedBit) = 1: robot vừa GẮP HÀNG RA → đọc D642 → HẠ M740 → gỡ mã đã xong → HẠ M100x (bit có hàng) → ĐÓNG khuôn đó.
    ///     M741 (Hs.HoldingBit) = 1: robot ĐANG CẦM HÀNG (robot tự hạ) → chưa có khuôn trống nào đang chờ thì mở 1 khuôn trống
    ///         theo quy tắc khuôn chồng, ƯU TIÊN KHUÔN DƯỚI, rồi báo EMPTY (1). Không mở được khuôn nào → báo trên app (log).
    ///     Khuôn test xong → mở → ghi MÃ KẾT QUẢ (2–5) cho robot gắp ra.
    ///   Mọi lần mở đều qua khóa an toàn (FixtureInterlock). Khác 0 = khuôn đang mở; robot đọc xong tự reset thanh ghi về 0.
    ///   Đóng không được sau vài lần → khuôn "lỗi chờ xử lý"; bấm Reset khuôn để dùng lại.
    /// Dừng chạy tự động khi mất liên lạc PLC (đọc / hạ bit / đọc số khuôn không được).
    /// Lệnh khuôn, đọc trạng thái khuôn, hộp thoại đi qua <c>onOwner</c> (luồng giao diện) để không chạy chồng.
    /// </summary>
    public sealed class FixtureHandshake : IDisposable
    {
        // Số lần thử ĐÓNG khuôn sau khi robot bỏ hàng; hết số lần mà vẫn không đóng được thì khuôn thành 'lỗi chờ xử lý'
        private const int Attempts = 3;
        // Nghỉ giữa 2 lần thử đóng (ms)
        private const int RetryDelayMs = 1500;
        // Đọc bit lỗi liên tiếp quá số lần này thì coi như mất PLC → dừng bắt tay
        private const int MaxReadFailures = 5;

        // Cấu hình thiết bị: đọc các ô 'Bắt tay robot' (M739, M740, M741, D642, trễ đóng...)
        private readonly DeviceCatalog _catalog;
        // Bộ quản lý kết nối: lấy PLC chính của máy
        private readonly DeviceManager _manager;
        // Hàm lấy danh sách khuôn đang bật (gọi mỗi lần cần, vì danh sách có thể đổi)
        private readonly Func<IReadOnlyList<FixtureUnit>> _fixtures;
        // Hàng đợi mã QR và việc test đang chạy ở từng khuôn
        private readonly TestJobQueue _jobs;
        // Hàm chạy một việc trên luồng giao diện (mọi lệnh khuôn phải chạy ở đó để không chồng lệnh tay / tự động)
        private readonly Func<Func<Task>, Task> _onOwner;
        // Hàm hiện hộp thoại Có / Không (dùng khi PLC báo khuôn không có hàng)
        private readonly Func<string, bool> _confirm;
        // Hàm ghi log
        private readonly Action<string> _log;
        // Dùng để dừng vòng bắt tay (Stop gọi Cancel)
        private CancellationTokenSource? _cts;
        // ---- Cấu hình đọc một lần khi Start ----
        // PLC chính và tên của nó (để ghi log khi mất liên lạc)
        private IPlcDriver _plc = null!;
        private string _plcName = "";
        // Bit robot bỏ hàng (Hs.PlacedBit, M739), gắp ra (Hs.PickedBit, M740), đang cầm hàng (Hs.HoldingBit, M741); rỗng = không dùng
        private string _placedBit = "", _pickedBit = "", _holdingBit = "";
        // Thanh ghi số khuôn robot vừa bỏ hàng / gắp ra (Hs.FixtureReg, D642)
        private string _reg = "";
        // Trễ trước khi đóng (Hs.CloseDelayMs): dùng cả khi robot bỏ hàng lẫn khi robot gắp ra
        private int _closeDelay;
        // Chu kỳ đọc bit (Hs.PollMs)
        private int _pollMs;
        // Câu log 'robot cầm hàng mà chưa mở được khuôn trống' đã ghi gần nhất (để không log lặp)
        private string? _holdingNote;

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
            // Lưu lại các tham số truyền vào để dùng trong cả class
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
            // Đang chạy rồi thì thôi (không chạy 2 vòng)
            if (IsRunning) return null;

            // Đọc địa chỉ bit robot bỏ hàng (vd M739) và thanh ghi số khuôn (vd D642) từ cấu hình
            string placed = Group("Hs.PlacedBit"), reg = Group("Hs.FixtureReg");
            // Chưa nhập bit robot bỏ hàng → không dùng bắt tay robot–khuôn (không báo lỗi)
            if (placed.Length == 0) return null;
            // Có bit mà thiếu thanh ghi số khuôn → báo lỗi, không cho bật tự động
            if (reg.Length == 0) return "Chưa đặt thanh ghi số khuôn đích (Hs.FixtureReg) cho bắt tay robot–khuôn.";

            // PLC chính của máy (cùng PLC với vòng vision và ghi độ bù)
            if (MachinePlc.Find(_manager) is not { } main) return MachinePlc.MissingText(_manager) + " (cần cho bắt tay robot–khuôn)";
            // cfg = cấu hình PLC (để lấy tên), plc = đối tượng đọc / ghi PLC
            var (cfg, plc) = main;

            // Lưu cấu hình vào biến của class (dùng trong suốt vòng bắt tay)
            _plc = plc;
            _plcName = cfg.Name;
            _placedBit = placed;
            _pickedBit = Group("Hs.PickedBit");
            _holdingBit = Group("Hs.HoldingBit");
            _reg = reg;
            _closeDelay = GroupInt("Hs.CloseDelayMs", 0, 0, 600000);
            _pollMs = GroupInt("Hs.PollMs", 50, 10, 1000);
            // Bit bỏ hàng trùng bit gắp ra (vd cấu hình cũ để bỏ hàng = M740) → không chạy được
            if (_pickedBit.Length > 0 && string.Equals(_pickedBit, placed, StringComparison.OrdinalIgnoreCase))
                return $"Bit robot bỏ hàng (Hs.PlacedBit) và bit robot gắp ra (Hs.PickedBit) cùng là {placed}. Mặc định: bỏ hàng = M739, gắp ra = M740, cầm hàng = M741.";

            // Tạo token để có thể dừng vòng
            _cts = new CancellationTokenSource();
            IsRunning = true;
            var ct = _cts.Token;
            // Chạy vòng bắt tay ở luồng nền (không chờ, Start trả về ngay)
            _ = Task.Run(() => LoopAsync(ct));
            _log($"[khuôn] Bắt tay robot: {placed}=1 (bỏ hàng) → đọc {reg}, hạ {placed}, kiểm bit có hàng, đóng, START (trễ {_closeDelay} ms)" +
                 (_pickedBit.Length > 0 ? $"; {_pickedBit}=1 (gắp ra) → đọc {reg}, hạ {_pickedBit}, đóng khuôn đó" : "; CHƯA đặt bit gắp ra (Hs.PickedBit)") +
                 (_holdingBit.Length > 0 ? $"; {_holdingBit}=1 (robot cầm hàng) → mở 1 khuôn trống, ưu tiên khuôn dưới." : "; CHƯA đặt bit robot cầm hàng (Hs.HoldingBit): không mở khuôn trống."));
            return null;
        }

        /// <summary>Dừng vòng bắt tay robot – khuôn.</summary>
        // Dừng vòng bắt tay: báo hủy, vòng tự thoát ở lần chờ tiếp theo
        public void Stop() => _cts?.Cancel();

        /// <summary>Vòng bắt tay robot – khuôn chạy nền: khởi động (đóng hết khuôn), chờ M739 = 1 → đọc số khuôn D642 → hạ M739 → kiểm có hàng → đóng + START; đồng thời theo dõi robot gắp hàng ra và tự mở khuôn.</summary>
        private async Task LoopAsync(CancellationToken ct)
        {
            // Lý do dừng (null = dừng bình thường do tắt tự động)
            string? stopReason = null;
            try
            {
                // Khởi động: báo 'không được vào' cho mọi khuôn, hỏi STATE, ĐÓNG TẤT CẢ khuôn
                await StartupAsync(ct);

                // Đếm số lần đọc bit lỗi liên tiếp
                int failures = 0;
                // VÒNG CHÍNH: lặp tới khi tắt tự động
                while (!ct.IsCancellationRequested)
                {
                    // Nghỉ một chu kỳ (PollMs) rồi mới đọc tiếp
                    await Task.Delay(_pollMs, ct);

                    bool place, picked;
                    try
                    {
                        // Đọc bit robot bỏ hàng (M739) và bit robot gắp ra (M740)
                        place = await _plc.ReadBitAsync(_placedBit, ct);
                        picked = _pickedBit.Length > 0 && await _plc.ReadBitAsync(_pickedBit, ct);
                        // Đọc được: xóa bộ đếm lỗi
                        failures = 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Lỗi đọc quá MaxReadFailures lần liên tiếp → dừng bắt tay (coi như mất PLC); chưa tới thì thử lại vòng sau
                        if (++failures >= MaxReadFailures) { stopReason = $"Mất liên lạc với {_plcName}: {ex.Message}"; break; }
                        continue;
                    }

                    // TRƯỜNG HỢP A: M739 = 1 → robot vừa bỏ hàng vào một khuôn
                    if (place)
                    {
                        // Xử lý: đọc số khuôn, hạ M739, kiểm có hàng, đóng, START. Trả về lý do nếu phải dừng hẳn
                        stopReason = await HandlePlacedAsync(ct);
                        if (stopReason != null) break;
                    }

                    // TRƯỜNG HỢP B: M740 = 1 → robot vừa gắp hàng ra khỏi một khuôn → đóng khuôn đó
                    if (picked)
                    {
                        stopReason = await HandlePickedAsync(ct);
                        if (stopReason != null) break;
                    }

                    // Báo lỗi khuôn cho PLC, mở khuôn test xong cho robot gắp ra, mở khuôn trống khi robot cầm hàng (M741)
                    await AutoOpenAsync(ct);
                }
            }
            // Bị hủy do tắt tự động: thoát bình thường
            catch (OperationCanceledException) { }
            // Lỗi bất ngờ: ghi lý do để báo dừng
            catch (Exception ex) { stopReason = ex.Message; }
            finally
            {
                // Dù dừng vì lý do gì: báo mọi khuôn 'không được vào' (ghi 0 vào thanh ghi khuôn) để robot không vào khuôn nào
                await PublishAllClosedAsync("tắt tự động");     // app không điều khiển nữa: robot không vào khuôn nào
                IsRunning = false;
                _cts?.Dispose();
                _cts = null;
                // Dừng vì lỗi thì báo ra ngoài (vòng tự động sẽ dừng cả máy)
                if (stopReason != null) Stopped?.Invoke(stopReason);
            }
        }

        /// <summary>
        /// Chung cho M739 (bỏ hàng) và M740 (gắp ra): đọc D642 (khuôn nào) → HẠ bit NGAY (báo robot app đã nhận) → tìm khuôn đang bật có số đó.
        /// Trả về (khuôn, null); (null, null) nếu không có khuôn số đó (đã log, bỏ qua lần này);
        /// (null, lý do) khi lỗi chung (không đọc được D642 / không hạ được bit) → dừng chạy tự động.
        /// </summary>
        private async Task<(FixtureUnit? Fixture, string? Stop)> TakeFixtureAsync(string bit, CancellationToken ct)
        {
            int no;
            // Đọc thanh ghi số khuôn (D642)
            try { no = await _plc.ReadWordAsync(_reg, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (null, $"Không đọc được thanh ghi số khuôn {_reg}: {ex.Message}"); }
            // HẠ bit về 0 NGAY
            try { await _plc.WriteBitAsync(bit, false, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (null, $"Không hạ được bit {bit}: {ex.Message}"); }
            // Tìm khuôn có số thứ tự = số vừa đọc trong các khuôn đang bật
            var fixture = await OnUiAsync(() => _fixtures().FirstOrDefault(d => d.FixtureNo == no));
            if (fixture == null)
                _log($"[khuôn - LỖI] {bit}=1 nhưng không có khuôn số {no:00} (đọc từ {_reg}) đang bật: đã hạ {bit}, bỏ qua. Kiểm tra lại khuôn này.");
            return (fixture, null);
        }

        /// <summary>
        /// M739 = 1: robot vừa BỎ HÀNG. Lấy khuôn (D642, hạ M739) → kiểm có hàng (bit PLC; = 0 thì hỏi người dùng) → đóng → START.
        /// Lỗi riêng của khuôn: đánh dấu lỗi chờ xử lý, các khuôn khác chạy tiếp. Trả về lý do dừng chạy tự động chỉ khi lỗi chung.
        /// </summary>
        private async Task<string?> HandlePlacedAsync(CancellationToken ct)
        {
            var (fixture, stop) = await TakeFixtureAsync(_placedBit, ct);
            if (fixture == null) return stop;
            int no = fixture.FixtureNo;

            // Khuôn đang 'lỗi chờ xử lý' thì không đóng / START (chờ người bấm Reset khuôn)
            string? fault = await OnUiAsync(() => fixture.AutoFault);
            if (fault != null)
            {
                _log($"[khuôn - LỖI] {_placedBit}=1 → khuôn {no:00} đang lỗi chờ xử lý ({fault}): đã hạ {_placedBit}, không đóng. Xử lý xong bấm Reset khuôn.");
                return null;
            }

            _log($"[khuôn] {_placedBit}=1 → robot vừa bỏ hàng vào khuôn {no:00} ({fixture.Name}): đã hạ {_placedBit} về 0" +
                 (_closeDelay > 0 ? $", đóng sau {_closeDelay} ms" : ""));
            // Ghi nhận trên app: cửa khuôn coi như 'đóng' (robot đã đọc xong EMPTY và tự reset D1001), KHÔNG ghi gì xuống PLC
            await OnUiAsync(() => { fixture.MarkDoor(DoorSignal.Closed, "robot đã bỏ hàng vào (robot tự reset thanh ghi)"); return true; });
            // Chờ tay robot rút ra hẳn
            if (_closeDelay > 0) await Task.Delay(_closeDelay, ct);

            // Có hàng: theo bit có hàng PLC (M100x). = 0 hoặc đọc lỗi → hỏi người dùng (trong lúc hỏi vòng chính đứng chờ)
            var (goods, error) = await OnUiTaskAsync(() => fixture.ReadPlcGoodsAsync());
            if (goods != true)
            {
                string why = error != null ? $"Không đọc được bit có hàng của khuôn {no:00}: {error}." : $"PLC báo khuôn {no:00} KHÔNG có hàng (bit có hàng = 0).";
                _log($"[khuôn] {why} Hỏi người dùng.");
                bool yes = await OnUiAsync(() => _confirm(
                    $"{why}\n\nRobot vừa báo đã bỏ hàng vào khuôn {no:00} ({fixture.Name}).\n" +
                    "Trong khuôn CÓ HÀNG không?\n\n" +
                    "Có: đóng khuôn và chạy START.\nKhông: giữ khuôn mở, chờ robot bỏ hàng vào."));
                await OnUiAsync(() => { fixture.SetGoodsByUser(yes); return true; });
                // KHÔNG có hàng: giữ khuôn mở, báo EMPTY (1) để robot bỏ hàng vào lại
                if (!yes)
                {
                    _log($"[khuôn] Người dùng xác nhận khuôn {no:00} TRỐNG: giữ mở, báo EMPTY cho robot bỏ hàng vào.");
                    await PublishAsync(fixture, DoorSignal.Empty, "người dùng xác nhận trống, chờ robot bỏ hàng");
                    return null;
                }
                _log($"[khuôn] Người dùng xác nhận khuôn {no:00} CÓ HÀNG: đóng và START.");
            }

            // Đóng (qua khóa an toàn: phải có hàng), thử tối đa Attempts lần; không được → khuôn lỗi chờ xử lý (mã vẫn trong hàng đợi)
            if (!await CloseWithRetryAsync(fixture, automatic: true, "robot đã bỏ hàng vào", ct)) return null;

            // Khuôn đã đóng: lấy mã QR đầu hàng đợi gắn vào khuôn này và gửi START_xx (lỗi chỉ ghi log, không dừng máy)
            string? jobError = await _jobs.OnClosedAsync(no);
            if (jobError != null) _log($"[khuôn - LỖI] {jobError}");
            return null;
        }

        /// <summary>
        /// M740 = 1: robot vừa GẮP HÀNG RA. Lấy khuôn (D642, hạ M740) → gỡ mã đã xong → hạ bit có hàng M100x → chờ Hs.CloseDelayMs → ĐÓNG khuôn đó.
        /// Trả về lý do dừng chạy tự động chỉ khi lỗi chung.
        /// </summary>
        private async Task<string?> HandlePickedAsync(CancellationToken ct)
        {
            var (fixture, stop) = await TakeFixtureAsync(_pickedBit, ct);
            if (fixture == null) return stop;
            int no = fixture.FixtureNo;

            _lastSkip.Remove(no);
            // Gỡ bản ghi mã đã xong; khuôn thành khuôn trống
            _jobs.OnPickedOut(no);
            // Hạ bit có hàng của khuôn này (M100x) về 0: khuôn đã trống. Lỗi chỉ ghi log, vẫn đóng khuôn
            string? goodsError = await OnUiTaskAsync(() => fixture.WritePlcGoodsAsync(false, "robot đã gắp ra"));
            if (goodsError != null) _log($"[khuôn - LỖI] Khuôn {no:00}: không hạ được bit có hàng: {goodsError}");
            _log($"[khuôn] {_pickedBit}=1 → robot đã gắp hàng ra khỏi khuôn {no:00} ({fixture.Name}): đã hạ {_pickedBit}, đóng khuôn" +
                 (_closeDelay > 0 ? $" sau {_closeDelay} ms." : "."));
            // Chờ tay robot rút ra hẳn, đánh dấu "không được vào" trên app rồi đóng
            if (_closeDelay > 0) await Task.Delay(_closeDelay, ct);
            await OnUiAsync(() => { fixture.MarkDoor(DoorSignal.Closed, "robot đã gắp ra, đóng khuôn"); return true; });
            // Khuôn trống: đóng như bấm tay (khóa an toàn chỉ cho đóng khi có hàng)
            await CloseWithRetryAsync(fixture, automatic: false, "robot đã gắp ra", ct);
            return null;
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
                // Gửi CLOSE (chờ khuôn rảnh trước) rồi xem khuôn đã đóng chưa; null = đã đóng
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
        /// Khuôn bị lỗi / mất kết nối / chưa rõ mở-đóng (FixtureUnit.Abnormality) → ghi mã ERROR (ô 'ERROR – mã gửi PLC',
        /// mặc định 6) vào thanh ghi kết quả của khuôn đó để PLC biết; các khuôn khác vẫn chạy (khuôn chồng: khuôn trên vẫn mở được).
        /// Khuôn hết lỗi → ghi lại 0 (không được vào). Ghi PLC lỗi thì lần sau thử lại. Chạy mỗi chu kỳ (đầu AutoOpenAsync).
        /// </summary>
        private async Task ReportFaultsAsync()
        {
            // Trên luồng giao diện: mọi khuôn đang bật + lý do bất thường hiện tại
            var lowers = await OnUiAsync(() => _fixtures().Select(u => (Unit: u, Why: u.Abnormality())).ToList());

            foreach (var (unit, why) in lowers)
            {
                int no = unit.FixtureNo;
                bool reported = _faultReported.TryGetValue(no, out string? lastWhy);

                if (why != null && !reported)
                {
                    // Mới lỗi → báo PLC mã ERROR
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
                    // Hết lỗi → trả thanh ghi về 0 (không được vào); khuôn đã mở lại bình thường thì không ghi đè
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
        /// Khuôn lỗi riêng: báo PLC 0 (không được vào), đánh dấu lỗi chờ xử lý. Từ giờ app không tự mở / đóng / START khuôn này;
        /// các khuôn khác chạy bình thường. Bấm Reset khuôn (sau khi xử lý xong) để dùng lại.
        /// </summary>
        private async Task FaultAsync(FixtureUnit fixture, string reason)
        {
            // Báo PLC khuôn này 'không được vào' (ghi 0); zero = lỗi nếu báo không được
            string? zero = await OnUiTaskAsync(() => fixture.PublishDoorAsync(DoorSignal.Closed, "khuôn lỗi chờ xử lý"));
            // Đánh dấu khuôn 'lỗi chờ xử lý': từ giờ app bỏ qua khuôn này tới khi người bấm Reset khuôn
            await OnUiAsync(() => { fixture.SetAutoFault(reason); return true; });
            _log($"[khuôn - LỖI] Khuôn {fixture.FixtureNo:00} ({fixture.Name}) LỖI CHỜ XỬ LÝ: {reason}." +
                 (zero != null ? $" Chú ý: chưa báo được PLC 'không được vào' ({zero})." : "") +
                 " Các khuôn khác vẫn chạy. Xử lý xong bấm Reset khuôn này.");
        }

        // Lần chạy AutoOpen gần nhất (để chỉ chạy 1 lần / giây)
        private DateTime _lastAutoOpen = DateTime.MinValue;
        // Lý do 'bỏ qua' đã log cho từng khuôn (để không log lặp lại cùng một câu)
        private readonly Dictionary<int, string> _lastSkip = new();
        // Khuôn vừa lỗi mở / báo PLC: không thử lại trước thời điểm này (nghỉ 30 giây)
        private readonly Dictionary<int, DateTime> _retryAt = new();
        // Khuôn đang được báo PLC mã ERROR: số khuôn → lý do đã báo
        private readonly Dictionary<int, string> _faultReported = new();

        /// <summary>Ghi nhật ký một lần cho mỗi lý do (không lặp lại mỗi vòng).</summary>
        private void SkipLog(int no, string reason)
        {
            // Cùng lý do đã log rồi thì không log lại
            if (_lastSkip.TryGetValue(no, out var old) && old == reason) return;
            _lastSkip[no] = reason;
            _log($"[khuôn] Khuôn {no:00} {reason}");
        }

        /// <summary>Khuôn trống: không có mã đang gắn và không chờ robot gắp ra.</summary>
        // Khuôn TRỐNG = không có mã đang test và không chờ robot gắp ra
        private bool IsEmpty(FixtureUnit d) => !_jobs.HasJob(d.FixtureNo) && !_jobs.NeedsPickOut(d.FixtureNo);

        /// <summary>
        /// Mỗi chu kỳ (tối đa 3 lần / giây):
        ///  0. Báo PLC khuôn lỗi / mất kết nối (mã ERROR), hết lỗi thì trả về 0.
        ///  1. Khuôn đã test xong: mở (nếu chưa mở) rồi ghi mã kết quả cho robot gắp ra.
        ///  2. M741 = 1 (robot đang cầm hàng) và chưa có khuôn trống nào đang chờ (đã báo EMPTY): báo EMPTY cho khuôn đang mở sẵn,
        ///     trống; không có thì mở 1 khuôn trống đang đóng, ƯU TIÊN KHUÔN DƯỚI, rồi báo EMPTY. Không mở được khuôn nào → log.
        ///     Khuôn đang đóng mà bit có hàng PLC = 1 (có hàng nhưng không có mã) thì không mở làm khuôn trống.
        /// Mọi mã khác 0 chỉ ghi SAU khi khuôn đã mở (OPEN_OK). Khóa an toàn chặn thì chờ, ghi nhật ký một lần; lỗi thì nghỉ 30 giây.
        /// </summary>
        private async Task AutoOpenAsync(CancellationToken ct)
        {
            // Chạy tối đa ~3 lần mỗi giây
            if ((DateTime.Now - _lastAutoOpen).TotalMilliseconds < 300) return;
            _lastAutoOpen = DateTime.Now;

            // 0. Khuôn lỗi / mất kết nối → báo PLC mã ERROR; hết lỗi → trả về 0
            await ReportFaultsAsync();

            // Trên luồng giao diện: chia các khuôn thành nhóm
            var (takeOut, waitingEmpty, openUnpublished, closedEmpty) = await OnUiAsync(() =>
            {
                var jobs = _jobs;
                var enabled = _fixtures();
                // Chỉ xét khuôn còn kết nối, không lỗi chờ xử lý
                var all = enabled.Where(d => d.IsConnected && d.AutoFault == null).OrderBy(d => d.FixtureNo).ToList();
                // Khuôn đã TEST XONG, chưa mở / chưa báo mã kết quả
                var take = all.Where(d => jobs.NeedsPickOut(d.FixtureNo) && !(d.IsOpen == true && d.Door == DoorSignal.Results)).ToList();
                // Đã có khuôn trống đang mở và đã báo EMPTY (đang chờ robot bỏ hàng) chưa
                bool waiting = all.Any(d => d.IsOpen == true && d.Door == DoorSignal.Empty && IsEmpty(d));
                // Khuôn đang MỞ, trống, chưa báo EMPTY
                var openUnpub = all.Where(d => d.IsOpen == true && IsEmpty(d) && d.Door == DoorSignal.Closed).ToList();
                // Khuôn đang ĐÓNG, trống: ưu tiên KHUÔN DƯỚI (có khuôn khác ghi ô 'Dưới' = số khuôn này), rồi theo số khuôn
                var closed = all.Where(d => d.IsOpen == false && IsEmpty(d))
                                .OrderByDescending(d => enabled.Any(x => x != d && x.BelowNo > 0 && x.BelowNo == d.FixtureNo))
                                .ThenBy(d => d.FixtureNo)
                                .ToList();
                return (take, waiting, openUnpub, closed);
            });

            // 1. Mở từng khuôn đã test xong (nếu chưa mở) rồi ghi MÃ KẾT QUẢ (2–5) cho robot gắp ra
            foreach (var d in takeOut)
            {
                ct.ThrowIfCancellationRequested();
                bool isOpen = await OnUiAsync(() => d.IsOpen == true);
                if (isOpen || await TryOpenAsync(d, "đã test xong, mở cho robot gắp ra"))
                    await PublishAsync(d, DoorSignal.Results, "đã test xong, robot gắp ra");
            }

            // 2. Robot đang cầm hàng (M741)? Không đặt bit / bit = 0 / đã có khuôn trống đang chờ → không mở thêm
            if (_holdingBit.Length == 0 || _plc == null) return;
            bool holding;
            try { holding = await _plc.ReadBitAsync(_holdingBit, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                NoteHolding($"[khuôn - LỖI] Không đọc được bit robot cầm hàng {_holdingBit}: {ex.Message}");
                return;
            }
            if (!holding || waitingEmpty) { _holdingNote = null; return; }

            // 2a. Khuôn đang mở sẵn, trống → chỉ cần báo EMPTY
            foreach (var d in openUnpublished)
            {
                ct.ThrowIfCancellationRequested();
                if (await PublishAsync(d, DoorSignal.Empty, "robot đang cầm hàng, khuôn đang mở, trống")) { _holdingNote = null; return; }
            }
            // 2b. Mở 1 khuôn trống đang đóng (ưu tiên khuôn dưới; khóa an toàn chặn thì thử khuôn kế tiếp)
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
                if (await TryOpenAsync(d, "trống, robot đang cầm hàng: mở cho robot bỏ hàng vào")
                    && await PublishAsync(d, DoorSignal.Empty, "đã mở, trống, robot đang cầm hàng"))
                {
                    _holdingNote = null;
                    return;
                }
            }
            // Không mở được khuôn trống nào → báo trên app (log một lần cho tới khi tình trạng đổi)
            NoteHolding(closedEmpty.Count == 0 && openUnpublished.Count == 0
                ? $"[khuôn - LỖI] Robot đang cầm hàng ({_holdingBit} = 1) nhưng không có khuôn trống nào (đang kết nối, không lỗi)."
                : $"[khuôn - LỖI] Robot đang cầm hàng ({_holdingBit} = 1) nhưng chưa mở được khuôn trống nào (xem lý do từng khuôn ở trên).");
        }

        /// <summary>Ghi log về bit robot cầm hàng một lần (không lặp lại mỗi chu kỳ).</summary>
        private void NoteHolding(string text)
        {
            if (text == _holdingNote) return;
            _holdingNote = text;
            _log(text);
        }

        /// <summary>Báo tín hiệu cửa khuôn cho PLC. Lỗi: ghi nhật ký, cố báo 0, nghỉ 30 giây với khuôn này. true = đã báo.</summary>
        private async Task<bool> PublishAsync(FixtureUnit d, DoorSignal door, string why)
        {
            // Khuôn vừa lỗi báo PLC: chưa hết 30 giây nghỉ thì bỏ qua
            int no = d.FixtureNo;
            if (_retryAt.TryGetValue(no, out var until) && DateTime.Now < until) return false;

            // Ghi mã cửa khuôn xuống PLC (D1001...): 1 EMPTY, 2–5 kết quả, 0 không được vào
            string? error = await OnUiTaskAsync(() => d.PublishDoorAsync(door, why));
            // Ghi được: xóa thời gian nghỉ, trả true
            if (error == null) { _retryAt.Remove(no); return true; }

            // Ghi lỗi: nghỉ 30 giây với khuôn này, cố báo 0 (không được vào), trả false
            _retryAt[no] = DateTime.Now.AddSeconds(30);
            _log($"[khuôn - LỖI] Khuôn {no:00}: không báo được PLC ({error}), thử lại sau 30 giây.");
            await OnUiTaskAsync(() => d.PublishDoorAsync(DoorSignal.Closed, "báo PLC lỗi"));
            return false;
        }

        /// <summary>Thử mở một khuôn (vd để robot gắp hàng / bỏ hàng). Bị khóa an toàn chặn, hoặc đang chờ thử lại sau lỗi, thì không mở và trả false.</summary>
        private async Task<bool> TryOpenAsync(FixtureUnit d, string why)
        {
            int no = d.FixtureNo;
            // Khuôn vừa lỗi mở: chưa hết 30 giây nghỉ thì bỏ qua
            if (_retryAt.TryGetValue(no, out var until) && DateTime.Now < until) return false;

            // Hỏi khóa an toàn: khuôn này có được mở lúc này không (null = được)
            string? reason = await OnUiAsync(() => d.WhyCannotOpen());
            // Bị chặn: log lý do (một lần cho mỗi lý do) rồi thôi, lần sau thử lại
            if (reason != null)
            {
                if (!_lastSkip.TryGetValue(no, out var old) || old != reason)
                {
                    _lastSkip[no] = reason;
                    _log($"[khuôn] Khuôn {no:00} {why} nhưng chưa mở được: {reason}");
                }
                return false;
            }

            _lastSkip.Remove(no);
            _log($"[khuôn] Khuôn {no:00} {why}.");
            // Gửi lệnh MỞ (tự động, qua khóa an toàn) và chờ khuôn báo đã mở; null = đã mở
            string? error = await OnUiTaskAsync(async () =>
            {
                if (d.IsOpen == true) return (string?)null;
                await d.RunCommandAsync(FixtureCommand.Open, automatic: true);
                return d.IsOpen == true ? null : (string.IsNullOrWhiteSpace(d.Message) ? "khuôn không đổi trạng thái" : d.Message);
            });
            // Mở lỗi: nghỉ 30 giây với khuôn này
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
        /// Khi bật tự động (robot phải ở vị trí an toàn, không nằm trong khuôn nào):
        ///  1. Báo 0 cho mọi slot mọi khuôn: robot không vào đâu cho tới khi app xác nhận khuôn mở.
        ///  2. Hỏi STATE từng khuôn (B / P / F... cập nhật mã đang test / kết quả cũ).
        ///  3. ĐÓNG TẤT CẢ khuôn, có hàng hay không (bỏ qua khóa "chỉ đóng khi có hàng"); khuôn đang lỗi chờ xử lý thì không đụng.
        ///     Sau đó vòng tự mở mở lần lượt khuôn nào cần.
        /// </summary>
        private async Task StartupAsync(CancellationToken ct)
        {
            // Bước 1: báo mọi khuôn 'không được vào' (ghi 0)
            await PublishAllClosedAsync("bật tự động");

            // Lấy danh sách khuôn đang bật
            var list = await OnUiAsync(() => _fixtures().ToList());
            // Bước 2: hỏi STATE từng khuôn để biết khuôn nào đang test / test xong (khớp lại với hàng đợi đã lưu)
            foreach (var d in list)
            {
                ct.ThrowIfCancellationRequested();
                // Khuôn chưa kết nối: bỏ qua
                if (!await OnUiAsync(() => d.IsConnected)) { _log($"[khuôn - LỖI] {d.Name} chưa kết nối, bỏ qua khi bật."); continue; }
                try { await OnUiTaskAsync(() => _jobs.ReconcileAsync(d)); }       // hỏi STATE; trả lời B/P/R cập nhật mã đang test
                catch (Exception ex) when (ex is not OperationCanceledException) { _log($"[khuôn - LỖI] Hỏi trạng thái {d.Name}: {ex.Message}"); }
            }

            // Bước 3: ĐÓNG TẤT CẢ khuôn (có hàng hay không), trừ khuôn mất kết nối / đang lỗi chờ xử lý
            foreach (var d in list)
            {
                ct.ThrowIfCancellationRequested();
                var (connected, fault) = await OnUiAsync(() => (d.IsConnected, d.AutoFault));
                if (!connected) continue;
                if (fault != null) { _log($"[khuôn] Khuôn {d.FixtureNo:00} đang lỗi chờ xử lý ({fault}): không đóng / mở. Xử lý xong bấm Reset."); continue; }

                // Chờ khuôn rảnh rồi gửi lệnh ĐÓNG
                await OnUiTaskAsync(async () => { await d.WaitIdleAsync(); await d.RunCommandAsync(FixtureCommand.Close); });
                // Kiểm tra đã đóng chưa để ghi log
                bool closed = await OnUiAsync(() => d.IsOpen == false);
                _log(closed ? $"[khuôn] Khuôn {d.FixtureNo:00}: đã đóng khi bật tự động."
                            : $"[khuôn - LỖI] Khuôn {d.FixtureNo:00}: đóng lúc bật không được ({d.Message}), trạng thái chưa rõ.");
            }
        }

        /// <summary>Báo 0 ("không được vào") cho mọi khuôn đang bật. Không ném lỗi.</summary>
        private async Task PublishAllClosedAsync(string why)
        {
            try
            {
                // Lấy danh sách khuôn rồi ghi 0 (không được vào) cho từng khuôn; lỗi khuôn nào thì log khuôn đó
                var list = await OnUiAsync(() => _fixtures().ToList());
                foreach (var d in list)
                {
                    string? error = await OnUiTaskAsync(() => d.PublishDoorAsync(DoorSignal.Closed, why));
                    if (error != null) _log($"[khuôn - LỖI] {d.Name}: không báo được 'không được vào' ({why}): {error}");
                }
            }
            catch (Exception ex) { _log($"[khuôn - LỖI] Báo 'không được vào' ({why}): {ex.Message}"); }
        }

        // Chạy trên luồng sở hữu các khuôn (onOwner) và chờ kết quả
        private async Task<T> OnUiTaskAsync<T>(Func<Task<T>> f)
        {
            T result = default!;
            // Đưa việc f sang luồng sở hữu khuôn (giao diện), chờ chạy xong và lấy kết quả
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
