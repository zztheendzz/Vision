using Communication.Common;
using Communication.Common.Config;
using Communication.Common.Transport;
using Communication.Fixtures;

namespace Machine.Fixture
{
    /// <summary>
    /// Một khuôn test (không dính giao diện): trạng thái mở / đóng, các slot, gửi lệnh TCP và đọc trả lời, gửi START,
    /// khóa an toàn khi chạy tự động, báo PLC (thanh ghi kết quả D1001... = tín hiệu cửa khuôn cho robot, bit có bản M1001...).
    /// Giao diện nghe <see cref="Changed"/> để cập nhật hiển thị, <see cref="Logged"/> để ghi nhật ký,
    /// <see cref="SlotResult"/> để báo hàng đợi mã. Hiện vẫn được gọi trên luồng giao diện như trước khi tách.
    /// </summary>
    public sealed class FixtureUnit
    {
        // Cấu hình thiết bị (ô chung của Khuôn: chế độ mở, khóa an toàn, mẫu lệnh...)
        private readonly DeviceCatalog _catalog;
        // Bộ quản lý kết nối (lấy kênh TCP của khuôn, lấy PLC)
        private readonly DeviceManager _manager;
        // Hàm lấy mọi khuôn (khóa an toàn cần xem khuôn khác)
        private readonly Func<IReadOnlyList<FixtureUnit>> _all;
        // Hàm hỏi hàng đợi mã: lý do chưa được mở khuôn số n
        private readonly Func<int, string?> _jobBlockReason;
        // Hàm hỏi hàng đợi mã: mã ở khuôn số n có cần kiểm tra không
        private readonly Func<int, string?> _jobCheckReason;
        // Danh sách slot của khuôn
        private readonly List<FixtureSlot> _slots = new();

        /// <param name="all">Các khuôn đang bật (dùng cho khóa an toàn và CLOSE ALL).</param>
        /// <param name="jobBlockReason">Lý do hàng đợi mã chặn mở khuôn số này (mã chưa có kết quả cuối...), null = không chặn.</param>
        /// <param name="jobCheckReason">Mã của khuôn số này đang "cần kiểm tra" (lý do), null = không.</param>
        public FixtureUnit(DeviceConfig config, DeviceCatalog catalog, DeviceManager manager,
                           Func<IReadOnlyList<FixtureUnit>> all, Func<int, string?> jobBlockReason, Func<int, string?>? jobCheckReason = null)
        {
            // Không truyền hàm kiểm tra thì coi như không bao giờ cần kiểm tra
            _jobCheckReason = jobCheckReason ?? (_ => null);
            Config = config;
            _catalog = catalog;
            _manager = manager;
            _all = all;
            _jobBlockReason = jobBlockReason;
            // Tạo đủ số slot theo cấu hình
            SyncSlotCount();
        }

        // ---------- Sự kiện cho giao diện / hàng đợi mã ----------

        /// <summary>Trạng thái hiển thị đổi (mở / đóng, slot, thông báo, bận...).</summary>
        // Bắn ra mỗi khi trạng thái khuôn đổi (giao diện vẽ lại)
        public event Action? Changed;

        /// <summary>Ghi nhật ký khuôn: (loại, nội dung). Loại: GỬI, NHẬN, PLC, LỖI...</summary>
        // Bắn ra mỗi dòng log (loại, nội dung)
        public event Action<string, string>? Logged;

        /// <summary>Khuôn báo trạng thái một slot (B / P / R / F / I / E): (số khuôn, trạng thái).</summary>
        // Bắn ra khi khuôn báo kết quả một slot (số khuôn, trạng thái) → hàng đợi mã nghe
        public event Action<int, SlotState>? SlotResult;

        /// <summary>Báo giao diện vẽ lại trạng thái khuôn.</summary>
        private void Notify() => Changed?.Invoke();
        /// <summary>Ghi một dòng log của khuôn (loại + nội dung).</summary>
        private void Log(string kind, string text) => Logged?.Invoke(kind, text);

        // ---------- Cấu hình ----------

        public DeviceConfig Config { get; }
        public Guid Id => Config.Id;
        public string Name => Config.Name;

        /// <summary>Kết nối TCP tới khuôn đang thông.</summary>
        // Kênh TCP tới khuôn đang nối không
        public bool IsConnected => _manager.IsConnected(Id);

        /// <summary>Số khuôn dùng trong lệnh (SS).</summary>
        // Số thứ tự khuôn (ô FixtureNo), dùng trong lệnh (_01) và để tìm theo D642
        public int FixtureNo => Config.GetInt("FixtureNo", 1);

        /// <summary>Số khuôn nằm ngay dưới khuôn này (0 = không có).</summary>
        // Số khuôn nằm NGAY DƯỚI khuôn này (ô 'Dưới'), 0 = không có
        public int BelowNo => Config.GetInt("BelowNo", 0);

        /// <summary>Khuôn có cảm biến báo có hàng không. Không có thì dùng bit 'robot đặt xong' thay cho CHECKSENSOR.</summary>

        // Khóa an toàn có bật không (ô chung 'Interlock', mặc định bật)
        public bool InterlockOn => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "Interlock") != "false";

        // Bộ mẫu lệnh khuôn (đọc mẫu lệnh từ cấu hình)
        public FixtureProtocol Protocol => new(k => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, k));

        /// <summary>Thời gian chờ trả lời từ khuôn (ms), lấy từ ô chung "Chờ trả lời từ khuôn (giây)", mặc định 20 giây.</summary>
        public int ReplyTimeoutMs
        {
            get
            {
                // Thời gian chờ khuôn trả lời (giây, mặc định 20, tối đa 600), đổi ra ms
                string text = _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "ReplyTimeoutS");
                int seconds = int.TryParse(text, out int v) && v > 0 ? Math.Min(v, 600) : 20;
                return seconds * 1000;
            }
        }

        // ---------- Trạng thái ----------

        public IReadOnlyList<FixtureSlot> Slots => _slots;

        /// <summary>Khuôn đang mở (true), đóng (false) hoặc chưa biết (null). Khóa an toàn dựa vào đây.</summary>
        // true = đang mở, false = đang đóng, null = chưa rõ
        public bool? IsOpen { get; private set; }

        /// <summary>Lệnh mở khuôn báo lỗi / không trả lời: khuôn nằm ngay trên và ngay dưới nó không được mở cho tới khi khuôn này mở / kiểm trạng thái lại được.</summary>
        // Khuôn báo lỗi / không trả lời khi mở
        public bool OpenFaulted { get; private set; }

        /// <summary>Tín hiệu cửa khuôn gần nhất: mã app đã ghi vào D1001, hoặc trạng thái chỉ ghi nhận trên app (MarkDoor).</summary>
        // Mã đang có trong D1001: Closed = 0, Results = mã kết quả, Fault = 6; Empty = mở, trống (chỉ ghi nhận trên app, D1001 vẫn 0)
        public DoorSignal Door { get; private set; } = DoorSignal.Closed;


        /// <summary>Đang chạy một lệnh (không gửi chồng lệnh).</summary>
        // Đang gửi lệnh / chờ trả lời
        public bool Busy { get; private set; }

        // Chữ trạng thái hiển thị
        public string StateText { get; private set; } = "Chưa rõ";
        // Chữ cảm biến hiển thị
        public string SensorText { get; private set; } = "Chưa kiểm";

        /// <summary>Thông báo gần nhất của khuôn (hiện ở ô thông báo của thiết bị).</summary>
        // Thông báo gần nhất của khuôn (lỗi, trả lời...)
        public string Message { get; private set; } = "";

        /// <summary>Đặt dòng thông báo của khuôn rồi báo giao diện.</summary>
        private void SetMessage(string text) { Message = text; Notify(); }

        /// <summary>Đặt cờ khuôn đang bận gửi lệnh rồi báo giao diện.</summary>
        private void SetBusy(bool busy) { Busy = busy; Notify(); }

        /// <summary>
        /// Chờ khuôn hết bận (lệnh khác / RESET đang chạy), tối đa thời gian chờ trả lời + 5 giây.
        /// true = đã rảnh. Dùng cho chạy tự động và RESET: không bỏ lệnh chỉ vì khuôn đang bận một lệnh khác.
        /// </summary>
        public async Task<bool> WaitIdleAsync()
        {
            // Chờ tối đa = thời gian chờ trả lời + 5 giây
            var until = DateTime.Now.AddMilliseconds(ReplyTimeoutMs + 5000);
            // Kiểm 100 ms một lần cho tới khi hết bận hoặc hết giờ
            while (Busy && DateTime.Now < until) await Task.Delay(100);
            // true = đã rảnh
            return !Busy;
        }

        // ---------- Lỗi chờ xử lý (chạy tự động) ----------

        /// <summary>
        /// Khuôn bị loại khỏi chạy tự động vì lỗi lúc xử lý M739 / M740 (đóng không được, còn hàng sau khi gắp ra...). null = bình thường.
        /// Trong lúc lỗi: app hạ bit cho phép vào, ghi D1001 = 0 rồi mã ERROR (6); không tự mở / đóng / START khuôn này;
        /// các khuôn khác chạy bình thường.
        /// Người xử lý xong bấm RESET khuôn (ASK trả lời được) thì khuôn được dùng lại.
        /// </summary>
        // Lý do 'lỗi chờ xử lý' (null = bình thường); có lỗi thì chạy tự động bỏ qua khuôn này
        public string? AutoFault { get; private set; }

        /// <summary>Đánh dấu khuôn lỗi chờ xử lý (gọi từ bắt tay robot – khuôn).</summary>
        public void SetAutoFault(string reason)
        {
            // Ghi lỗi, đổi chữ trạng thái, log, báo giao diện
            AutoFault = reason;
            StateText = "LỖI – chờ xử lý";
            Message = "Lỗi chờ xử lý: " + reason + ". Xử lý xong bấm Reset.";
            Log("LỖI", Message);
            Notify();
        }

        /// <summary>Bỏ đánh dấu lỗi (sau RESET).</summary>
        public void ClearAutoFault()
        {
            // Không có lỗi thì thôi
            if (AutoFault == null) return;
            // Xóa lỗi (sau khi người bấm Reset khuôn)
            AutoFault = null;
            Log("INFO", "Hết lỗi chờ xử lý: khuôn được dùng lại trong chạy tự động");
            Notify();
        }

        /// <summary>Ghi nhận khuôn đang mở / đang đóng (xóa lỗi cửa cũ) rồi báo giao diện.</summary>
        private void SetOpen(bool open)
        {
            // Có trả lời mở / đóng rõ ràng → xóa cờ lỗi mở
            OpenFaulted = false;
            // Lưu trạng thái cửa
            IsOpen = open;
            StateText = open ? "Đang mở" : "Đang đóng";
            Notify();
        }

        /// <summary>Ghi nhận cửa khuôn lỗi (không rõ mở hay đóng) kèm chữ trạng thái.</summary>
        private void SetOpenFault(string stateText)
        {
            // Đánh dấu lỗi mở (khóa an toàn dùng để chặn khuôn kề)
            OpenFaulted = true;
            StateText = stateText;
            Notify();
        }

        /// <summary>Tạo / bớt slot theo ô "Số slot" trong cấu hình; giữ trạng thái các slot còn lại.</summary>
        public void SyncSlotCount()
        {
            // Số slot theo cấu hình (1..64)
            int count = Math.Clamp(Config.GetInt("Slots", 1), 1, 64);
            // Thừa thì bỏ bớt slot cuối
            while (_slots.Count > count) _slots.RemoveAt(_slots.Count - 1);
            // Thiếu thì thêm slot mới
            while (_slots.Count < count) _slots.Add(new FixtureSlot(_slots.Count + 1));
            Notify();
        }

        /// <summary>Người dùng chọn kết quả của một slot trên giao diện (để gửi tay).</summary>
        public void SetSlotState(int number, SlotState state)
        {
            // Tìm slot theo số
            var slot = _slots.FirstOrDefault(x => x.Number == number);
            // Không có hoặc không đổi thì thôi
            if (slot == null || slot.State == state) return;
            slot.State = state;
            Notify();
        }

        /// <summary>Mất kết nối khuôn: trạng thái chưa biết, ghi D1001 = 0 (bỏ mã kết quả cũ).</summary>
        public void MarkLost()
        {
            // Mất kết nối: không còn biết cửa mở hay đóng
            IsOpen = null;
            // Ghi D1001 = 0: khuôn app không điều khiển được thì không giữ mã kết quả cũ (bit cho phép vào do FixtureHandshake hạ)
            _ = PublishDoorAsync(DoorSignal.Closed, "mất kết nối khuôn");
            SensorText = "MẤT KẾT NỐI";
            StateText = "Mất kết nối";
            Notify();
        }

        /// <summary>Danh sách tất cả khuôn trong hệ thống (để xét khóa an toàn).</summary>
        private IReadOnlyList<FixtureUnit> AllFixtures() => _all();

        /// <summary>
        /// Bất thường của khuôn này (dùng để chặn mở khuôn ngay dưới nó ở chế độ 1 khuôn): mất kết nối, chưa rõ mở / đóng,
        /// lỗi khi mở, lỗi chờ xử lý, mã cần kiểm tra, khuôn báo ERROR. null = bình thường.
        /// </summary>
        public string? Abnormality()
        {
            // Mất kết nối
            if (!IsConnected) return "mất kết nối / không phản hồi";
            // Đang lỗi chờ xử lý
            if (AutoFault != null) return $"đang lỗi chờ xử lý ({AutoFault})";
            // Lỗi khi mở
            if (OpenFaulted) return "báo lỗi / không trả lời khi mở";
            // Chưa rõ mở hay đóng
            if (IsOpen == null) return "chưa rõ đang mở hay đóng (lệnh lỗi / không trả lời)";
            // Có slot báo ERROR
            if (_slots.FirstOrDefault(x => x.State == SlotState.Error) is { } err) return $"{err.Title} báo ERROR";
            // Mã ở khuôn này cần kiểm tra
            if (_jobCheckReason(FixtureNo) is { } check) return check;
            // null = không có bất thường
            return null;
        }

        /// <summary>Khuôn bị TẮT trong cấu hình (không bật) mà nằm ngay trên khuôn này (ô "Dưới" = số khuôn này): tên, số.</summary>
        public IReadOnlyList<(string Name, int No)> DisabledUppers()
            => _catalog.Devices
                // Các khuôn đang TẮT trong cấu hình mà ô 'Dưới' trỏ tới khuôn này (tức khuôn trên bị tắt)
                .Where(d => d.Type == DeviceType.Fixture && !d.Enabled && d.Id != Config.Id && d.GetInt("BelowNo", 0) == FixtureNo)
                .Select(d => (d.Name, d.GetInt("FixtureNo", 0)))
                .ToList();

        // Kênh TCP của khuôn nếu đang nối, không thì null
        private ITransport? Transport => _manager.GetLink(Id) is ITransport t && t.IsConnected ? t : null;

        // ---------- Lệnh ----------

        /// <summary>
        /// Gửi một lệnh tới khuôn, chờ trả lời một dòng rồi cập nhật trạng thái.
        /// automatic = true (vòng chạy tự động): đi qua khóa an toàn. Bấm tay trên giao diện thì không bị chặn.
        /// </summary>
        public async Task RunCommandAsync(FixtureCommand command, bool automatic = false)
        {
            // Chưa nối khuôn → báo, không gửi
            if (Transport is not { } transport)
            {
                SetMessage("Chưa kết nối khuôn này");
                return;
            }
            // Khuôn đang bận lệnh khác
            if (Busy)
            {
                // Bấm tay: bỏ qua khi đang bận. Chạy tự động: chờ lệnh khác / RESET xong rồi làm tiếp (chờ quá lâu thì bỏ).
                if (!automatic || !await WaitIdleAsync())
                {
                    if (automatic) SetMessage($"Khuôn bận quá lâu, chưa chạy được lệnh {command}");
                    return;
                }
            }

            // Đánh dấu bận (chặn lệnh khác chen vào)
            SetBusy(true);
            try
            {
                // Lệnh tự động + khóa an toàn bật → kiểm khóa an toàn trước
                if (automatic && InterlockOn)
                {
                    // Hỏi khóa an toàn (có thể hỏi thêm trạng thái khuôn kề); null = được làm
                    string? reason = await CheckInterlockAsync(transport, command);
                    // Bị chặn: báo lý do, không gửi lệnh
                    if (reason != null)
                    {
                        SetMessage("Khóa an toàn: " + reason);
                        Log("LỖI", "Khóa an toàn chặn lệnh " + command + ": " + reason);
                        return;
                    }
                }
                // Đóng: ghi D1001 = 0 TRƯỚC khi gửi lệnh (bỏ mã kết quả cũ của khuôn sắp đóng).
                // Chạy tự động mà không ghi được thì KHÔNG đóng (người gọi thử lại / dừng). Bấm tay: chỉ cảnh báo.
                if (command is FixtureCommand.Close or FixtureCommand.CloseAll)
                {
                    // Đóng 1 khuôn → chỉ khuôn này; Đóng tất cả → mọi khuôn
                    var targets = command == FixtureCommand.CloseAll ? AllFixtures().ToList() : new List<FixtureUnit> { this };
                    foreach (var d in targets)
                    {
                        if (d.Door == DoorSignal.Closed) continue;   // đã là 0 (app ghi, hoặc robot đã tự reset sau khi đọc)
                        // Ghi 0 xuống thanh ghi khuôn
                        string? zero = await d.PublishDoorAsync(DoorSignal.Closed, "trước khi đóng");
                        // Ghi được → xét khuôn tiếp
                        if (zero == null) continue;
                        // Tự động mà ghi lỗi → KHÔNG đóng (an toàn)
                        if (automatic)
                        {
                            SetMessage($"Không báo được PLC trước khi đóng ({d.Name}): {zero}");
                            Log("LỖI", Message);
                            return;
                        }
                        Log("LỖI", $"Cảnh báo: chưa ghi được D1001 = 0 cho {d.Name} trước khi đóng: {zero}");
                    }
                }

                // Gửi lệnh tới khuôn và chờ / áp trả lời
                await SendCommandAsync(transport, command);
            }
            catch (Exception ex)
            {
                // Lỗi khi gửi / chờ lệnh: hiện thông báo và log
                SetMessage("Lỗi: " + ex.Message);
                Log("LỖI", ex.Message);
                // Lỗi khi MỞ: coi như chưa rõ cửa, khóa khuôn kề, ghi D1001 = 0
                if (command is FixtureCommand.Open or FixtureCommand.OpenAll)
                {
                    IsOpen = null;
                    SetOpenFault("Lỗi khi mở");              // không trả lời / lỗi khi mở: coi như chưa rõ và khóa khuôn kề
                    _ = PublishDoorAsync(DoorSignal.Closed, "mở lỗi");
                }
            }
            // Dù thế nào cũng bỏ cờ bận
            finally { SetBusy(false); }
        }

        // ---------- RESET (ASK) ----------

        private HashSet<int>? _askSeen;                       // slot đã trả lời ASK (null = không đang hỏi)
        private TaskCompletionSource<bool>? _askDone;         // mọi slot đã trả lời

        /// <summary>Lệnh hỏi trạng thái: ô "Quét khuôn – lệnh gửi" (mặc định ASK).</summary>
        public string AskCommand
        {
            get
            {
                // Lệnh RESET (ô 'Scan.Command'), mặc định ASK
                string text = _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "Scan.Command").Trim();
                return text.Length > 0 ? text : "ASK";
            }
        }

        /// <summary>
        /// RESET khuôn: gửi lệnh hỏi (ASK). Khuôn trả mỗi slot một dòng {TT}_{SS}_{NN} (B / P / F / R / I / E), về kết nối lệnh
        /// hoặc về cổng nhận (TCP Split): dòng nào đến trước cũng được. Mỗi dòng cập nhật slot như một dòng kết quả
        /// (đang test → coi là đóng; kết quả → báo hàng đợi mã). Không gửi lệnh mở / đóng.
        /// Dòng trả lời đầu chờ tối đa thời gian chờ trả lời chung (mặc định 20 giây). null = đã nhận trả lời, ngược lại là lý do.
        /// Khuôn trả lời thì ghi kết quả từng slot xuống D1001 (B → 0, P → 2, R → 3, F → 4, I → 5, E → 6).
        /// reset = true (nút Reset): thêm xóa lỗi chờ xử lý / khóa mở lỗi.
        /// reset = false (hỏi lúc bật tự động): giữ cờ lỗi cho người kiểm tra.
        /// </summary>
        public async Task<string?> AskAsync(bool reset = true)
        {
            // Tên lần hỏi hiện trong log / giao diện
            string label = reset ? "RESET" : "ASK (bật tự động)";
            // Chưa nối khuôn → báo lỗi
            if (Transport is not { } transport)
            {
                SetMessage("Chưa kết nối khuôn này");
                return "chưa kết nối";
            }
            // Chạy tự động vẫn RESET được: chờ lệnh đang chạy (đóng / mở / kiểm hàng) xong rồi mới hỏi
            if (Busy)
            {
                SetMessage($"{label}: chờ lệnh đang chạy xong...");
                if (!await WaitIdleAsync()) return $"khuôn bận quá lâu, chưa {label} được";
            }

            // Chuẩn bị: chữ lệnh, thời gian chờ, kênh TCP
            string text = AskCommand;
            int timeoutMs = ReplyTimeoutMs;
            var tcp = transport as TcpTransport;
            // Đánh dấu bận; bắt đầu ghi nhận slot nào đã trả lời
            SetBusy(true);
            _askSeen = new HashSet<int>();
            // done hoàn thành khi mọi slot đã trả lời (ApplyLine gọi)
            var done = _askDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Log("GỬI", text + (tcp != null ? RawTrace.Visible(tcp.TxTerminator) : "") + $" ({label})");
                SetMessage($"{label}: gửi {text}");

                List<string> lines = new();
                using var stop = new CancellationTokenSource();
                // Kênh TCP: gửi lệnh, đọc nhiều dòng trả lời (im 300 ms là hết)
                if (tcp != null)
                {
                    // Trả lời trên kết nối lệnh: đọc hết các dòng (im lặng 300 ms là hết).
                    // Trả lời về cổng nhận: đủ mọi slot thì thôi chờ kết nối lệnh.
                    var request = tcp.RequestLinesAsync(text, timeoutMs, 300, stop.Token);
                    // Nếu mọi slot đã trả lời qua cổng nhận trước → thôi đọc kết nối lệnh
                    if (await Task.WhenAny(request, done.Task) == done.Task) stop.Cancel();
                    // Lấy các dòng đã đọc (hết giờ thì danh sách rỗng)
                    try { lines = await request; }
                    catch (TimeoutException) { }
                }
                else
                {
                    // Kênh khác: chỉ gửi rồi chờ trả lời về cổng nhận
                    await transport.SendAsync(text);
                    await Task.WhenAny(done.Task, Task.Delay(timeoutMs));
                }

                // Áp từng dòng trả lời (kết quả slot) vào khuôn
                foreach (string line in lines)
                {
                    Log("NHẬN", line + (tcp != null ? RawTrace.Visible(tcp.RxTerminator) : ""));
                    if (!ApplyLine(line)) Log("INFO", $"{label}: dòng không khớp mẫu kết quả: {line}");
                }

                // Đếm số slot đã trả lời
                int seen = _askSeen.Count;
                // Không slot nào trả lời → RESET lỗi
                if (seen == 0)
                {
                    string why = $"khuôn không trả lời {text} trong {timeoutMs / 1000} giây";
                    SetMessage($"{label}: {why}");
                    Log("LỖI", $"{label}: {why}");
                    return why;
                }

                // Chỉ nút Reset: xóa lỗi (hỏi lúc bật tự động thì giữ cờ lỗi cho người kiểm tra)
                if (reset)
                {
                    OpenFaulted = false;                                // khuôn đã trả lời: bỏ khóa "mở lỗi" với khuôn kề
                    ClearAutoFault();                                   // người đã xử lý xong: khuôn dùng lại trong chạy tự động
                }
                // Ghi kết quả slot đã trả lời xuống PLC (B → 0, P → 2, R → 3, F → 4, I → 5, E → 6)
                var answered = _slots.Where(x => _askSeen.Contains(x.Number)).ToList();
                foreach (var s in answered)
                    await WriteSlotResultAsync(s.Number, s.State);
                // Cập nhật tín hiệu cửa (Door) cho khớp mã vừa ghi, để vòng bắt tay không ghi đè
                // (vd khuôn hết lỗi mà Door còn Fault → vòng bắt tay sẽ ghi D1001 = 0, mất kết quả vừa ghi)
                if (answered.Any(x => x.State == SlotState.Error)) Door = DoorSignal.Fault;
                else if (answered.Any(x => x.State is SlotState.Pass or SlotState.Repair or SlotState.Fail or SlotState.Nan)) Door = DoorSignal.Results;
                else if (answered.Count > 0 && answered.All(x => x.State == SlotState.Busy)) Door = DoorSignal.Closed;
                // Cập nhật trạng thái hiển thị theo trả lời (slot đang test đã chuyển khuôn sang "Đang đóng" ở ApplyLine)
                // Chữ trạng thái theo cửa hiện tại
                StateText = IsOpen == true ? "Đang mở" : IsOpen == false ? "Đang đóng" : "Chưa rõ";
                // Tóm tắt trạng thái các slot để hiển thị
                string states = string.Join(", ", _slots.Select(x => $"{x.Number}:{x.State.ToString().ToUpperInvariant()}"));
                SetMessage($"{label}: {seen}/{_slots.Count} slot trả lời ({states})");
                // Thiếu slot trả lời → trả lỗi; đủ → null
                return seen < _slots.Count ? $"chỉ {seen}/{_slots.Count} slot trả lời" : null;
            }
            catch (Exception ex)
            {
                SetMessage($"{label} lỗi: {ex.Message}");
                Log("LỖI", $"{label}: {ex.Message}");
                return ex.Message;
            }
            finally
            {
                // Kết thúc hỏi: xóa ghi nhận, bỏ cờ bận
                _askSeen = null;
                _askDone = null;
                SetBusy(false);
            }
        }

        // Chờ trả lời START về cổng nhận (null = không đang chờ)
        private TaskCompletionSource<string>? _startReply;

        /// <summary>Dòng này có phải trả lời của lệnh START không (START..._OK hoặc START..._ERROR).</summary>
        private static bool IsStartReply(string line)
        {
            // Dòng có dạng START..._OK hoặc START..._ERROR không
            string u = (line ?? "").Trim().ToUpperInvariant();
            return u.StartsWith("START") && (u.EndsWith("_OK") || u.EndsWith("_ERROR"));
        }

        /// <summary>
        /// Gửi lệnh START một lần tới khuôn này rồi chờ START_OK / START_ERROR (thời gian chờ theo ô chung, mặc định 20 giây).
        /// Chữ lệnh theo mẫu "START – lệnh gửi" ở bảng lệnh (mặc định START:{CODE}_{NN}); hiện khuôn 1 slot nên slot luôn = 1 (_01).
        /// Trả về null nếu khuôn trả START_OK, ngược lại là lý do lỗi. Không bao giờ gửi lại. Ném lỗi nếu chưa nối.
        /// </summary>
        public async Task<string?> SendStartAsync(string code)
        {
            // Chưa nối khuôn → ném lỗi (người gọi bắt và ghi NeedsCheck)
            if (Transport is not { } transport)
                throw new InvalidOperationException("chưa kết nối khuôn này");

            const int Slot = 1;                                  // khuôn 1 slot. Khuôn nhiều slot: cần biết slot nào (làm sau)
            // Tạo lệnh START theo mẫu cấu hình, vd START_01 + mã
            string text = Protocol.BuildStart(code, FixtureNo, Slot);
            int timeoutMs = ReplyTimeoutMs;
            var tcp = transport as TcpTransport;
            Log("GỬI", text + (tcp != null ? RawTrace.Visible(tcp.TxTerminator) : ""));
            SetMessage($"Gửi: {text}");

            // Trả lời có thể đến trên kết nối lệnh hoặc về "Cổng nhận": cái nào đến trước thì dùng
            // Chuẩn bị nhận trả lời từ cổng nhận
            var fromListener = _startReply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                // Gửi lệnh, chờ trả lời trên kết nối lệnh HOẶC cổng nhận (cổng nhận trước thì hủy yêu cầu kia, nhả khóa kết nối)
                var (reply, viaListener) = await RequestOrListenerAsync(ct => transport.RequestAsync(text, timeoutMs, ct), fromListener.Task);
                // Trả lời trên kết nối lệnh thì ghi log ở đây (trả lời về cổng nhận đã được ghi log ở cổng nhận)
                if (!viaListener) Log("NHẬN", reply + (tcp != null ? RawTrace.Visible(tcp.RxTerminator) : ""));

                // Đọc trả lời: _OK → null (thành công), _ERROR hoặc lạ → trả lỗi
                string u = reply.Trim().ToUpperInvariant();
                if (u.StartsWith("START") && u.EndsWith("_OK")) return null;
                if (u.StartsWith("START") && u.EndsWith("_ERROR")) return "khuôn trả START_ERROR";
                return $"khuôn trả lời lạ: {reply.Trim()}";
            }
            catch (TimeoutException)
            {
                // Hết giờ không trả lời
                return $"khuôn không trả lời START trong {timeoutMs / 1000} giây";
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                return $"lỗi chờ trả lời START: {ex.Message}";
            }
            finally
            {
                // Thôi chờ trả lời từ cổng nhận
                _startReply = null;
            }
        }

        /// <summary>
        /// Gửi lệnh rồi chờ trả lời ở HAI nơi: kết nối lệnh (request) và cổng nhận (listener) - cái nào đến trước thì dùng.
        /// Cổng nhận đến trước → HỦY yêu cầu trên kết nối lệnh để nhả khóa kết nối ngay
        /// (trước đây yêu cầu đó vẫn giữ khóa tới hết 'Chờ trả lời từ khuôn', lệnh sau của khuôn này phải chờ → gửi chậm).
        /// Trả về (dòng trả lời, true nếu đến từ cổng nhận). Kết nối lệnh hết giờ / lỗi thì ném lỗi như RequestAsync.
        /// </summary>
        private static async Task<(string Reply, bool ViaListener)> RequestOrListenerAsync(
            Func<CancellationToken, Task<string>> request, Task<string> listener)
        {
            // Nguồn hủy cho yêu cầu trên kết nối lệnh
            var cancel = new CancellationTokenSource();
            var onCommand = request(cancel.Token);
            if (await Task.WhenAny(onCommand, listener).ConfigureAwait(true) == listener)
            {
                // Cổng nhận trả lời trước: hủy yêu cầu kia (nhả khóa), nuốt lỗi / hủy của nó, giải phóng nguồn hủy khi nó xong hẳn
                cancel.Cancel();
                _ = onCommand.ContinueWith(t => { _ = t.Exception; cancel.Dispose(); }, TaskScheduler.Default);
                return (listener.Result, true);
            }
            cancel.Dispose();
            // Kết nối lệnh trả lời trước (hoặc hết giờ / lỗi: ném ra cho người gọi)
            return (await onCommand.ConfigureAwait(true), false);
        }

        /// <summary>Gửi một lệnh tới khuôn, chờ trả lời và áp kết quả (mở / đóng / trạng thái...). Hết thời gian thì báo lỗi.</summary>
        private async Task SendCommandAsync(ITransport transport, FixtureCommand command, int timeoutMs = 0)
        {
            // Không truyền thời gian chờ → dùng giá trị cấu hình
            if (timeoutMs <= 0) timeoutMs = ReplyTimeoutMs;
            var protocol = Protocol;
            int ss = FixtureNo;
            // Tạo chữ lệnh theo mẫu cấu hình, vd OPEN_01
            string text = protocol.BuildCommand(command, ss);
            SetMessage($"Gửi: {text}");
            var tcp = transport as TcpTransport;
            Log("GỬI", text + (tcp != null ? RawTrace.Visible(tcp.TxTerminator) : ""));      // hiện rõ ký tự kết thúc: ASK<CR><LF>

            // Khuôn có thể trả lời trên chính kết nối lệnh, hoặc gửi về "Cổng nhận" (TCP Split): cái nào đến trước thì dùng
            // Ghi nhận lệnh đang chờ trả lời (để cổng nhận khớp trả lời với lệnh này)
            _pendingCommand = command;
            var fromListener = _replyFromListener = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                // Gửi lệnh: CLOSE nhận mọi kiểu xuống dòng (khuôn trả lúc \r, lúc \n, lúc \r\n), lệnh khác theo ký tự kết thúc cấu hình
                var (reply, viaListener) = await RequestOrListenerAsync(
                    ct => command == FixtureCommand.Close && tcp != null
                        ? tcp.RequestAnyLineEndAsync(text, timeoutMs, ct)
                        : transport.RequestAsync(text, timeoutMs, ct),
                    fromListener.Task);
                // Trả lời về cổng nhận trước → đã được áp ở TryApplyReply (và ghi log ở cổng nhận), thoát
                if (viaListener) return;

                // Trả lời trên kết nối lệnh → ghi log và áp vào trạng thái
                Log("NHẬN", reply + (tcp != null ? RawTrace.Visible(tcp.RxTerminator) : ""));
                ApplyReply(command, reply, ss, protocol);
            }
            finally
            {
                // Thôi chờ lệnh này
                _pendingCommand = null;
                _replyFromListener = null;
            }
        }

        private FixtureCommand? _pendingCommand;
        private TaskCompletionSource<string>? _replyFromListener;

        /// <summary>
        /// Dòng nhận được ở "Cổng nhận" có phải trả lời lệnh của khuôn này không (OPEN_01_OK, CLOSE_01_ERROR, YES_01, OPENED_01,
        /// OPEN_ALL_OK...). Khớp thì cập nhật như khi trả lời đến trên kết nối lệnh.
        /// </summary>
        public bool TryApplyReply(string line)
        {
            // Đang chờ START mà dòng là trả lời START (START_OK / START_ERROR về cổng nhận) → giao cho SendStartAsync
            if (_startReply != null && IsStartReply(line))
            {
                _startReply.TrySetResult(line);
                return true;
            }

            var protocol = Protocol;
            int ss = FixtureNo;

            // Thử khớp dòng với từng loại lệnh, ưu tiên lệnh đang chờ
            var order = new List<FixtureCommand>();
            if (_pendingCommand is { } pending) order.Add(pending);          // lệnh đang chờ trả lời thì thử trước
            order.AddRange(Enum.GetValues<FixtureCommand>().Where(c => !order.Contains(c)));

            foreach (var command in order)
            {
                // CHECKSENSOR có mẫu trả lời riêng (theo số slot); lệnh khác dùng mẫu chung
                bool matched = command == FixtureCommand.CheckSensor
                    ? protocol.InterpretSensor(line, ss, _slots.Count).Matched
                    : protocol.Interpret(command, line, ss).Matched;
                if (!matched) continue;

                // Khớp → áp trả lời vào trạng thái, báo cho lệnh đang chờ
                ApplyReply(command, line, ss, protocol);
                _replyFromListener?.TrySetResult(line);
                return true;
            }
            // Không khớp lệnh nào
            return false;
        }

        // ---------- Khóa an toàn ----------

        /// <summary>Khuôn đang mở (hoặc chưa rõ) và mở được theo khóa an toàn lúc này; trả về lý do nếu không.</summary>
        // Lý do không mở được (đã mở / bị khóa an toàn chặn); null = mở được
        public string? WhyCannotOpen() => IsOpen == true ? "đã mở" : OpenBlockReason();

        /// <summary>Lý do khuôn này chưa được mở theo khóa an toàn (khuôn trên/dưới, chế độ mở); null là được mở.</summary>
        private string? OpenBlockReason()
            // Hỏi FixtureInterlock, kèm lý do từ hàng đợi mã
            => FixtureInterlock.OpenBlockReason(this, AllFixtures(), _jobBlockReason(FixtureNo));

        /// <summary>Kiểm tra khóa an toàn trước khi gửi lệnh (mở, đóng, START...). Trả lý do bị chặn, hoặc null nếu được gửi.</summary>
        private async Task<string?> CheckInterlockAsync(ITransport transport, FixtureCommand command)
        {
            // Kiểm khóa an toàn theo từng lệnh
            switch (command)
            {
                case FixtureCommand.Open:
                    // Mở 1 khuôn: theo luật mở
                    return OpenBlockReason();

                case FixtureCommand.Close:
                    // Có hàng hay không lấy theo bit có hàng PLC (M1001) đã đọc / người dùng xác nhận trước đó
                    // Đóng: theo luật đóng (phải có hàng)
                    return FixtureInterlock.CloseBlockReason(this);

                case FixtureCommand.OpenAll:
                    {
                        var all = AllFixtures();
                        // Có cặp khuôn trên / dưới (cả hai đang bật) → không OPEN ALL: mở cùng lúc sẽ va chạm robot
                        var stacked = all.FirstOrDefault(d => d.BelowNo > 0 && all.Any(x => x != d && x.FixtureNo == d.BelowNo));
                        if (stacked != null)
                            return $"OPEN ALL mở cùng lúc {stacked.Name} và khuôn dưới nó (khuôn {stacked.BelowNo:00}), sẽ va chạm robot; mở từng khuôn, khuôn dưới đóng trước";
                        // Xét từng khuôn chưa mở theo luật mở
                        foreach (var d in all)
                        {
                            if (d.IsOpen == true) continue;
                            string? r = d.OpenBlockReason();
                            if (r != null) return r;
                        }
                        return null;
                    }

                // Đóng tất cả: mọi khuôn đang mở đều phải có hàng (đọc lại bit có hàng PLC trước khi xét)
                case FixtureCommand.CloseAll:
                    {
                        foreach (var d in AllFixtures())
                        {
                            if (d.IsOpen == false) continue;
                            await d.ReadPlcGoodsAsync();
                            string? r = FixtureInterlock.CloseBlockReason(d);
                            if (r != null) return r;
                        }
                        return null;
                    }
            }
            // Lệnh khác (STATE, CHECKSENSOR...): không chặn
            return null;
        }

        // ---------- Đọc trả lời ----------

        /// <summary>Áp trả lời của khuôn vào trạng thái: cửa mở/đóng, kết quả test của slot, hoặc kết quả kiểm cảm biến.</summary>
        private void ApplyReply(FixtureCommand command, string reply, int ss, FixtureProtocol protocol)
        {
            // CHECKSENSOR xử lý riêng
            if (command == FixtureCommand.CheckSensor)
            {
                ApplySensorReply(reply, ss, protocol);
                return;
            }

            // Dịch trả lời theo mẫu của lệnh
            var r = protocol.Interpret(command, reply, ss);
            // Không khớp mẫu lệnh → thử xem có phải dòng kết quả slot không
            if (!r.Matched)
            {
                // Có thể là dòng kết quả slot trả về thay cho trả lời lệnh
                SetMessage(ApplyLine(reply) ? $"Nhận: {reply}" : $"Trả lời không khớp mẫu nào: {reply}");
                return;
            }

            // Áp trả lời vào trạng thái cửa
            switch (command)
            {
                case FixtureCommand.Open:
                case FixtureCommand.OpenAll:
                    // MỞ: OK → đang mở; lỗi → đánh dấu lỗi mở + ghi D1001 = 0
                    if (r.Positive) SetOpen(true);
                    else
                    {
                        SetOpenFault("Lỗi khi mở");
                        _ = PublishDoorAsync(DoorSignal.Closed, "khuôn trả lỗi khi mở");
                    }
                    break;
                case FixtureCommand.Close:
                case FixtureCommand.CloseAll:
                    // ĐÓNG: OK → đang đóng
                    if (r.Positive) SetOpen(false);
                    break;
                case FixtureCommand.State:
                    // STATE: trả lời tích cực = đang mở, ngược lại = đang đóng
                    SetOpen(r.Positive);
                    break;
            }

            // Hiện kết quả lệnh lên giao diện
            string verdict = r.Positive ? "OK" : "LỖI";
            SetMessage(r.Slots.Length > 0 ? $"{command}: {verdict} (slot: {r.Slots})" : $"{command}: {verdict} ({reply})");
        }

        /// <summary>Đọc trả lời CHECKSENSOR (YES_{SS} / NO_{SS}, có thể kèm trạng thái từng slot) rồi cập nhật slot và bit có bản.</summary>
        private void ApplySensorReply(string reply, int ss, FixtureProtocol protocol)
        {
            // Dịch trả lời CHECKSENSOR theo số slot
            var r = protocol.InterpretSensor(reply, ss, _slots.Count);
            // Không khớp mẫu CHECKSENSOR → thử như dòng kết quả slot
            if (!r.Matched)
            {
                SetMessage(ApplyLine(reply) ? $"Nhận: {reply}" : $"Trả lời không khớp mẫu nào: {reply}");
                return;
            }
            // Khớp mẫu nhưng không đọc được từng slot → cảnh báo
            if (r.Slots == null)
            {
                SetMessage($"CHECKSENSOR: {r.Warning} ({reply})");
                return;
            }

            // Ghi có hàng / trống cho từng slot theo cảm biến khuôn
            for (int i = 0; i < _slots.Count; i++) _slots[i].HasSample = r.Slots[i];
            // Đếm số slot có hàng để hiển thị
            int have = r.Slots.Count(x => x);
            SensorText = have == 0 ? "Không có hàng" : have == r.Slots.Length ? "Có hàng" : $"Có hàng {have}/{r.Slots.Length}";
            SetMessage($"CHECKSENSOR: {SensorText} ({reply})");
            // Lưu kết quả cho CheckSensorAsync (chạy tự động tự so và hỏi người, không so ở đây)
            _lastSensor = r.Slots;
            if (_sensorQuery) return;
            // Bấm tay: so với bit có hàng PLC; khác nhau thì log cảnh báo và DÙNG GIÁ TRỊ PLC
            _ = ComparePlcGoodsAsync(r.Slots);
        }

        // Kết quả CHECKSENSOR gần nhất (có hàng từng slot); null = chưa có trả lời
        private bool[]? _lastSensor;
        // true = đang gửi CHECKSENSOR cho chạy tự động (CheckSensorAsync): không tự so với PLC
        private bool _sensorQuery;

        /// <summary>
        /// Gửi CHECKSENSOR (chạy tự động) và chờ trả lời. Trả về (true = có hàng ở ít nhất một slot / false = trống, null)
        /// hoặc (null, lý do) khi khuôn không trả lời / trả lời sai mẫu. Không so với bit có hàng PLC (người gọi tự so).
        /// </summary>
        public async Task<(bool? HasGoods, string? Error)> CheckSensorAsync()
        {
            _lastSensor = null;
            _sensorQuery = true;
            try { await RunCommandAsync(FixtureCommand.CheckSensor, automatic: true); }
            finally { _sensorQuery = false; }
            if (_lastSensor is not { } slots)
                return (null, string.IsNullOrWhiteSpace(Message) ? "khuôn không trả lời CHECKSENSOR" : Message);
            return (slots.Any(x => x), null);
        }

        /// <summary>
        /// Đọc một dòng kết quả slot (ví dụ P_01_02) và cập nhật slot tương ứng nếu đúng số khuôn này.
        /// Trả về true nếu dòng khớp một mẫu kết quả.
        /// </summary>
        public bool ApplyLine(string line)
        {
            // Dòng có phải KẾT QUẢ SLOT không (vd P_01_02: khuôn 01, slot 02, PASS); không thì false
            if (!Protocol.TryParseSlotResult(line, out int ss, out int nn, out var state)) return false;
            // Kết quả của khuôn khác → bỏ qua
            if (ss != FixtureNo) return false;

            // Cập nhật trạng thái slot
            var slot = _slots.FirstOrDefault(x => x.Number == nn);
            if (slot != null) slot.State = state;

            // Đang RESET (ASK): đánh dấu slot đã trả lời; đủ mọi slot thì xong
            if (_askSeen != null)
            {
                _askSeen.Add(nn);
                if (_askSeen.Count >= _slots.Count) _askDone?.TrySetResult(true);
            }

            // Slot đang test (BUSY) → khuôn chắc chắn đang đóng; D1001 chưa là 0 thì ghi 0
            if (state == SlotState.Busy)
            {
                if (IsOpen != false) SetOpen(false);
                if (Door != DoorSignal.Closed) _ = PublishDoorAsync(DoorSignal.Closed, "khuôn đang test");
            }
            Notify();

            // Báo hàng đợi mã (TestJobQueue.OnSlotResult) để cập nhật bước của mã
            SlotResult?.Invoke(FixtureNo, state);       // mã đang test ở khuôn này: cập nhật bước / trả mã nếu REPAIR
            // Ở đây kết quả chỉ lưu và báo hàng đợi mã, chưa ghi D1001. D1001 được ghi khi app mở khuôn cho robot gắp ra
            // (PublishDoorAsync(Results) sau OPEN_OK), hoặc ngay khi RESET (AskAsync → WriteSlotResultAsync).
            return true;
        }

        // ---------- Báo PLC ----------

        /// <summary>
        /// Ghi mã cửa khuôn vào thanh ghi kết quả của MỌI slot (D1001..., qua PLC nguồn của khuôn), đọc lại kiểm chứng.
        /// D1001 chỉ là thông tin cho PLC; robot vào khuôn theo bit cho phép vào (FixtureHandshake).
        ///  - Closed : mã BUSY (mặc định 0) = chưa có kết quả.
        ///  - Empty  : mã EMPTY (mặc định 1). Chạy tự động KHÔNG dùng (khuôn trống chỉ ghi nhận trên app bằng MarkDoor).
        ///  - Results: mã kết quả từng slot (PASS / REPAIR / FAIL / NAN); chạy tự động ghi sau khi khuôn trả OPEN_OK.
        ///    Slot chưa có kết quả cuối (ví dụ đang tắt gửi START để thử) thì gửi mã NAN.
        ///  - Fault  : mã ERROR (mặc định 6) = khuôn lỗi / mất kết nối / chưa rõ trạng thái.
        /// Trả về null nếu ghi xong, ngược lại là lý do lỗi.
        /// </summary>
        public async Task<string?> PublishDoorAsync(DoorSignal door, string why)
        {
            try
            {
                var protocol = Protocol;
                // Mã PLC theo cấu hình: chưa có kết quả (mặc định 0), EMPTY (1), NAN (5)
                int closed = protocol.PlcCode(SlotState.Busy) ?? 0;
                int empty = protocol.PlcCode(SlotState.Empty) ?? 1;
                int nan = protocol.PlcCode(SlotState.Nan) ?? 5;
                // Mã báo khuôn lỗi / mất kết nối (ô 'ERROR – mã gửi PLC', mặc định 6)
                int fault = protocol.PlcCode(SlotState.Error) ?? 6;

                // Mã ghi cho từng slot: Closed → 0; Empty → 1; Results → mã kết quả slot (2–5, lạ thì NAN); Fault → 6
                int CodeOf(FixtureSlot slot) => door switch
                {
                    DoorSignal.Empty => empty,
                    DoorSignal.Fault => fault,
                    DoorSignal.Results => slot.State is SlotState.Pass or SlotState.Repair or SlotState.Fail or SlotState.Nan
                        ? protocol.PlcCode(slot.State) ?? nan
                        : nan,
                    _ => closed
                };

                // PLC dùng cho khuôn này (ghi thanh ghi kết quả)
                var plc = _manager.PlcFor(Config);
                if (plc == null) return "chưa có PLC kết nối";

                var slots = _slots.ToList();
                // Địa chỉ thanh ghi kết quả của từng slot (từ ô ResultReg, vd D1001 → D1001, D1002...)
                var addresses = SlotAddressing.Resolve(Config.GetString("ResultReg"), slots.Count, out string? warning);
                var parts = new List<string>();
                // Ghi từng slot
                for (int i = 0; i < slots.Count; i++)
                {
                    string? address = addresses[i];
                    // Slot chưa có địa chỉ → lỗi
                    if (address == null)
                        return $"slot {slots[i].Number} chưa có thanh ghi kết quả" + (warning != null ? $" ({warning})" : "");

                    int code = CodeOf(slots[i]);
                    // Ghi mã xuống PLC rồi đọc lại; khác → lỗi
                    if (await WriteCheckedAsync(plc, address, code) is { } bad) return bad;
                    parts.Add($"{address} = {code}");
                }

                // Ghi được hết → lưu tín hiệu cửa hiện tại
                Door = door;
                string text = door switch
                {
                    DoorSignal.Empty => "mã EMPTY",
                    DoorSignal.Results => "mã kết quả",
                    DoorSignal.Fault => "mã LỖI",
                    _ => "0 (chưa có kết quả)"
                };
                // Ghi log + hiện lên giao diện
                ReportPlc($"Ghi PLC {text} ({why}): {string.Join(", ", parts)}");
                return null;
            }
            catch (Exception ex)
            {
                // Lỗi ghi PLC → trả lỗi
                ReportPlc($"Lỗi báo PLC tín hiệu cửa khuôn ({why}): {ex.Message}");
                return ex.Message;
            }
        }

        /// <summary>Hiện thông báo và ghi vào nhật ký (kind PLC, hoặc LỖI nếu nội dung báo lỗi).</summary>
        private void ReportPlc(string text)
        {
            SetMessage(text);
            // Câu có chữ 'lỗi' / 'đọc lại' → log loại LỖI, còn lại log loại PLC
            Log(text.Contains("lỗi", StringComparison.OrdinalIgnoreCase) || text.Contains("nhưng đọc lại") ? "LỖI" : "PLC", text);
        }

        /// <summary>Ghi mã kết quả của một slot vào thanh ghi PLC của slot đó (gửi tay từ giao diện), rồi đọc lại để kiểm tra.</summary>
        public async Task WriteSlotResultAsync(int slotNumber, SlotState state)
        {
            try
            {
                // Ghi mã kết quả của MỘT slot xuống PLC (nút bấm tay trong cửa sổ khuôn)
                int? code = Protocol.PlcCode(state);
                if (code == null) { ReportPlc($"Slot {slotNumber}: {state.ToString().ToUpperInvariant()} không có mã gửi PLC"); return; }

                var plc = _manager.PlcFor(Config);
                if (plc == null) { ReportPlc($"Slot {slotNumber}: chưa có PLC kết nối để ghi mã {code}"); return; }

                var addresses = SlotAddressing.Resolve(Config.GetString("ResultReg"), _slots.Count, out string? warning);
                string? address = slotNumber >= 1 && slotNumber <= addresses.Length ? addresses[slotNumber - 1] : null;
                if (address == null)
                {
                    ReportPlc($"Slot {slotNumber}: chưa có thanh ghi kết quả" + (warning != null ? $" ({warning})" : ""));
                    return;
                }

                string? bad = await WriteCheckedAsync(plc, address, code.Value);
                ReportPlc(bad == null
                    ? $"Slot {slotNumber}: {state.ToString().ToUpperInvariant()} → ghi {address} = {code}"
                    : $"Slot {slotNumber}: {bad}");
            }
            catch (Exception ex)
            {
                ReportPlc($"Slot {slotNumber}: lỗi ghi PLC: {ex.Message}");
            }
        }

        /// <summary>Ghi một thanh ghi PLC rồi đọc lại để chắc PLC đã nhận. null = ổn, ngược lại là lý do (đọc lại khác giá trị ghi).</summary>
        private static async Task<string?> WriteCheckedAsync(Communication.Plc.IPlcDriver plc, string address, int code)
        {
            await plc.WriteWordAsync(address, code);
            short back = await plc.ReadWordAsync(address);
            return back == code ? null : $"ghi {address} = {code} nhưng đọc lại được {back}";
        }

        // ---------- Bit có hàng (PLC báo, app CHỈ ĐỌC) ----------

        /// <summary>
        /// Đọc bit có hàng của từng slot (mặc định M1001...) do PLC báo; app không bao giờ ghi bit này.
        /// Cập nhật slot.HasSample. Trả về (true = có hàng ở ít nhất một slot / false = trống, null) hoặc (null, lý do).
        /// </summary>
        public async Task<(bool? HasGoods, string? Error)> ReadPlcGoodsAsync()
        {
            // Đọc bit có hàng (M1001...) của từng slot từ PLC
            var values = await ReadPlcSampleBitsAsync();
            // Đọc bit có hàng lỗi → chưa biết
            if (values.Error != null) return (null, values.Error);
            // Ghi có hàng / trống cho từng slot theo PLC
            for (int i = 0; i < _slots.Count; i++) _slots[i].HasSample = values.Bits![i];
            int have = values.Bits!.Count(x => x);
            SensorText = have == 0 ? "PLC: trống" : have == values.Bits!.Length ? "PLC: có hàng" : $"PLC: có hàng {have}/{values.Bits!.Length}";
            Notify();
            // Có ít nhất 1 slot có hàng → true
            return (have > 0, null);
        }

        /// <summary>Đọc bit có hàng từng slot từ PLC. Không ghi gì.</summary>
        private async Task<(bool[]? Bits, string? Error)> ReadPlcSampleBitsAsync()
        {
            try
            {
                // PLC dùng cho khuôn này (đọc bit có hàng)
                var plc = _manager.PlcFor(Config);
                if (plc == null) return (null, "chưa có PLC kết nối");

                // Địa chỉ bit có hàng của từng slot (từ ô HasSampleBit, vd M1001 → M1001, M1002...)
                var addresses = SlotAddressing.Resolve(Config.GetString("HasSampleBit"), _slots.Count, out string? warning);
                var bits = new bool[_slots.Count];
                for (int i = 0; i < addresses.Length; i++)
                {
                    if (addresses[i] == null)
                        return (null, $"slot {i + 1} chưa có bit có hàng" + (warning != null ? $" ({warning})" : ""));
                    // Đọc bit (app CHỈ ĐỌC, không ghi)
                    bits[i] = await plc.ReadBitAsync(addresses[i]!);
                }
                return (bits, null);
            }
            catch (Exception ex)
            {
                return (null, "lỗi đọc bit có hàng: " + ex.Message);
            }
        }

        /// <summary>Người dùng xác nhận có hàng / trống (PLC báo khác thực tế). Chỉ cập nhật trạng thái trong app.</summary>
        public void SetGoodsByUser(bool hasGoods)
        {
            // Người dùng trả lời hộp thoại: ghi có hàng / trống cho mọi slot
            foreach (var slot in _slots) slot.HasSample = hasGoods;
            SensorText = hasGoods ? "Có hàng (người dùng xác nhận)" : "Trống (người dùng xác nhận)";
            Log("INFO", $"Người dùng xác nhận khuôn {(hasGoods ? "CÓ HÀNG" : "TRỐNG")}");
            Notify();
        }

        /// <summary>
        /// Ghi nhận tín hiệu cửa CHỈ TRÊN APP, không ghi PLC: robot đã bỏ hàng / gắp ra (robot đọc xong tự reset D1001 về 0),
        /// hoặc khuôn đã mở, trống (chạy tự động không ghi mã EMPTY xuống D1001).
        /// </summary>
        public void MarkDoor(DoorSignal door, string why)
        {
            // Đổi tín hiệu cửa CHỈ TRÊN APP, không ghi PLC
            if (Door == door) return;
            Door = door;
            ReportPlc($"Ghi nhận (không ghi PLC): {(door == DoorSignal.Empty ? "khuôn mở, trống" : door == DoorSignal.Results ? "khuôn có kết quả" : "D1001 coi như 0")}, {why}");
            Notify();
        }

        /// <summary>CHECKSENSOR (khuôn báo) so với bit có hàng PLC: khác nhau thì cảnh báo và LẤY THEO PLC.</summary>
        private async Task ComparePlcGoodsAsync(bool[] fromFixture)
        {
            // Đọc bit có hàng PLC để so với CHECKSENSOR
            var plc = await ReadPlcSampleBitsAsync();
            if (plc.Error != null)
            {
                Log("LỖI", "So CHECKSENSOR với PLC: " + plc.Error);
                return;
            }
            bool differ = false;
            // So từng slot; khác nhau thì log cảnh báo
            for (int i = 0; i < _slots.Count && i < fromFixture.Length; i++)
            {
                if (plc.Bits![i] == fromFixture[i]) continue;
                differ = true;
                Log("CẢNH BÁO", $"Slot {i + 1}: CHECKSENSOR báo {(fromFixture[i] ? "có hàng" : "trống")} nhưng PLC báo {(plc.Bits[i] ? "có hàng" : "trống")}: lấy theo PLC");
            }
            // Có khác → đọc lại PLC và dùng giá trị PLC (PLC được ưu tiên)
            if (differ) await ReadPlcGoodsAsync();
        }
    }
}
