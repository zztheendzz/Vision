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
        private const int Attempts = 3;
        private const int RetryDelayMs = 1500;
        private const int MaxReadFailures = 5;
        private const int PickOutCheckMs = 200;       // chu kỳ đọc bit có hàng của khuôn đang chờ robot gắp ra

        private readonly DeviceCatalog _catalog;
        private readonly DeviceManager _manager;
        private readonly Func<IReadOnlyList<FixtureUnit>> _fixtures;
        private readonly TestJobQueue _jobs;
        private readonly Func<Func<Task>, Task> _onOwner;
        private readonly Func<string, bool> _confirm;
        private readonly Action<string> _log;
        private CancellationTokenSource? _cts;

        public event Action<string>? Stopped;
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

        /// <summary>Đọc ô cấu hình chung của Khuôn (vd "Hs.PlacedBit" → "M740"), bỏ dấu cách thừa. Ô trống thì lấy giá trị mặc định.</summary>
        private string Group(string key) => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, key).Trim();

        /// <summary>Đọc ô cấu hình chung của Khuôn dạng số nguyên, ép vào khoảng min..max; sai định dạng thì trả fallback.</summary>
        private int GroupInt(string key, int fallback, int min, int max)
            => int.TryParse(Group(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? Math.Clamp(v, min, max) : fallback;

        /// <summary>Bắt đầu. Trả về lỗi (chữ) nếu chưa đủ điều kiện; null nếu đã chạy. Chưa đặt bit M740 thì bỏ qua (trả về null, không chạy).</summary>
        public string? Start()
        {
            if (IsRunning) return null;

            string placed = Group("Hs.PlacedBit"), reg = Group("Hs.FixtureReg");
            if (placed.Length == 0) return null;
            if (reg.Length == 0) return "Chưa đặt thanh ghi số khuôn đích (Hs.FixtureReg) cho bắt tay robot–khuôn.";

            // PLC chính của máy (cùng PLC với vòng vision và ghi độ bù)
            if (MachinePlc.Find(_manager) is not { } main) return MachinePlc.MissingText(_manager) + " (cần cho bắt tay robot–khuôn)";
            var (cfg, plc) = main;

            int closeDelay = GroupInt("Hs.CloseDelayMs", 0, 0, 600000);
            int pollMs = GroupInt("Hs.PollMs", 50, 10, 1000);

            _cts = new CancellationTokenSource();
            IsRunning = true;
            var ct = _cts.Token;
            _ = Task.Run(() => LoopAsync(plc, cfg.Name, placed, reg, closeDelay, pollMs, ct));
            _log($"[khuôn] Bắt tay robot: {placed}=1 → đọc số khuôn {reg}, hạ {placed}, kiểm bit có hàng, đóng, START (trễ {closeDelay} ms). " +
                 "Robot gắp ra: biết qua bit có hàng PLC về 0. App tự mở khuôn khi test xong / có mã chờ.");
            return null;
        }

        /// <summary>Dừng vòng bắt tay robot – khuôn.</summary>
        public void Stop() => _cts?.Cancel();

        /// <summary>Vòng bắt tay robot – khuôn chạy nền: khởi động (đóng hết khuôn), chờ M740 = 1 → đọc số khuôn D642 → hạ M740 → kiểm có hàng → đóng + START; đồng thời theo dõi robot gắp hàng ra và tự mở khuôn.</summary>
        private async Task LoopAsync(IPlcDriver plc, string plcName, string placed, string reg, int closeDelay, int pollMs, CancellationToken ct)
        {
            string? stopReason = null;
            try
            {
                await StartupAsync(ct);

                int failures = 0;
                var lastPickCheck = DateTime.MinValue;
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(pollMs, ct);

                    bool place;
                    try
                    {
                        place = await plc.ReadBitAsync(placed, ct);
                        failures = 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (++failures >= MaxReadFailures) { stopReason = $"Mất liên lạc với {plcName}: {ex.Message}"; break; }
                        continue;
                    }

                    if (place)
                    {
                        stopReason = await HandlePlacedAsync(plc, placed, reg, closeDelay, ct);
                        if (stopReason != null) break;
                    }

                    if ((DateTime.Now - lastPickCheck).TotalMilliseconds >= PickOutCheckMs)
                    {
                        lastPickCheck = DateTime.Now;
                        await WatchPickedOutAsync(ct);
                    }

                    await AutoOpenAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { stopReason = ex.Message; }
            finally
            {
                await PublishAllClosedAsync("tắt tự động");     // app không điều khiển nữa: robot không vào khuôn nào
                IsRunning = false;
                _cts?.Dispose();
                _cts = null;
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
            try { no = await plc.ReadWordAsync(reg, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"Không đọc được thanh ghi số khuôn {reg}: {ex.Message}";
            }

            try { await plc.WriteBitAsync(bit, false, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"Không hạ được bit {bit}: {ex.Message}";
            }

            var fixture = await OnUiAsync(() => _fixtures().FirstOrDefault(d => d.FixtureNo == no));
            if (fixture == null)
            {
                _log($"[khuôn - LỖI] {bit}=1 nhưng không có khuôn số {no:00} (đọc từ {reg}) đang bật: đã hạ {bit}, bỏ qua. Kiểm tra lại khuôn này.");
                return null;
            }
            string? fault = await OnUiAsync(() => fixture.AutoFault);
            if (fault != null)
            {
                _log($"[khuôn - LỖI] {bit}=1 → khuôn {no:00} đang lỗi chờ xử lý ({fault}): đã hạ {bit}, không đóng. Xử lý xong bấm Reset khuôn.");
                return null;
            }

            _log($"[khuôn] {bit}=1 → robot vừa bỏ hàng vào khuôn {no:00} ({fixture.Name}): đã hạ {bit} về 0" +
                 (delayMs > 0 ? $", đóng sau {delayMs} ms" : ""));
            // Robot đọc EMPTY xong đã tự reset thanh ghi kết quả về 0: app chỉ ghi nhận, không ghi PLC
            await OnUiAsync(() => { fixture.MarkDoor(DoorSignal.Closed, "robot đã bỏ hàng vào (robot tự reset thanh ghi)"); return true; });
            if (delayMs > 0) await Task.Delay(delayMs, ct);

            // Có hàng: theo bit có hàng PLC. = 0 (hoặc đọc không được) thì hỏi người dùng; trong lúc hỏi không mở khuôn nào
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
                if (!yes)
                {
                    _log($"[khuôn] Người dùng xác nhận khuôn {no:00} TRỐNG: giữ mở, báo EMPTY cho robot bỏ hàng vào.");
                    await PublishAsync(fixture, DoorSignal.Empty, "người dùng xác nhận trống, chờ robot bỏ hàng");
                    return null;
                }
                _log($"[khuôn] Người dùng xác nhận khuôn {no:00} CÓ HÀNG: đóng và START.");
            }

            string? last = null;
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                last = await OnUiTaskAsync(() => CloseAsync(fixture));
                if (last == null) break;
                _log($"[khuôn - LỖI] ĐÓNG khuôn {no:00} lần {attempt}/{Attempts}: {last}");
                if (attempt < Attempts) await Task.Delay(RetryDelayMs, ct);
            }
            if (last != null)
            {
                // Khuôn này hỏng: để người xử lý sau. Mã chưa gắn vào khuôn này (vẫn trong hàng đợi, dùng cho khuôn khác).
                await FaultAsync(fixture, $"robot đã bỏ hàng vào nhưng không đóng được: {last}");
                return null;
            }

            _log($"[khuôn] Đã đóng khuôn {no:00}.");
            // Khuôn đã đóng: gắn mã quét đầu hàng đợi vào khuôn và gửi START một lần. Lỗi chỉ ghi nhật ký, không dừng chạy.
            string? jobError = await _jobs.OnClosedAsync(no);
            if (jobError != null) _log($"[khuôn - LỖI] {jobError}");
            return null;
        }

        /// <summary>
        /// Khuôn đang mở cho robot gắp ra (đã báo mã kết quả): bit có hàng PLC về 0 = robot đã gắp ra →
        /// gỡ mã đã xong, khuôn GIỮ MỞ chờ robot bỏ hàng mới (không ghi PLC: robot đã tự reset thanh ghi).
        /// </summary>
        private async Task WatchPickedOutAsync(CancellationToken ct)
        {
            var waiting = await OnUiAsync(() => _fixtures()
                .Where(d => d.IsConnected && d.AutoFault == null && d.IsOpen == true && d.Door == DoorSignal.Results)
                .ToList());
            foreach (var d in waiting)
            {
                ct.ThrowIfCancellationRequested();
                var (goods, error) = await OnUiTaskAsync(() => d.ReadPlcGoodsAsync());
                if (error != null)
                {
                    SkipLog(d.FixtureNo, $"chờ robot gắp ra nhưng không đọc được bit có hàng: {error}");
                    continue;
                }
                if (goods != false) continue;

                int no = d.FixtureNo;
                _lastSkip.Remove(no);
                _jobs.OnPickedOut(no);                  // gỡ bản ghi mã đã xong; khuôn thành khuôn trống
                await OnUiAsync(() => { d.MarkDoor(DoorSignal.Empty, "robot đã gắp ra (bit có hàng = 0), giữ mở chờ robot bỏ hàng mới"); return true; });
                _log($"[khuôn] Robot đã gắp hàng ra khỏi khuôn {no:00} (bit có hàng PLC = 0): giữ mở, chờ robot bỏ hàng mới vào.");
            }
        }

        /// <summary>
        /// Khuôn lỗi riêng: báo PLC 0 (không được vào), đánh dấu lỗi chờ xử lý. Từ giờ app không tự mở / đóng / START khuôn này;
        /// các khuôn khác chạy bình thường. Bấm Reset khuôn (sau khi xử lý xong) để dùng lại.
        /// </summary>
        private async Task FaultAsync(FixtureUnit fixture, string reason)
        {
            string? zero = await OnUiTaskAsync(() => fixture.PublishDoorAsync(DoorSignal.Closed, "khuôn lỗi chờ xử lý"));
            await OnUiAsync(() => { fixture.SetAutoFault(reason); return true; });
            _log($"[khuôn - LỖI] Khuôn {fixture.FixtureNo:00} ({fixture.Name}) LỖI CHỜ XỬ LÝ: {reason}." +
                 (zero != null ? $" Chú ý: chưa báo được PLC 'không được vào' ({zero})." : "") +
                 " Các khuôn khác vẫn chạy. Xử lý xong bấm Reset khuôn này.");
        }

        /// <summary>Đóng (chạy trên UI thread). null = đã đóng, hoặc lý do lỗi.</summary>
        private static async Task<string?> CloseAsync(FixtureUnit d)
        {
            if (d.IsOpen == false) return null;                       // đã đóng sẵn
            await d.RunCommandAsync(FixtureCommand.Close, automatic: true);   // khuôn bận (RESET...) thì tự chờ
            return d.IsOpen == false ? null : (string.IsNullOrWhiteSpace(d.Message) ? "khuôn không đổi trạng thái" : d.Message);
        }

        /// <summary>Mở (chạy trên UI thread). null = đã mở, hoặc lý do lỗi.</summary>
        private static async Task<string?> OpenAsync(FixtureUnit d)
        {
            if (d.IsOpen == true) return null;                        // đã mở sẵn
            await d.RunCommandAsync(FixtureCommand.Open, automatic: true);
            return d.IsOpen == true ? null : (string.IsNullOrWhiteSpace(d.Message) ? "khuôn không đổi trạng thái" : d.Message);
        }

        private DateTime _lastAutoOpen = DateTime.MinValue;
        private readonly Dictionary<int, string> _lastSkip = new();
        private readonly Dictionary<int, DateTime> _retryAt = new();

        /// <summary>Ghi nhật ký một lần cho mỗi lý do (không lặp lại mỗi vòng).</summary>
        private void SkipLog(int no, string reason)
        {
            if (_lastSkip.TryGetValue(no, out var old) && old == reason) return;
            _lastSkip[no] = reason;
            _log($"[khuôn] Khuôn {no:00} {reason}");
        }

        /// <summary>Khuôn trống: không có mã đang gắn và không chờ robot gắp ra.</summary>
        private bool IsEmpty(FixtureUnit d) => !_jobs.HasJob(d.FixtureNo) && !_jobs.NeedsPickOut(d.FixtureNo);

        /// <summary>Số khuôn trống còn cần mở cho robot bỏ hàng: mã đã xác nhận đang chờ trừ số khuôn đang mở trống. Gọi trên UI thread.</summary>
        private int EmptyNeeded()
        {
            int open = _fixtures().Count(d => d.AutoFault == null && d.IsOpen == true && d.Door == DoorSignal.Empty && IsEmpty(d));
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
            if ((DateTime.Now - _lastAutoOpen).TotalMilliseconds < 1000) return;
            _lastAutoOpen = DateTime.Now;

            var (takeOut, openUnpublished, closedEmpty, need) = await OnUiAsync(() =>
            {
                var jobs = _jobs;
                var all = _fixtures().Where(d => d.IsConnected && d.AutoFault == null).OrderBy(d => d.FixtureNo).ToList();   // khuôn lỗi chờ xử lý: bỏ qua
                var take = all.Where(d => jobs.NeedsPickOut(d.FixtureNo) && !(d.IsOpen == true && d.Door == DoorSignal.Results)).ToList();
                var openUnpub = all.Where(d => d.IsOpen == true && IsEmpty(d) && d.Door == DoorSignal.Closed).ToList();
                var closed = all.Where(d => d.IsOpen == false && IsEmpty(d)).ToList();
                return (take, openUnpub, closed, EmptyNeeded());
            });

            foreach (var d in takeOut)
            {
                ct.ThrowIfCancellationRequested();
                bool isOpen = await OnUiAsync(() => d.IsOpen == true);
                if (isOpen || await TryOpenAsync(d, "đã test xong, mở cho robot gắp ra"))
                    await PublishAsync(d, DoorSignal.Results, "đã test xong, robot gắp ra");
            }
            int done = 0;
            foreach (var d in openUnpublished)
            {
                if (done >= need) break;
                ct.ThrowIfCancellationRequested();
                if (await PublishAsync(d, DoorSignal.Empty, "khuôn đang mở, trống, có mã chờ")) done++;
            }
            foreach (var d in closedEmpty)
            {
                if (done >= need) break;
                ct.ThrowIfCancellationRequested();
                var (goods, _) = await OnUiTaskAsync(() => d.ReadPlcGoodsAsync());
                if (goods == true)
                {
                    SkipLog(d.FixtureNo, "đang đóng, không có mã nhưng bit có hàng PLC = 1: không mở làm khuôn trống, cần kiểm tra.");
                    continue;
                }
                if (await TryOpenAsync(d, "trống, có mã đang chờ, mở cho robot bỏ hàng vào")
                    && await PublishAsync(d, DoorSignal.Empty, "đã mở, trống, có mã chờ"))
                    done++;
            }
        }

        /// <summary>Báo tín hiệu cửa khuôn cho PLC. Lỗi: ghi nhật ký, cố báo 0, nghỉ 30 giây với khuôn này. true = đã báo.</summary>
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

        /// <summary>Thử mở một khuôn (vd để robot gắp hàng / bỏ hàng). Bị khóa an toàn chặn, hoặc đang chờ thử lại sau lỗi, thì không mở và trả false.</summary>
        private async Task<bool> TryOpenAsync(FixtureUnit d, string why)
        {
            int no = d.FixtureNo;
            if (_retryAt.TryGetValue(no, out var until) && DateTime.Now < until) return false;

            string? reason = await OnUiAsync(() => d.WhyCannotOpen());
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
            string? error = await OnUiTaskAsync(() => OpenAsync(d));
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
            await PublishAllClosedAsync("bật tự động");

            var list = await OnUiAsync(() => _fixtures().ToList());
            foreach (var d in list)
            {
                ct.ThrowIfCancellationRequested();
                if (!await OnUiAsync(() => d.IsConnected)) { _log($"[khuôn - LỖI] {d.Name} chưa kết nối, bỏ qua khi bật."); continue; }
                try { await OnUiTaskAsync(() => _jobs.ReconcileAsync(d)); }       // hỏi STATE; trả lời B/P/R cập nhật mã đang test
                catch (Exception ex) when (ex is not OperationCanceledException) { _log($"[khuôn - LỖI] Hỏi trạng thái {d.Name}: {ex.Message}"); }
            }

            foreach (var d in list)
            {
                ct.ThrowIfCancellationRequested();
                var (connected, fault) = await OnUiAsync(() => (d.IsConnected, d.AutoFault));
                if (!connected) continue;
                if (fault != null) { _log($"[khuôn] Khuôn {d.FixtureNo:00} đang lỗi chờ xử lý ({fault}): không đóng / mở. Xử lý xong bấm Reset."); continue; }

                await OnUiTaskAsync(async () => { await d.WaitIdleAsync(); await d.RunCommandAsync(FixtureCommand.Close); });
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
