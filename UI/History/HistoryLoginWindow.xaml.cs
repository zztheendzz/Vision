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
using Machine.Calibration;
using Machine.Cycle;
using Machine.Records;
using UI.Common;
using UI.Calibration;
using UI.Converters;
using UI.Devices;
using UI.Devices.Fixture;
using UI.Devices.Plc;
using UI.Devices.Robot;
using UI.Fov;
using UI.Graph;
using UI.Properties;
using UI.Run;
using UI.TestJobs;
using UI.Toolbox;
using UI.Services;

namespace UI.History
{
    public enum HistoryLoginMode { Login, Setup }

    /// <summary>Nhập mật khẩu xem lịch sử, hoặc đặt hai mật khẩu (thật và giả).</summary>
    public partial class HistoryLoginWindow : Window
    {
        private readonly HistoryLoginMode _mode;

        public HistoryLoginWindow(HistoryLoginMode mode)
        {
            InitializeComponent();
            _mode = mode;
            if (mode == HistoryLoginMode.Setup)
            {
                Title = "Đặt mật khẩu lịch sử sản phẩm";
                Label1.Text = "Mật khẩu xem lịch sử (thật)";
                Label2.Visibility = Visibility.Visible;
                Pw2.Visibility = Visibility.Visible;
            }
            Loaded += (_, _) => Pw1.Focus();
        }

        /// <summary>Mật khẩu nhập ở ô đầu (Login: mật khẩu; Setup: mật khẩu thật).</summary>
        public string Password1 => Pw1.Password;

        /// <summary>Chỉ có ở Setup: mật khẩu giả.</summary>
        public string Password2 => Pw2.Password;

        private void Pw_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) Ok_Click(sender, e);
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            if (_mode == HistoryLoginMode.Setup)
            {
                string? error = HistoryAccess.Validate(Pw1.Password, Pw2.Password);
                if (error != null) { ErrorText.Text = error; return; }
            }
            else if (Pw1.Password.Length == 0)
            {
                ErrorText.Text = "Nhập mật khẩu.";
                return;
            }
            DialogResult = true;
        }
    }
}
