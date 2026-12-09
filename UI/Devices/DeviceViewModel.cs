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
    /// <summary>
    /// Một thiết bị trên giao diện: tên (đổi được), bật/tắt, PLC nguồn, các ô thuộc tính sinh từ schema,
    /// và trạng thái kết nối. Sửa là sửa thẳng vào DeviceConfig trong catalog; lưu file là việc của DeviceConfigViewModel.
    /// </summary>
    /// <summary>
    /// Tín hiệu cửa khuôn app đang báo cho PLC qua thanh ghi kết quả slot (D1001...). PLC / robot coi giá trị khác 0 là khuôn ĐANG MỞ, được vào.
    /// </summary>
    public enum DoorSignal
    {
        /// <summary>Không được vào (mã BUSY, mặc định 0): khuôn đóng, đang đóng, đang test hoặc chưa rõ.</summary>
        Closed,
        /// <summary>Khuôn mở, trống: robot vào bỏ hàng (mã EMPTY, mặc định 1).</summary>
        Empty,
        /// <summary>Khuôn mở, đã test xong: robot vào gắp ra (mã kết quả từng slot: PASS / REPAIR / FAIL / NAN).</summary>
        Results
    }

    public partial class DeviceViewModel : ViewModelBase, IDisposable
    {
        private readonly DeviceCatalog _catalog;
        private readonly DeviceConfigViewModel _owner;

        public DeviceConfig Config { get; }

        public IReadOnlyList<FieldViewModel> Fields { get; }

        /// <summary>
        /// Các ô hiện ở tab "Thông số". Camera: bỏ nhóm "Tinh chỉnh" (phơi sáng, gain, gamma...) vì đã chỉnh bằng thanh trượt ở tab "Thử nghiệm";
        /// giá trị vẫn lưu vào cấu hình qua các ô này.
        /// Ô địa chỉ bit / thanh ghi PLC không hiện ở đây: gom về cửa sổ Bảng tín hiệu PLC (AddressFields).
        /// </summary>
        public IReadOnlyList<FieldViewModel> EditorFields
            => Fields.Where(f => !f.IsAddress && (Config.Type != DeviceType.Camera || f.Def.Section != "Tinh chỉnh")).ToList();

        /// <summary>Các ô địa chỉ bit / thanh ghi PLC của thiết bị này (hiện ở cửa sổ Bảng tín hiệu PLC).</summary>
        public IReadOnlyList<FieldViewModel> AddressFields => Fields.Where(f => f.IsAddress).ToList();

        /// <summary>Tra ô theo khóa, để bảng khuôn test gắn từng cột: FieldMap[Ip].Text.</summary>
        public Dictionary<string, FieldViewModel> FieldMap { get; } = new();

        public DeviceViewModel(DeviceConfig config, DeviceCatalog catalog, DeviceConfigViewModel owner)
        {
            Config = config;
            _catalog = catalog;
            _owner = owner;

            var schema = DeviceSchemas.For(config.Type);
            Fields = schema.DeviceFields
                .Select(def => new FieldViewModel(
                    def,
                    () => config.GetString(def.Key),
                    v => config.Set(def.Key, v),
                    () =>
                    {
                        foreach (var f in Fields) f.RefreshVisibility();   // đổi Hãng / Kiểu truyền thông thì ẩn-hiện ô liên quan
                        OnPropertyChanged(nameof(Summary));
                        OnPropertyChanged(nameof(CanConnect));
                        OnPropertyChanged(nameof(IsSimulatedPlc));
                        if (Config.Type == DeviceType.Fixture) RebuildSlots();
                        _owner.MarkDirty();
                    },
                    config.GetString))
                .ToList();

            foreach (var f in Fields) FieldMap[f.Def.Key] = f;
            if (Config.Type == DeviceType.Fixture) RebuildSlots();

            if (IsCamera) BuildCameraParams();
        }

        public Guid Id => Config.Id;
        public DeviceType Type => Config.Type;
        public string TypeName => DeviceSchemas.For(Config.Type).DisplayName;
        public bool HasPlcSource => DeviceSchemas.For(Config.Type).HasPlcSource;
        public bool IsPlc => Config.Type == DeviceType.PLC;
        public bool IsCamera => Config.Type == DeviceType.Camera;
        public bool IsNotCamera => !IsCamera;
        public bool IsRobot => Config.Type == DeviceType.Robot;
        /// <summary>Có tab "Thử nghiệm" không (robot dùng tab "Điều khiển" riêng).</summary>
        public bool HasTestTab => IsPlc || IsCamera || CanSendText;
        /// <summary>PLC chạy chế độ Simulated (trong bộ nhớ): cho phép đặt bit bằng tay để thử luồng tự động.</summary>
        public bool IsSimulatedPlc => IsPlc && Config.GetString(DeviceSchemas.KeyMode) == DeviceSchemas.Simulated;
        /// <summary>Có ô "Gửi thử" chữ không (chỉ thiết bị nói chuyện bằng chữ qua TCP).</summary>
        public bool CanSendText => Config.Type is DeviceType.Fixture or DeviceType.PC;

        // ---------- Tên ----------

        [ObservableProperty] private string _nameError = "";

        /// <summary>Đổi tên. Tên rỗng hoặc trùng bị từ chối: giữ tên cũ và hiện lỗi.</summary>
        /// <summary>Danh sách chọn (PLC nguồn...) hiện tên thiết bị thay vì tên kiểu.</summary>
        public override string ToString() => Name;

        public string Name
        {
            get => Config.Name;
            set
            {
                string? error = _catalog.CheckName(Config, value);
                if (error != null)
                {
                    NameError = error;
                    // Báo thay đổi sau khi lượt cập nhật hiện tại xong, để ô nhập chắc chắn quay về tên cũ
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                        new Action(() => OnPropertyChanged(nameof(Name))));
                    return;
                }

                NameError = "";
                string newName = value.Trim();
                if (Config.Name == newName) return;
                Config.Name = newName;
                OnPropertyChanged(nameof(Name));
                _owner.MarkDirty();
            }
        }

        public bool Enabled
        {
            get => Config.Enabled;
            set
            {
                if (Config.Enabled == value) return;
                Config.Enabled = value;
                OnPropertyChanged(nameof(Enabled));
                OnPropertyChanged(nameof(Summary));
                if (!value) Disconnect();
                _owner.MarkDirty();
            }
        }

        // ---------- PLC nguồn ----------

        /// <summary>PLC đang được chọn làm nguồn (null: chưa chọn). Danh sách lựa chọn là _owner.Plcs.</summary>
        public DeviceViewModel? SourcePlc
        {
            get => Config.SourcePlcId is Guid id ? _owner.Plcs.FirstOrDefault(p => p.Id == id) : null;
            set
            {
                if (value?.Id == Config.SourcePlcId) return;
                Config.SourcePlcId = value?.Id;
                OnPropertyChanged(nameof(SourcePlc));
                _owner.MarkDirty();
            }
        }

        public void RefreshSourcePlc() => OnPropertyChanged(nameof(SourcePlc));

        /// <summary>Danh sách PLC để chọn (dùng cho ô "PLC nguồn" trong bảng khuôn test).</summary>
        public ObservableCollection<DeviceViewModel> PlcChoices => _owner.Plcs;

        // ---------- Trạng thái ----------

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(StatusText))]
        private bool _isConnected;

        [ObservableProperty] private string _message = "";
        [ObservableProperty] private string _testText = "";

        public string StatusText => IsConnected ? "Đã kết nối" : "Chưa kết nối";

        /// <summary>Một dòng tóm tắt cho thẻ trong tab Kết nối.</summary>
        public string Summary => DeviceFactory.Describe(_catalog, Config);

        /// <summary>Có đường kết nối TCP để bấm Kết nối không.</summary>
        public bool CanConnect => DeviceFactory.CanConnect(_catalog, Config);

        // ---------- Lệnh ----------

        [RelayCommand]
        private async Task ConnectAsync()
        {
            if (!Config.Enabled)
            {
                Message = "Thiết bị đang tắt: tick ô \"Bật\" ở trên rồi bấm Kết nối lại";
                return;
            }

            try
            {
                Message = "Đang kết nối...";
                string? description = await _owner.Manager.ConnectAsync(Config);

                if (description == null)
                {
                    IsConnected = false;
                    Message = "Thiết bị này không có gì để nối (thông số chưa đủ)";
                    return;
                }

                IsConnected = _owner.Manager.IsConnected(Id);
                Message = IsConnected ? $"Kết nối thành công ({description})" : "Không kết nối được";
                if (IsConnected) { _wantConnected = true; AttachCamera(); }
            }
            catch (Exception ex)
            {
                IsConnected = false;
                Message = "Lỗi: " + ex.Message;
            }
        }

        [RelayCommand]
        private void Disconnect()
        {
            _wantConnected = false;           // tự ngắt thì không tự nối lại
            DetachCamera();
            _owner.Manager.Disconnect(Id);
            IsConnected = false;
            Message = "Đã ngắt kết nối";
        }

        [RelayCommand]
        private async Task SendTestAsync()
        {
            if (_owner.Manager.GetLink(Id) is not ITransport transport || !transport.IsConnected)
            {
                Message = "Chưa kết nối hoặc thiết bị này không gửi chữ thô được";
                return;
            }

            try
            {
                await transport.SendAsync(TestText);
                Message = $"Đã gửi: {TestText}";
                if (Config.Type == DeviceType.Fixture) Log("GỬI", TestText);
            }
            catch (Exception ex)
            {
                Message = "Lỗi gửi: " + ex.Message;
                if (Config.Type == DeviceType.Fixture) Log("LỖI", ex.Message);
            }
        }

        // ---------- Tự nối lại ----------

        /// <summary>Thiết bị đã nối thành công và người dùng chưa bấm Ngắt: mất kết nối thì tự nối lại.</summary>
        private bool _wantConnected;
        private DateTime _lostAt = DateTime.MinValue;
        private DateTime _lastAttempt = DateTime.MinValue;
        private bool _reconnecting;

        /// <summary>
        /// Gọi định kỳ: thiết bị mất kết nối quá "Tự nối lại sau" giây thì thử nối lại; chưa được thì thử tiếp sau cùng khoảng đó.
        /// </summary>
        public async Task AutoReconnectAsync()
        {
            if (!_wantConnected || IsConnected || _reconnecting || !Config.Enabled || Config.Type == DeviceType.PC) return;

            string raw = _catalog.GetGroupValueOrDefault(Config.Type, DeviceSchemas.KeyReconnectSec);
            int seconds = int.TryParse(raw, out int v) ? v : 5;
            if (seconds <= 0) return;

            var since = _lostAt > _lastAttempt ? _lostAt : _lastAttempt;
            if ((DateTime.Now - since).TotalSeconds < seconds) return;

            _lastAttempt = DateTime.Now;
            _reconnecting = true;
            try
            {
                await ConnectAsync();
                _owner.StatusMessage = IsConnected ? $"{Name} đã tự nối lại" : $"{Name}: tự nối lại chưa được, sẽ thử lại sau {seconds} giây";
            }
            finally { _reconnecting = false; }
        }

        /// <summary>Được gọi định kỳ để phát hiện thiết bị tự ngắt kết nối.</summary>
        public void RefreshStatus()
        {
            bool alive = _owner.Manager.IsConnected(Id);
            if (alive == IsConnected) return;

            IsConnected = alive;
            if (!alive)
            {
                _lostAt = DateTime.Now;
                DetachCamera();
                string why = _owner.Manager.LostReason(Id);
                Message = why.Length > 0 ? "Mất kết nối: " + why : "Mất kết nối";
                if (Config.Type == DeviceType.Fixture)
                {
                    IsOpen = null;
                    _ = PublishDoorAsync(DoorSignal.Closed, "mất kết nối khuôn");     // robot không vào khuôn app không điều khiển được
                    SensorText = "MẤT KẾT NỐI";
                    FixtureStateText = "Mất kết nối";
                    Log("LỖI", $"MẤT KẾT NỐI {Name}: đường truyền bị ngắt");
                    _owner.StatusMessage = $"Mất kết nối {Name}";
                }
            }
        }

        public void Dispose()
        {
            StopJog();
            DetachCamera();
            _owner.Manager.Disconnect(Id);
        }

        /// <summary>
        /// Thoát app: dừng nhích, TRẢ quyền điều khiển robot (OperationEnabled = false) và ghi bit quyền = 1 cho PLC.
        /// Phải gọi TRƯỚC khi ngắt PLC. Mỗi bước có giới hạn 2 giây để thoát app không bị treo khi mất kết nối.
        /// </summary>
        public async Task ReleaseOnExitAsync()
        {
            if (Config.Type != DeviceType.Robot) return;
            StopJog();

            if (_owner.Manager.GetLink(Id) is IRobotDriver robot && robot.IsConnected)
            {
                try { await robot.ReleaseControlAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception) { /* không trả được thì vẫn đi tiếp để ghi bit cho PLC */ }
            }

            try { await WriteAuthorityAsync(plcControls: true).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception) { /* PLC đã mất kết nối */ }
        }

        // ---------- PLC: đọc thử ----------

        [ObservableProperty] private string _readAddress = "M1";

        [RelayCommand]
        private async Task ReadBitAsync()
        {
            if (!TryGetPlc(out var plc, out string address)) return;
            try
            {
                bool value = await plc.ReadBitAsync(address);
                Message = $"Đọc bit {address} = {(value ? 1 : 0)}";
            }
            catch (Exception ex)
            {
                Message = $"Đọc bit {address} lỗi: {ex.Message}";
            }
        }

        [RelayCommand]
        private async Task ReadWordAsync()
        {
            if (!TryGetPlc(out var plc, out string address)) return;
            try
            {
                short value = await plc.ReadWordAsync(address);
                Message = $"Đọc thanh ghi {address} = {value}";
            }
            catch (Exception ex)
            {
                Message = $"Đọc thanh ghi {address} lỗi: {ex.Message}";
            }
        }

        [RelayCommand]
        private Task WriteBitOnAsync() => WriteSimulatedBitAsync(true);

        [RelayCommand]
        private Task WriteBitOffAsync() => WriteSimulatedBitAsync(false);

        // Chỉ cho ghi vào PLC giả lập: ghi vào PLC thật từ ô thử có thể làm máy chạy ngoài ý muốn
        private async Task WriteSimulatedBitAsync(bool value)
        {
            if (!IsSimulatedPlc) { Message = "Chỉ ghi thử được với PLC chế độ Simulated"; return; }
            if (!TryGetPlc(out var plc, out string address)) return;
            try
            {
                await plc.WriteBitAsync(address, value);
                Message = $"Đã ghi bit {address} = {(value ? 1 : 0)}";
            }
            catch (Exception ex)
            {
                Message = $"Ghi bit {address} lỗi: {ex.Message}";
            }
        }

        private bool TryGetPlc(out IPlcDriver plc, out string address)
        {
            plc = null!;
            address = (ReadAddress ?? "").Trim();

            if (_owner.Manager.GetLink(Id) is not IPlcDriver driver || !driver.IsConnected)
            {
                Message = "Chưa kết nối PLC";
                return false;
            }
            if (address.Length == 0)
            {
                Message = "Nhập địa chỉ cần đọc, ví dụ M1 hoặc D100";
                return false;
            }
            plc = driver;
            return true;
        }

        // ---------- Robot: danh sách điểm, chọn điểm cần bù ----------

        [ObservableProperty] private string? _selectedPoint;
        public ObservableCollection<string> RobotPoints { get; } = new();

        partial void OnSelectedPointChanged(string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            var field = Fields.FirstOrDefault(f => f.Def.Key == "TargetPoint");
            if (field != null) field.Text = value;          // ghi vào cấu hình + đánh dấu đã sửa
        }

        private bool TryGetRobot(out IRobotDriver robot)
        {
            robot = null!;
            if (_owner.Manager.GetLink(Id) is not IRobotDriver driver || !driver.IsConnected)
            {
                Message = "Chưa kết nối robot";
                return false;
            }
            robot = driver;
            return true;
        }

        // Điều khiển robot: chiếm/trả quyền, dừng + reset, servo
        private async Task ControlAsync(Func<IRobotDriver, Task<RobotReply>> action)
        {
            if (!TryGetRobot(out var robot)) return;
            var reply = await action(robot);
            Message = reply.Accepted ? reply.Raw : reply.Error ?? "Lệnh điều khiển thất bại";
        }

        // ---------- Quyền điều khiển robot giữa PLC và app ----------
        // Một bit trên PLC nguồn (mặc định M305): 1 = PLC điều khiển robot, 0 = app điều khiển robot.

        private string AuthorityBit => Config.GetString("IoEnaBit").Trim();

        /// <summary>Ghi bit quyền (false = app giữ quyền, true = trả PLC). Không có PLC nguồn / chưa đặt địa chỉ thì bỏ qua.</summary>
        private async Task<string?> WriteAuthorityAsync(bool plcControls)
        {
            string bit = AuthorityBit;
            var plc = _owner.Manager.PlcFor(Config);
            if (bit.Length == 0 || plc == null) return null;
            try
            {
                await plc.WriteBitAsync(bit, plcControls);
                return $"bit quyền {bit} = {(plcControls ? 1 : 0)} ({(plcControls ? "PLC" : "app")} điều khiển)";
            }
            catch (Exception ex) { return $"không ghi được bit quyền {bit}: {ex.Message}"; }
        }

        /// <summary>Trước khi app điều khiển robot: nếu PLC đang giữ quyền (bit = 1) thì từ chối. Không có PLC / không đặt bit thì cho qua.</summary>
        private async Task<bool> EnsureAppControlAsync()
        {
            string bit = AuthorityBit;
            var plc = _owner.Manager.PlcFor(Config);
            if (bit.Length == 0 || plc == null) return true;
            try
            {
                if (!await plc.ReadBitAsync(bit)) return true;
                Message = $"PLC đang điều khiển robot ({bit} = 1). Bấm 'Chiếm quyền' để app điều khiển";
                return false;
            }
            catch (Exception ex)
            {
                Message = $"Không đọc được bit quyền {bit}: {ex.Message}";
                return false;
            }
        }

        [RelayCommand]
        private async Task TakeControlAsync()
        {
            await ControlAsync(r => r.TakeControlAsync(stopAndReset: true));
            string? note = await WriteAuthorityAsync(plcControls: false);
            if (note != null) Message += "; " + note;
        }

        [RelayCommand]
        private async Task ReleaseControlAsync()
        {
            await ControlAsync(r => r.ReleaseControlAsync());
            string? note = await WriteAuthorityAsync(plcControls: true);
            if (note != null) Message += "; " + note;
        }
        [RelayCommand] private Task StopAndResetAsync() => ControlAsync(r => r.StopAndResetAsync());
        [RelayCommand] private Task ServoOnAsync() => ControlAsync(r => r.SetServoAsync(true));
        [RelayCommand] private Task ServoOffAsync() => ControlAsync(r => r.SetServoAsync(false));

        // Điều khiển thủ công: nhích X, Y, Z, Rz theo bước đã chọn
        public double[] JogStepsMm { get; } = { 0.1, 0.5, 1, 5, 10, 20 };
        public double[] JogStepsDeg { get; } = { 0.1, 0.5, 1, 5, 10 };
        [ObservableProperty] private double _jogStepMm = 1;
        [ObservableProperty] private double _jogStepDeg = 1;
        [ObservableProperty] private int _speedPercent = 10;
        [ObservableProperty] private string _positionText = "";

        // Điều khiển theo tọa độ: nhập X, Y, Z, A, B, C rồi di chuyển tới đó
        [ObservableProperty] private double _targetX;
        [ObservableProperty] private double _targetY;
        [ObservableProperty] private double _targetZ;
        [ObservableProperty] private double _targetA;
        [ObservableProperty] private double _targetB;
        [ObservableProperty] private double _targetC;
        [ObservableProperty] private bool _moveLinear = true;
        private int _targetFlag1 = 7, _targetFlag2;      // cờ cấu hình lấy từ vị trí/điểm đã điền, tay robot không đổi tư thế
        private bool _targetFilled;                       // đã điền các ô từ robot chưa (tránh đi tới Z = 0 do chưa nhập)

        private async Task<bool> FillTargetFromCurrentAsync(IRobotDriver robot)
        {
            var r = await robot.GetCurrentPointAsync();
            if (!r.Ok) { Message = "Đọc vị trí hiện tại lỗi: " + r.Error; return false; }

            TargetX = r.Point.X; TargetY = r.Point.Y; TargetZ = r.Point.Z;
            TargetA = r.Point.A; TargetB = r.Point.B; TargetC = r.Point.C;
            _targetFlag1 = r.Point.Flag1; _targetFlag2 = r.Point.Flag2;
            _targetFilled = true;
            // Hiện cả chữ gốc robot trả về để đối chiếu cờ khi gặp lỗi 2810 (cờ tư thế không khớp)
            string rawText = await robot.GetPositionTextAsync();
            PositionText = $"{r.Point}\nLệnh sẽ gửi: {r.Point.ToMelfa()}\nChữ gốc từ robot: {rawText}";
            return true;
        }

        /// <summary>Điền các ô tọa độ bằng vị trí hiện tại của robot (rồi sửa lại số cần đổi).</summary>
        [RelayCommand]
        private async Task FillCurrentPositionAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            if (await FillTargetFromCurrentAsync(robot))
                Message = "Đã điền vị trí hiện tại, sửa số cần đổi rồi bấm Di chuyển";
        }

        [RelayCommand]
        private async Task MoveToCoordinatesAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            if (!await EnsureAppControlAsync()) return;

            // Chưa điền các ô từ robot thì điền sẵn rồi dừng, để không gửi nhầm đích Z = 0
            // Người dùng tự gõ số vào các ô thì coi như đã nhập (cờ giữ mặc định 7,0 nếu chưa điền từ robot)
            bool typed = TargetX != 0 || TargetY != 0 || TargetZ != 0 || TargetA != 0 || TargetB != 0 || TargetC != 0;
            if (!_targetFilled && !typed)
            {
                if (await FillTargetFromCurrentAsync(robot))
                    Message = "Các ô chưa có số: đã điền vị trí hiện tại. Sửa số cần đổi rồi bấm Di chuyển lại";
                return;
            }

            var target = new RobotPoint(TargetX, TargetY, TargetZ, TargetA, TargetB, TargetC, _targetFlag1, _targetFlag2);
            string how = MoveLinear ? "đường thẳng (MVS)" : "nội suy khớp (MOV, đường đi có thể cong)";
            if (!_owner.Dialogs.Confirm($"Robot sẽ chuyển động thật tới:\n{target}\nKiểu: {how}\nTốc độ: {SpeedPercent}%\n\nChắc chắn vùng làm việc trống và tay đang gần nút dừng khẩn?"))
                return;

            var speed = await robot.SetSpeedAsync(SpeedPercent);
            if (!speed.Accepted) { Message = speed.Error ?? "Không đặt được tốc độ"; return; }

            var reply = await robot.MoveToAsync(target, MoveLinear);
            Message = reply.Accepted ? reply.Raw : reply.Error ?? "Lệnh di chuyển thất bại";
            if (reply.Accepted)
            {
                await Task.Delay(600);
                PositionText = await robot.GetPositionTextAsync();
            }
        }

        /// <summary>Đi tới điểm đã chọn trong danh sách điểm của chương trình (điểm đã dạy sẵn).</summary>
        [RelayCommand]
        private async Task GoToPointAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            if (!await EnsureAppControlAsync()) return;
            string name = (SelectedPoint ?? "").Trim();
            if (name.Length == 0) { Message = "Chọn một điểm trong danh sách trước (bấm 'Đọc danh sách điểm')"; return; }

            var read = await robot.ReadPointAsync(name);
            if (!read.Ok) { Message = $"Đọc điểm {name} lỗi: {read.Error}"; return; }

            string distanceText = "";
            var now = await robot.GetCurrentPointAsync();
            if (now.Ok)
            {
                double dx = read.Point.X - now.Point.X, dy = read.Point.Y - now.Point.Y, dz = read.Point.Z - now.Point.Z;
                distanceText = $"\nCách vị trí hiện tại: {Math.Sqrt(dx * dx + dy * dy + dz * dz):0.#} mm";
            }

            string how = MoveLinear ? "đường thẳng (MVS)" : "nội suy khớp (MOV, đường đi có thể cong)";
            if (!_owner.Dialogs.Confirm(
                    $"Robot sẽ chuyển động thật tới điểm {name}:\n{read.Point}{distanceText}\nKiểu: {how}\nTốc độ: {SpeedPercent}%\n\nChắc chắn vùng làm việc trống và tay đang gần nút dừng khẩn?"))
                return;

            var speed = await robot.SetSpeedAsync(SpeedPercent);
            if (!speed.Accepted) { Message = speed.Error ?? "Không đặt được tốc độ"; return; }

            // Điểm đã dạy sẵn: không áp giới hạn khoảng cách (đã xác nhận ở trên)
            var reply = await robot.MoveToAsync(read.Point, MoveLinear, enforceDistanceLimit: false);
            Message = reply.Accepted ? $"Đi tới {name}: {reply.Raw}" : reply.Error ?? "Lệnh di chuyển thất bại";
            if (reply.Accepted)
            {
                await Task.Delay(600);
                PositionText = await robot.GetPositionTextAsync();
            }
        }

        /// <summary>Điền tọa độ của điểm đã chọn vào các ô "Di chuyển tới tọa độ" để xem hoặc sửa trước khi đi.</summary>
        [RelayCommand]
        private async Task FillFromPointAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            string name = (SelectedPoint ?? "").Trim();
            if (name.Length == 0) { Message = "Chọn một điểm trong danh sách trước"; return; }

            var read = await robot.ReadPointAsync(name);
            if (!read.Ok) { Message = $"Đọc điểm {name} lỗi: {read.Error}"; return; }

            TargetX = read.Point.X; TargetY = read.Point.Y; TargetZ = read.Point.Z;
            TargetA = read.Point.A; TargetB = read.Point.B; TargetC = read.Point.C;
            _targetFlag1 = read.Point.Flag1; _targetFlag2 = read.Point.Flag2;
            _targetFilled = true;
            Message = $"Đã điền tọa độ của {name} vào các ô, sửa nếu cần rồi bấm Di chuyển";
        }

        // Gửi thử độ lệch theo cách đã chọn (điểm trung gian hoặc gói tin) để kiểm tra phía robot nhận đúng
        [ObservableProperty] private double _testDx = 1;
        [ObservableProperty] private double _testDy;
        [ObservableProperty] private double _testDrz;



        // ---------- Nhích liên tục: giữ nút để chạy, thả nút thì dừng ----------

        [ObservableProperty] private int _jogRepeatMs = 150;
        private CancellationTokenSource? _jogCts;

        /// <summary>
        /// Bắt đầu nhích theo trục: axis "X+", "X-", "Y+", "Y-", "Z+", "Z-", "R+", "R-" (R = xoay Rz).
        /// Bấm nhanh = một bước; giữ nút quá 0,35 s thì lặp liên tục mỗi "Lặp (ms)" cho đến khi gọi StopJog (thả nút).
        /// </summary>
        public void StartJog(string? axis)
        {
            StopJog();
            if (string.IsNullOrEmpty(axis) || axis.Length != 2) return;
            var cts = new CancellationTokenSource();
            _jogCts = cts;
            _ = JogLoopAsync(axis, cts.Token);
        }

        /// <summary>Dừng nhích (thả nút, mất focus, đóng cửa sổ). Gọi nhiều lần cũng an toàn.</summary>
        public void StopJog()
        {
            var cts = _jogCts;
            _jogCts = null;
            try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task JogLoopAsync(string axis, CancellationToken ct)
        {
            IRobotDriver? robot = null;
            try
            {
                if (!TryGetRobot(out var r)) return;
                robot = r;
                if (!await EnsureAppControlAsync()) return;

                double sign = axis[1] == '-' ? -1 : 1;
                double dx = 0, dy = 0, dz = 0, drz = 0;
                switch (char.ToUpperInvariant(axis[0]))
                {
                    case 'X': dx = sign * JogStepMm; break;
                    case 'Y': dy = sign * JogStepMm; break;
                    case 'Z': dz = sign * JogStepMm; break;
                    case 'R': drz = sign * JogStepDeg; break;
                    default: return;
                }

                // Đặt tốc độ một lần (mặc định 10 %), không đặt lại ở mỗi bước để chuyển động liền mạch
                var speed = await robot.SetSpeedAsync(SpeedPercent);
                if (!speed.Accepted) { Message = speed.Error ?? "Không đặt được tốc độ"; return; }

                int repeatMs = Math.Clamp(JogRepeatMs, 50, 2000);
                int wait = 350;                                  // lần đầu chờ xem người dùng có giữ nút không
                while (!ct.IsCancellationRequested)
                {
                    var reply = await robot.MoveRelativeAsync(dx, dy, dz, drz);
                    if (!reply.Accepted) { Message = reply.Error ?? "Lệnh di chuyển thất bại"; return; }
                    Message = reply.Raw;

                    await Task.Delay(wait, ct);
                    wait = repeatMs;
                }
            }
            catch (OperationCanceledException)
            {
                // Thả nút: bình thường
            }
            catch (Exception ex)
            {
                Message = "Lỗi nhích robot: " + ex.Message;
            }
            finally
            {
                // Robot cần chút thời gian để dừng hẳn rồi mới đọc vị trí cuối
                if (robot != null)
                {
                    try { await Task.Delay(400); PositionText = await robot.GetPositionTextAsync(); }
                    catch (Exception) { /* mất kết nối: bỏ qua */ }
                }
            }
        }

        [RelayCommand]
        private async Task RefreshPositionAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            PositionText = await robot.GetPositionTextAsync();
        }

        [RelayCommand]
        private async Task ApplySpeedAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            var reply = await robot.SetSpeedAsync(SpeedPercent);
            Message = reply.Accepted ? reply.Raw : reply.Error ?? "Không đặt được tốc độ";
        }

        [RelayCommand]
        private async Task ReadPointListAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            Message = "Đang đọc danh sách điểm từ robot...";
            try
            {
                var names = await robot.ListPointsAsync();
                RobotPoints.Clear();
                foreach (var n in names) RobotPoints.Add(n);

                // Giữ điểm đã chọn trước đó nếu vẫn còn trong danh sách
                string current = Config.GetString("TargetPoint");
                SelectedPoint = names.Contains(current) ? current : null;
                Message = $"Thấy {names.Count} điểm. Chọn điểm cần bù trong danh sách.";
            }
            catch (Exception ex)
            {
                Message = $"Đọc danh sách điểm lỗi: {ex.Message}";
            }
        }

        /// <summary>Thử đường ghi điểm an toàn: đọc điểm rồi ghi lại đúng giá trị đó (điểm không đổi). Thành công nghĩa là ghi điểm hoạt động.</summary>
        [RelayCommand]
        private async Task WritePointBackAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            string name = (SelectedPoint ?? Config.GetString("TargetPoint")).Trim();
            if (name.Length == 0) { Message = "Chọn một điểm trước"; return; }

            var read = await robot.ReadPointAsync(name);
            if (!read.Ok) { Message = $"Đọc điểm {name} lỗi: {read.Error}"; return; }

            var write = await robot.WritePointAsync(name, read.Point);
            Message = write.Accepted
                ? $"Ghi lại {name} thành công ({read.Point.ToMelfa()}), điểm không đổi"
                : $"Ghi điểm {name} lỗi: {write.Error}";
        }

        [RelayCommand]
        private async Task ShowPointAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            string name = SelectedPoint ?? Config.GetString("TargetPoint");
            if (string.IsNullOrWhiteSpace(name)) { Message = "Chọn một điểm trước"; return; }

            var reply = await robot.ReadPointAsync(name.Trim());
            Message = reply.Ok ? $"{name} = {reply.Point}" : $"Đọc điểm {name} lỗi: {reply.Error}";
        }

        // ---------- Camera: quét, xem trực tiếp, chụp ----------

        /// <summary>Ảnh đang xem trước. Ảnh thuộc về ViewModel này: nó tự Dispose khi thay ảnh mới hoặc ngắt kết nối.</summary>
        [ObservableProperty] private ImageDisplay _preview = ImageDisplay.Empty;
        [ObservableProperty] private bool _isLive;
        [ObservableProperty] private HalconCamera.FoundCamera? _selectedFound;

        public ObservableCollection<HalconCamera.FoundCamera> FoundCameras { get; } = new();

        private HalconCamera? _camera;
        private int _framePending;     // 1 = giao diện còn đang vẽ ảnh trước, bỏ khung mới để không dồn hàng đợi
        private int _frameCount;

        partial void OnSelectedFoundChanged(HalconCamera.FoundCamera? value)
        {
            if (value == null) return;
            var field = Fields.FirstOrDefault(f => f.Def.Key == "DeviceId");
            if (field != null) field.Text = value.Id;         // ghi vào cấu hình + đánh dấu đã sửa
        }

        [RelayCommand]
        private async Task ScanCamerasAsync()
        {
            Message = "Đang quét camera...";
            var (list, error) = await Task.Run(() =>
            {
                var l = HalconCamera.ScanCameraInfos(out string? e);
                return (l, e);
            });

            FoundCameras.Clear();
            foreach (var cam in list) FoundCameras.Add(cam);
            SelectedFound = list.FirstOrDefault(c => c.Id == Config.GetString("DeviceId"));
            Message = error ?? (list.Count == 0 ? "Không thấy camera nào" : $"Thấy {list.Count} camera");
        }

        private void AttachCamera()
        {
            if (!IsCamera) return;
            DetachCamera();
            _camera = _owner.Manager.GetLink(Id) as HalconCamera;
            if (_camera == null) return;
            _camera.OnImageGrabbed += OnFrame;
            _camera.OnError += OnCameraError;
            _ = ReadCameraParamsAsync();               // nạp khoảng giá trị và giá trị thật của camera vào thanh trượt
        }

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

        private void Log(string kind, string text)
        {
            if (_quietPoll && kind != "LỖI") return;          // kiểm tra định kỳ: chỉ ghi nhật ký khi có lỗi
            _owner.AddFixtureLog(Name, kind, text);
        }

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

        // ---------- Camera: chỉnh thông số ảnh / camera khi xem trực tiếp ----------

        /// <summary>Các thông số chỉnh bằng thanh trượt. Tên theo camera GenICam; camera không có thì ô bị khóa.</summary>
        public ObservableCollection<CameraParamViewModel> CameraParams { get; } = new();

        private CameraParamViewModel? _exposureParam;
        private CameraParamViewModel? _gainParam;

        private void BuildCameraParams()
        {
            _exposureParam = new CameraParamViewModel("ExposureTime", "Phơi sáng", "µs",
                v => _camera?.SetNumericParam("ExposureTime", v, integer: false, "Phơi sáng") ?? false);
            _gainParam = new CameraParamViewModel("Gain", "Gain", "",
                v => _camera?.SetNumericParam("Gain", v, integer: false, "Gain") ?? false);
            var gamma = new CameraParamViewModel("Gamma", "Gamma", "",
                v => _camera?.SetNumericParam("Gamma", v, integer: true, "Gamma") ?? false);
            var contrast = new CameraParamViewModel("Contrast", "Tương phản", "",
                v => _camera?.SetNumericParam("Contrast", v, integer: true, "Tương phản") ?? false);
            var fps = new CameraParamViewModel("AcquisitionFrameRate", "Tốc độ khung hình", "fps",
                v => _camera?.SetFrameRate(v) ?? false);

            // Mỗi lần chỉnh xong thì ghi vào cấu hình và lưu luôn, để mở lại app vẫn còn
            foreach (var (param, key) in new[] { (_exposureParam, "Exposure"), (_gainParam, "Gain"), (gamma, "CamGamma"), (contrast, "CamContrast"), (fps, "CamFrameRate") })
            {
                CameraParams.Add(param);
                string k = key;
                param.Applied += v => PersistCameraParam(k, v);
            }
        }

        private void PersistCameraParam(string key, double value)
        {
            var field = Fields.FirstOrDefault(f => f.Def.Key == key);
            if (field == null) return;
            field.Text = value.ToString("0.###", CultureInfo.InvariantCulture);   // đánh dấu đã sửa
            _owner.TrySaveQuietly();
        }

        /// <summary>Đọc lại khoảng giá trị và giá trị hiện tại của từng thông số từ camera.</summary>
        [RelayCommand]
        private async Task ReadCameraParamsAsync()
        {
            var camera = _camera;
            if (camera == null || !camera.IsConnected) { Message = "Chưa kết nối camera"; return; }

            var items = CameraParams.ToList();
            var results = await Task.Run(() => items.Select(p =>
            {
                bool ok = camera.TryReadNumericParam(p.HalconName, out double current, out double min, out double max);
                return (Param: p, Ok: ok, Current: current, Min: min, Max: max);
            }).ToList());

            foreach (var r in results) r.Param.Load(r.Ok, r.Current, r.Min, r.Max);

            int count = results.Count(r => r.Ok);
            Message = count == 0
                ? "Camera không trả về khoảng giá trị của thông số nào"
                : $"Đọc được {count}/{results.Count} thông số của camera";
        }

        /// <summary>Ghi cả 5 thông số hiện tại vào cấu hình rồi lưu (thanh trượt cũng tự ghi mỗi lần chỉnh).</summary>
        [RelayCommand]
        private void SaveCameraParamsToConfig()
        {
            int saved = 0;
            var keys = new[] { "Exposure", "Gain", "CamGamma", "CamContrast", "CamFrameRate" };
            for (int i = 0; i < CameraParams.Count && i < keys.Length; i++)
            {
                var param = CameraParams[i];
                if (!param.IsSupported) continue;
                var field = Fields.FirstOrDefault(f => f.Def.Key == keys[i]);
                if (field == null) continue;
                field.Text = param.Value.ToString("0.###", CultureInfo.InvariantCulture);
                saved++;
            }

            if (saved == 0) { Message = "Chưa có giá trị để ghi (camera chưa kết nối hoặc không báo khoảng giá trị)"; return; }
            Message = _owner.TrySaveQuietly()
                ? $"Đã lưu {saved} thông số camera vào cấu hình"
                : "Đã ghi vào cấu hình nhưng chưa lưu được (còn ô cấu hình sai). Bấm Lưu cấu hình sau khi sửa.";
        }

        private void DetachCamera()
        {
            if (_camera != null)
            {
                _camera.OnImageGrabbed -= OnFrame;
                _camera.OnError -= OnCameraError;
                try { _camera.StopGrabbing(); } catch { }
                _camera = null;
            }
            SetLive(false);
            ClearPreview();
            RunOnUi(() => { foreach (var p in CameraParams) p.Load(false, 0, 0, 0); });
        }

        private void SetLive(bool live)
        {
            void Apply() => IsLive = live;
            RunOnUi(Apply);
        }

        private static void RunOnUi(Action action)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(action);
        }

        private void OnCameraError(object? sender, string message) => RunOnUi(() => Message = message);

        // Chạy trên luồng chụp của camera. Người nhận sự kiện phải Dispose ảnh.
        private void OnFrame(object? sender, HObject frame)
        {
            if (Interlocked.Exchange(ref _framePending, 1) == 1)
            {
                frame.Dispose();                           // giao diện chưa kịp vẽ khung trước: bỏ khung này
                return;
            }

            HImage image;
            try { image = new HImage(frame); }
            catch { frame.Dispose(); Interlocked.Exchange(ref _framePending, 0); return; }
            frame.Dispose();

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                image.Dispose();
                Interlocked.Exchange(ref _framePending, 0);
                return;
            }

            dispatcher.BeginInvoke(new Action(() =>
            {
                var old = Preview.Image;
                _frameCount++;
                Preview = new ImageDisplay(image, Array.Empty<HObject>(), $"khung {_frameCount}");
                old?.Dispose();                            // khung cũ đã được thay, an toàn để giải phóng
                Interlocked.Exchange(ref _framePending, 0);
            }));
        }

        private void ClearPreview()
        {
            RunOnUi(() =>
            {
                var old = Preview.Image;
                Preview = ImageDisplay.Empty;              // đặt lại trước, rồi mới giải phóng ảnh
                old?.Dispose();
                _frameCount = 0;
                Interlocked.Exchange(ref _framePending, 0);
            });
        }

        [RelayCommand]
        private void ToggleLive()
        {
            if (_camera == null || !_camera.IsConnected) { Message = "Chưa kết nối camera"; return; }

            if (IsLive)
            {
                _camera.StopGrabbing();
                IsLive = false;
                RestoreTestTrigger();
                Message = "Đã dừng xem trực tiếp";
                return;
            }

            _camera.StartGrabbing();
            IsLive = true;
            Message = Config.GetString("Trigger") == "Liên tục"
                ? "Đang xem trực tiếp"
                : "Đang chờ trigger: bấm Chụp để lấy ảnh (Software) hoặc cấp tín hiệu (Hardware)";
        }

        // Thử chụp hardware: tạm chuyển camera sang Hardware (kể cả khi cấu hình đang Liên tục/Software); dừng xem thì trả về kiểu đã cấu hình
        private bool _testTriggerChanged;

        private void RestoreTestTrigger()
        {
            if (!_testTriggerChanged || _camera == null) return;
            _testTriggerChanged = false;
            if (_camera.IsConnected) _camera.SetTriggerMode(Config.GetString("Trigger"));
        }

        [RelayCommand]
        private void SnapHardware()
        {
            if (_camera == null || !_camera.IsConnected) { Message = "Chưa kết nối camera"; return; }

            if (IsLive) { _camera.StopGrabbing(); IsLive = false; }   // đang chụp thì camera khóa không cho đổi trigger

            string cfgMode = Config.GetString("Trigger");
            string cfgLine = Config.GetString("TriggerLine");
            _camera.HardwareLine = string.IsNullOrWhiteSpace(cfgLine) ? "Line0" : cfgLine.Trim();   // line vừa đổi trong cài đặt
            if (!_camera.SetTriggerMode("Hardware")) { Message = "Không bật được Hardware trigger: " + _camera.LastError; return; }
            _testTriggerChanged = _testTriggerChanged || cfgMode != "Hardware";

            _camera.StartGrabbing();
            IsLive = true;
            Message = $"Đang chờ tín hiệu trigger phần cứng trên {_camera.HardwareLine}: cấp tín hiệu để chụp. Bấm Dừng xem để thoát.";
        }

        [RelayCommand]
        private void Snap()
        {
            if (_camera == null || !_camera.IsConnected) { Message = "Chưa kết nối camera"; return; }

            if (!IsLive)
            {
                _camera.StartGrabbing();
                IsLive = true;
            }

            string mode = Config.GetString("Trigger");
            if (mode == "Software")
                Message = _camera.TriggerSoftware() ? "Đã gửi lệnh chụp" : _camera.LastError;
            else if (mode == "Hardware")
                Message = "Đang chờ tín hiệu trigger phần cứng";
            else
                Message = "Camera đang chạy liên tục";
        }
    }
}