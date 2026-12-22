using System.Windows.Controls;

namespace UI.Run
{
    /// <summary>Màn Tự động: ô khuôn, log, ảnh vừa xử lý. Logic nằm ở AutoScreenViewModel.</summary>
    public partial class AutoScreenView : UserControl
    {
        public AutoScreenView() => InitializeComponent();

        /// <summary>Log có dòng mới → cuộn xuống cuối.</summary>
        private void Log_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (sender is TextBox box) box.ScrollToEnd();
        }
    }
}
