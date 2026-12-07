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
using System.Windows.Navigation;
using System.Windows.Shapes;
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
    /// <summary>
    /// Interaction logic for ConnectionsPanel.xaml
    /// </summary>
    public partial class ConnectionsPanel : UserControl
    {
        public ConnectionsPanel()
        {
            InitializeComponent();
        }
        // Mở cửa sổ cấu hình thiết bị (do cửa sổ chính quản lý để chỉ mở một cửa sổ)
        private void OpenConfig_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow main)
                main.OpenDeviceConfig();
        }
    }
}
