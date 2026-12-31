using Communication.Fixtures;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Machine.Fixture;
using UI.Common;

namespace UI.Run
{
    /// <summary>
    /// Một ô khuôn trên màn Tự động: tên, kết nối, cửa mở / đóng, tín hiệu đang báo PLC (D1001),
    /// mã đang test, trạng thái từng slot, lỗi chờ xử lý và nút Reset.
    /// Chỉ đọc từ FixtureUnit / TestJobQueue (Refresh gọi định kỳ), không tự quyết định gì.
    /// </summary>
    public partial class FixtureTileViewModel : ViewModelBase
    {
        // Khuôn mà ô này hiển thị
        private readonly FixtureUnit _unit;
        // Để gọi Reset (gửi ASK, khuôn trả lời thì xóa lỗi chờ xử lý)
        private readonly FixtureSystem _system;

        public FixtureTileViewModel(FixtureUnit unit, FixtureSystem system)
        {
            _unit = unit;
            _system = system;
        }

        /// <summary>Khuôn của ô này (để so khi danh sách khuôn thay đổi).</summary>
        public FixtureUnit Unit => _unit;

        // Tiêu đề ô: "Khuôn 01 – tên"
        [ObservableProperty] private string _title = "";
        // "Đã kết nối" / "Mất kết nối"
        [ObservableProperty] private string _connText = "";
        // "Đang mở" / "Đang đóng" / "Chưa rõ" (+ "đang gửi lệnh")
        [ObservableProperty] private string _doorText = "";
        // Tín hiệu cửa: thanh ghi kết quả của khuôn (vd D1003) = 0 / có kết quả / lỗi (6); 'mở, trống' chỉ ghi nhận trên app
        [ObservableProperty] private string _signalText = "";
        // Mã đang test và bước (hoặc "Không có mã")
        [ObservableProperty] private string _codeText = "";
        // Trạng thái từng slot, vd "1: PASS (có bản)  2: BUSY"
        [ObservableProperty] private string _slotsText = "";
        // Thông báo mới nhất của khuôn
        [ObservableProperty] private string _messageText = "";
        // Lỗi chờ xử lý (rỗng = không lỗi)
        [ObservableProperty] private string _faultText = "";
        // Mức hiển thị để tô màu ô: Fault, Off, Open, Closed, Unknown
        [ObservableProperty] private string _level = "Unknown";
        // Đang reset: khóa nút
        [ObservableProperty] private bool _resetting;

        /// <summary>Đọc lại trạng thái khuôn và hàng đợi mã để vẽ ô. Gọi trên luồng giao diện.</summary>
        public void Refresh(IReadOnlyList<FixtureJob> jobs, TestJobQueue queue)
        {
            var u = _unit;
            int no = u.FixtureNo;

            Title = $"Khuôn {no:00} – {u.Name}";
            ConnText = u.IsConnected ? "Đã kết nối" : "Mất kết nối";
            DoorText = (u.IsOpen == true ? "Đang mở" : u.IsOpen == false ? "Đang đóng" : "Chưa rõ") + (u.Busy ? " (đang gửi lệnh…)" : "");

            // Tín hiệu cửa (mã đang ghi trong thanh ghi kết quả của khuôn này, hoặc trạng thái chỉ ghi nhận trên app).
            // Hiện đúng địa chỉ thanh ghi của khuôn (ô 'Thanh ghi kết quả' trong cấu hình khuôn), nhiều slot thì cách dấu phẩy.
            var regs = SlotAddressing.Resolve(u.Config.GetString("ResultReg"), u.Slots.Count, out _).Where(r => !string.IsNullOrEmpty(r));
            string reg = string.Join(", ", regs);
            if (reg.Length == 0) reg = "thanh ghi kết quả (chưa đặt)";
            SignalText = u.Door switch
            {
                DoorSignal.Empty => $"Mở, trống ({reg} = 0)",
                DoorSignal.Results => $"{reg} = mã kết quả, chờ gắp ra",
                DoorSignal.Fault => $"{reg} = mã LỖI",
                _ => $"{reg} = 0 (chưa có kết quả)",
            };

            // Mã đang gắn với khuôn này
            var job = jobs.FirstOrDefault(j => j.FixtureNo == no);
            string pick = queue.NeedsPickOut(no) ? " – chờ gắp ra" : "";
            CodeText = job == null
                ? "Không có mã" + pick
                : $"Mã {job.Code}: {StepText(job.Step)}" + (job.Result != SlotState.Unknown ? $" ({job.Result.ToString().ToUpperInvariant()})" : "") + pick;

            // Từng slot: trạng thái + có bản theo PLC
            SlotsText = string.Join("   ", u.Slots.Select(s =>
                $"{s.Number}: {s.State.ToString().ToUpperInvariant()}" +
                (s.HasSample == true ? " (có bản)" : s.HasSample == false ? " (trống)" : "")));

            MessageText = u.Message;
            FaultText = u.AutoFault ?? "";

            // Màu ô: lỗi > mất kết nối > mở > đóng > chưa rõ
            Level = u.AutoFault != null ? "Fault"
                  : !u.IsConnected ? "Off"
                  : u.IsOpen == true ? "Open"
                  : u.IsOpen == false ? "Closed"
                  : "Unknown";
        }

        /// <summary>Chữ của bước mã test.</summary>
        private static string StepText(JobStep step) => step switch
        {
            JobStep.Placed => "đã đặt hàng, chờ đóng",
            JobStep.Closed => "đã đóng, chờ START",
            JobStep.Started => "đang test",
            JobStep.Done => "test xong",
            JobStep.NeedsCheck => "cần kiểm tra",
            _ => step.ToString(),
        };

        /// <summary>
        /// Nút Reset: gửi ASK cho khuôn (như nút RESET ở tab Kết nối). Khuôn trả lời thì app xóa lỗi chờ xử lý
        /// và cập nhật trạng thái slot; khuôn dùng lại được trong chạy tự động.
        /// </summary>
        [RelayCommand]
        private async Task ResetAsync()
        {
            if (Resetting) return;
            Resetting = true;
            try
            {
                string? error = await _system.ResetAsync(_unit);
                MessageText = error == null ? "RESET xong" : "RESET lỗi: " + error;
            }
            finally { Resetting = false; }
        }
    }
}
