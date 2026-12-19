using Communication.Fixtures;

namespace Machine.Fixture
{
    /// <summary>Một slot (ô test hàng) của khuôn: kết quả test và có bản hay không (theo CHECKSENSOR).</summary>
    public sealed class FixtureSlot
    {
        /// <summary>Tạo slot với số thứ tự cho trước (bắt đầu từ 1).</summary>
        public FixtureSlot(int number) => Number = number;

        public int Number { get; }
        public string Title => $"Slot {Number}";

        /// <summary>Trạng thái / kết quả test khuôn báo gần nhất (hoặc người dùng chọn để gửi tay).</summary>
        public SlotState State { get; set; } = SlotState.Unknown;

        /// <summary>Có bản theo CHECKSENSOR: true / false, null = chưa kiểm (hoặc đã xóa để chờ trả lời mới).</summary>
        public bool? HasSample { get; set; }
    }
}
