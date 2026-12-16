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

            // Đã muốn nối (mở app tự nối / bấm Kết nối / tự nối lại): không được thì cơ chế tự nối lại thử tiếp, không cần bấm lại.
            // Chỉ thôi khi bấm Ngắt hoặc bỏ tick Bật.
            _wantConnected = true;
            _lastAttempt = DateTime.Now;
            try
            {
                Message = "Đang kết nối...";
                string? description = await _owner.Manager.ConnectAsync(Config);

                if (description == null)
                {
                    IsConnected = false;
                    _wantConnected = false;                  // không có gì để nối: thử lại cũng vô ích
                    Message = "Thiết bị này không có gì để nối (thông số chưa đủ)";
                    return;
                }

                IsConnected = _owner.Manager.IsConnected(Id);
                Message = IsConnected ? $"Kết nối thành công ({description})" : "Không kết nối được, sẽ tự thử lại";
                if (IsConnected) AttachCamera();
            }
            catch (Exception ex)
            {
                IsConnected = false;
                Message = "Lỗi: " + ex.Message + " (sẽ tự thử lại)";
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

        /// <summary>Đã yêu cầu nối (mở app / bấm Kết nối) và chưa bấm Ngắt: chưa nối được hoặc mất kết nối thì tự nối lại.</summary>
        private bool _wantConnected;
        private DateTime _lostAt = DateTime.MinValue;
        private DateTime _lastAttempt = DateTime.MinValue;
        private bool _reconnecting;

        /// <summary>
        /// Gọi định kỳ: thiết bị mất kết nối (hoặc lần nối trước không được) quá "Tự nối lại sau" giây thì thử nối lại;
        /// chưa được thì thử tiếp sau cùng khoảng đó.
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
                    MarkFixtureLost();                       // trạng thái chưa biết, báo PLC "không được vào"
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


        // ---------- Tiện ích chung ----------

        private void Log(string kind, string text)
        {
            _owner.AddFixtureLog(Name, kind, text);
        }

        private static void RunOnUi(Action action)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(action);
        }
    }
}
