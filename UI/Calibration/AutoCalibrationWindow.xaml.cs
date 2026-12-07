using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using UI.Devices;
using UI.Run;
using UI.Converters;
using UI.Devices.Fixture;
using UI.Devices.Plc;
using UI.Devices.Robot;
using UI.Fov;
using UI.Graph;
using UI.History;
using UI.Properties;
using UI.TestJobs;
using UI.Toolbox;
namespace UI.Calibration
{
    public partial class AutoCalibrationWindow : Window
    {
        public AutoCalibrationWindow()
        {
            InitializeComponent();

            // Bảng chụp tự cuộn tới dòng mới nhất
            DataContextChanged += (_, e) =>
            {
                if (e.NewValue is AutoCalibrationViewModel vm)
                    vm.Captures.CollectionChanged += (_, args) =>
                    {
                        if (args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add || args.NewItems is not { Count: > 0 })
                            return;
                        var last = args.NewItems[^1];
                        // Hoãn tới khi DataGrid xử lý xong dòng mới: cuộn ngay trong sự kiện gây lỗi "ItemsControl is inconsistent with its items source"
                        Dispatcher.BeginInvoke(() =>
                        {
                            try { if (vm.Captures.Contains(last)) CaptureGrid.ScrollIntoView(last); }
                            catch (Exception) { /* chỉ là cuộn: lỗi thì bỏ qua, không làm sập app */ }
                        }, System.Windows.Threading.DispatcherPriority.Background);
                    };
            };

            // Robot đang tự chạy thì không cho đóng cửa sổ: phải bấm Dừng trước
            Closing += (_, e) =>
            {
                if (DataContext is AutoCalibrationViewModel { CanClose: false })
                {
                    MessageBox.Show(this, "Robot đang chạy. Bấm Dừng rồi mới đóng cửa sổ.", "Đang chạy",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    e.Cancel = true;
                }
            };
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        /// <summary>Nhật ký tự cuộn xuống dòng mới nhất.</summary>
        private void Log_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (sender is TextBox box) box.ScrollToEnd();
        }
    }
}
