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
using UI.Calibration;
using UI.Converters;
using UI.Devices;
using UI.Devices.Fixture;
using UI.Devices.Plc;
using UI.Fov;
using UI.Graph;
using UI.History;
using UI.Properties;
using UI.Run;
using UI.TestJobs;
using UI.Toolbox;

namespace UI.Devices.Robot
{
    public partial class RobotControlWindow : Window
    {
        public RobotControlWindow()
        {
            InitializeComponent();
            Control.IsFloating = true;

            // Mất focus giữa lúc đang giữ nút nhích thì dừng robot
            Deactivated += (_, _) => (Control.DataContext as DeviceViewModel)?.StopJog();
            Closing += (_, _) => (Control.DataContext as DeviceViewModel)?.StopJog();
        }
    }
}
