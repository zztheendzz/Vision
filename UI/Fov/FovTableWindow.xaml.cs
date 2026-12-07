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
using UI.Devices.Robot;
using UI.Graph;
using UI.History;
using UI.Properties;
using UI.Run;
using UI.TestJobs;
using UI.Toolbox;

namespace UI.Fov
{
    /// <summary>
    /// Interaction logic for FovTableWindow.xaml
    /// </summary>
    public partial class FovTableWindow : Window
    {
       public FovTableWindow() => InitializeComponent();
    }
    
}
