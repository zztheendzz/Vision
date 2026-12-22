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
    ///   Bật: báo 0 cho mọi khuôn, hỏi STATE, ĐÓNG TẤT CẢ khuôn (có hàng hay không; trừ khuôn đang lỗi chờ xử lý).
    ///   App tự MỞ khuôn lần lượt theo khóa an toàn (khuôn chồng / 2 bên A,B / 1 khuôn):
    ///     - khuôn đã test xong → mở → ghi MÃ KẾT QUẢ vào thanh ghi slot (D1001...) cho robot gắp ra;
    ///     - còn mã chờ trong hàng đợi → mở khuôn trống → ghi EMPTY (1) cho robot bỏ hàng vào.
    ///     Khác 0 = khuôn đang mở. Robot đọc xong thì ROBOT tự reset thanh ghi về 0; luồng bình thường app không ghi 0.
    ///   Robot gắp ra: biết qua bit có hàng PLC (M1001..., app CHỈ ĐỌC) chuyển 1 → 0 → gỡ mã cũ, khuôn GIỮ MỞ chờ robot bỏ hàng mới.
    ///   M740 = 1 (robot bỏ hàng vào): đọc D642 (khuôn nào) → HẠ M740 → đọc M1001 của khuôn đó:
    ///     = 1 → đóng → gắn mã đầu hàng đợi → START;
    ///     = 0 → hỏi người dùng (trong lúc chờ không mở khuôn nào): Có hàng → đóng, START; Không → giữ mở, báo EMPTY.
    ///   Đóng không được sau vài lần → khuôn "lỗi chờ xử lý" (báo 0), các khuôn khác chạy tiếp; bấm Reset khuôn để dùng lại.
    ///   App chỉ ghi 0 khi bật / tắt tự động, mất kết nối khuôn, khuôn lỗi.
    /// Dừng chạy tự động khi mất liên lạc PLC (đọc / hạ bit / đọc số khuôn không được).
    /// Lệnh khuôn, đọc trạng thái khuôn, hộp thoại đi qua <c>onOwner</c> (luồng giao diện) để không chạy chồng.
    /// </summary>
    public sealed class FixtureHandshake : IDisposable
    {
        // Số lần thử ĐÓNG khuôn sau khi robot bỏ hàng; hết số lần mà vẫn không đóng được thì khuôn thành 'lỗi chờ xử lý'
        private const int Attempts = 3;
        // Nghỉ giữa 2 lần thử đóng (ms)
        private const int RetryDelayMs = 1500;
        // Đọc bit M740 lỗi liên tiếp quá số lần này thì coi như mất PLC → dừng bắt tay
        private const int MaxReadFailures = 5;
        private const int PickOutCheckMs = 200;       // chu kỳ đọc bit có hàng của khuôn đang chờ robot gắp ra

        // Cấu hình thiết bị: đọc các ô 'Bắt tay robot' (M740, D642, trễ đóng...)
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
        // PLC chính và bit "không bỏ hàng nữa" (Hs.NoMoreBit, rỗng = không dùng), gán khi Start
        private IPlcDriver? _plc;
        private string _noMoreBit = "";
        // Trễ trước khi đóng (Hs.CloseDelayMs): dùng cả khi đóng sau lúc robot gắp ra
        private int _closeDelay;
        // Lỗi đọc bit "không bỏ hàng nữa" đã log gần nhất (để không log lặp mỗi giây)
        private string? _noMoreError;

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

        /// <summary>Đọc ô cấu hình chung của Khuôn (vd "Hs.PlacedBit" → "M740"), bỏ dấu cách thừa. Ô trống thì lấy giá trị mặc định.</summary>
        private string Group(string key) => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, key).Trim();

        /// <summary>Đọc ô cấu hình chung của Khuôn dạng số nguyên, ép vào khoảng min..max; sai định dạng thì trả fallback.</summary>
        private int GroupInt(string key, int fallback, int min, int max)
            => int.TryParse(Group(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? Math.Clamp(v, min, max) : fallback;

        /// <summary>Bắt đầu. Trả về lỗi (chữ) nếu chưa đủ điều kiện; null nếu đã chạy. Chưa đặt bit M740 thì bỏ qua (trả về null, không chạy).</summary>
        public string? Start()
        {
            // Đang chạy rồi thì thôi (không chạy 2 vòng)
            if (IsRunning) return null;

            // Đọc địa chỉ bit robot bỏ hàng (vd M740) và thanh ghi số khuôn (vd D642) từ cấu hình
            string placed = Group("Hs.PlacedBit"), reg = Group("Hs.FixtureReg");
            // Chưa nhập bit robot bỏ hàng → không dùng bắt tay robot–khuôn (không báo lỗi)
            if (placed.Length == 0) return null;
            // Có bit mà thiếu thanh ghi số khuôn → báo lỗi, không cho bật tự động
            if (reg.Length == 0) return "Chưa đặt thanh ghi số khuôn đích (Hs.FixtureReg) cho bắt tay robot–khuôn.";

            // PLC chính của máy (cùng PLC với vòng vision và ghi độ bù)
            if (MachinePlc.Find(_manager) is not { } main) return MachinePlc.MissingText(_manager) + " (cần cho bắt tay robot–khuôn)";
            // cfg = cấu hình PLC (để lấy tên), plc = đối tượng đọc / ghi PLC
            var (cfg, plc) = main;

            // Trễ trước khi đóng khuôn sau khi robot bỏ hàng (ms), mặc định 0
            int closeDelay = GroupInt("Hs.CloseDelayMs", 0, 0, 600000);
            _plc = plc;
            _noMoreBit = Group("Hs.NoMoreBit");
            _closeDelay = closeDelay;
            // Chu kỳ đọc bit M740 (ms), mặc định 50
            int pollMs = GroupInt("Hs.PollMs", 50, 10, 1000);

            // Tạo token để có thể dừng vòng
            _cts = new CancellationTokenSource();
            IsRunning = true;
            var ct = _cts.Token;
            // Chạy vòng bắt tay ở luồng nền (không chờ, Start trả về ngay)
            _ = Task.Run(() => LoopAsync(plc, cfg.Name, placed, reg, closeDelay, pollMs, ct));
            _log($"[khuôn] Bắt tay robot: {placed}=1 → đọc số khuôn {reg}, hạ {placed}, kiểm bit có hàng, đóng, START (trễ {closeDelay} ms). " +
                 "Robot gắp ra: biết qua bit có hàng PLC về 0. App tự mở khuôn khi test xong / có mã chờ." +
                 (_noMoreBit.Length > 0 ? $" {_noMoreBit}=1: robot gắp ra xong thì đóng luôn, không mở khuôn trống chờ hàng." : ""));
            return null;
        }

        /// <summary>Dừng vòng bắt tay robot – khuôn.</summary>
        // Dừng vòng bắt tay: báo hủy, vòng tự thoát ở lần chờ tiếp theo
        public void Stop() => _cts?.Cancel();

        /// <summary>Vòng bắt tay robot – khuôn chạy nền: khởi động (đóng hết khuôn), chờ M740 = 1 → đọc số khuôn D642 → hạ M740 → kiểm có hàng → đóng + START; đồng thời theo dõi robot gắp hàng ra và tự mở khuôn.</summary>
        private async Task LoopAsync(IPlcDriver plc, string plcName, string placed, string reg, int closeDelay, int pollMs, CancellationToken ct)
        {
            // Lý do dừng (null = dừng bình thường do tắt tự động)
            string? stopReason = null;
            try
            {
                // Khởi động: báo 'không được vào' cho mọi khuôn, hỏi STATE, ĐÓNG TẤT CẢ khuôn
                await StartupAsync(ct);

                // Đếm số lần đọc M740 lỗi liên tiếp
                int failures = 0;
                // Lần cuối kiểm tra robot gắp ra (để kiểm mỗi PickOutCheckMs)
                var lastPickCheck = DateTime.MinValue;
                // VÒNG CHÍNH: lặp tới khi tắt tự động
                while (!ct.IsCancellationRequested)
                {
                    // Nghỉ một chu kỳ (PollMs) rồi mới đọc tiếp
                    await Task.Delay(pollMs, ct);

                    bool place;
                    try
                    {
                        // Đọc bit robot bỏ hàng (M740)
                        place = await plc.ReadBitAsync(placed, ct);
                        // Đọc được: xóa bộ đếm lỗi
                        failures = 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Lỗi đọc quá MaxReadFailures lần liên tiếp → dừng bắt tay (coi như mất PLC); chưa tới thì thử lại vòng sau
                        if (++failures >= MaxReadFailures) { stopReason = $"Mất liên lạc với {plcName}: {ex.Message}"; break; }
                        continue;
                    }

                    // TRƯỜNG HỢP A: M740 = 1 → robot vừa bỏ hàng vào một khuôn
                    if (place)
                    {
                        // Xử lý: đọc số khuôn, hạ M740, kiểm có hàng, đóng, START. Trả về lý do nếu phải dừng hẳn
                        stopReason = await HandlePlacedAsync(plc, placed, reg, closeDelay, ct);
                        if (stopReason != null) break;
                    }

                    // TRƯỜNG HỢP B (nửa sau): mỗi PickOutCheckMs kiểm khuôn đang chờ robot gắp ra đã gắp xong chưa
                    if ((DateTime.Now - lastPickCheck).TotalMilliseconds >= PickOutCheckMs)
                    {
                        lastPickCheck = DateTime.Now;
                        await WatchPickedOutAsync(ct);
                    }

                    // TRƯỜNG HỢP B (nửa đầu) + C: mở khuôn test xong cho robot gắp ra, mở khuôn trống khi còn mã chờ (tự giới hạn 1 lần / giây)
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
        /// M740 = 1: đọc số khuôn, HẠ M740 NGAY, rồi kiểm có hàng (bit PLC; = 0 thì hỏi người dùng), đóng, START.
        /// Lỗi riêng của khuôn: đánh dấu lỗi chờ xử lý, các khuôn khác chạy tiếp.
        /// Trả về lý do dừng chạy tự động chỉ khi lỗi chung (không đọc được số khuôn, không hạ được bit); null nếu đã hạ bit.
        /// </summary>
        private async Task<string?> HandlePlacedAsync(IPlcDriver plc, string bit, string reg, int delayMs, CancellationToken ct)
        {
            int no;
            // Đọc thanh ghi số khuôn (D642): robot vừa bỏ hàng vào khuôn số mấy. Lỗi đọc → dừng bắt tay
            try { no = await plc.ReadWordAsync(reg, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"Không đọc được thanh ghi số khuôn {reg}: {ex.Message}";
            }

            // HẠ M740 về 0 NGAY (báo robot là app đã nhận). Lỗi ghi → dừng bắt tay
            try { await plc.WriteBitAsync(bit, false, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"Không hạ được bit {bit}: {ex.Message}";
            }

            // Tìm khuôn có số thứ tự = số vừa đọc trong các khuôn đang bật
            var fixture = await OnUiAsync(() => _fixtures().FirstOrDefault(d => d.FixtureNo == no));
            // Không có khuôn số đó (sai số, khuôn đang tắt): ghi log, bỏ qua lần này
            if (fixture == null)
            {
                _log($"[khuôn - LỖI] {bit}=1 nhưng không có khuôn số {no:00} (đọc từ {reg}) đang bật: đã hạ {bit}, bỏ qua. Kiểm tra lại khuôn này.");
                return null;
            }
            // Khuôn đang 'lỗi chờ xử lý' thì không đóng / START (chờ người bấm Reset khuôn)
            string? fault = await OnUiAsync(() => fixture.AutoFault);
            if (fault != null)
            {
                _log($"[khuôn - LỖI] {bit}=1 → khuôn {no:00} đang lỗi chờ xử lý ({fault}): đã hạ {bit}, không đóng. Xử lý xong bấm Reset khuôn.");
                return null;
            }

            _log($"[khuôn] {bit}=1 → robot vừa bỏ hàng vào khuôn {no:00} ({fixture.Name}): đã hạ {bit} về 0" +
                 (delayMs > 0 ? $", đóng sau {delayMs} ms" : ""));
            // Robot đọc EMPTY xong đã tự reset thanh ghi kết quả về 0: app chỉ ghi nhận, không ghi PLC
            // Ghi nhận trên app: cửa khuôn coi như 'đóng' (robot đã đọc xong EMPTY và tự reset D1001), KHÔNG ghi gì xuống PLC
            await OnUiAsync(() => { fixture.MarkDoor(DoorSignal.Closed, "robot đã bỏ hàng vào (robot tự reset thanh ghi)"); return true; });
            // Có đặt trễ thì chờ trước khi đóng (vd chờ robot rút tay ra hẳn)
            if (delayMs > 0) await Task.Delay(delayMs, ct);

            // Có hàng: theo bit có hàng PLC. = 0 (hoặc đọc không được) thì hỏi người dùng; trong lúc hỏi không mở khuôn nào
            // Đọc bit có hàng của khuôn (M1001...) từ PLC. goods: true / false / null (đọc lỗi)
            var (goods, error) = await OnUiTaskAsync(() => fixture.ReadPlcGoodsAsync());
            // Không chắc có hàng (= 0 hoặc đọc lỗi) → hỏi người dùng
            if (goods != true)
            {
                // Câu giải thích vì sao phải hỏi (đọc lỗi hay PLC báo 0)
                string why = error != null ? $"Không đọc được bit có hàng của khuôn {no:00}: {error}." : $"PLC báo khuôn {no:00} KHÔNG có hàng (bit có hàng = 0).";
                _log($"[khuôn] {why} Hỏi người dùng.");
                // Hiện hộp thoại Có / Không, chờ người bấm (trong lúc chờ, vòng chính đứng ở đây nên không mở khuôn nào khác)
                bool yes = await OnUiAsync(() => _confirm(
                    $"{why}\n\nRobot vừa báo đã bỏ hàng vào khuôn {no:00} ({fixture.Name}).\n" +
                    "Trong khuôn CÓ HÀNG không?\n\n" +
                    "Có: đóng khuôn và chạy START.\nKhông: giữ khuôn mở, chờ robot bỏ hàng vào."));
                // Ghi nhận câu trả lời của người dùng vào khuôn (hiển thị)
                await OnUiAsync(() => { fixture.SetGoodsByUser(yes); return true; });
                // Người dùng nói KHÔNG có hàng: giữ khuôn mở, báo EMPTY (1) để robot bỏ hàng vào lại, rồi thôi
                if (!yes)
                {
                    _log($"[khuôn] Người dùng xác nhận khuôn {no:00} TRỐNG: giữ mở, báo EMPTY cho robot bỏ hàng vào.");
                    await PublishAsync(fixture, DoorSignal.Empty, "người dùng xác nhận trống, chờ robot bỏ hàng");
                    return null;
                }
                _log($"[khuôn] Người dùng xác nhận khuôn {no:00} CÓ HÀNG: đóng và START.");
            }

            // last = lỗi của lần đóng cuối (null = đóng được)
            string? last = null;
            // Thử đóng tối đa Attempts lần
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                // Gửi lệnh ĐÓNG và chờ khuôn báo đã đóng; trả lỗi nếu không đóng được
                last = await OnUiTaskAsync(() => CloseAsync(fixture));
                // Đóng được → thoát vòng thử
                if (last == null) break;
                _log($"[khuôn - LỖI] ĐÓNG khuôn {no:00} lần {attempt}/{Attempts}: {last}");
                // Chưa hết số lần thử thì nghỉ RetryDelayMs rồi thử lại
                if (attempt < Attempts) await Task.Delay(RetryDelayMs, ct);
            }
            // Hết số lần mà vẫn không đóng được
            if (last != null)
            {
                // Khuôn này hỏng: để người xử lý sau. Mã chưa gắn vào khuôn này (vẫn trong hàng đợi, dùng cho khuôn khác).
                await FaultAsync(fixture, $"robot đã bỏ hàng vào nhưng không đóng được: {last}");
                return null;
            }

            _log($"[khuôn] Đã đóng khuôn {no:00}.");
            // Khuôn đã đóng: gắn mã quét đầu hàng đợi vào khuôn và gửi START một lần. Lỗi chỉ ghi nhật ký, không dừng chạy.
            // Khuôn đã đóng: lấy mã QR đầu hàng đợi gắn vào khuôn này và gửi START_xx (xem TestJobQueue.OnClosedAsync)
            string? jobError = await _jobs.OnClosedAsync(no);
            // Lỗi gắn mã / START chỉ ghi log, không dừng máy
            if (jobError != null) _log($"[khuôn - LỖI] {jobError}");
            return null;
        }

        /// <summary>
        /// Khuôn đang mở cho robot gắp ra (đã báo mã kết quả): bit có hàng PLC về 0 = robot đã gắp ra →
        /// gỡ mã đã xong, khuôn GIỮ MỞ chờ robot bỏ hàng mới (không ghi PLC: robot đã tự reset thanh ghi).
        /// </summary>
        private async Task WatchPickedOutAsync(CancellationToken ct)
        {
            // Lấy các khuôn đang MỞ và đang báo MÃ KẾT QUẢ (chờ robot gắp ra), còn kết nối, không lỗi
            var waiting = await OnUiAsync(() => _fixtures()
                .Where(d => d.IsConnected && d.AutoFault == null && d.IsOpen == true && d.Door == DoorSignal.Results)
                .ToList());
            foreach (var d in waiting)
            {
                ct.ThrowIfCancellationRequested();
                // Đọc bit có hàng (M1001...) của khuôn đó
                var (goods, error) = await OnUiTaskAsync(() => d.ReadPlcGoodsAsync());
                // Đọc lỗi: ghi log (một lần cho mỗi lý do), xét khuôn khác
                if (error != null)
                {
                    SkipLog(d.FixtureNo, $"chờ robot gắp ra nhưng không đọc được bit có hàng: {error}");
                    continue;
                }
                // Còn hàng (1) hoặc chưa rõ → robot chưa gắp xong, bỏ qua
                if (goods != false) continue;

                // Bit có hàng = 0 → robot ĐÃ GẮP RA
                int no = d.FixtureNo;
                // Xóa log 'bỏ qua' cũ của khuôn này (để lần sau có lỗi thì log lại)
                _lastSkip.Remove(no);
                _jobs.OnPickedOut(no);                  // gỡ bản ghi mã đã xong; khuôn thành khuôn trống

                // Bit "không bỏ hàng nữa" = 1 → đóng luôn khuôn vừa gắp ra, không giữ mở chờ hàng
                if (await ReadNoMoreAsync(ct) == true)
                {
                    await CloseAfterPickAsync(d, ct);
                    continue;
                }

                // Ghi nhận cửa khuôn = 'trống, đang mở' (không ghi PLC: robot tự reset D1001); khuôn này giờ chờ robot bỏ hàng mới
                await OnUiAsync(() => { d.MarkDoor(DoorSignal.Empty, "robot đã gắp ra (bit có hàng = 0), giữ mở chờ robot bỏ hàng mới"); return true; });
                _log($"[khuôn] Robot đã gắp hàng ra khỏi khuôn {no:00} (bit có hàng PLC = 0): giữ mở, chờ robot bỏ hàng mới vào.");
            }
        }

        /// <summary>
        /// Đọc bit "không bỏ hàng nữa" (Hs.NoMoreBit). null = không dùng bit này hoặc đọc lỗi (đọc lỗi thì ghi log, coi như 0).
        /// </summary>
        private async Task<bool?> ReadNoMoreAsync(CancellationToken ct)
        {
            // Chưa đặt địa chỉ bit → không dùng
            if (_noMoreBit.Length == 0 || _plc == null) return null;
            try { bool v = await _plc.ReadBitAsync(_noMoreBit, ct); _noMoreError = null; return v; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Đọc lỗi: chạy như cũ (khuôn giữ mở), cùng lỗi chỉ ghi log một lần
                string msg = $"[khuôn - LỖI] Không đọc được bit không bỏ hàng nữa {_noMoreBit}: {ex.Message}, coi như 0.";
                if (msg != _noMoreError) { _noMoreError = msg; _log(msg); }
                return null;
            }
        }

        /// <summary>
        /// Robot đã gắp ra và bit "không bỏ hàng nữa" = 1: chờ Hs.CloseDelayMs cho tay robot rút ra rồi đóng khuôn trống.
        /// Đóng không qua khóa an toàn (khóa chỉ cho đóng khi có hàng); RunCommandAsync tự ghi 0 vào D1001 trước khi đóng.
        /// </summary>
        private async Task CloseAfterPickAsync(FixtureUnit d, CancellationToken ct)
        {
            int no = d.FixtureNo;
            _log($"[khuôn] Robot đã gắp hàng ra khỏi khuôn {no:00}, {_noMoreBit}=1 (không bỏ hàng nữa): đóng khuôn" +
                 (_closeDelay > 0 ? $" sau {_closeDelay} ms." : "."));
            // Chờ tay robot rút ra hẳn
            if (_closeDelay > 0) await Task.Delay(_closeDelay, ct);
            // Đánh dấu "không được vào" trên app trước khi đóng
            await OnUiAsync(() => { d.MarkDoor(DoorSignal.Closed, "không bỏ hàng nữa, đóng khuôn"); return true; });
            // Gửi lệnh đóng như bấm tay: không qua khóa an toàn vì khuôn trống
            await OnUiTaskAsync(async () => { await d.WaitIdleAsync(); await d.RunCommandAsync(FixtureCommand.Close); });
            bool closed = await OnUiAsync(() => d.IsOpen == false);
            if (closed) _log($"[khuôn] Đã đóng khuôn {no:00} (không bỏ hàng nữa).");
            else _log($"[khuôn - LỖI] Đóng khuôn {no:00} sau khi gắp ra không được ({d.Message}): khuôn vẫn mở, kiểm tra lại.");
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

        /// <summary>Đóng (chạy trên UI thread). null = đã đóng, hoặc lý do lỗi.</summary>
        private static async Task<string?> CloseAsync(FixtureUnit d)
        {
            // Đã đóng sẵn thì không gửi lệnh
            if (d.IsOpen == false) return null;                       // đã đóng sẵn
            // Gửi lệnh ĐÓNG (automatic = true: lệnh tự động, vẫn qua khóa an toàn); khuôn đang bận thì tự chờ
            await d.RunCommandAsync(FixtureCommand.Close, automatic: true);   // khuôn bận (RESET...) thì tự chờ
            // Sau lệnh: đã đóng → null (ổn); chưa đóng → trả lý do (tin nhắn khuôn hoặc 'không đổi trạng thái')
            return d.IsOpen == false ? null : (string.IsNullOrWhiteSpace(d.Message) ? "khuôn không đổi trạng thái" : d.Message);
        }

        /// <summary>Mở (chạy trên UI thread). null = đã mở, hoặc lý do lỗi.</summary>
        private static async Task<string?> OpenAsync(FixtureUnit d)
        {
            // Đã mở sẵn thì không gửi lệnh
            if (d.IsOpen == true) return null;                        // đã mở sẵn
            // Gửi lệnh MỞ (tự động)
            await d.RunCommandAsync(FixtureCommand.Open, automatic: true);
            // Sau lệnh: đã mở → null (ổn); chưa mở → trả lý do
            return d.IsOpen == true ? null : (string.IsNullOrWhiteSpace(d.Message) ? "khuôn không đổi trạng thái" : d.Message);
        }

        // Lần chạy AutoOpen gần nhất (để chỉ chạy 1 lần / giây)
        private DateTime _lastAutoOpen = DateTime.MinValue;
        // Lý do 'bỏ qua' đã log cho từng khuôn (để không log lặp lại cùng một câu)
        private readonly Dictionary<int, string> _lastSkip = new();
        // Khuôn vừa lỗi mở / báo PLC: không thử lại trước thời điểm này (nghỉ 30 giây)
        private readonly Dictionary<int, DateTime> _retryAt = new();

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

        /// <summary>Số khuôn trống còn cần mở cho robot bỏ hàng: mã đã xác nhận đang chờ trừ số khuôn đang mở trống. Gọi trên UI thread.</summary>
        private int EmptyNeeded()
        {
            // Số khuôn đang mở, trống, đã báo EMPTY (đang chờ robot bỏ hàng)
            int open = _fixtures().Count(d => d.AutoFault == null && d.IsOpen == true && d.Door == DoorSignal.Empty && IsEmpty(d));
            // Số khuôn trống CẦN THÊM = số mã QR đã xác nhận trong hàng đợi − số khuôn trống đang chờ
            return _jobs.ConfirmedQueueCount() - open;
        }

        /// <summary>
        /// App tự mở khuôn (mỗi giây xét một lần), lần lượt theo khóa an toàn:
        ///  1. Khuôn đã test xong: mở (nếu chưa mở) rồi ghi mã kết quả cho robot gắp ra.
        ///  2. Còn mã chờ: khuôn đang mở, trống mà chưa báo thì báo EMPTY; thiếu nữa thì mở khuôn trống đang đóng rồi báo EMPTY.
        ///     Khuôn đang đóng mà bit có hàng PLC = 1 (có hàng nhưng không có mã) thì không mở làm khuôn trống.
        /// Mọi mã khác 0 chỉ ghi SAU khi khuôn đã mở (OPEN_OK). Khóa an toàn chặn thì chờ, ghi nhật ký một lần; lỗi thì nghỉ 30 giây.
        /// </summary>
        private async Task AutoOpenAsync(CancellationToken ct)
        {
            // Chạy tối đa 1 lần mỗi giây
            if ((DateTime.Now - _lastAutoOpen).TotalMilliseconds < 1000) return;
            _lastAutoOpen = DateTime.Now;

            // Trên luồng giao diện: chia các khuôn thành 3 nhóm + tính số khuôn trống cần thêm
            var (takeOut, openUnpublished, closedEmpty, need) = await OnUiAsync(() =>
            {
                var jobs = _jobs;
                // Chỉ xét khuôn còn kết nối, không lỗi chờ xử lý, theo thứ tự số khuôn
                var all = _fixtures().Where(d => d.IsConnected && d.AutoFault == null).OrderBy(d => d.FixtureNo).ToList();   // khuôn lỗi chờ xử lý: bỏ qua
                // Nhóm 1 (B): khuôn đã TEST XONG, chưa mở / chưa báo mã kết quả
                var take = all.Where(d => jobs.NeedsPickOut(d.FixtureNo) && !(d.IsOpen == true && d.Door == DoorSignal.Results)).ToList();
                // Nhóm 2 (C): khuôn đang MỞ, trống, chưa báo EMPTY
                var openUnpub = all.Where(d => d.IsOpen == true && IsEmpty(d) && d.Door == DoorSignal.Closed).ToList();
                // Nhóm 3 (C): khuôn đang ĐÓNG, trống
                var closed = all.Where(d => d.IsOpen == false && IsEmpty(d)).ToList();
                return (take, openUnpub, closed, EmptyNeeded());
            });

            // B: mở từng khuôn đã test xong (nếu chưa mở) rồi ghi MÃ KẾT QUẢ (2–5) cho robot gắp ra
            foreach (var d in takeOut)
            {
                ct.ThrowIfCancellationRequested();
                bool isOpen = await OnUiAsync(() => d.IsOpen == true);
                if (isOpen || await TryOpenAsync(d, "đã test xong, mở cho robot gắp ra"))
                    await PublishAsync(d, DoorSignal.Results, "đã test xong, robot gắp ra");
            }
            // Bit "không bỏ hàng nữa" = 1 → không mở / không báo EMPTY cho khuôn trống (chỉ mở cho gắp ra ở trên)
            if (await ReadNoMoreAsync(ct) == true) return;

            // Đếm số khuôn trống đã báo EMPTY trong lần này (không vượt quá 'need')
            int done = 0;
            // C (1): khuôn đang mở sẵn, trống → chỉ cần báo EMPTY
            foreach (var d in openUnpublished)
            {
                // Đủ số khuôn trống cần rồi thì thôi
                if (done >= need) break;
                ct.ThrowIfCancellationRequested();
                if (await PublishAsync(d, DoorSignal.Empty, "khuôn đang mở, trống, có mã chờ")) done++;
            }
            // C (2): còn thiếu thì mở thêm khuôn trống đang đóng
            foreach (var d in closedEmpty)
            {
                if (done >= need) break;
                ct.ThrowIfCancellationRequested();
                // Đọc bit có hàng: khuôn đóng, không có mã mà PLC báo CÓ hàng → bất thường, không mở
                var (goods, _) = await OnUiTaskAsync(() => d.ReadPlcGoodsAsync());
                if (goods == true)
                {
                    SkipLog(d.FixtureNo, "đang đóng, không có mã nhưng bit có hàng PLC = 1: không mở làm khuôn trống, cần kiểm tra.");
                    continue;
                }
                // Mở được (qua khóa an toàn) VÀ báo EMPTY được thì tính là 1 khuôn trống
                if (await TryOpenAsync(d, "trống, có mã đang chờ, mở cho robot bỏ hàng vào")
                    && await PublishAsync(d, DoorSignal.Empty, "đã mở, trống, có mã chờ"))
                    done++;
            }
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
            // Gửi lệnh MỞ và chờ khuôn báo đã mở
            string? error = await OnUiTaskAsync(() => OpenAsync(d));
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
