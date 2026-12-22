using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Machine.Fixture;
using UI.Common;

namespace UI.Run
{
    /// <summary>
    /// Màn Tự động: một ô cho mỗi khuôn đang bật (trạng thái + nút Reset), nút bật / tắt tự động.
    /// Ảnh vừa xử lý và log lấy thẳng từ RunViewModel (DebugDisplay, OutputText).
    /// Cập nhật bằng đồng hồ 500 ms trên luồng giao diện: đơn giản, không phải nối sự kiện từ luồng nền.
    /// </summary>
    public partial class AutoScreenViewModel : ViewModelBase
    {
        // Danh sách khuôn + hàng đợi mã
        private readonly FixtureSystem _fixtures;
        // Vòng chạy tự động (bật / tắt, trạng thái)
        private readonly RunViewModel _run;
        // Đồng hồ cập nhật màn hình
        private readonly DispatcherTimer _timer;

        public AutoScreenViewModel(FixtureSystem fixtures, RunViewModel run)
        {
            _fixtures = fixtures;
            _run = run;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _timer.Tick += (_, _) => Refresh();
            _timer.Start();
            Refresh();
        }

        /// <summary>Các ô khuôn, theo số khuôn.</summary>
        public ObservableCollection<FixtureTileViewModel> Tiles { get; } = new();

        /// <summary>Nút bật / tắt tự động: dùng lại lệnh của màn chạy.</summary>
        public ICommand ToggleAutoCommand => _run.ToggleAutoCommand;

        // "ĐANG CHẠY TỰ ĐỘNG" / "Đang dừng"
        [ObservableProperty] private string _autoText = "";
        // Chữ trên nút: "Tắt tự động" / "Bật tự động"
        [ObservableProperty] private string _toggleText = "";
        // true = đang chạy tự động (tô màu thanh trên)
        [ObservableProperty] private bool _isAutoRunning;
        // Tóm tắt hàng đợi mã: "Hàng đợi: 3 mã (1 chưa xác nhận)"
        [ObservableProperty] private string _queueText = "";

        /// <summary>Đọc lại khuôn, hàng đợi mã và trạng thái tự động.</summary>
        private void Refresh()
        {
            // Trạng thái chạy tự động
            IsAutoRunning = _run.IsAutoRunning;
            AutoText = IsAutoRunning ? "ĐANG CHẠY TỰ ĐỘNG" : "Đang dừng";
            ToggleText = IsAutoRunning ? "Tắt tự động" : "Bật tự động";

            // Khuôn đang bật, theo số khuôn
            var units = _fixtures.Enabled.OrderBy(u => u.FixtureNo).ToList();

            // Danh sách khuôn đổi (thêm / bớt / đổi thứ tự) → dựng lại các ô
            if (units.Count != Tiles.Count || units.Where((u, i) => !ReferenceEquals(Tiles[i].Unit, u)).Any())
            {
                Tiles.Clear();
                foreach (var u in units) Tiles.Add(new FixtureTileViewModel(u, _fixtures));
            }

            // Cập nhật từng ô
            var queue = _fixtures.Jobs;
            var jobs = queue.JobsSnapshot();
            foreach (var t in Tiles) t.Refresh(jobs, queue);

            // Hàng đợi mã
            int total = queue.QueueSnapshot().Count;
            int confirmed = queue.ConfirmedQueueCount();
            QueueText = $"Hàng đợi: {total} mã" + (total > confirmed ? $" ({total - confirmed} chưa xác nhận)" : "");
        }
    }
}
