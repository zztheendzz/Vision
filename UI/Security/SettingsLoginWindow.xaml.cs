using System.Windows;

namespace UI.Security
{
    /// <summary>Nhập mật khẩu cài đặt, hoặc đặt mật khẩu mới. DialogResult = true: mật khẩu đúng / đã lưu mật khẩu mới.</summary>
    public partial class SettingsLoginWindow : Window
    {
        private readonly bool _setup;

        /// <param name="setup">true: đặt mật khẩu mới (nhập hai lần). false: kiểm tra mật khẩu.</param>
        public SettingsLoginWindow(bool setup)
        {
            InitializeComponent();
            _setup = setup;
            if (setup)
            {
                Title = "Đặt mật khẩu cài đặt";
                Label1.Text = "Mật khẩu mới";
                Label2.Visibility = Visibility.Visible;
                Pw2.Visibility = Visibility.Visible;
            }
            Loaded += (_, _) => Pw1.Focus();
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            if (_setup)
            {
                string? error = SettingsAccess.Validate(Pw1.Password, Pw2.Password);
                if (error != null) { ErrorText.Text = error; return; }
                try { SettingsAccess.Set(Pw1.Password); }
                catch (Exception ex) { ErrorText.Text = "Không lưu được mật khẩu: " + ex.Message; return; }
            }
            else if (!SettingsAccess.Check(Pw1.Password))
            {
                ErrorText.Text = "Sai mật khẩu.";
                Pw1.Clear();
                Pw1.Focus();
                return;
            }
            DialogResult = true;
        }
    }
}
