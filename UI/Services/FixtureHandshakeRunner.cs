
using Communication.Common.Config;
using Communication.Fixtures;
using Communication.Plc;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UI.Devices;
using UI.Devices.Camera;
using UI.Devices.Fixture;
using UI.Devices.Plc;
using UI.Devices.Robot;
using Machine.Calibration;
using Machine.Cycle;
using Machine.Records;
using UI.Common;

namespace UI.Services
{
    /// <summary>
    /// Bắt tay robot ↔ khuôn test bằng 2 bit PLC (mặc định M739 / M740) và 1 thanh ghi số khuôn (mặc định D642):
    ///   M739 = 1  Robot VỪA GẮP HÀNG RA khỏi khuôn D642 → (khuôn có cảm biến) CHECKSENSOR phải báo TRỐNG → gỡ bản ghi mã → hạ M739 về 0.
    ///   M740 = 1  Robot VỪA BỎ HÀNG VÀO khuôn D642 → (khuôn có cảm biến) CHECKSENSOR phải báo CÓ HÀNG → ĐÓNG khuôn → hạ M740 về 0
    ///             → gắn mã quét đầu hàng đợi vào khuôn và gửi START.
    /// Việc MỞ khuôn do app tự quyết, không còn do PLC kích:
    ///   - Khuôn báo test xong (PASS / FAIL / REPAIR...) → mở để robot gắp ra.
    ///   - Có mã đang chờ trong hàng đợi → mở một khuôn trống để robot bỏ hàng vào (tối đa bằng số mã chờ).
    /// Khuôn nào mở trước do khóa an toàn quyết (chế độ khuôn chồng / 2 bên A,B / chỉ 1). Bị chặn thì chờ, không dừng chạy.
    /// Lệnh bị chặn hoặc lỗi lúc xử lý M739 / M740 thì KHÔNG hạ bit, thử lại vài lần; vẫn không được thì dừng chạy tự động
    /// để robot không đặt hàng vào khuôn đóng / khuôn còn hàng.
    /// Chạy cùng chế độ tự động; vòng đọc ở thread nền, lệnh khuôn gửi trên UI thread.
    /// </summary>
    public sealed class FixtureHandshakeRunner : IDisposable
    {
        private const int Attempts = 3;
        private const int RetryDelayMs = 1500;
        private const int MaxReadFailures = 5;

        private readonly DeviceConfigViewModel _root;
        private readonly Action<string> _log;
        private CancellationTokenSource? _cts;

        public event Action<string>? Stopped;
        public bool IsRunning { get; private set; }

        public FixtureHandshakeRunner(DeviceConfigViewModel root, Action<string> log)
        {
            _root = root;
            _log = log;
        }

        private string Group(string key) => _root.Catalog.GetGroupValueOrDefault(DeviceType.Fixture, key).Trim();

        private int GroupInt(string key, int fallback, int min, int max)
            => int.TryParse(Group(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? Math.Clamp(v, min, max) : fallback;

        /// <summary>Bắt đầu. Trả về lỗi (chữ) nếu chưa đủ điều kiện; null nếu đã chạy. Chưa đặt bit nào thì bỏ qua (trả về null, không chạy).</summary>
        public string? Start()
        {
            if (IsRunning) return null;

            string picked = Group("Hs.PickedBit"), placed = Group("Hs.PlacedBit"), reg = Group("Hs.FixtureReg");
            if (picked.Length == 0 && placed.Length == 0) return null;
            if (reg.Length == 0) return "Chưa đặt thanh ghi số khuôn đích (Hs.FixtureReg) cho bắt tay robot–khuôn.";

            var plcs = _root.Manager.ConnectedPlcs();
            if (plcs.Count == 0) return "Chưa có PLC nào kết nối (cần cho bắt tay robot–khuôn).";
            var (cfg, plc) = plcs[0];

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
                await RefreshStatesAsync(ct);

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

            var fixture = await OnUiAsync(() => _root.Devices.FirstOrDefault(d => d.Config.Type == DeviceType.Fixture && d.Enabled && d.FixtureNo == no));
            if (fixture == null)
                return $"{bit}=1 nhưng không có khuôn số {no:00} (đọc từ {reg}) đang bật.";

            _log($"[khuôn] {bit}=1 → {what} khuôn {no:00} ({fixture.Name})" + (delayMs > 0 ? $" sau {delayMs} ms" : ""));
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
                _root.Jobs.OnPickedOut(no);                  // gỡ bản ghi mã đã xong; khuôn thành khuôn trống
            }
            else
            {
                _log($"[khuôn] Đã đóng khuôn {no:00}, hạ {bit} về 0.");
                // Khuôn đã đóng: gắn mã quét đầu hàng đợi vào khuôn và gửi START một lần. Lỗi chỉ ghi nhật ký, không dừng chạy.
                string? jobError = await _root.Jobs.OnClosedAsync(no);
                if (jobError != null) _log($"[khuôn - LỖI] {jobError}");
            }
            return null;
        }

        /// <summary>Sau khi robot gắp ra: khuôn có cảm biến phải báo trống. Chạy trên UI thread; null = đạt (hoặc khuôn không có cảm biến).</summary>
        private static async Task<string?> CheckEmptyAsync(DeviceViewModel d)
        {
            if (!d.HasSensor) return null;                       // không cảm biến: tin vào bit robot gắp ra
            var (hasGoods, error) = await d.CheckGoodsAsync();
            if (error != null) return "không kiểm được cảm biến: " + error;
            return hasGoods == true ? "cảm biến vẫn báo CÓ HÀNG sau khi robot gắp ra" : null;
        }

        /// <summary>Chạy trên UI thread. Trả về null nếu thành công, hoặc lý do lỗi.</summary>
        private static async Task<string?> DoAsync(DeviceViewModel d, bool open)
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

            for (int i = 0; i < 50 && d.FixtureBusy; i++) await Task.Delay(100);   // chờ lệnh khác đang chạy (tối đa 5 s)
            await d.RunFixtureCommandAsync(open ? FixtureCommand.Open : FixtureCommand.Close, automatic: true);

            bool ok = d.IsOpen == open;
            return ok ? null : (string.IsNullOrWhiteSpace(d.Message) ? "khuôn không đổi trạng thái" : d.Message);
        }

        private DateTime _lastAutoOpen = DateTime.MinValue;
        private readonly Dictionary<int, string> _lastSkip = new();
        private readonly Dictionary<int, DateTime> _retryAt = new();

        /// <summary>
        /// App tự mở khuôn (mỗi giây xét một lần): trước hết khuôn đã test xong cho robot gắp ra, sau đó khuôn trống cho robot bỏ hàng vào
        /// (không mở nhiều hơn số mã đang chờ). Khóa an toàn chặn thì chờ và ghi nhật ký một lần; mở lỗi thì nghỉ 30 giây rồi thử lại.
        /// </summary>
        private async Task AutoOpenAsync(CancellationToken ct)
        {
            if ((DateTime.Now - _lastAutoOpen).TotalMilliseconds < 1000) return;
            _lastAutoOpen = DateTime.Now;

            var (takeOut, receive, need) = await OnUiAsync(() =>
            {
                var jobs = _root.Jobs;
                var all = _root.Devices.Where(d => d.Config.Type == DeviceType.Fixture && d.Enabled).OrderBy(d => d.FixtureNo).ToList();
                var take = all.Where(d => d.IsOpen != true && jobs.NeedsPickOut(d.FixtureNo)).ToList();
                bool Empty(DeviceViewModel d) => !jobs.HasJob(d.FixtureNo) && !jobs.NeedsPickOut(d.FixtureNo);
                int openEmpty = all.Count(d => d.IsOpen == true && Empty(d));
                int needed = jobs.ConfirmedQueueCount() - openEmpty;
                var recv = all.Where(d => d.IsOpen == false && Empty(d)).ToList();
                return (take, recv, needed);
            });

            foreach (var d in takeOut)
            {
                ct.ThrowIfCancellationRequested();
                await TryOpenAsync(d, "đã test xong, mở cho robot gắp ra");
            }

            int opened = 0;
            foreach (var d in receive)
            {
                if (opened >= need) break;
                ct.ThrowIfCancellationRequested();
                if (await TryOpenAsync(d, "trống, có mã đang chờ, mở cho robot bỏ hàng vào")) opened++;
            }
        }

        private async Task<bool> TryOpenAsync(DeviceViewModel d, string why)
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

        /// <summary>Khi bật: hỏi trạng thái mở/đóng của từng khuôn đang nối, để khóa an toàn biết khuôn nào đang mở.</summary>
        private async Task RefreshStatesAsync(CancellationToken ct)
        {
            var list = await OnUiAsync(() => _root.Devices.Where(d => d.Config.Type == DeviceType.Fixture && d.Enabled).ToList());
            foreach (var d in list)
            {
                ct.ThrowIfCancellationRequested();
                try { await OnUiTaskAsync(() => _root.Jobs.ReconcileAsync(d)); }       // hỏi STATE; trả lời B/P/R cập nhật mã đang test
                catch (Exception ex) when (ex is not OperationCanceledException) { _log($"[khuôn - LỖI] Hỏi trạng thái {d.Name}: {ex.Message}"); }
            }
        }

        private static Task<T> OnUiTaskAsync<T>(Func<Task<T>> f)
            => System.Windows.Application.Current.Dispatcher.InvokeAsync(f).Task.Unwrap();

        private static Task OnUiTaskAsync(Func<Task> f)
            => System.Windows.Application.Current.Dispatcher.InvokeAsync(f).Task.Unwrap();

        private static Task<T> OnUiAsync<T>(Func<T> f)
        {
            var dispatcher = System.Windows.Application.Current.Dispatcher;
            return dispatcher.InvokeAsync(f).Task;
        }

        public void Dispose() => Stop();
    }
}
