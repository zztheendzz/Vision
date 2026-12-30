using Communication.Common;
using Communication.Common.Config;
using Communication.Common.Transport;

using Communication.Fixtures;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Threading;
using UI.Common;
using Machine.Calibration;
using Machine.Cycle;
using Machine.Fixture;
using Machine.Records;
using Machine.Signals;
using UI.Calibration;
using UI.Run;
using UI.Devices.Camera;
using UI.Devices.Fixture;
using UI.Devices.Plc;
using UI.Devices.Robot;
using UI.Fov;
using UI.Main;

namespace UI.Devices
{
    /// <summary>
    /// Cấu hình kết nối: 6 tab theo loại thiết bị, mỗi tab thêm / đổi tên / xóa thiết bị.
    /// Còn giữ danh sách phẳng Devices cho thanh trạng thái và tab Kết nối.
    /// </summary>
    public partial class DeviceConfigViewModel : ViewModelBase, IDisposable
    {
        private readonly DeviceConfigStore _store;
        private readonly IDialogService _dialogs;
        private readonly DeviceCatalog _catalog;
        private readonly DispatcherTimer _timer;

        public IDialogService Dialogs => _dialogs;

        /// <summary>Cấu hình thiết bị đang dùng (cùng đối tượng với các ô trên cửa sổ cấu hình).</summary>
        public DeviceCatalog Catalog => _catalog;

        /// <summary>Giữ các kết nối đang sống; vòng chạy lấy robot/PLC đang nối từ đây.</summary>
        public DeviceManager Manager { get; }

        /// <summary>Toàn bộ khuôn test (logic ở Machine.Fixture): các khuôn, hàng đợi mã, cổng nhận, bắt tay robot.</summary>
        public FixtureSystem Fixtures { get; }

        /// <summary>Mã QR do vision quét ↔ khuôn test: hàng đợi, START, trạng thái lưu file.</summary>
        public TestJobQueue Jobs => Fixtures.Jobs;

        /// <summary>Có thay đổi chưa lưu không (cửa sổ cấu hình hỏi trước khi đóng).</summary>
        public bool IsDirty { get; private set; }

        public ObservableCollection<DeviceTypeViewModel> Types { get; } = new();

        /// <summary>Mọi thiết bị của mọi loại.</summary>
        public ObservableCollection<DeviceViewModel> Devices { get; } = new();

        /// <summary>Riêng các PLC, làm danh sách chọn "PLC nguồn".</summary>
        public ObservableCollection<DeviceViewModel> Plcs { get; } = new();

        /// <summary>Nhật ký gửi/nhận của các khuôn test (giữ tối đa 500 dòng gần nhất).</summary>
        public ObservableCollection<LogLine> FixtureLog { get; } = new();

        /// <summary>
        /// DEBUG: mọi byte nhận / gửi của khuôn test (kể cả cổng nhận và quét), hiện rõ ký tự kết thúc và mã hex.
        /// Để xem khuôn thực sự gửi những ký tự gì. Sau khi chỉnh xong mẫu thì xóa ô này (cùng lớp RawTrace).
        /// </summary>
        public ObservableCollection<LogLine> RawLog { get; } = new();

        private void OnRawFrame(string source, string direction, byte[] data)
        {
            var line = new LogLine(DateTime.Now.ToString("HH:mm:ss.fff"), source, direction, RawTrace.Describe(data));
            void Add()
            {
                RawLog.Add(line);
                while (RawLog.Count > 1000) RawLog.RemoveAt(0);
            }
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) Add();
            else dispatcher.BeginInvoke(Add);
        }
        [RelayCommand]
        private void ClearFixtureLog() => FixtureLog.Clear();
        [RelayCommand]
        private void ClearRawLog() => RawLog.Clear();

        // ---------- Nhật ký giao tiếp (màn hình chính): mọi thứ app ghi / nhận ----------

        /// <summary>
        /// Mọi thứ app ghi và nhận: PLC (ghi mọi lần, đọc khi giá trị đổi), lệnh robot, và chữ gửi / nhận qua TCP
        /// (khuôn test, cổng nhận, scanner...). Giữ tối đa 2000 dòng gần nhất.
        /// </summary>
        public ObservableCollection<LogLine> CommLog { get; } = new();

        /// <summary>
        /// Nhật ký giao tiếp cho màn Tự động (nửa trên cột Log): như CommLog nhưng BỎ robot (đọc vị trí liên tục khi chờ Z),
        /// gồm PLC, khuôn test, scanner và kết quả vision. Giữ tối đa 200 dòng gần nhất (quá thì xóa dòng cũ nhất).
        /// </summary>
        public ObservableCollection<LogLine> AutoCommLog { get; } = new();

        private void AddCommLog(string source, string kind, string text)
        {
            var line = new LogLine(DateTime.Now.ToString("HH:mm:ss.fff"), source, kind, text);
            // Dòng của robot không đưa vào nhật ký màn Tự động
            bool robot = _catalog.Devices.Any(d => d.Type == DeviceType.Robot && d.Name == source);
            void Add()
            {
                CommLog.Add(line);
                while (CommLog.Count > 2000) CommLog.RemoveAt(0);
                if (robot) return;
                AutoCommLog.Add(line);
                while (AutoCommLog.Count > 200) AutoCommLog.RemoveAt(0);
            }
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) Add();
            else dispatcher.BeginInvoke(Add);
        }

        private void OnCommEntry(string device, string direction, string text) => AddCommLog(device, direction, text);

        private void OnCommFrame(string source, string direction, byte[] data)
        {
            if (source.StartsWith("Quét ", StringComparison.Ordinal)) return;       // quét dải IP gửi hàng trăm gói: không đưa vào nhật ký chính
            AddCommLog(source, direction, RawTrace.Visible(data));
        }

        [RelayCommand]
        private void ClearCommLog() => CommLog.Clear();

        /// <summary>Xóa nhật ký giao tiếp của màn Tự động.</summary>
        [RelayCommand]
        private void ClearAutoCommLog() => AutoCommLog.Clear();

        [RelayCommand]
        private void CopyCommLog()
        {
            try
            {
                System.Windows.Clipboard.SetText(string.Join(Environment.NewLine,
                    CommLog.Select(l => $"{l.Time}  {l.Source}  {l.Kind}  {l.Text}")));
                StatusMessage = "Đã chép nhật ký giao tiếp vào clipboard";
            }
            catch (Exception ex) { StatusMessage = "Không chép được: " + ex.Message; }
        }

        [RelayCommand]
        private void CopyRawLog()
        {
            try
            {
                System.Windows.Clipboard.SetText(string.Join(Environment.NewLine,
                    RawLog.Select(l => $"{l.Time}  {l.Source}  {l.Kind}  {l.Text}")));
                StatusMessage = "Đã chép nhật ký thô vào clipboard";
            }
            catch (Exception ex) { StatusMessage = "Không chép được: " + ex.Message; }
        }

        /// <summary>Thêm một dòng vào nhật ký khuôn test (gọi từ luồng nào cũng được).</summary>
        public void AddFixtureLog(string source, string kind, string text)
        {
            AddCommLog(source, kind, text);                   // cũng hiện ở nhật ký giao tiếp của màn hình chính
            var line = new LogLine(DateTime.Now.ToString("HH:mm:ss.fff"), source, kind, text);
            void Add()
            {
                FixtureLog.Add(line);
                while (FixtureLog.Count > 500) FixtureLog.RemoveAt(0);
            }

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) Add();
            else dispatcher.BeginInvoke(Add);
        }

        // ---------- Mất kết nối: báo ra màn hình và báo PLC bằng bit ----------

        /// <summary>Dòng cảnh báo các thiết bị bật mà đang không nối được (rỗng = bình thường). Hiện ở thanh trạng thái.</summary>
        [ObservableProperty] private string _connectionAlert = "";

        private readonly LostLinkReporter _lostReporter;
        private HashSet<Guid> _lostIds = new();

        /// <summary>
        /// Thiết bị bật mà không nối (hoặc khuôn test không trả lời) coi là mất kết nối: hiện cảnh báo ở đây,
        /// còn ghi bit lên PLC do Machine.Signals.LostLinkReporter làm.
        /// </summary>
        private async Task ReportLostAsync()
        {
            var lost = Devices.Where(d => d.Config.Type != DeviceType.PC && d.Enabled && !d.IsConnected).ToList();
            var ids = lost.Select(d => d.Id).ToHashSet();
            foreach (var d in lost.Where(d => !_lostIds.Contains(d.Id)))
            {
                string text = $"MẤT KẾT NỐI {d.Name}";
                StatusMessage = text;
                if (d.Config.Type != DeviceType.Fixture) AddFixtureLog(d.Name, "LỖI", text);
            }
            foreach (var d in Devices.Where(d => _lostIds.Contains(d.Id) && !ids.Contains(d.Id)))
                StatusMessage = $"{d.Name} đã nối lại";
            _lostIds = ids;
            ConnectionAlert = lost.Count == 0 ? "" : "⚠ Mất kết nối: " + string.Join(", ", lost.Select(d => d.Name));

            await _lostReporter.ReportAsync(lost.Select(d => d.Config.Type).Distinct().ToList());
        }

        // ---------- Cổng nhận của khuôn test (logic ở Machine.Fixture.FixtureInbound) ----------

        /// <summary>Tình trạng cổng nhận, hiện ở tab Khuôn test: đang nghe, hoặc lý do chưa mở.</summary>
        [ObservableProperty] private string _listenerStatus = "Cổng nhận: chưa kiểm tra";

        /// <summary>Chạy một việc trên luồng giao diện (các khuôn đang chạy trên luồng này), không chờ.</summary>
        private static void PostToUi(Action work)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) work();
            else dispatcher.BeginInvoke(work);
        }

        /// <summary>Chạy một việc trên luồng giao diện và chờ nó xong (đang ở luồng giao diện thì chạy luôn).</summary>
        private static Task InvokeOnUi(Func<Task> work)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) return work();
            return dispatcher.InvokeAsync(work).Task.Unwrap();
        }

        private void SyncFixtureListener() => Fixtures.Inbound.Sync();

        /// <summary>RESET mọi khuôn (nút ở màn hình chính): gửi ASK lần lượt tới từng khuôn đang Bật và đang nối.</summary>
        [RelayCommand]
        private async Task ResetAllFixturesAsync()
        {
            StatusMessage = "RESET tất cả khuôn: đang hỏi...";
            var (asked, errors) = await Fixtures.ResetAllAsync();
            StatusMessage = asked == 0 && errors.Count == 0
                ? "Không có khuôn nào đang Bật để RESET"
                : $"RESET tất cả: hỏi {asked} khuôn" + (errors.Count > 0 ? $", {errors.Count} lỗi: {string.Join("; ", errors)}" : ", xong");
        }

        /// <summary>Chép toàn bộ nhật ký vào clipboard.</summary>
        [RelayCommand]
        private void CopyFixtureLog()
        {
            try
            {
                System.Windows.Clipboard.SetText(string.Join(Environment.NewLine,
                    FixtureLog.Select(l => $"{l.Time}  {l.Source}  {l.Kind}  {l.Text}")));
                StatusMessage = "Đã chép nhật ký vào clipboard";
            }
            catch (Exception ex) { StatusMessage = "Không chép được: " + ex.Message; }
        }

        [ObservableProperty] private DeviceTypeViewModel? _selectedType;
        [ObservableProperty] private string _statusMessage = "";

        public DeviceConfigViewModel(DeviceConfigStore store, IDialogService dialogs)
        {
            _store = store;
            _dialogs = dialogs;
            _catalog = store.Load();
            Manager = new DeviceManager(_catalog);
            // Toàn bộ logic khuôn test (khuôn, hàng đợi mã, cổng nhận, bắt tay) ở Machine.Fixture; khuôn chạy trên luồng giao diện
            Fixtures = new FixtureSystem(_catalog, Manager, PostToUi, InvokeOnUi, AddFixtureLog);
            _lostReporter = new LostLinkReporter(Manager, AddFixtureLog);
            Fixtures.Inbound.StatusChanged += text => PostToUi(() => ListenerStatus = text);
            Fixtures.Inbound.LineHandled += (remote, line, _) =>
                Types.FirstOrDefault(t => t.IsFixture)?.NoteInbound(remote, line);   // khuôn lạ tự nối vào: đưa vào bảng quét
            RawTrace.Frame += OnRawFrame;
            RawTrace.Frame += OnCommFrame;
            CommTrace.Entry += OnCommEntry;

            foreach (var schema in DeviceSchemas.All)
                Types.Add(new DeviceTypeViewModel(schema, _catalog, this, dialogs));

            // PLC dựng trước để các thiết bị khác tìm được PLC nguồn
            foreach (var config in _catalog.Devices.OrderBy(d => d.Type != DeviceType.PLC))
                AddViewModel(config);
            foreach (var t in Types) t.SelectedDevice = t.Devices.FirstOrDefault();
            foreach (var d in Devices) d.RefreshSourcePlc();
            SelectedType = Types.FirstOrDefault();

            if (store.LoadNotes.Count > 0)
                StatusMessage = string.Join(" ", store.LoadNotes);

            // Cứ 2 giây kiểm tra lại xem thiết bị còn nối không
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _timer.Tick += (_, _) =>
            {
                SyncFixtureListener();
                foreach (var d in Devices) d.RefreshStatus();
                _ = Manager.ProbeAllAsync();
                foreach (var d in Devices) _ = d.AutoReconnectAsync();
                _ = ReportLostAsync();
            };
            _timer.Start();
            SyncFixtureListener();

            // Mở app: cửa sổ hiện xong (lúc rảnh) thì tự kết nối các thiết bị đang Bật
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => _ = AutoConnectOnStartAsync()));
        }

        /// <summary>Thứ tự tự kết nối khi mở app: PLC trước (thiết bị khác dùng PLC nguồn), rồi camera, máy quét, robot, khuôn.</summary>
        private static readonly DeviceType[] StartOrder = { DeviceType.PLC, DeviceType.Camera, DeviceType.Scanner, DeviceType.Robot, DeviceType.Fixture };

        /// <summary>
        /// Mở app: kết nối mọi thiết bị đang Bật, có đường kết nối, loại có tick "Tự kết nối khi mở app" (mặc định có).
        /// Từng nhóm theo StartOrder, trong nhóm nối song song. Thiết bị chưa nối được thì cơ chế tự nối lại thử tiếp.
        /// Robot chỉ kết nối: không chiếm quyền, không bật servo.
        /// </summary>
        public async Task AutoConnectOnStartAsync()
        {
            try
            {
                var targets = Devices
                    .Where(d => d.Config.Type != DeviceType.PC && d.Config.Enabled && d.CanConnect && !d.IsConnected
                                && !string.Equals(_catalog.GetGroupValueOrDefault(d.Config.Type, DeviceSchemas.KeyAutoConnect), "false", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (targets.Count == 0) return;

                StatusMessage = $"Đang tự kết nối {targets.Count} thiết bị...";
                foreach (var group in targets
                             .GroupBy(d => Array.IndexOf(StartOrder, d.Config.Type) is int i and >= 0 ? i : StartOrder.Length)
                             .OrderBy(g => g.Key))
                {
                    await Task.WhenAll(group.Select(d => d.ConnectCommand.ExecuteAsync(null)));
                }

                var failed = targets.Where(d => !d.IsConnected).ToList();
                StatusMessage = failed.Count == 0
                    ? $"Đã tự kết nối {targets.Count} thiết bị"
                    : $"Tự kết nối: được {targets.Count - failed.Count}/{targets.Count}; chưa được: {string.Join(", ", failed.Select(d => d.Name))} (đang tự thử lại)";
            }
            catch (Exception ex)
            {
                StatusMessage = "Tự kết nối khi mở app lỗi: " + ex.Message;
            }
        }

        // ---------- Thêm / xóa (gọi từ DeviceTypeViewModel) ----------

        internal DeviceViewModel CreateDevice(DeviceType type)
        {
            var config = _catalog.AddDevice(type);
            var vm = AddViewModel(config);
            vm.RefreshSourcePlc();
            MarkDirty();
            return vm;
        }

        internal void DeleteDevice(DeviceViewModel device)
        {
            device.Dispose();
            if (device.Config.Type == DeviceType.Fixture) Fixtures.Remove(device.Id);
            _catalog.Remove(device.Config);          // PLC bị xóa: thiết bị dùng nó được bỏ chọn trong catalog

            Devices.Remove(device);
            Plcs.Remove(device);
            Types.First(t => t.Schema.Type == device.Type).Devices.Remove(device);
            foreach (var d in Devices) d.RefreshSourcePlc();
            MarkDirty();
        }

        private DeviceViewModel AddViewModel(DeviceConfig config)
        {
            var vm = new DeviceViewModel(config, _catalog, this);
            Devices.Add(vm);
            if (config.Type == DeviceType.PLC) Plcs.Add(vm);
            Types.First(t => t.Schema.Type == config.Type).Devices.Add(vm);
            return vm;
        }

        // Tự lưu: sau mỗi thay đổi chờ 1 giây (gom nhiều thao tác liền nhau) rồi lưu nếu cấu hình hợp lệ,
        // để lần sau mở app là nạp lại đúng. Còn lỗi thì giữ trạng thái "chưa lưu" cho tới khi sửa xong.
        private DispatcherTimer? _autoSave;

        private void ScheduleAutoSave()
        {
            if (_autoSave == null)
            {
                _autoSave = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _autoSave.Tick += (_, _) =>
                {
                    _autoSave!.Stop();
                    if (IsDirty && !TrySaveQuietly()) StatusMessage = "Có thay đổi chưa lưu (còn ô sai, sửa xong sẽ tự lưu)";
                };
            }
            _autoSave.Stop();
            _autoSave.Start();
        }

        internal void MarkDirty()
        {
            IsDirty = true;
            StatusMessage = "Có thay đổi chưa lưu";
            ScheduleAutoSave();
            SyncFixtureListener();     // đổi chế độ / cổng / Bật thì cổng nhận đổi theo ngay
        }

        // ---------- Lưu / kết nối ----------

        [RelayCommand]
        private void Save()
        {
            var errors = _catalog.Validate();
            if (errors.Count > 0)
            {
                string shown = string.Join("\n", errors.Take(12));
                if (errors.Count > 12) shown += $"\n... và {errors.Count - 12} lỗi nữa";
                _dialogs.ShowError("Chưa lưu được:\n" + shown);
                return;
            }

            try
            {
                _store.Save(_catalog);
                IsDirty = false;
                StatusMessage = $"Đã lưu lúc {DateTime.Now:HH:mm:ss}";
            }
            catch (Exception ex)
            {
                _dialogs.ShowError("Không lưu được: " + ex.Message);
            }
        }

        /// <summary>Lưu cấu hình không hiện hộp thoại. Trả về false nếu còn lỗi hoặc không ghi được file.</summary>
        internal bool TrySaveQuietly()
        {
            try
            {
                if (_catalog.Validate().Count > 0) return false;
                _store.Save(_catalog);
                IsDirty = false;
                StatusMessage = $"Đã lưu lúc {DateTime.Now:HH:mm:ss}";
                return true;
            }
            catch { return false; }
        }

        [RelayCommand]
        private async Task ConnectAllAsync()
        {
            await Task.WhenAll(Devices.Where(d => d.CanConnect).Select(d => d.ConnectCommand.ExecuteAsync(null)));
        }

        [RelayCommand]
        private void DisconnectAll()
        {
            foreach (var d in Devices) d.DisconnectCommand.Execute(null);
        }

        public void Dispose()
        {
            _timer.Stop();
            _autoSave?.Stop();
            if (IsDirty) TrySaveQuietly();        // lưu nốt khi đóng
            Fixtures.Dispose();
            RawTrace.Frame -= OnRawFrame;
            RawTrace.Frame -= OnCommFrame;
            CommTrace.Entry -= OnCommEntry;

            // Thoát app thì trả quyền điều khiển robot cho PLC, trước khi ngắt các kết nối
            try
            {
                var robots = Devices.Where(d => d.Config.Type == DeviceType.Robot).ToList();
                if (robots.Count > 0)
                    Task.Run(() => Task.WhenAll(robots.Select(d => d.ReleaseOnExitAsync()))).Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception) { /* thoát app: không để lỗi ở đây chặn việc ngắt kết nối */ }

            Manager.Dispose();
        }
    }
}
