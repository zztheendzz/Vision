
using System.Windows;
using Machine.Calibration;
using Machine.Cycle;
using Machine.Records;
using UI.Common;
using UI.Fov;
using UI.Main;
using UI.Calibration;
using UI.Converters;
using UI.Devices;
using UI.Devices.Fixture;
using UI.Devices.Plc;
using UI.Devices.Robot;
using UI.Graph;
using UI.History;
using UI.Properties;
using UI.Run;
using UI.TestJobs;
using UI.Toolbox;
using UI.Services;


namespace UI
{
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private DeviceConfigWindow? _deviceWindow;
        private AutoCalibrationWindow? _autoCalWindow;
        private RobotControlWindow? _robotWindow;
        private PlcMapWindow? _plcMapWindow;

        public MainWindow()
        {
            InitializeComponent();

            _viewModel = new MainViewModel(new DialogService());
            DataContext = _viewModel;

            // Nhật ký giao tiếp: tự cuộn tới dòng mới nhất
            _viewModel.Devices.CommLog.CollectionChanged += (_, e) =>
            {
                if (e.NewItems is not { Count: > 0 }) return;
                var last = e.NewItems[^1];
                Dispatcher.BeginInvoke(() => { try { CommGrid.ScrollIntoView(last); } catch { } });
            };

            // Còn thay đổi chưa lưu thì hỏi; chọn Hủy thì không đóng
            Closing += (_, e) =>
            {
                if (!_viewModel.ConfirmDiscardOrSave()) e.Cancel = true;
            };

            Closed += (_, _) => _viewModel.Dispose();   // ngắt thiết bị, giải phóng graph và tool
        }

        /// <summary>Mở cửa sổ cấu hình thiết bị. Đã mở rồi thì đưa lên phía trước, không mở thêm cửa sổ nữa.</summary>
        public void OpenDeviceConfig()
        {
            if (_deviceWindow != null)
            {
                _deviceWindow.Activate();
                return;
            }

            _deviceWindow = new DeviceConfigWindow
            {
                Owner = this,
                DataContext = _viewModel.Devices
            };
            _deviceWindow.Closed += (_, _) => _deviceWindow = null;
            _deviceWindow.Show();
        }

        /// <summary>Mở cửa sổ thả nổi "Robot + camera" (chỉ một cửa sổ). Không khóa cửa sổ chính, kéo đặt cạnh ảnh được.</summary>
        public void OpenRobotControl(DeviceViewModel? robot = null)
        {
            if (_robotWindow != null)
            {
                _robotWindow.Activate();
                return;
            }

            _robotWindow = new RobotControlWindow
            {
                Owner = this,
                DataContext = new RobotControlViewModel(_viewModel.Devices, robot)
            };
            _robotWindow.Closed += (_, _) => _robotWindow = null;
            _robotWindow.Show();
        }

        private void OpenRobotControl_Click(object sender, RoutedEventArgs e) => OpenRobotControl();

        private void OpenTestJobs_Click(object sender, RoutedEventArgs e)
            => new TestJobsWindow(_viewModel.Devices.Jobs) { Owner = this }.Show();

        /// <summary>
        /// Lịch sử sản phẩm cần mật khẩu. Lần đầu: đặt hai mật khẩu. Mật khẩu thật mở lịch sử; mật khẩu giả chỉ báo "chưa hoàn thiện".
        /// </summary>
        private void OpenHistory_Click(object sender, RoutedEventArgs e)
        {
            if (!HistoryAccess.IsConfigured)
            {
                var setup = new HistoryLoginWindow(HistoryLoginMode.Setup) { Owner = this };
                if (setup.ShowDialog() != true) return;
                try { HistoryAccess.Set(setup.Password1, setup.Password2); }
                catch (Exception ex) { MessageBox.Show(this, "Không lưu được mật khẩu: " + ex.Message, "Lịch sử sản phẩm"); return; }
            }

            var login = new HistoryLoginWindow(HistoryLoginMode.Login) { Owner = this };
            if (login.ShowDialog() != true) return;

            switch (HistoryAccess.Check(login.Password1))
            {
                case HistoryAccessResult.Real:
                    new HistoryWindow { Owner = this }.Show();
                    break;
                case HistoryAccessResult.Decoy:
                    MessageBox.Show(this, "Chức năng này chưa được hoàn thiện.", "Lịch sử sản phẩm");
                    break;
                default:
                    MessageBox.Show(this, "Sai mật khẩu.", "Lịch sử sản phẩm");
                    break;
            }
        }

        private void OpenFovTable_Click(object sender, RoutedEventArgs e)
        {
            var window = new FovTableWindow
            {
                Owner = this,
                DataContext = new FovTableViewModel(_viewModel.FovTable, _viewModel.Devices.Manager, _viewModel.Editor.Model.Nodes)
            };
            window.ShowDialog();
        }

        /// <summary>Output tự cuộn xuống dòng mới nhất.</summary>
        private void OutputBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (sender is System.Windows.Controls.TextBox box) box.ScrollToEnd();
        }

        private void Exit_Click(object sender, RoutedEventArgs e) => Close();

        private void OpenDeviceConfig_Click(object sender, RoutedEventArgs e)
        {
            OpenDeviceConfig();
        }

        /// <summary>Mở cửa sổ bản đồ tín hiệu PLC (chỉ một cửa sổ).</summary>
        private void OpenPlcMap_Click(object sender, RoutedEventArgs e)
        {
            if (_plcMapWindow != null)
            {
                _plcMapWindow.Activate();
                return;
            }

            _viewModel.PlcMap.RefreshDeviceAddresses();     // thiết bị có thể vừa thêm / xóa / đổi tên
            _plcMapWindow = new PlcMapWindow
            {
                Owner = this,
                DataContext = _viewModel.PlcMap
            };
            _plcMapWindow.Closed += (_, _) => _plcMapWindow = null;
            _plcMapWindow.Show();
        }

        /// <summary>Mở cửa sổ hiệu chuẩn tự động / chụp tại vị trí cố định (chỉ một cửa sổ).</summary>
        private void OpenAutoCalibration_Click(object sender, RoutedEventArgs e)
        {
            if (_autoCalWindow != null)
            {
                _autoCalWindow.Activate();
                return;
            }

            _autoCalWindow = new AutoCalibrationWindow
            {
                Owner = this,
                DataContext = _viewModel.AutoCal
            };
            _autoCalWindow.Closed += (_, _) => _autoCalWindow = null;
            _autoCalWindow.Show();
        }
    }
}
