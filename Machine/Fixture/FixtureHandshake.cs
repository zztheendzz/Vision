using Communication.Common;
using Communication.Common.Config;
using Communication.Fixtures;
using Communication.Plc;
using Machine.Signals;
using System.Globalization;

namespace Machine.Fixture
{
    /// <summary>
    /// Bắt tay robot ↔ khuôn test bằng 2 bit PLC (mặc định M739 / M740) và 1 thanh ghi số khuôn (mặc định D642):
    ///   M739 = 1  Robot VỪA GẮP HÀNG RA khỏi khuôn D642 → (khuôn có cảm biến) CHECKSENSOR phải báo TRỐNG → gỡ bản ghi mã → hạ M739 về 0.
    ///   M740 = 1  Robot VỪA BỎ HÀNG VÀO khuôn D642 → (khuôn có cảm biến) CHECKSENSOR phải báo CÓ HÀNG → ĐÓNG khuôn → hạ M740 về 0
    ///             → gắn mã quét đầu hàng đợi vào khuôn và gửi START.
    /// Việc MỞ khuôn do app tự quyết, không còn do PLC kích:
    ///   - Khuôn báo test xong (PASS / FAIL / REPAIR...) → mở để robot gắp ra.
    ///   - Có mã đang chờ trong hàng đợi → mở một khuôn trống để robot bỏ hàng vào (tối đa bằng số mã chờ).
    /// Tín hiệu cho robot là thanh ghi kết quả slot (D1001...): khác 0 = khuôn ĐANG MỞ, được vào; 0 = không được vào.
    ///   - Chỉ ghi EMPTY / mã kết quả SAU khi khuôn trả OPEN_OK; ghi 0 TRƯỚC khi đóng, ngay khi robot bỏ hàng (M740),
    ///     khi bật / tắt tự động, khi mở lỗi, khi mất kết nối khuôn. Khuôn báo kết quả thì app chỉ lưu, chưa ghi.
    ///   - Robot gắp ra (M739) xong: còn mã chờ thì giữ mở, báo EMPTY; hết mã thì báo 0 rồi đóng.
    ///   - Khuôn báo ERROR: không xử lý tự động (giữ đóng, chờ người kiểm tra).
    /// Khi bật: báo 0 cho mọi khuôn, hỏi STATE, khuôn không đang test thì gửi CLOSE để biết chắc trạng thái.
    /// Khuôn nào mở trước do khóa an toàn quyết (chế độ khuôn chồng / 2 bên A,B / chỉ 1). Bị chặn thì chờ, không dừng chạy.
    /// Lệnh bị chặn hoặc lỗi lúc xử lý M739 / M740 thì KHÔNG hạ bit, thử lại vài lần; vẫn không được thì dừng chạy tự động
    /// để robot không đặt hàng vào khuôn đóng / khuôn còn hàng.
    /// Chạy cùng chế độ tự động (AutoController bật / tắt); vòng đọc PLC ở luồng nền. Lệnh khuôn và việc đọc trạng thái khuôn
    /// đi qua hàm <c>onOwner</c> do giao diện đưa vào (hiện là luồng giao diện, cùng luồng với cổng nhận 5002) để không chạy chồng.
    /// </summary>
    public sealed class FixtureHandshake : IDisposable
    {
        private const int Attempts = 3;
        private const int RetryDelayMs = 1500;
        private const int MaxReadFailures = 5;

        private readonly DeviceCatalog _catalog;
        private readonly DeviceManager _manager;
        private readonly Func<IReadOnlyList<FixtureUnit>> _fixtures;
        private readonly TestJobQueue _jobs;
        private readonly Func<Func<Task>, Task> _onOwner;
        private readonly Action<string> _log;
        private CancellationTokenSource? _cts;

        public event Action<string>? Stopped;
        public bool IsRunning { get; private set; }

        /// <param name="fixtures">Các khuôn đang bật. Chỉ gọi bên trong <paramref name="onOwner"/>.</param>
        /// <param name="onOwner">Chạy một việc trên luồng sở hữu các khuôn (luồng giao diện) và chờ nó xong.</param>
        public FixtureHandshake(DeviceCatalog catalog, DeviceManager manager, Func<IReadOnlyList<FixtureUnit>> fixtures,
                                TestJobQueue jobs, Func<Func<Task>, Task> onOwner, Action<string> log)
        {
            _catalog = catalog;
            _manager = manager;
            _fixtures = fixtures;
            _jobs = jobs;
            _onOwner = onOwner;
            _log = log;
        }

        private string Group(string key) => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, key).Trim();

        private int GroupInt(string key, int fallback, int min, int max)
            => int.TryParse(Group(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? Math.Clamp(v, min, max) : fallback;

        /// <summary>Bắt đầu. Trả về lỗi (chữ) nếu chưa đủ điều kiện; null nếu đã chạy. Chưa đặt bit nào thì bỏ qua (trả về null, không chạy).</summary>
        public string? Start()
        {
            if (IsRunning) return null;

            string picked = Group("Hs.PickedBit"), placed = Group("Hs.PlacedBit"), reg = Group("Hs.FixtureReg");
            if (picked.Length == 0 && placed.Length == 0) return null;
            if (reg.Length == 0) return "Chưa đặt thanh ghi số khuôn đích (Hs.FixtureReg) cho bắt tay robot–khuôn.";

            // PLC chính của máy (cùng PLC với vòng vision và ghi độ bù)
            if (MachinePlc.Find(_manager) is not { } main) return MachinePlc.MissingText(_manager) + " (cần cho bắt tay robot–khuôn)";
            var (cfg, plc) = main;

            int openDelay = GroupInt("Hs.OpenDelayMs", 0, 0, 600000);
            int closeDelay = GroupInt("Hs.CloseDelayMs", 0, 0, 600000);
            int pollMs = GroupInt("Hs.PollMs", 50, 10, 1000);

            _cts = new CancellationTokenSource();
            IsRunning = true;
            var ct = _cts.Token;
            _ = Task.Run(() => LoopAsync(plc, cfg.Name, picked, placed, reg, openDelay, closeDelay, pollMs, ct));
            _log($"[khuôn] Bắt tay robot: kiểm trống khi {(picked.Length > 0 ? picked : "—")}=1 (trễ {openDelay} ms), kiểm có hàng rồi đóng khi {(placed.Length > 0 ? placed : "—")}=1 (trễ {closeDelay} ms); số khuôn đọc từ {reg}. App tự mở khuôn khi test xong / có mã chờ.");
            return null;
        }

        public void Stop() => _cts?.Cancel();

        private async Task LoopAsync(IPlcDriver plc, string plcName, string picked, string placed, string reg,
                                     int openDelay, int closeDelay, int pollMs, CancellationToken ct)
        {
            string? stopReason = null;
            try
            {
                await StartupAsync(ct);

                int failures = 0;
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(pollMs, ct);

                    bool pick, place;
                    try
                    {
                        pick = picked.Length > 0 && await plc.ReadBitAsync(picked, ct);
                        place = placed.Length > 0 && await plc.ReadBitAsync(placed, ct);
                        failures = 0;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (++failures >= MaxReadFailures) { stopReason = $"Mất liên lạc với {plcName}: {ex.Message}"; break; }
                        continue;
                    }

                    if (pick)
                    {
                        stopReason = await HandleAsync(plc, picked, reg, pickedOut: true, openDelay, ct);
                        if (stopReason != null) break;
                    }
                    if (place)
                    {
                        stopReason = await HandleAsync(plc, placed, reg, pickedOut: false, closeDelay, ct);
                        if (stopReason != null) break;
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
        /// Xử lý một lần bit lên 1. pickedOut = true: M739 (robot gắp ra, kiểm khuôn trống); false: M740 (robot bỏ vào, kiểm có hàng, đóng).
        /// Trả về lý do dừng nếu không làm được; null nếu xong (đã hạ bit).
        /// </summary>
        private async Task<string?> HandleAsync(IPlcDriver plc, string bit, string reg, bool pickedOut, int delayMs, CancellationToken ct)
        {
            string what = pickedOut ? "KIỂM TRỐNG" : "ĐÓNG";
            int no;
            try { no = await plc.ReadWordAsync(reg, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"Không đọc được thanh ghi số khuôn {reg}: {ex.Message}";
            }

            var fixture = await OnUiAsync(() => _fixtures().FirstOrDefault(d => d.FixtureNo == no));
            if (fixture == null)
                return $"{bit}=1 nhưng không có khuôn số {no:00} (đọc từ {reg}) đang bật.";

            _log($"[khuôn] {bit}=1 → {what} khuôn {no:00} ({fixture.Name})" + (delayMs > 0 ? $" sau {delayMs} ms" : ""));

            if (!pickedOut)
            {
                // Robot vừa bỏ hàng: báo "không được vào" NGAY, trước khi kiểm hàng và đóng, để robot không quay lại khuôn này
                string? zero = await OnUiTaskAsync(() => fixture.PublishDoorAsync(DoorSignal.Closed, "robot vừa bỏ hàng vào"));
                if (zero != null) return $"Không báo được PLC 'không được vào' cho khuôn {no:00} ({fixture.Name}): {zero}";
            }
            if (delayMs > 0) await Task.Delay(delayMs, ct);

            string? last = null;
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                last = await OnUiTaskAsync(() => pickedOut ? CheckEmptyAsync(fixture) : DoAsync(fixture, open: false));
                if (last == null) break;
                _log($"[khuôn - LỖI] {what} khuôn {no:00} lần {attempt}/{Attempts}: {last}");
                if (attempt < Attempts) await Task.Delay(RetryDelayMs, ct);
            }
            if (last != null) return $"Khuôn {no:00} ({fixture.Name}) {what.ToLowerInvariant()} không được: {last}";

            try { await plc.WriteBitAsync(bit, false, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"Không hạ được bit {bit}: {ex.Message}";
            }

            if (pickedOut)
            {
                _log($"[khuôn] Robot đã gắp hàng ra khỏi khuôn {no:00}, hạ {bit} về 0.");
                _jobs.OnPickedOut(no);                  // gỡ bản ghi mã đã xong; khuôn thành khuôn trống
                await AfterPickedOutAsync(fixture, no);
            }
            else
            {
                _log($"[khuôn] Đã đóng khuôn {no:00}, hạ {bit} về 0.");
                // Khuôn đã đóng: gắn mã quét đầu hàng đợi vào khuôn và gửi START một lần. Lỗi chỉ ghi nhật ký, không dừng chạy.
                string? jobError = await _jobs.OnClosedAsync(no);
                if (jobError != null) _log($"[khuôn - LỖI] {jobError}");
            }
            return null;
        }

        /// <summary>Sau khi robot gắp ra: khuôn có cảm biến phải báo trống. Chạy trên UI thread; null = đạt (hoặc khuôn không có cảm biến).</summary>
        private static async Task<string?> CheckEmptyAsync(FixtureUnit d)
        {
            if (!d.HasSensor) return null;                       // không cảm biến: tin vào bit robot gắp ra
            var (hasGoods, error) = await d.CheckGoodsAsync();
            if (error != null) return "không kiểm được cảm biến: " + error;
            return hasGoods == true ? "cảm biến vẫn báo CÓ HÀNG sau khi robot gắp ra" : null;
        }

        /// <summary>Chạy trên UI thread. Trả về null nếu thành công, hoặc lý do lỗi.</summary>
        private static async Task<string?> DoAsync(FixtureUnit d, bool open)
        {
            if (open)
            {
                if (d.IsOpen == true) return null;                    // đã mở sẵn
                d.RobotPlaced = false;
            }
            else
            {
                d.RobotPlaced = true;                                 // khuôn không cảm biến: bit 'đặt xong' là bằng chứng có hàng
                if (d.IsOpen == false) return null;                   // đã đóng sẵn
            }

            for (int i = 0; i < 50 && d.Busy; i++) await Task.Delay(100);   // chờ lệnh khác đang chạy (tối đa 5 s)
            await d.RunCommandAsync(open ? FixtureCommand.Open : FixtureCommand.Close, automatic: true);

            bool ok = d.IsOpen == open;
            return ok ? null : (string.IsNullOrWhiteSpace(d.Message) ? "khuôn không đổi trạng thái" : d.Message);
        }

        private DateTime _lastAutoOpen = DateTime.MinValue;
        private readonly Dictionary<int, string> _lastSkip = new();
        private readonly Dictionary<int, DateTime> _retryAt = new();

        /// <summary>Khuôn trống: không có mã đang gắn và không chờ robot gắp ra.</summary>
        private bool IsEmpty(FixtureUnit d) => !_jobs.HasJob(d.FixtureNo) && !_jobs.NeedsPickOut(d.FixtureNo);

        /// <summary>Số khuôn trống còn cần báo EMPTY: mã đã xác nhận đang chờ trừ số khuôn đang mở và đã báo EMPTY. Gọi trên UI thread.</summary>
        private int EmptyNeeded(FixtureUnit? exclude = null)
        {
            int published = _fixtures().Count(d => d != exclude && d.IsOpen == true && d.Door == DoorSignal.Empty && IsEmpty(d));
            return _jobs.ConfirmedQueueCount() - published;
        }

        /// <summary>
        /// Robot đã gắp ra (M739) và khuôn đã kiểm trống: còn mã chờ thì giữ khuôn mở và báo EMPTY (robot bỏ hàng mới vào luôn);
        /// hết mã thì báo 0 rồi đóng. Lỗi chỉ ghi nhật ký (khuôn để mở và báo 0 là an toàn), không dừng chạy.
        /// </summary>
        private async Task AfterPickedOutAsync(FixtureUnit fixture, int no)
        {
            bool keepOpen = await OnUiAsync(() => fixture.IsOpen == true && EmptyNeeded(exclude: fixture) > 0);
            if (keepOpen)
            {
                string? error = await OnUiTaskAsync(() => fixture.PublishDoorAsync(DoorSignal.Empty, "còn mã chờ, giữ mở cho robot bỏ hàng vào"));
                if (error == null) { _log($"[khuôn] Khuôn {no:00} còn mã chờ: giữ mở, báo EMPTY cho robot bỏ hàng vào."); return; }
                _log($"[khuôn - LỖI] Khuôn {no:00}: không báo được EMPTY ({error}), đóng khuôn.");
            }

            string? zero = await OnUiTaskAsync(() => fixture.PublishDoorAsync(DoorSignal.Closed, "hết mã chờ, chuẩn bị đóng"));
            if (zero != null)
            {
                _log($"[khuôn - LỖI] Khuôn {no:00}: không báo được 'không được vào' ({zero}), KHÔNG đóng (để mở).");
                return;
            }
            // Đóng khuôn trống: bỏ qua luật khóa an toàn "chỉ đóng khi có hàng" (đây là đóng có chủ ý, robot đã ra)
            await OnUiTaskAsync(() => fixture.RunCommandAsync(FixtureCommand.Close));
            bool closed = await OnUiAsync(() => fixture.IsOpen == false);
            _log(closed ? $"[khuôn] Khuôn {no:00} hết mã chờ: đã đóng."
                        : $"[khuôn - LỖI] Khuôn {no:00} hết mã chờ nhưng đóng không được ({fixture.Message}); để mở, đã báo 0.");
        }

        /// <summary>
        /// App tự mở khuôn (mỗi giây xét một lần):
        ///  1. Khuôn đã test xong: mở (nếu chưa mở) rồi báo mã kết quả cho robot gắp ra.
        ///  2. Khuôn trống, cần thêm chỗ cho mã đang chờ: khuôn đang mở mà chưa báo EMPTY thì báo; thiếu nữa thì mở khuôn trống đang đóng
        ///     rồi báo EMPTY. Không báo nhiều khuôn trống hơn số mã chờ.
        /// Mọi mã khác 0 chỉ ghi SAU khi khuôn đã mở (OPEN_OK). Khóa an toàn chặn thì chờ, ghi nhật ký một lần; lỗi thì nghỉ 30 giây.
        /// </summary>
        private async Task AutoOpenAsync(CancellationToken ct)
        {
            if ((DateTime.Now - _lastAutoOpen).TotalMilliseconds < 1000) return;
            _lastAutoOpen = DateTime.Now;

            var (takeOut, openUnpublished, closedEmpty, need) = await OnUiAsync(() =>
            {
                var jobs = _jobs;
                var all = _fixtures().Where(d => d.IsConnected).OrderBy(d => d.FixtureNo).ToList();
                var take = all.Where(d => jobs.NeedsPickOut(d.FixtureNo) && !(d.IsOpen == true && d.Door == DoorSignal.Results)).ToList();
                var openUnpub = all.Where(d => d.IsOpen == true && IsEmpty(d) && d.Door != DoorSignal.Empty).ToList();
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
            string? error = await OnUiTaskAsync(() => DoAsync(d, open: true));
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
        ///  2. Hỏi STATE từng khuôn (B / P / F... cập nhật mã đang test; không trả lời thì cần kiểm tra).
        ///  3. Khuôn đang test (BUSY) là đang đóng. Khuôn khác (trừ khuôn cần kiểm tra) gửi CLOSE để biết chắc là đóng
        ///     (bỏ qua luật "chỉ đóng khi có hàng"). Sau đó vòng tự mở mở lại khuôn nào cần.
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
                var (connected, busy, step) = await OnUiAsync(() =>
                    (d.IsConnected, d.Slots.Any(x => x.State == SlotState.Busy), _jobs.StepOf(d.FixtureNo)));
                if (!connected) continue;
                if (busy) { _log($"[khuôn] Khuôn {d.FixtureNo:00} đang test: giữ đóng."); continue; }
                if (step == JobStep.NeedsCheck) { _log($"[khuôn] Khuôn {d.FixtureNo:00} cần kiểm tra: không đóng / mở."); continue; }

                await OnUiTaskAsync(() => d.RunCommandAsync(FixtureCommand.Close));
                bool closed = await OnUiAsync(() => d.IsOpen == false);
                _log(closed ? $"[khuôn] Khuôn {d.FixtureNo:00}: đã đóng để biết chắc trạng thái."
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

        private Task OnUiTaskAsync(Func<Task> f) => _onOwner(f);

        private Task<T> OnUiAsync<T>(Func<T> f) => OnUiTaskAsync(() => Task.FromResult(f()));

        public void Dispose() => Stop();
    }
}
