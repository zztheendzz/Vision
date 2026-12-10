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
using Machine.Fixture;

namespace UI.Devices
{
    /// <summary>
    /// Phần khuôn test của DeviceViewModel: chỉ HIỂN THỊ và chuyển lệnh. Logic (lệnh, START, khóa an toàn, trả lời, báo PLC)
    /// nằm ở <see cref="Machine.Fixture.FixtureUnit"/>; ở đây giữ tên cũ để giao diện, bắt tay robot và hàng đợi mã gọi như trước.
    /// </summary>
    public partial class DeviceViewModel
    {
        // ---------- Khuôn test: nối với FixtureUnit ----------

        private FixtureUnit? _fixture;

        /// <summary>Khuôn test (logic) của thiết bị này; null nếu không phải khuôn.</summary>
        public FixtureUnit? FixtureUnit => _fixture;

        private FixtureUnit EnsureFixtureUnit()
        {
            if (_fixture != null) return _fixture;
            _fixture = new FixtureUnit(Config, _catalog, _owner.Manager,
                () => _owner.Devices.Where(d => d.Config.Type == DeviceType.Fixture && d.Enabled && d._fixture != null)
                                    .Select(d => d._fixture!).ToList(),
                no => _owner.Jobs.OpenBlockReason(no));
            _fixture.Changed += () => RunOnUi(SyncFromFixture);
            _fixture.Logged += Log;
            _fixture.SlotResult += (no, state) => _owner.Jobs.OnSlotResult(no, state);
            return _fixture;
        }

        private string _lastFixtureMessage = "";
        private bool _syncingSlots;

        /// <summary>Chép trạng thái của FixtureUnit lên các ô hiển thị. Chạy trên luồng giao diện.</summary>
        private void SyncFromFixture()
        {
            var u = _fixture;
            if (u == null) return;

            FixtureStateText = u.StateText;
            SensorText = u.SensorText;
            FixtureBusy = u.Busy;
            if (u.Message != _lastFixtureMessage)          // chỉ đè ô thông báo khi khuôn có thông báo mới
            {
                _lastFixtureMessage = u.Message;
                Message = u.Message;
            }

            _syncingSlots = true;
            try
            {
                for (int i = 0; i < Slots.Count && i < u.Slots.Count; i++)
                {
                    Slots[i].State = u.Slots[i].State;
                    Slots[i].SampleText = u.Slots[i].HasSample switch { true => "Có bản", false => "Trống", _ => "" };
                }
            }
            finally { _syncingSlots = false; }
        }

        /// <summary>Các slot của khuôn (hiển thị), tạo theo ô "Số slot" trong cấu hình.</summary>
        public ObservableCollection<SlotViewModel> Slots { get; } = new();

        [ObservableProperty] private string _fixtureStateText = "Chưa rõ";
        [ObservableProperty] private string _sensorText = "Chưa kiểm";
        [ObservableProperty] private bool _fixtureBusy;

        /// <summary>Khuôn đang mở (true), đóng (false) hoặc chưa biết (null). Khóa an toàn dựa vào đây.</summary>
        public bool? IsOpen => _fixture?.IsOpen;

        /// <summary>Lệnh mở khuôn báo lỗi / không trả lời (khóa khuôn kề trên / dưới).</summary>
        public bool OpenFaulted => _fixture?.OpenFaulted == true;

        /// <summary>Tín hiệu cửa khuôn app đã ghi thành công cho PLC gần nhất.</summary>
        public DoorSignal Door => _fixture?.Door ?? DoorSignal.Closed;

        /// <summary>Số khuôn dùng trong lệnh (SS).</summary>
        public int FixtureNo => Config.GetInt("FixtureNo", 1);

        public int BelowNo => Config.GetInt("BelowNo", 0);
        public string Side => _fixture?.Side ?? "A";
        public string OpenMode => _fixture?.OpenMode ?? DeviceSchemas.OpenModeStacked;
        public bool HasSensor => Config.GetString("HasSensor") != "false";

        /// <summary>Khuôn không cảm biến: robot đã báo đặt hàng vào (bit M740) kể từ lần mở gần nhất.</summary>
        public bool RobotPlaced
        {
            get => _fixture?.RobotPlaced == true;
            set { if (_fixture != null) _fixture.RobotPlaced = value; }
        }

        private bool _refreshingSlots;

        private void RebuildSlots()
        {
            OnPropertyChanged(nameof(FixtureNo));
            var unit = EnsureFixtureUnit();
            unit.SyncSlotCount();
            int count = unit.Slots.Count;

            // Giữ trạng thái các slot còn lại khi đổi số slot
            while (Slots.Count > count) Slots.RemoveAt(Slots.Count - 1);
            while (Slots.Count < count)
            {
                var slot = new SlotViewModel(Slots.Count + 1);
                slot.RegisterEdited += OnSlotRegisterEdited;
                slot.SendRequested += s => _ = SendSlotAsync(s);
                slot.PropertyChanged += (_, e) =>
                {
                    // Người dùng chọn kết quả trên giao diện: chép xuống FixtureUnit (để gửi tay / báo PLC dùng đúng kết quả)
                    if (e.PropertyName == nameof(SlotViewModel.State) && !_syncingSlots)
                        _fixture?.SetSlotState(slot.Number, slot.State);
                };
                Slots.Add(slot);
            }
            RefreshSlotRegisters();
            SyncFromFixture();
        }

        /// <summary>Mất kết nối khuôn: trạng thái chưa biết, báo PLC "không được vào".</summary>
        private void MarkFixtureLost() => _fixture?.MarkLost();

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
            await EnsureFixtureUnit().WriteSlotResultAsync(slot.Number, slot.State);
        }

        /// <summary>Đặt cùng một kết quả cho mọi slot của khuôn rồi gửi từng slot vào PLC.</summary>
        [RelayCommand]
        private async Task FixtureSendAllAsync()
        {
            var state = AllState;
            foreach (var slot in Slots.ToList())
            {
                slot.State = state;
                await EnsureFixtureUnit().WriteSlotResultAsync(slot.Number, state);
            }
            Message = $"Đã gửi {state.ToString().ToUpperInvariant()} cho {Slots.Count} slot";
        }

        [RelayCommand] private Task FixtureOpenAsync() => RunFixtureCommandAsync(FixtureCommand.Open);
        [RelayCommand] private Task FixtureCloseAsync() => RunFixtureCommandAsync(FixtureCommand.Close);
        [RelayCommand] private Task FixtureCheckSensorAsync() => RunFixtureCommandAsync(FixtureCommand.CheckSensor);
        [RelayCommand] private Task FixtureStateAsync() => RunFixtureCommandAsync(FixtureCommand.State);

        // ---------- Chuyển sang FixtureUnit (tên giữ như cũ) ----------

        /// <summary>Gửi một lệnh tới khuôn. automatic = true (chạy tự động): đi qua khóa an toàn.</summary>
        public Task RunFixtureCommandAsync(FixtureCommand command, bool automatic = false)
            => _fixture?.RunCommandAsync(command, automatic) ?? Task.CompletedTask;

        /// <summary>Gửi START:&lt;mã&gt; một lần, chờ START_OK. null = OK, ngược lại là lý do lỗi.</summary>
        public Task<string?> SendStartAsync(string code)
            => _fixture?.SendStartAsync(code) ?? Task.FromResult<string?>("không phải khuôn test");

        /// <summary>Dòng ở cổng nhận có phải trả lời lệnh của khuôn này không; khớp thì áp dụng.</summary>
        public bool TryApplyReply(string line) => _fixture?.TryApplyReply(line) == true;

        /// <summary>Dòng kết quả slot (P_01_02...) của khuôn này; khớp thì áp dụng.</summary>
        public bool ApplyLine(string line) => _fixture?.ApplyLine(line) == true;

        public Task<(bool? HasGoods, string? Error)> CheckGoodsAsync()
            => _fixture?.CheckGoodsAsync() ?? Task.FromResult<(bool?, string?)>((null, "không phải khuôn test"));

        public string? WhyCannotOpen() => _fixture?.WhyCannotOpen() ?? "không phải khuôn test";

        public Task<string?> PublishDoorAsync(DoorSignal door, string why)
            => _fixture?.PublishDoorAsync(door, why) ?? Task.FromResult<string?>("không phải khuôn test");
    }
}
