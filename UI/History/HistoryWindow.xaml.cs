using History.Model;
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
    /// <summary>Xem và tìm lịch sử sản phẩm theo mã QR: số lần quét, số lần Repair, từng sự kiện. Dữ liệu mỗi ngày một file.</summary>
    public partial class HistoryWindow : Window
    {
        private sealed record CodeRow(string Code, int ScanCount, int RepairCount, string LastResult, string Fixture, string LastTime);

        private sealed record EventRow(string Time, string Kind, string Result, string Fixture, string Note);

        public HistoryWindow()
        {
            InitializeComponent();
            FromPicker.SelectedDate = DateTime.Today.AddDays(-29);
            ToPicker.SelectedDate = DateTime.Today;
            Loaded += (_, _) => Search();
        }

        private DateTime From => FromPicker.SelectedDate ?? DateTime.Today.AddDays(-29);
        private DateTime To => ToPicker.SelectedDate ?? DateTime.Today;

        private void Search_Click(object sender, RoutedEventArgs e) => Search();

        /// <summary>Đổi hai mật khẩu: phải nhập đúng mật khẩu thật hiện tại.</summary>
        private void ChangePassword_Click(object sender, RoutedEventArgs e)
        {
            var ask = new HistoryLoginWindow(HistoryLoginMode.Login) { Owner = this, Title = "Nhập mật khẩu thật hiện tại" };
            if (ask.ShowDialog() != true) return;
            if (HistoryAccess.Check(ask.Password1) != HistoryAccessResult.Real)
            {
                MessageBox.Show(this, "Sai mật khẩu hiện tại.", "Lịch sử sản phẩm");
                return;
            }

            var setup = new HistoryLoginWindow(HistoryLoginMode.Setup) { Owner = this };
            if (setup.ShowDialog() != true) return;
            try
            {
                HistoryAccess.Set(setup.Password1, setup.Password2);
                MessageBox.Show(this, "Đã đổi mật khẩu.", "Lịch sử sản phẩm");
            }
            catch (Exception ex) { MessageBox.Show(this, "Không lưu được mật khẩu: " + ex.Message, "Lịch sử sản phẩm"); }
        }

        private void CodeBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) Search();
        }

        private void Search()
        {
            string result = ResultBox.SelectedIndex <= 0 ? "" : ((ComboBoxItem)ResultBox.SelectedItem).Content.ToString() ?? "";
            var query = new HistoryQuery { FromDate = From, ToDate = To, CodeContains = CodeBox.Text, Result = result };

            var found = HistoryService.Store.Search(query);
            CodesGrid.ItemsSource = found.Select(s => new CodeRow(
                s.Code, s.ScanCount, s.RepairCount, s.LastResult,
                s.LastFixtureNo > 0 ? s.LastFixtureNo.ToString("00") : "",
                s.LastTime.ToString("yyyy-MM-dd HH:mm:ss"))).ToList();
            EventsGrid.ItemsSource = null;
            DetailTitle.Text = "Chọn một mã để xem từng lần quét và kết quả khuôn";

            int days = HistoryService.Store.Days(From, To).Count;
            string status = $"{found.Count} mã trong {days} ngày có dữ liệu ({From:yyyy-MM-dd} đến {To:yyyy-MM-dd}). " +
                            "Số lần quét và Repair tính trong khoảng ngày này.";
            string? error = HistoryService.LastError;
            StatusText.Text = error == null ? status : status + " Lỗi: " + error;
        }

        private void CodesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CodesGrid.SelectedItem is not CodeRow row) return;
            var events = HistoryService.Store.Events(row.Code, From, To);
            EventsGrid.ItemsSource = events.Select(r => new EventRow(
                r.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                r.Kind == HistoryKind.Scan ? "Vision quét" : "Khuôn báo",
                r.Result, r.FixtureNo > 0 ? r.FixtureNo.ToString("00") : "", r.Note)).ToList();
            DetailTitle.Text = $"Mã {row.Code}: {events.Count} sự kiện";
        }
    }
}
