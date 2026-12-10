using Communication.Camera;
using Communication.Common;
using Communication.Common.Config;
using Communication.Common.Transport;
using Communication.Fixtures;
using Communication.Plc;
using Communication.Robot;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HalconDotNet;
using System.Collections.ObjectModel;
using System.Globalization;
using UI.Common;
using UI.Run;
using UI.Devices.Camera;
using UI.Devices.Fixture;


namespace UI.Devices
{
    /// <summary>Phần khuôn test của DeviceViewModel: slot, lệnh, START, khóa an toàn, trả lời, báo PLC (D1001 / M1001).</summary>
    public partial class DeviceViewModel
    {
        // ---------- Khuôn test: slot và lệnh điều khiển ----------

        /// <summary>Các slot của khuôn, tạo theo ô "Số slot" trong cấu hình.</summary>
        public ObservableCollection<SlotViewModel> Slots { get; } = new();

        [ObservableProperty] private string _fixtureStateText = "Chưa rõ";

        /// <summary>Khuôn đang mở (true), đóng (false) hoặc chưa biết (null). Khóa an toàn dựa vào đây.</summary>
        public bool? IsOpen { get; private set; }

        /// <summary>Lệnh mở khuôn báo lỗi / không trả lời: khuôn nằm ngay trên và ngay dưới nó không được mở cho tới khi khuôn này mở / kiểm trạng thái lại được.</summary>
        public bool OpenFaulted { get; private set; }

        private void SetOpen(bool open)
        {
            OpenFaulted = false;
            IsOpen = open;
            if (open) RobotPlaced = false;   // vừa mở: chờ robot đặt hàng mới (mã đã xong chỉ được gỡ khi robot báo gắp ra, bit M739)
            FixtureStateText = open ? "Đang mở" : "Đang đóng";
        }
        [ObservableProperty] private string _sensorText = "Chưa kiểm";
        [ObservableProperty] private bool _fixtureBusy;

        /// <summary>Số khuôn dùng trong lệnh (SS).</summary>
        public int FixtureNo => Config.GetInt("FixtureNo", 1);

        private bool _refreshingSlots;

        private void RebuildSlots()
        {
            OnPropertyChanged(nameof(FixtureNo));
            int count = Math.Clamp(Config.GetInt("Slots", 1), 1, 64);

            // Giữ trạng thái các slot còn lại khi đổi số slot
            while (Slots.Count > count) Slots.RemoveAt(Slots.Count - 1);
            while (Slots.Count < count)
            {
                var slot = new SlotViewModel(Slots.Count + 1);
                slot.RegisterEdited += OnSlotRegisterEdited;
                slot.SendRequested += s => _ = SendSlotAsync(s);
                Slots.Add(slot);
            }
            RefreshSlotRegisters();
        }

        /// <summary>Điền thanh ghi từng slot từ ô cấu hình (một địa chỉ thì các slot liên tiếp).</summary>
        private void RefreshSlotRegisters()
        {
            _refreshingSlots = true;
            try
            {
                var resolved = SlotAddressing.Resolve(Config.GetString("ResultReg"), Slots.Count, out _);
                for (int i = 0; i < Slots.Count; i++) Slots[i].SetRegisterQuiet(resolved[i] ?? "");
            }
            finally { _refreshingSlots = false; }
        }

        /// <summary>Người dùng sửa thanh ghi của một slot: ghi lại thành danh sách trong cấu hình (liên tiếp thì chỉ giữ địa chỉ đầu).</summary>
        private void OnSlotRegisterEdited(SlotViewModel changed)
        {
            if (_refreshingSlots) return;

            var field = Fields.FirstOrDefault(f => f.Def.Key == "ResultReg");
            if (field == null) return;

            var parsed = new List<Communication.Plc.PlcAddress>();
            foreach (var slot in Slots)
            {
                if (!Communication.Plc.PlcAddress.TryParse(slot.Register, out var addr, out string? error))
                {
                    Message = $"{slot.Title}: {(slot.Register.Length == 0 ? "chưa nhập thanh ghi" : error)}";
                    RefreshSlotRegisters();     // trả ô về giá trị đang lưu
                    return;
                }
                parsed.Add(addr);
            }

            bool sequential = true;
            for (int i = 1; i < parsed.Count && sequential; i++)
                sequential = parsed[0].TryOffset(i, out var expected) && expected == parsed[i];

            field.Text = sequential ? parsed[0].ToString() : string.Join(", ", parsed.Select(a => a.ToString()));
            Message = sequential ? "Thanh ghi các slot liên tiếp từ " + parsed[0] : "Đã lưu danh sách thanh ghi riêng từng slot";
        }

        // Kết quả chọn để gửi cho cả khuôn
        public IReadOnlyList<SlotState> SlotChoices => SlotViewModel.Choices;
        [ObservableProperty] private SlotState _allState = SlotState.Pass;

        /// <summary>Gửi kết quả đang chọn của một slot vào PLC.</summary>
        private async Task SendSlotAsync(SlotViewModel slot)
        {
            if (slot.State == SlotState.Unknown) { Message = $"{slot.Title}: chọn kết quả trước khi gửi"; return; }
            await WriteSlotResultToPlcAsync(slot.Number, slot.State);
        }

        /// <summary>Đặt cùng một kết quả cho mọi slot của khuôn rồi gửi từng slot vào PLC.</summary>
        [RelayCommand]
        private async Task FixtureSendAllAsync()
        {
            var state = AllState;
            foreach (var slot in Slots.ToList())
            {
                slot.State = state;
                await WriteSlotResultToPlcAsync(slot.Number, state);
            }
            Message = $"Đã gửi {state.ToString().ToUpperInvariant()} cho {Slots.Count} slot";
        }

        private FixtureProtocol Protocol => new(k => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, k));

        [RelayCommand] private Task FixtureOpenAsync() => RunFixtureCommandAsync(FixtureCommand.Open);
        [RelayCommand] private Task FixtureCloseAsync() => RunFixtureCommandAsync(FixtureCommand.Close);
        [RelayCommand] private Task FixtureCheckSensorAsync() => RunFixtureCommandAsync(FixtureCommand.CheckSensor);
        [RelayCommand] private Task FixtureStateAsync() => RunFixtureCommandAsync(FixtureCommand.State);

        /// <summary>
        /// Gửi một lệnh tới khuôn, chờ trả lời một dòng rồi cập nhật trạng thái hiển thị.
        /// automatic = true (vòng chạy tự động): đi qua khóa an toàn. Bấm tay trên giao diện thì không bị chặn.
        /// </summary>
        public async Task RunFixtureCommandAsync(FixtureCommand command, bool automatic = false)
        {
            if (_owner.Manager.GetLink(Id) is not ITransport transport || !transport.IsConnected)
            {
                Message = "Chưa kết nối khuôn này";
                return;
            }
            if (FixtureBusy) return;

            FixtureBusy = true;
            try
            {
                if (automatic && InterlockOn)
                {
                    string? reason = await CheckInterlockAsync(transport, command);
                    if (reason != null)
                    {
                        Message = "Khóa an toàn: " + reason;
                        Log("LỖI", "Khóa an toàn chặn lệnh " + command + ": " + reason);
                        return;
                    }
                }
                // Đóng: báo PLC "không được vào" TRƯỚC khi gửi lệnh, để robot không đi vào khuôn đang đóng.
                // Chạy tự động mà không ghi được thì KHÔNG đóng (người gọi thử lại / dừng). Bấm tay: chỉ cảnh báo.
                if (command is FixtureCommand.Close or FixtureCommand.CloseAll)
                {
                    var targets = command == FixtureCommand.CloseAll ? AllFixtures().ToList() : new List<DeviceViewModel> { this };
                    foreach (var d in targets)
                    {
                        string? zero = await d.PublishDoorAsync(DoorSignal.Closed, "trước khi đóng");
                        if (zero == null) continue;
                        if (automatic)
                        {
                            Message = $"Không báo được PLC trước khi đóng ({d.Name}): {zero}";
                            Log("LỖI", Message);
                            return;
                        }
                        Log("LỖI", $"Cảnh báo: chưa báo được PLC 'không được vào' cho {d.Name} trước khi đóng: {zero}");
                    }
                }

                await SendFixtureCommandAsync(transport, command);
            }
            catch (Exception ex)
            {
                Message = "Lỗi: " + ex.Message;
                Log("LỖI", ex.Message);
                if (command is FixtureCommand.Open or FixtureCommand.OpenAll)
                {
                    OpenFaulted = true;                      // không trả lời / lỗi khi mở: coi như chưa rõ và khóa khuôn kề
                    IsOpen = null;
                    FixtureStateText = "Lỗi khi mở";
                    _ = PublishDoorAsync(DoorSignal.Closed, "mở lỗi");
                }
            }
            finally { FixtureBusy = false; }
        }

        private TaskCompletionSource<string>? _startReply;

        private static bool IsStartReply(string line)
        {
            string u = (line ?? "").Trim().ToUpperInvariant();
            return u.StartsWith("START") && (u.EndsWith("_OK") || u.EndsWith("_ERROR"));
        }

        /// <summary>
        /// Gửi "START:&lt;mã&gt;" một lần tới khuôn này rồi chờ START_OK / START_ERROR (thời gian chờ theo ô chung, mặc định 20 giây).
        /// Trả về null nếu khuôn trả START_OK, ngược lại là lý do lỗi. Không bao giờ gửi lại. Ném lỗi nếu chưa nối.
        /// </summary>
        public async Task<string?> SendStartAsync(string code)
        {
            if (_owner.Manager.GetLink(Id) is not ITransport transport || !transport.IsConnected)
                throw new InvalidOperationException("chưa kết nối khuôn này");

            string text = "START:" + code;
            int timeoutMs = ReplyTimeoutMs;
            var tcp = transport as TcpTransport;
            Log("GỬI", text + (tcp != null ? RawTrace.Visible(tcp.TxTerminator) : ""));
            RunOnUi(() => Message = $"Gửi: {text}");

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

        // CHECKSENSOR chỉ gửi khi bấm nút hoặc trước khi đóng khuôn lúc chạy tự động; không kiểm tra liên tục.
        private bool _quietPoll;     // giữ cho Log() (không còn dùng để nén nhật ký)

        /// <summary>Thời gian chờ trả lời từ khuôn (ms), lấy từ ô chung "Chờ trả lời từ khuôn (giây)", mặc định 20 giây.</summary>
        private int ReplyTimeoutMs
        {
            get
            {
                string text = _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "ReplyTimeoutS");
                int seconds = int.TryParse(text, out int v) && v > 0 ? Math.Min(v, 600) : 20;
                return seconds * 1000;
            }
        }

        private async Task SendFixtureCommandAsync(ITransport transport, FixtureCommand command, int timeoutMs = 0)
        {
            if (timeoutMs <= 0) timeoutMs = ReplyTimeoutMs;
            var protocol = Protocol;
            int ss = FixtureNo;
            string text = protocol.BuildCommand(command, ss);
            Message = $"Gửi: {text}";
            var tcp = transport as TcpTransport;
            Log("GỬI", text + (tcp != null ? RawTrace.Visible(tcp.TxTerminator) : ""));      // hiện rõ ký tự kết thúc: ASK<CR><LF>

            // Khuôn có thể trả lời trên chính kết nối lệnh, hoặc gửi về "Cổng nhận" (TCP Split): cái nào đến trước thì dùng
            _pendingCommand = command;
            var fromListener = _replyFromListener = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var request = transport.RequestAsync(text, timeoutMs);
                if (await Task.WhenAny(request, fromListener.Task) == fromListener.Task)
                {
                    _ = request.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // yêu cầu bỏ dở, nuốt lỗi quá hạn
                    return;                                          // dòng trả lời đã được ghi nhật ký và áp dụng ở cổng nhận
                }

                string reply = await request;
                Log("NHẬN", reply + (tcp != null ? RawTrace.Visible(tcp.RxTerminator) : ""));
                ApplyFixtureReply(command, reply, ss, protocol);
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
        /// OPEN_ALL_OK...). Khớp thì cập nhật như khi trả lời đến trên kết nối lệnh. Gọi trên luồng giao diện.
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
                    ? protocol.InterpretSensor(line, ss, Slots.Count).Matched
                    : protocol.Interpret(command, line, ss).Matched;
                if (!matched) continue;

                ApplyFixtureReply(command, line, ss, protocol);
                _replyFromListener?.TrySetResult(line);
                return true;
            }
            return false;
        }

        // ---------- Khóa an toàn đóng / mở (chỉ cho chạy tự động; bấm tay không bị chặn) ----------
        //  Đóng: chỉ khi khuôn đang mở và có hàng (tự kiểm CHECKSENSOR trước khi đóng).
        //  Mở:   không mở khi có slot đang test (BUSY) hoặc mã chưa có kết quả cuối; khuôn đã báo PASS / FAIL / REPAIR thì mở được (robot gắp ra).
        //  Va chạm robot: khuôn nằm ngay trên không được mở khi khuôn nằm ngay dưới đang mở (hoặc chưa rõ).

        /// <summary>
        /// Gửi CHECKSENSOR rồi cho biết khuôn còn hàng không (chỉ khuôn có cảm biến). Trả về (true/false, null) nếu biết,
        /// hoặc (null, lý do) nếu không kiểm được. Gọi trên luồng giao diện.
        /// </summary>
        public async Task<(bool? HasGoods, string? Error)> CheckGoodsAsync()
        {
            if (!HasSensor) return (null, "khuôn không có cảm biến");
            if (_owner.Manager.GetLink(Id) is not ITransport transport || !transport.IsConnected)
                return (null, "chưa kết nối khuôn này");
            for (int i = 0; i < 50 && FixtureBusy; i++) await Task.Delay(100);
            if (FixtureBusy) return (null, "khuôn đang bận lệnh khác");

            foreach (var slot in Slots) slot.SampleText = "";            // xóa kết quả cũ để biết có trả lời mới không
            FixtureBusy = true;
            try { await SendFixtureCommandAsync(transport, FixtureCommand.CheckSensor); }
            catch (Exception ex) { Log("LỖI", ex.Message); return (null, ex.Message); }
            finally { FixtureBusy = false; }

            if (Slots.All(x => x.SampleText.Length == 0)) return (null, "khuôn không trả lời CHECKSENSOR đúng mẫu");
            return (Slots.Any(x => x.SampleText == "Có bản"), null);
        }

        /// <summary>Khuôn đang mở (hoặc chưa rõ) và mở được theo khóa an toàn lúc này; trả về lý do nếu không.</summary>
        public string? WhyCannotOpen() => IsOpen == true ? "đã mở" : OpenBlockReason();

        private bool InterlockOn => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "Interlock") != "false";

        /// <summary>Số khuôn nằm ngay dưới khuôn này (0 = không có).</summary>
        public int BelowNo => Config.GetInt("BelowNo", 0);

        /// <summary>Chế độ đóng/mở đang chọn (1 trong 3, chung cho mọi khuôn).</summary>
        public string OpenMode
        {
            get
            {
                string m = _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "OpenMode");
                return m == DeviceSchemas.OpenModeSides || m == DeviceSchemas.OpenModeSingle ? m : DeviceSchemas.OpenModeStacked;
            }
        }

        /// <summary>Bên A hoặc B của khuôn này (chế độ 2 bên).</summary>
        public string Side => Config.GetString("Side").Trim().ToUpperInvariant() == "B" ? "B" : "A";

        /// <summary>Khuôn có cảm biến báo có hàng không. Không có thì dùng bit 'robot đặt xong' thay cho CHECKSENSOR.</summary>
        public bool HasSensor => Config.GetString("HasSensor") != "false";

        /// <summary>Khuôn không cảm biến: robot đã báo đặt hàng vào (bit M740) kể từ lần mở gần nhất.</summary>
        public bool RobotPlaced { get; set; }

        private IEnumerable<DeviceViewModel> AllFixtures()
            => _owner.Devices.Where(d => d.Config.Type == DeviceType.Fixture && d.Enabled);

        /// <summary>Trả về lý do không được đóng, hoặc null nếu đóng được.</summary>
        private string? CloseBlockReason()
        {
            if (IsOpen == false) return $"{Name}: khuôn đang đóng rồi";
            if (!HasSensor)
                return RobotPlaced ? null : $"{Name}: khuôn không có cảm biến, chưa nhận tín hiệu robot đặt hàng xong, không được đóng";
            if (Slots.All(x => x.SampleText.Length == 0)) return $"{Name}: chưa biết có hàng không (kiểm sensor chưa được)";
            if (!Slots.Any(x => x.SampleText == "Có bản")) return $"{Name}: không có hàng, không được đóng";
            return null;
        }

        /// <summary>Trả về lý do không được mở, hoặc null nếu mở được. ignoreBelow: bỏ qua luật khuôn dưới (OPEN ALL xét riêng).</summary>
        private string? OpenBlockReason(bool ignoreBelow = false)
        {
            if (IsOpen == true) return $"{Name}: khuôn đang mở rồi";

            string? jobReason = _owner.Jobs.OpenBlockReason(FixtureNo);       // mã chưa có kết quả cuối thì không mở
            if (jobReason != null) return $"{Name}: {jobReason}";

            var busy = Slots.FirstOrDefault(x => x.State == SlotState.Busy);
            if (busy != null) return $"{Name}: {busy.Title} đang test, chưa được mở";

            // Khuôn kề trên / kề dưới đang lỗi mở: không mở khuôn này
            foreach (var d in AllFixtures())
            {
                if (d == this || !d.OpenFaulted) continue;
                bool neighbour = (BelowNo > 0 && d.FixtureNo == BelowNo) || (d.BelowNo > 0 && d.BelowNo == FixtureNo);
                if (neighbour) return $"{Name}: {d.Name} (khuôn {d.FixtureNo:00}) báo lỗi khi mở, khuôn kề trên / dưới không được mở";
            }

            string mode = OpenMode;
            if (mode != DeviceSchemas.OpenModeStacked)
            {
                // Chế độ 2 bên / 1 khuôn: trong phạm vi (cùng bên, hoặc cả hệ thống) chỉ 1 khuôn được mở
                foreach (var d in AllFixtures())
                {
                    if (d == this) continue;
                    if (mode == DeviceSchemas.OpenModeSides && d.Side != Side) continue;
                    string scope = mode == DeviceSchemas.OpenModeSides ? $"bên {Side}" : "hệ thống";
                    if (d.IsOpen == true) return $"{Name}: {d.Name} (khuôn {d.FixtureNo:00}) đang mở, mỗi {scope} chỉ được mở 1 khuôn";
                    if (d.IsOpen == null) return $"{Name}: chưa biết {d.Name} (khuôn {d.FixtureNo:00}) đang mở hay đóng, kiểm trạng thái trước";
                }
                return null;
            }

            if (!ignoreBelow && BelowNo > 0)
            {
                var below = AllFixtures().FirstOrDefault(d => d != this && d.FixtureNo == BelowNo);
                if (below != null)
                {
                    if (below.IsOpen == true) return $"{Name}: khuôn dưới ({below.Name}, khuôn {BelowNo:00}) đang mở, mở lên sẽ va chạm robot";
                    if (below.IsOpen == null) return $"{Name}: chưa biết khuôn dưới ({below.Name}) đang mở hay đóng, bấm 'Kiểm trạng thái' ở khuôn đó trước";
                }
            }
            return null;
        }

        private async Task<string?> CheckInterlockAsync(ITransport transport, FixtureCommand command)
        {
            switch (command)
            {
                case FixtureCommand.Open:
                    return OpenBlockReason();

                case FixtureCommand.Close:
                    if (HasSensor) await SendFixtureCommandAsync(transport, FixtureCommand.CheckSensor);   // lấy hiện trạng hàng trước khi đóng
                    return CloseBlockReason();

                case FixtureCommand.OpenAll:
                    {
                        if (OpenMode != DeviceSchemas.OpenModeStacked)
                            return "OPEN ALL không dùng được ở chế độ này (mỗi bên / toàn hệ thống chỉ mở 1 khuôn)";
                        foreach (var d in AllFixtures())
                        {
                            if (d.IsOpen == true) continue;
                            string? r = d.OpenBlockReason(ignoreBelow: true);
                            if (r != null) return r;
                            if (d.BelowNo > 0 && AllFixtures().Any(x => x != d && x.FixtureNo == d.BelowNo))
                                return $"OPEN ALL mở cùng lúc {d.Name} và khuôn dưới nó (khuôn {d.BelowNo:00}), sẽ va chạm robot; mở từng khuôn, khuôn dưới đóng trước";
                        }
                        return null;
                    }

                case FixtureCommand.CloseAll:
                    {
                        foreach (var d in AllFixtures())
                        {
                            if (d.IsOpen == false) continue;
                            if (d._owner.Manager.GetLink(d.Id) is not ITransport t || !t.IsConnected)
                                return $"{d.Name}: chưa kết nối, không kiểm được có hàng";
                            if (d.HasSensor) await d.SendFixtureCommandAsync(t, FixtureCommand.CheckSensor);
                            string? r = d.CloseBlockReason();
                            if (r != null) return r;
                        }
                        return null;
                    }
            }
            return null;
        }

        private void ApplyFixtureReply(FixtureCommand command, string reply, int ss, FixtureProtocol protocol)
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
                if (!ApplyLine(reply)) Message = $"Trả lời không khớp mẫu nào: {reply}";
                else Message = $"Nhận: {reply}";
                return;
            }

            switch (command)
            {
                case FixtureCommand.Open:
                case FixtureCommand.OpenAll:
                    if (r.Positive) SetOpen(true);
                    else
                    {
                        OpenFaulted = true;
                        FixtureStateText = "Lỗi khi mở";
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
            if (command == FixtureCommand.Close && !r.Positive) { /* đóng lỗi không khóa khuôn kề */ }

            string verdict = r.Positive ? "OK" : "LỖI";
            Message = r.Slots.Length > 0 ? $"{command}: {verdict} (slot: {r.Slots})" : $"{command}: {verdict} ({reply})";
        }

        /// <summary>Đọc trả lời CHECKSENSOR (YES_{SS} / NO_{SS}, có thể kèm trạng thái từng slot) rồi cập nhật slot và bit có bản.</summary>
        private void ApplySensorReply(string reply, int ss, FixtureProtocol protocol)
        {
            var r = protocol.InterpretSensor(reply, ss, Slots.Count);
            if (!r.Matched)
            {
                Message = ApplyLine(reply) ? $"Nhận: {reply}" : $"Trả lời không khớp mẫu nào: {reply}";
                return;
            }
            if (r.Slots == null)
            {
                Message = $"CHECKSENSOR: {r.Warning} ({reply})";
                return;
            }

            for (int i = 0; i < Slots.Count; i++) Slots[i].SampleText = r.Slots[i] ? "Có bản" : "Trống";
            int have = r.Slots.Count(x => x);
            SensorText = have == 0 ? "Không có hàng" : have == r.Slots.Length ? "Có hàng" : $"Có hàng {have}/{r.Slots.Length}";
            Message = $"CHECKSENSOR: {SensorText} ({reply})";
            _ = WriteSampleBitsAsync(r.Slots);
        }

        /// <summary>
        /// Đọc một dòng kết quả slot (ví dụ P_01_02) và cập nhật slot tương ứng nếu đúng số khuôn này.
        /// Trả về true nếu dòng khớp một mẫu kết quả.
        /// </summary>
        public bool ApplyLine(string line)
        {
            if (!Protocol.TryParseSlotResult(line, out int ss, out int nn, out var state)) return false;
            if (ss != FixtureNo) return false;

            RunOnUi(() =>
            {
                var slot = Slots.FirstOrDefault(x => x.Number == nn);
                if (slot != null) slot.State = state;

                // Khuôn không tự mở / đóng: đang test (BUSY) thì chắc chắn đang ĐÓNG
                if (state == SlotState.Busy)
                {
                    if (IsOpen != false) SetOpen(false);
                    if (Door != DoorSignal.Closed) _ = PublishDoorAsync(DoorSignal.Closed, "khuôn đang test");
                }
            });
            _owner.Jobs.OnSlotResult(FixtureNo, state);          // mã đang test ở khuôn này: cập nhật bước / trả mã nếu REPAIR
            // Kết quả test CHỈ LƯU, KHÔNG ghi PLC lúc này: khuôn còn đóng, mà PLC coi có mã kết quả là khuôn đã mở.
            // Mã kết quả được ghi khi app mở khuôn cho robot gắp ra (PublishDoorAsync(Results) sau OPEN_OK).
            return true;
        }

        /// <summary>Tín hiệu cửa khuôn app đã ghi thành công cho PLC gần nhất.</summary>
        public DoorSignal Door { get; private set; } = DoorSignal.Closed;

        /// <summary>
        /// Ghi tín hiệu cửa khuôn vào thanh ghi kết quả của MỌI slot (qua PLC nguồn của khuôn), đọc lại kiểm chứng.
        ///  - Closed : mã BUSY (mặc định 0) = robot không được vào.
        ///  - Empty  : mã EMPTY (mặc định 1) = khuôn mở, trống, robot bỏ hàng vào. Chỉ gọi SAU khi khuôn trả OPEN_OK.
        ///  - Results: mã kết quả từng slot (PASS / REPAIR / FAIL / NAN) = khuôn mở, robot gắp ra. Chỉ gọi SAU khi khuôn trả OPEN_OK.
        ///    Slot chưa có kết quả cuối (ví dụ đang tắt gửi START để thử) thì gửi mã NAN.
        /// Trả về null nếu ghi xong, ngược lại là lý do lỗi. Gọi trên luồng giao diện.
        /// </summary>
        public async Task<string?> PublishDoorAsync(DoorSignal door, string why)
        {
            try
            {
                var protocol = Protocol;
                int closed = protocol.PlcCode(SlotState.Busy) ?? 0;
                int empty = protocol.PlcCode(SlotState.Empty) ?? 1;
                int nan = protocol.PlcCode(SlotState.Nan) ?? 5;

                int CodeOf(SlotViewModel slot) => door switch
                {
                    DoorSignal.Empty => empty,
                    DoorSignal.Results => slot.State is SlotState.Pass or SlotState.Repair or SlotState.Fail or SlotState.Nan
                        ? protocol.PlcCode(slot.State) ?? nan
                        : nan,
                    _ => closed
                };

                var plc = _owner.Manager.PlcFor(Config);
                if (plc == null) return "chưa có PLC kết nối";

                var slots = Slots.ToList();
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
            => RunOnUi(() =>
            {
                Message = text;
                Log(text.Contains("lỗi", StringComparison.OrdinalIgnoreCase) || text.Contains("nhưng đọc lại") ? "LỖI" : "PLC", text);
            });

        private async Task WriteSlotResultToPlcAsync(int slotNumber, SlotState state)
        {
            try
            {
                int? code = Protocol.PlcCode(state);
                if (code == null) { ReportPlc($"Slot {slotNumber}: {state.ToString().ToUpperInvariant()} không có mã gửi PLC"); return; }

                var plc = _owner.Manager.PlcFor(Config);
                if (plc == null) { ReportPlc($"Slot {slotNumber}: chưa có PLC kết nối để ghi mã {code}"); return; }

                var addresses = SlotAddressing.Resolve(Config.GetString("ResultReg"), Slots.Count, out string? warning);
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

        /// <summary>Ghi cờ "có bản" của từng slot (1 = có bản) vào bit riêng của slot đó.</summary>
        private async Task WriteSampleBitsAsync(bool[] hasSample)
        {
            try
            {
                var plc = _owner.Manager.PlcFor(Config);
                if (plc == null) return;

                var addresses = SlotAddressing.Resolve(Config.GetString("HasSampleBit"), hasSample.Length, out _);
                for (int i = 0; i < addresses.Length; i++)
                {
                    if (addresses[i] == null) continue;
                    await plc.WriteBitAsync(addresses[i]!, hasSample[i]);
                    ReportPlc($"Slot {i + 1}: ghi bit có bản {addresses[i]} = {(hasSample[i] ? 1 : 0)}");
                }
            }
            catch (Exception ex)
            {
                ReportPlc("Lỗi ghi bit có bản: " + ex.Message);
            }
        }
    }
}
