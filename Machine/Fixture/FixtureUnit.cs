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
        private readonly DeviceCatalog _catalog;
        private readonly DeviceManager _manager;
        private readonly Func<IReadOnlyList<FixtureUnit>> _all;
        private readonly Func<int, string?> _jobBlockReason;
        private readonly Func<int, string?> _jobCheckReason;
        private readonly List<FixtureSlot> _slots = new();

        /// <param name="all">Các khuôn đang bật (dùng cho khóa an toàn và CLOSE ALL).</param>
        /// <param name="jobBlockReason">Lý do hàng đợi mã chặn mở khuôn số này (mã chưa có kết quả cuối...), null = không chặn.</param>
        /// <param name="jobCheckReason">Mã của khuôn số này đang "cần kiểm tra" (lý do), null = không.</param>
        public FixtureUnit(DeviceConfig config, DeviceCatalog catalog, DeviceManager manager,
                           Func<IReadOnlyList<FixtureUnit>> all, Func<int, string?> jobBlockReason, Func<int, string?>? jobCheckReason = null)
        {
            _jobCheckReason = jobCheckReason ?? (_ => null);
            Config = config;
            _catalog = catalog;
            _manager = manager;
            _all = all;
            _jobBlockReason = jobBlockReason;
            SyncSlotCount();
        }

        // ---------- Sự kiện cho giao diện / hàng đợi mã ----------

        /// <summary>Trạng thái hiển thị đổi (mở / đóng, slot, thông báo, bận...).</summary>
        public event Action? Changed;

        /// <summary>Ghi nhật ký khuôn: (loại, nội dung). Loại: GỬI, NHẬN, PLC, LỖI...</summary>
        public event Action<string, string>? Logged;

        /// <summary>Khuôn báo trạng thái một slot (B / P / R / F / I / E): (số khuôn, trạng thái).</summary>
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
        public bool IsConnected => _manager.IsConnected(Id);

        /// <summary>Số khuôn dùng trong lệnh (SS).</summary>
        public int FixtureNo => Config.GetInt("FixtureNo", 1);

        /// <summary>Số khuôn nằm ngay dưới khuôn này (0 = không có).</summary>
        public int BelowNo => Config.GetInt("BelowNo", 0);

        /// <summary>Bên A hoặc B của khuôn này (chế độ 2 bên).</summary>
        public string Side => Config.GetString("Side").Trim().ToUpperInvariant() == "B" ? "B" : "A";

        /// <summary>Khuôn có cảm biến báo có hàng không. Không có thì dùng bit 'robot đặt xong' thay cho CHECKSENSOR.</summary>

        /// <summary>Chế độ đóng/mở đang chọn (1 trong 3, chung cho mọi khuôn).</summary>
        public string OpenMode
        {
            get
            {
                string m = _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "OpenMode");
                return m == DeviceSchemas.OpenModeSides || m == DeviceSchemas.OpenModeSingle ? m : DeviceSchemas.OpenModeStacked;
            }
        }

        public bool InterlockOn => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "Interlock") != "false";

        public FixtureProtocol Protocol => new(k => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, k));

        /// <summary>Thời gian chờ trả lời từ khuôn (ms), lấy từ ô chung "Chờ trả lời từ khuôn (giây)", mặc định 20 giây.</summary>
        public int ReplyTimeoutMs
        {
            get
            {
                string text = _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "ReplyTimeoutS");
                int seconds = int.TryParse(text, out int v) && v > 0 ? Math.Min(v, 600) : 20;
                return seconds * 1000;
            }
        }

        // ---------- Trạng thái ----------

        public IReadOnlyList<FixtureSlot> Slots => _slots;

        /// <summary>Khuôn đang mở (true), đóng (false) hoặc chưa biết (null). Khóa an toàn dựa vào đây.</summary>
        public bool? IsOpen { get; private set; }

        /// <summary>Lệnh mở khuôn báo lỗi / không trả lời: khuôn nằm ngay trên và ngay dưới nó không được mở cho tới khi khuôn này mở / kiểm trạng thái lại được.</summary>
        public bool OpenFaulted { get; private set; }

        /// <summary>Tín hiệu cửa khuôn app đã ghi thành công cho PLC gần nhất.</summary>
        public DoorSignal Door { get; private set; } = DoorSignal.Closed;


        /// <summary>Đang chạy một lệnh (không gửi chồng lệnh).</summary>
        public bool Busy { get; private set; }

        public string StateText { get; private set; } = "Chưa rõ";
        public string SensorText { get; private set; } = "Chưa kiểm";

        /// <summary>Thông báo gần nhất của khuôn (hiện ở ô thông báo của thiết bị).</summary>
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
            var until = DateTime.Now.AddMilliseconds(ReplyTimeoutMs + 5000);
            while (Busy && DateTime.Now < until) await Task.Delay(100);
            return !Busy;
        }

        // ---------- Lỗi chờ xử lý (chạy tự động) ----------

        /// <summary>
        /// Khuôn bị loại khỏi chạy tự động vì lỗi lúc xử lý M740 (đóng không được, kiểm hàng sai...). null = bình thường.
        /// Trong lúc lỗi: app báo PLC 0 (không được vào), không tự mở / đóng / START khuôn này; các khuôn khác chạy bình thường.
        /// Người xử lý xong bấm RESET khuôn (ASK trả lời được) thì khuôn được dùng lại.
        /// </summary>
        public string? AutoFault { get; private set; }

        /// <summary>Đánh dấu khuôn lỗi chờ xử lý (gọi từ bắt tay robot – khuôn).</summary>
        public void SetAutoFault(string reason)
        {
            AutoFault = reason;
            StateText = "LỖI – chờ xử lý";
            Message = "Lỗi chờ xử lý: " + reason + ". Xử lý xong bấm Reset.";
            Log("LỖI", Message);
            Notify();
        }

        /// <summary>Bỏ đánh dấu lỗi (sau RESET).</summary>
        public void ClearAutoFault()
        {
            if (AutoFault == null) return;
            AutoFault = null;
            Log("INFO", "Hết lỗi chờ xử lý: khuôn được dùng lại trong chạy tự động");
            Notify();
        }

        /// <summary>Ghi nhận khuôn đang mở / đang đóng (xóa lỗi cửa cũ) rồi báo giao diện.</summary>
        private void SetOpen(bool open)
        {
            OpenFaulted = false;
            IsOpen = open;
            StateText = open ? "Đang mở" : "Đang đóng";
            Notify();
        }

        /// <summary>Ghi nhận cửa khuôn lỗi (không rõ mở hay đóng) kèm chữ trạng thái.</summary>
        private void SetOpenFault(string stateText)
        {
            OpenFaulted = true;
            StateText = stateText;
            Notify();
        }

        /// <summary>Tạo / bớt slot theo ô "Số slot" trong cấu hình; giữ trạng thái các slot còn lại.</summary>
        public void SyncSlotCount()
        {
            int count = Math.Clamp(Config.GetInt("Slots", 1), 1, 64);
            while (_slots.Count > count) _slots.RemoveAt(_slots.Count - 1);
            while (_slots.Count < count) _slots.Add(new FixtureSlot(_slots.Count + 1));
            Notify();
        }

        /// <summary>Người dùng chọn kết quả của một slot trên giao diện (để gửi tay).</summary>
        public void SetSlotState(int number, SlotState state)
        {
            var slot = _slots.FirstOrDefault(x => x.Number == number);
            if (slot == null || slot.State == state) return;
            slot.State = state;
            Notify();
        }

        /// <summary>Mất kết nối khuôn: trạng thái chưa biết, báo PLC "không được vào".</summary>
        public void MarkLost()
        {
            IsOpen = null;
            _ = PublishDoorAsync(DoorSignal.Closed, "mất kết nối khuôn");     // robot không vào khuôn app không điều khiển được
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
            if (!IsConnected) return "mất kết nối / không phản hồi";
            if (AutoFault != null) return $"đang lỗi chờ xử lý ({AutoFault})";
            if (OpenFaulted) return "báo lỗi / không trả lời khi mở";
            if (IsOpen == null) return "chưa rõ đang mở hay đóng (lệnh lỗi / không trả lời)";
            if (_slots.FirstOrDefault(x => x.State == SlotState.Error) is { } err) return $"{err.Title} báo ERROR";
            if (_jobCheckReason(FixtureNo) is { } check) return check;
            return null;
        }

        /// <summary>Khuôn bị TẮT trong cấu hình (không bật) mà nằm ngay trên khuôn này (ô "Dưới" = số khuôn này): tên, số.</summary>
        public IReadOnlyList<(string Name, int No)> DisabledUppers()
            => _catalog.Devices
                .Where(d => d.Type == DeviceType.Fixture && !d.Enabled && d.Id != Config.Id && d.GetInt("BelowNo", 0) == FixtureNo)
                .Select(d => (d.Name, d.GetInt("FixtureNo", 0)))
                .ToList();

        private ITransport? Transport => _manager.GetLink(Id) is ITransport t && t.IsConnected ? t : null;

        // ---------- Lệnh ----------

        /// <summary>
        /// Gửi một lệnh tới khuôn, chờ trả lời một dòng rồi cập nhật trạng thái.
        /// automatic = true (vòng chạy tự động): đi qua khóa an toàn. Bấm tay trên giao diện thì không bị chặn.
        /// </summary>
        public async Task RunCommandAsync(FixtureCommand command, bool automatic = false)
        {
            if (Transport is not { } transport)
            {
                SetMessage("Chưa kết nối khuôn này");
                return;
            }
            if (Busy)
            {
                // Bấm tay: bỏ qua khi đang bận. Chạy tự động: chờ lệnh khác / RESET xong rồi làm tiếp.
                if (!automatic || !await WaitIdleAsync())
                {
                    if (automatic) SetMessage($"Khuôn bận quá lâu, chưa chạy được lệnh {command}");
                    return;
                }
            }

            SetBusy(true);
            try
            {
                if (automatic && InterlockOn)
                {
                    string? reason = await CheckInterlockAsync(transport, command);
                    if (reason != null)
                    {
                        SetMessage("Khóa an toàn: " + reason);
                        Log("LỖI", "Khóa an toàn chặn lệnh " + command + ": " + reason);
                        return;
                    }
                }
                // Đóng: báo PLC "không được vào" TRƯỚC khi gửi lệnh, để robot không đi vào khuôn đang đóng.
                // Chạy tự động mà không ghi được thì KHÔNG đóng (người gọi thử lại / dừng). Bấm tay: chỉ cảnh báo.
                if (command is FixtureCommand.Close or FixtureCommand.CloseAll)
                {
                    var targets = command == FixtureCommand.CloseAll ? AllFixtures().ToList() : new List<FixtureUnit> { this };
                    foreach (var d in targets)
                    {
                        if (d.Door == DoorSignal.Closed) continue;   // đã là 0 (app ghi, hoặc robot đã tự reset sau khi đọc)
                        string? zero = await d.PublishDoorAsync(DoorSignal.Closed, "trước khi đóng");
                        if (zero == null) continue;
                        if (automatic)
                        {
                            SetMessage($"Không báo được PLC trước khi đóng ({d.Name}): {zero}");
                            Log("LỖI", Message);
                            return;
                        }
                        Log("LỖI", $"Cảnh báo: chưa báo được PLC 'không được vào' cho {d.Name} trước khi đóng: {zero}");
                    }
                }

                await SendCommandAsync(transport, command);
            }
            catch (Exception ex)
            {
                SetMessage("Lỗi: " + ex.Message);
                Log("LỖI", ex.Message);
                if (command is FixtureCommand.Open or FixtureCommand.OpenAll)
                {
                    IsOpen = null;
                    SetOpenFault("Lỗi khi mở");              // không trả lời / lỗi khi mở: coi như chưa rõ và khóa khuôn kề
                    _ = PublishDoorAsync(DoorSignal.Closed, "mở lỗi");
                }
            }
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
                string text = _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "Scan.Command").Trim();
                return text.Length > 0 ? text : "ASK";
            }
        }

        /// <summary>
        /// RESET khuôn: gửi lệnh hỏi (ASK). Khuôn trả mỗi slot một dòng {TT}_{SS}_{NN} (B / P / F / R / I / E), về kết nối lệnh
        /// hoặc về cổng nhận (TCP Split): dòng nào đến trước cũng được. Mỗi dòng cập nhật slot như một dòng kết quả
        /// (đang test → coi là đóng; kết quả → báo hàng đợi mã). Không mở / đóng, không ghi PLC kết quả.
        /// Dòng trả lời đầu chờ tối đa thời gian chờ trả lời chung (mặc định 20 giây). null = đã nhận trả lời, ngược lại là lý do.
        /// </summary>
        public async Task<string?> AskAsync()
        {
            if (Transport is not { } transport)
            {
                SetMessage("Chưa kết nối khuôn này");
                return "chưa kết nối";
            }
            // Chạy tự động vẫn RESET được: chờ lệnh đang chạy (đóng / mở / kiểm hàng) xong rồi mới hỏi
            if (Busy)
            {
                SetMessage("RESET: chờ lệnh đang chạy xong...");
                if (!await WaitIdleAsync()) return "khuôn bận quá lâu, chưa RESET được";
            }

            string text = AskCommand;
            int timeoutMs = ReplyTimeoutMs;
            var tcp = transport as TcpTransport;
            SetBusy(true);
            _askSeen = new HashSet<int>();
            var done = _askDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Log("GỬI", text + (tcp != null ? RawTrace.Visible(tcp.TxTerminator) : "") + " (RESET)");
                SetMessage($"RESET: gửi {text}");

                List<string> lines = new();
                using var stop = new CancellationTokenSource();
                if (tcp != null)
                {
                    // Trả lời trên kết nối lệnh: đọc hết các dòng (im lặng 300 ms là hết).
                    // Trả lời về cổng nhận: đủ mọi slot thì thôi chờ kết nối lệnh.
                    var request = tcp.RequestLinesAsync(text, timeoutMs, 300, stop.Token);
                    if (await Task.WhenAny(request, done.Task) == done.Task) stop.Cancel();
                    try { lines = await request; }
                    catch (TimeoutException) { }
                }
                else
                {
                    await transport.SendAsync(text);
                    await Task.WhenAny(done.Task, Task.Delay(timeoutMs));
                }

                foreach (string line in lines)
                {
                    Log("NHẬN", line + (tcp != null ? RawTrace.Visible(tcp.RxTerminator) : ""));
                    if (!ApplyLine(line)) Log("INFO", $"RESET: dòng không khớp mẫu kết quả: {line}");
                }

                int seen = _askSeen.Count;
                if (seen == 0)
                {
                    string why = $"khuôn không trả lời {text} trong {timeoutMs / 1000} giây";
                    SetMessage("RESET: " + why);
                    Log("LỖI", "RESET: " + why);
                    return why;
                }

                OpenFaulted = false;                                    // khuôn đã trả lời: bỏ khóa "mở lỗi" với khuôn kề
                ClearAutoFault();                                       // người đã xử lý xong: khuôn dùng lại trong chạy tự động
                // Cập nhật trạng thái hiển thị theo trả lời (slot đang test đã chuyển khuôn sang "Đang đóng" ở ApplyLine)
                StateText = IsOpen == true ? "Đang mở" : IsOpen == false ? "Đang đóng" : "Chưa rõ";
                string states = string.Join(", ", _slots.Select(x => $"{x.Number}:{x.State.ToString().ToUpperInvariant()}"));
                SetMessage($"RESET: {seen}/{_slots.Count} slot trả lời ({states})");
                return seen < _slots.Count ? $"chỉ {seen}/{_slots.Count} slot trả lời" : null;
            }
            catch (Exception ex)
            {
                SetMessage("RESET lỗi: " + ex.Message);
                Log("LỖI", "RESET: " + ex.Message);
                return ex.Message;
            }
            finally
            {
                _askSeen = null;
                _askDone = null;
                SetBusy(false);
            }
        }

        private TaskCompletionSource<string>? _startReply;

        /// <summary>Dòng này có phải trả lời của lệnh START không (START..._OK hoặc START..._ERROR).</summary>
        private static bool IsStartReply(string line)
        {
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
            if (Transport is not { } transport)
                throw new InvalidOperationException("chưa kết nối khuôn này");

            const int Slot = 1;                                  // khuôn 1 slot. Khuôn nhiều slot: cần biết slot nào (làm sau)
            string text = Protocol.BuildStart(code, FixtureNo, Slot);
            int timeoutMs = ReplyTimeoutMs;
            var tcp = transport as TcpTransport;
            Log("GỬI", text + (tcp != null ? RawTrace.Visible(tcp.TxTerminator) : ""));
            SetMessage($"Gửi: {text}");

            // Trả lời có thể đến trên kết nối lệnh hoặc về "Cổng nhận": cái nào đến trước thì dùng
            var fromListener = _startReply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var request = transport.RequestAsync(text, timeoutMs);
                string reply;
                if (await Task.WhenAny(request, fromListener.Task) == fromListener.Task)
                {
                    _ = request.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    reply = fromListener.Task.Result;
                }
                else
                {
                    reply = await request;
                    Log("NHẬN", reply + (tcp != null ? RawTrace.Visible(tcp.RxTerminator) : ""));
                }

                string u = reply.Trim().ToUpperInvariant();
                if (u.StartsWith("START") && u.EndsWith("_OK")) return null;
                if (u.StartsWith("START") && u.EndsWith("_ERROR")) return "khuôn trả START_ERROR";
                return $"khuôn trả lời lạ: {reply.Trim()}";
            }
            catch (TimeoutException)
            {
                return $"khuôn không trả lời START trong {timeoutMs / 1000} giây";
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                return $"lỗi chờ trả lời START: {ex.Message}";
            }
            finally
            {
                _startReply = null;
            }
        }

        /// <summary>Gửi một lệnh tới khuôn, chờ trả lời và áp kết quả (mở / đóng / trạng thái...). Hết thời gian thì báo lỗi.</summary>
        private async Task SendCommandAsync(ITransport transport, FixtureCommand command, int timeoutMs = 0)
        {
            if (timeoutMs <= 0) timeoutMs = ReplyTimeoutMs;
            var protocol = Protocol;
            int ss = FixtureNo;
            string text = protocol.BuildCommand(command, ss);
            SetMessage($"Gửi: {text}");
            var tcp = transport as TcpTransport;
            Log("GỬI", text + (tcp != null ? RawTrace.Visible(tcp.TxTerminator) : ""));      // hiện rõ ký tự kết thúc: ASK<CR><LF>

            // Khuôn có thể trả lời trên chính kết nối lệnh, hoặc gửi về "Cổng nhận" (TCP Split): cái nào đến trước thì dùng
            _pendingCommand = command;
            var fromListener = _replyFromListener = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                // CLOSE: khuôn trả CLOSE_xx_OK / _ERROR lúc kết thúc \r, lúc \n, lúc \r\n → nhận cả ba
                var request = command == FixtureCommand.Close && tcp != null
                    ? tcp.RequestAnyLineEndAsync(text, timeoutMs)
                    : transport.RequestAsync(text, timeoutMs);
                if (await Task.WhenAny(request, fromListener.Task) == fromListener.Task)
                {
                    _ = request.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // yêu cầu bỏ dở, nuốt lỗi quá hạn
                    return;                                          // dòng trả lời đã được ghi nhật ký và áp dụng ở cổng nhận
                }

                string reply = await request;
                Log("NHẬN", reply + (tcp != null ? RawTrace.Visible(tcp.RxTerminator) : ""));
                ApplyReply(command, reply, ss, protocol);
            }
            finally
            {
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
            // Trả lời START về cổng nhận: START_OK / START_ERROR
            if (_startReply != null && IsStartReply(line))
            {
                _startReply.TrySetResult(line);
                return true;
            }

            var protocol = Protocol;
            int ss = FixtureNo;

            var order = new List<FixtureCommand>();
            if (_pendingCommand is { } pending) order.Add(pending);          // lệnh đang chờ trả lời thì thử trước
            order.AddRange(Enum.GetValues<FixtureCommand>().Where(c => !order.Contains(c)));

            foreach (var command in order)
            {
                bool matched = command == FixtureCommand.CheckSensor
                    ? protocol.InterpretSensor(line, ss, _slots.Count).Matched
                    : protocol.Interpret(command, line, ss).Matched;
                if (!matched) continue;

                ApplyReply(command, line, ss, protocol);
                _replyFromListener?.TrySetResult(line);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Gửi CHECKSENSOR rồi cho biết khuôn còn hàng không (chỉ khuôn có cảm biến). Trả về (true/false, null) nếu biết,
        /// hoặc (null, lý do) nếu không kiểm được.
        /// </summary>
        public async Task<(bool? HasGoods, string? Error)> CheckGoodsAsync()
        {
            if (Transport is not { } transport) return (null, "chưa kết nối khuôn này");
            if (!await WaitIdleAsync()) return (null, "khuôn đang bận lệnh khác");

            foreach (var slot in _slots) slot.HasSample = null;          // xóa kết quả cũ để biết có trả lời mới không
            SetBusy(true);
            try { await SendCommandAsync(transport, FixtureCommand.CheckSensor); }
            catch (Exception ex) { Log("LỖI", ex.Message); return (null, ex.Message); }
            finally { SetBusy(false); }

            if (_slots.All(x => x.HasSample == null)) return (null, "khuôn không trả lời CHECKSENSOR đúng mẫu");
            return (_slots.Any(x => x.HasSample == true), null);
        }

        // ---------- Khóa an toàn ----------

        /// <summary>Khuôn đang mở (hoặc chưa rõ) và mở được theo khóa an toàn lúc này; trả về lý do nếu không.</summary>
        public string? WhyCannotOpen() => IsOpen == true ? "đã mở" : OpenBlockReason();

        /// <summary>Lý do khuôn này chưa được mở theo khóa an toàn (khuôn trên/dưới, chế độ mở); null là được mở.</summary>
        private string? OpenBlockReason(bool ignoreBelow = false)
            => FixtureInterlock.OpenBlockReason(this, AllFixtures(), _jobBlockReason(FixtureNo), ignoreBelow);

        /// <summary>Kiểm tra khóa an toàn trước khi gửi lệnh (mở, đóng, START...). Trả lý do bị chặn, hoặc null nếu được gửi.</summary>
        private async Task<string?> CheckInterlockAsync(ITransport transport, FixtureCommand command)
        {
            switch (command)
            {
                case FixtureCommand.Open:
                    return OpenBlockReason();

                case FixtureCommand.Close:
                    // Có hàng hay không lấy theo bit có hàng PLC (M1001) đã đọc / người dùng xác nhận trước đó
                    return FixtureInterlock.CloseBlockReason(this);

                case FixtureCommand.OpenAll:
                    {
                        if (OpenMode != DeviceSchemas.OpenModeStacked)
                            return "OPEN ALL không dùng được ở chế độ này (mỗi bên / toàn hệ thống chỉ mở 1 khuôn)";
                        var all = AllFixtures();
                        foreach (var d in all)
                        {
                            if (d.IsOpen == true) continue;
                            string? r = d.OpenBlockReason(ignoreBelow: true);
                            if (r != null) return r;
                            if (d.BelowNo > 0 && all.Any(x => x != d && x.FixtureNo == d.BelowNo))
                                return $"OPEN ALL mở cùng lúc {d.Name} và khuôn dưới nó (khuôn {d.BelowNo:00}), sẽ va chạm robot; mở từng khuôn, khuôn dưới đóng trước";
                        }
                        return null;
                    }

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
            return null;
        }

        // ---------- Đọc trả lời ----------

        /// <summary>Áp trả lời của khuôn vào trạng thái: cửa mở/đóng, kết quả test của slot, hoặc kết quả kiểm cảm biến.</summary>
        private void ApplyReply(FixtureCommand command, string reply, int ss, FixtureProtocol protocol)
        {
            if (command == FixtureCommand.CheckSensor)
            {
                ApplySensorReply(reply, ss, protocol);
                return;
            }

            var r = protocol.Interpret(command, reply, ss);
            if (!r.Matched)
            {
                // Có thể là dòng kết quả slot trả về thay cho trả lời lệnh
                SetMessage(ApplyLine(reply) ? $"Nhận: {reply}" : $"Trả lời không khớp mẫu nào: {reply}");
                return;
            }

            switch (command)
            {
                case FixtureCommand.Open:
                case FixtureCommand.OpenAll:
                    if (r.Positive) SetOpen(true);
                    else
                    {
                        SetOpenFault("Lỗi khi mở");
                        _ = PublishDoorAsync(DoorSignal.Closed, "khuôn trả lỗi khi mở");
                    }
                    break;
                case FixtureCommand.Close:
                case FixtureCommand.CloseAll:
                    if (r.Positive) SetOpen(false);
                    break;
                case FixtureCommand.State:
                    SetOpen(r.Positive);
                    break;
            }

            string verdict = r.Positive ? "OK" : "LỖI";
            SetMessage(r.Slots.Length > 0 ? $"{command}: {verdict} (slot: {r.Slots})" : $"{command}: {verdict} ({reply})");
        }

        /// <summary>Đọc trả lời CHECKSENSOR (YES_{SS} / NO_{SS}, có thể kèm trạng thái từng slot) rồi cập nhật slot và bit có bản.</summary>
        private void ApplySensorReply(string reply, int ss, FixtureProtocol protocol)
        {
            var r = protocol.InterpretSensor(reply, ss, _slots.Count);
            if (!r.Matched)
            {
                SetMessage(ApplyLine(reply) ? $"Nhận: {reply}" : $"Trả lời không khớp mẫu nào: {reply}");
                return;
            }
            if (r.Slots == null)
            {
                SetMessage($"CHECKSENSOR: {r.Warning} ({reply})");
                return;
            }

            for (int i = 0; i < _slots.Count; i++) _slots[i].HasSample = r.Slots[i];
            int have = r.Slots.Count(x => x);
            SensorText = have == 0 ? "Không có hàng" : have == r.Slots.Length ? "Có hàng" : $"Có hàng {have}/{r.Slots.Length}";
            SetMessage($"CHECKSENSOR: {SensorText} ({reply})");
            _ = ComparePlcGoodsAsync(r.Slots);
        }

        /// <summary>
        /// Đọc một dòng kết quả slot (ví dụ P_01_02) và cập nhật slot tương ứng nếu đúng số khuôn này.
        /// Trả về true nếu dòng khớp một mẫu kết quả.
        /// </summary>
        public bool ApplyLine(string line)
        {
            if (!Protocol.TryParseSlotResult(line, out int ss, out int nn, out var state)) return false;
            if (ss != FixtureNo) return false;

            var slot = _slots.FirstOrDefault(x => x.Number == nn);
            if (slot != null) slot.State = state;

            // Đang RESET (ASK): đánh dấu slot đã trả lời; đủ mọi slot thì xong
            if (_askSeen != null)
            {
                _askSeen.Add(nn);
                if (_askSeen.Count >= _slots.Count) _askDone?.TrySetResult(true);
            }

            // Khuôn không tự mở / đóng: đang test (BUSY) thì chắc chắn đang ĐÓNG
            if (state == SlotState.Busy)
            {
                if (IsOpen != false) SetOpen(false);
                if (Door != DoorSignal.Closed) _ = PublishDoorAsync(DoorSignal.Closed, "khuôn đang test");
            }
            Notify();

            SlotResult?.Invoke(FixtureNo, state);       // mã đang test ở khuôn này: cập nhật bước / trả mã nếu REPAIR
            // Kết quả test CHỈ LƯU, KHÔNG ghi PLC lúc này: khuôn còn đóng, mà PLC coi có mã kết quả là khuôn đã mở.
            // Mã kết quả được ghi khi app mở khuôn cho robot gắp ra (PublishDoorAsync(Results) sau OPEN_OK).
            return true;
        }

        // ---------- Báo PLC ----------

        /// <summary>
        /// Ghi tín hiệu cửa khuôn vào thanh ghi kết quả của MỌI slot (qua PLC nguồn của khuôn), đọc lại kiểm chứng.
        ///  - Closed : mã BUSY (mặc định 0) = robot không được vào.
        ///  - Empty  : mã EMPTY (mặc định 1) = khuôn mở, trống, robot bỏ hàng vào. Chỉ gọi SAU khi khuôn trả OPEN_OK.
        ///  - Results: mã kết quả từng slot (PASS / REPAIR / FAIL / NAN) = khuôn mở, robot gắp ra. Chỉ gọi SAU khi khuôn trả OPEN_OK.
        ///    Slot chưa có kết quả cuối (ví dụ đang tắt gửi START để thử) thì gửi mã NAN.
        /// Trả về null nếu ghi xong, ngược lại là lý do lỗi.
        /// </summary>
        public async Task<string?> PublishDoorAsync(DoorSignal door, string why)
        {
            try
            {
                var protocol = Protocol;
                int closed = protocol.PlcCode(SlotState.Busy) ?? 0;
                int empty = protocol.PlcCode(SlotState.Empty) ?? 1;
                int nan = protocol.PlcCode(SlotState.Nan) ?? 5;

                int CodeOf(FixtureSlot slot) => door switch
                {
                    DoorSignal.Empty => empty,
                    DoorSignal.Results => slot.State is SlotState.Pass or SlotState.Repair or SlotState.Fail or SlotState.Nan
                        ? protocol.PlcCode(slot.State) ?? nan
                        : nan,
                    _ => closed
                };

                var plc = _manager.PlcFor(Config);
                if (plc == null) return "chưa có PLC kết nối";

                var slots = _slots.ToList();
                var addresses = SlotAddressing.Resolve(Config.GetString("ResultReg"), slots.Count, out string? warning);
                var parts = new List<string>();
                for (int i = 0; i < slots.Count; i++)
                {
                    string? address = addresses[i];
                    if (address == null)
                        return $"slot {slots[i].Number} chưa có thanh ghi kết quả" + (warning != null ? $" ({warning})" : "");

                    int code = CodeOf(slots[i]);
                    await plc.WriteWordAsync(address, code);
                    short back = await plc.ReadWordAsync(address);
                    if (back != code) return $"ghi {address} = {code} nhưng đọc lại được {back}";
                    parts.Add($"{address} = {code}");
                }

                Door = door;
                string text = door switch
                {
                    DoorSignal.Empty => "khuôn MỞ, trống (robot bỏ hàng vào)",
                    DoorSignal.Results => "khuôn MỞ, có kết quả (robot gắp ra)",
                    _ => "KHÔNG được vào"
                };
                ReportPlc($"Báo PLC {text}, {why}: {string.Join(", ", parts)}");
                return null;
            }
            catch (Exception ex)
            {
                ReportPlc($"Lỗi báo PLC tín hiệu cửa khuôn ({why}): {ex.Message}");
                return ex.Message;
            }
        }

        /// <summary>Hiện thông báo và ghi vào nhật ký (kind PLC, hoặc LỖI nếu nội dung báo lỗi).</summary>
        private void ReportPlc(string text)
        {
            SetMessage(text);
            Log(text.Contains("lỗi", StringComparison.OrdinalIgnoreCase) || text.Contains("nhưng đọc lại") ? "LỖI" : "PLC", text);
        }

        /// <summary>Ghi mã kết quả của một slot vào thanh ghi PLC của slot đó (gửi tay từ giao diện), rồi đọc lại để kiểm tra.</summary>
        public async Task WriteSlotResultAsync(int slotNumber, SlotState state)
        {
            try
            {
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

                await plc.WriteWordAsync(address, code.Value);
                short back = await plc.ReadWordAsync(address);
                ReportPlc(back == code.Value
                    ? $"Slot {slotNumber}: {state.ToString().ToUpperInvariant()} → ghi {address} = {code}"
                    : $"Slot {slotNumber}: ghi {address} = {code} nhưng đọc lại được {back}");
            }
            catch (Exception ex)
            {
                ReportPlc($"Slot {slotNumber}: lỗi ghi PLC: {ex.Message}");
            }
        }

        // ---------- Bit có hàng (PLC báo, app CHỈ ĐỌC) ----------

        /// <summary>
        /// Đọc bit có hàng của từng slot (mặc định M1001...) do PLC báo; app không bao giờ ghi bit này.
        /// Cập nhật slot.HasSample. Trả về (true = có hàng ở ít nhất một slot / false = trống, null) hoặc (null, lý do).
        /// </summary>
        public async Task<(bool? HasGoods, string? Error)> ReadPlcGoodsAsync()
        {
            var values = await ReadPlcSampleBitsAsync();
            if (values.Error != null) return (null, values.Error);
            for (int i = 0; i < _slots.Count; i++) _slots[i].HasSample = values.Bits![i];
            int have = values.Bits!.Count(x => x);
            SensorText = have == 0 ? "PLC: trống" : have == values.Bits!.Length ? "PLC: có hàng" : $"PLC: có hàng {have}/{values.Bits!.Length}";
            Notify();
            return (have > 0, null);
        }

        /// <summary>Đọc bit có hàng từng slot từ PLC. Không ghi gì.</summary>
        private async Task<(bool[]? Bits, string? Error)> ReadPlcSampleBitsAsync()
        {
            try
            {
                var plc = _manager.PlcFor(Config);
                if (plc == null) return (null, "chưa có PLC kết nối");

                var addresses = SlotAddressing.Resolve(Config.GetString("HasSampleBit"), _slots.Count, out string? warning);
                var bits = new bool[_slots.Count];
                for (int i = 0; i < addresses.Length; i++)
                {
                    if (addresses[i] == null)
                        return (null, $"slot {i + 1} chưa có bit có hàng" + (warning != null ? $" ({warning})" : ""));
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
            foreach (var slot in _slots) slot.HasSample = hasGoods;
            SensorText = hasGoods ? "Có hàng (người dùng xác nhận)" : "Trống (người dùng xác nhận)";
            Log("INFO", $"Người dùng xác nhận khuôn {(hasGoods ? "CÓ HÀNG" : "TRỐNG")}");
            Notify();
        }

        /// <summary>
        /// Ghi nhận tín hiệu cửa mà KHÔNG ghi PLC: robot / PLC đã tự đổi thanh ghi kết quả (robot đọc xong thì reset về 0),
        /// hoặc khuôn vẫn mở sau khi robot gắp ra (robot bỏ hàng mới vào luôn).
        /// </summary>
        public void MarkDoor(DoorSignal door, string why)
        {
            if (Door == door) return;
            Door = door;
            ReportPlc($"Ghi nhận (không ghi PLC): {(door == DoorSignal.Empty ? "khuôn MỞ, trống, chờ robot bỏ hàng" : door == DoorSignal.Results ? "khuôn MỞ, có kết quả" : "không được vào")}, {why}");
            Notify();
        }

        /// <summary>CHECKSENSOR (khuôn báo) so với bit có hàng PLC: khác nhau thì cảnh báo và LẤY THEO PLC.</summary>
        private async Task ComparePlcGoodsAsync(bool[] fromFixture)
        {
            var plc = await ReadPlcSampleBitsAsync();
            if (plc.Error != null)
            {
                Log("LỖI", "So CHECKSENSOR với PLC: " + plc.Error);
                return;
            }
            bool differ = false;
            for (int i = 0; i < _slots.Count && i < fromFixture.Length; i++)
            {
                if (plc.Bits![i] == fromFixture[i]) continue;
                differ = true;
                Log("CẢNH BÁO", $"Slot {i + 1}: CHECKSENSOR báo {(fromFixture[i] ? "có hàng" : "trống")} nhưng PLC báo {(plc.Bits[i] ? "có hàng" : "trống")}: lấy theo PLC");
            }
            if (differ) await ReadPlcGoodsAsync();
        }
    }
}
