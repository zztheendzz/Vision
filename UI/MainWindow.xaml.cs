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
using UI.Security;
using UI.TestJobs;
using UI.Toolbox;


namespace UI
{
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private DeviceConfigWindow? _deviceWindow;
        private AutoCalibrationWindow? _autoCalWindow;
        private RobotControlWindow? _robotWindow;
        private PlcMapWindow? _plcMapWindow;
        // Bề rộng cột Toolbox trước khi ẩn (người dùng có thể đã kéo rộng / hẹp), để hiện lại đúng như cũ
        private GridLength _leftWidth = new(240);
        // Chiều cao dải tab dưới trước khi ẩn ở tab Tự động (người dùng có thể đã kéo), để hiện lại đúng như cũ
        private GridLength _bottomHeight = new(250);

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
            // Nhật ký giao tiếp màn Tự động (nửa trên cột Log): tự cuộn tới dòng mới nhất
            _viewModel.Devices.AutoCommLog.CollectionChanged += (_, e) =>
            {
                if (e.NewItems is not { Count: > 0 }) return;
                var last = e.NewItems[^1];
                Dispatcher.BeginInvoke(() => { try { AutoCommGrid.ScrollIntoView(last); } catch { } });
            };

            // Còn thay đổi chưa lưu thì hỏi; chọn Hủy thì không đóng
            Closing += (_, e) =>
            {
                if (!_viewModel.ConfirmDiscardOrSave()) e.Cancel = true;
            };

            // Bắt đầu chạy tự động mà cài đặt đang mở khóa thì khóa lại ngay
            _viewModel.Run.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(_viewModel.Run.IsAuto) && _viewModel.Run.IsAuto && _viewModel.IsUnlocked)
                    LockSettings();
            };

            // Dựng xong cửa sổ: ẩn / hiện cột Toolbox theo tab đang chọn
            Loaded += (_, _) => { UpdateLeftPanel(); UpdateBottomPanel(); };

            Closed += (_, _) => _viewModel.Dispose();   // ngắt thiết bị, giải phóng graph và tool
        }

        /// <summary>Đổi tab màn chính (Graph / Tự động / Debug) → ẩn / hiện cột Toolbox.</summary>
        private void MainTabs_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            // Sự kiện này cũng nổi lên từ ComboBox / ListBox bên trong các tab: chỉ xử lý khi chính TabControl đổi tab
            if (!ReferenceEquals(e.OriginalSource, MainTabs)) return;
            UpdateLeftPanel();
            UpdateBottomPanel();
        }

        /// <summary>
        /// Dải tab dưới (Output / Kết nối / Giao tiếp / Kết quả) ẩn khi đang ở tab Tự động: cột phải đã có Giao tiếp + Log,
        /// để thêm dải dưới là lặp và chiếm chỗ của các ô khuôn. Thu hàng về 0, nhớ chiều cao cũ để hiện lại đúng.
        /// </summary>
        private void UpdateBottomPanel()
        {
            // Gọi sớm lúc đang dựng cửa sổ thì bỏ qua (Loaded sẽ gọi lại)
            if (!IsLoaded || BottomRow == null || BottomSplitRow == null || BottomTabs == null || BottomSplitter == null
                || AutoTab == null) return;

            bool show = !AutoTab.IsSelected;
            bool shown = BottomTabs.Visibility == Visibility.Visible;
            if (show == shown) return;

            if (show)
            {
                BottomRow.Height = _bottomHeight;
                BottomRow.MinHeight = 80;
                BottomSplitRow.Height = new GridLength(4);
                BottomTabs.Visibility = Visibility.Visible;
                BottomSplitter.Visibility = Visibility.Visible;
            }
            else
            {
                _bottomHeight = BottomRow.Height;
                BottomRow.MinHeight = 0;
                BottomRow.Height = new GridLength(0);
                BottomSplitRow.Height = new GridLength(0);
                BottomTabs.Visibility = Visibility.Collapsed;
                BottomSplitter.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>Bấm nút "Ẩn / Hiện Toolbox" trong tab Graph.</summary>
        private void ToolboxToggle_Changed(object sender, RoutedEventArgs e) => UpdateLeftPanel();

        /// <summary>
        /// Cột trái (Toolbox + Thuộc tính) chỉ hiện khi đang ở tab Graph VÀ nút Toolbox đang bật.
        /// Thu cột về 0 (không chỉ ẩn nội dung) để màn giữa rộng ra; nhớ bề rộng cũ để hiện lại đúng.
        /// </summary>
        private void UpdateLeftPanel()
        {
            // Gọi sớm lúc đang dựng cửa sổ thì bỏ qua (Loaded sẽ gọi lại)
            if (!IsLoaded || LeftCol == null || LeftSplitCol == null || LeftPanel == null || LeftSplitter == null
                || GraphTab == null || ToolboxToggle == null) return;

            bool show = GraphTab.IsSelected && ToolboxToggle.IsChecked == true;
            bool shown = LeftPanel.Visibility == Visibility.Visible;
            if (show == shown) return;

            if (show)
            {
                // Hiện lại với bề rộng cũ
                LeftCol.Width = _leftWidth;
                LeftCol.MinWidth = 160;
                LeftSplitCol.Width = new GridLength(4);
                LeftPanel.Visibility = Visibility.Visible;
                LeftSplitter.Visibility = Visibility.Visible;
            }
            else
            {
                // Nhớ bề rộng hiện tại rồi thu cột về 0
                _leftWidth = LeftCol.Width;
                LeftCol.MinWidth = 0;
                LeftCol.Width = new GridLength(0);
                LeftSplitCol.Width = new GridLength(0);
                LeftPanel.Visibility = Visibility.Collapsed;
                LeftSplitter.Visibility = Visibility.Collapsed;
            }
        }

        // ================= KHÓA CÀI ĐẶT BẰNG MẬT KHẨU =================

        /// <summary>
        /// Đã mở khóa thì trả true ngay; chưa thì hỏi mật khẩu (mặc định hoặc tự đặt). Mở khóa có hiệu lực tới khi bấm Khóa hoặc tắt app.
        /// Mọi cửa sổ cài đặt phải gọi hàm này trước khi mở. Đang chạy tự động thì không cho mở khóa.
        /// </summary>
        private bool EnsureUnlocked()
        {
            if (_viewModel.IsUnlocked) return true;

            // Đang chạy tự động thì không cho mở khóa cài đặt
            if (_viewModel.Run.IsAuto)
            {
                MessageBox.Show(this, "Đang chạy tự động. Tắt tự động rồi mới mở khóa cài đặt.", "Khóa cài đặt",
                                MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            var login = new SettingsLoginWindow(setup: false) { Owner = this };
            if (login.ShowDialog() != true) return false;

            _viewModel.IsUnlocked = true;
            return true;
        }

        /// <summary>Nút trên thanh công cụ: đang khóa thì hỏi mật khẩu, đang mở thì khóa lại.</summary>
        private void SettingsLock_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.IsUnlocked) LockSettings();
            else EnsureUnlocked();
        }

        /// <summary>
        /// Khóa lại: đóng các cửa sổ cài đặt, về tab Tự động, ẩn tab Graph / Debug.
        /// Còn cửa sổ chưa đóng được (robot đang chạy, bấm Hủy khi hỏi lưu) thì chưa khóa.
        /// </summary>
        private void LockSettings()
        {
            _deviceWindow?.Close();
            _plcMapWindow?.Close();
            _robotWindow?.Close();
            _autoCalWindow?.Close();
            if (_deviceWindow != null || _plcMapWindow != null || _robotWindow != null || _autoCalWindow != null) return;

            _viewModel.Editor.SelectedNodes.Clear();     // phím Delete không xóa nhầm node khi đồ thị đã ẩn
            AutoTab.IsSelected = true;                   // phải rời tab Graph / Debug trước: ẩn tab đang chọn thì nội dung vẫn còn hiện
            _viewModel.IsUnlocked = false;
        }

        /// <summary>Đổi mật khẩu cài đặt: nhập đúng mật khẩu hiện tại rồi đặt mật khẩu mới.</summary>
        private void ChangeSettingsPassword_Click(object sender, RoutedEventArgs e)
        {
            var current = new SettingsLoginWindow(setup: false) { Owner = this, Title = "Nhập mật khẩu hiện tại" };
            if (current.ShowDialog() != true) return;

            if (new SettingsLoginWindow(setup: true) { Owner = this }.ShowDialog() == true)
                MessageBox.Show(this, "Đã đổi mật khẩu cài đặt.", "Mật khẩu cài đặt");
        }

        /// <summary>Mở cửa sổ cấu hình thiết bị. Đã mở rồi thì đưa lên phía trước, không mở thêm cửa sổ nữa.</summary>
        public void OpenDeviceConfig()
        {
            if (!EnsureUnlocked()) return;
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
            if (!EnsureUnlocked()) return;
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
            if (!EnsureUnlocked()) return;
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
            if (!EnsureUnlocked()) return;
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
            if (!EnsureUnlocked()) return;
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
