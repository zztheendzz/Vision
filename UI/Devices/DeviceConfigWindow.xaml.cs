
using System.Windows;
using System.Windows.Controls;
using UI.Calibration;
using UI.Converters;
using UI.Devices.Fixture;
using UI.Devices.Plc;
using UI.Devices.Robot;
using UI.Fov;
using UI.Graph;
using UI.History;
using UI.Properties;
using UI.Run;
using UI.TestJobs;
using UI.Toolbox;


namespace UI.Devices
{
    public partial class DeviceConfigWindow : Window
    {
        public DeviceConfigWindow()
        {
            InitializeComponent();

            // Cửa sổ mất focus hoặc bị khóa giữa lúc đang giữ nút thì dừng robot
            Deactivated += (_, _) =>
            {
                if (DataContext is DeviceConfigViewModel root)
                    foreach (var d in root.Devices) d.StopJog();
            };

            // Đóng khi còn thay đổi chưa lưu: hỏi Lưu / Không lưu / Hủy
            Closing += (_, e) =>
            {
                if (DataContext is not DeviceConfigViewModel vm || !vm.IsDirty) return;

                var answer = MessageBox.Show(this, "Cấu hình thiết bị có thay đổi chưa lưu. Lưu lại?", "Xác nhận",
                    MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

                if (answer == MessageBoxResult.Cancel) e.Cancel = true;
                else if (answer == MessageBoxResult.Yes)
                {
                    vm.SaveCommand.Execute(null);
                    if (vm.IsDirty) e.Cancel = true;      // lưu không được (có lỗi): giữ cửa sổ để sửa
                }
            };
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
