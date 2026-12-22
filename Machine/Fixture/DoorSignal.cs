namespace Machine.Fixture
{
    /// <summary>
    /// Tín hiệu cửa khuôn app đang báo cho PLC qua thanh ghi kết quả slot (D1001...). PLC / robot coi giá trị khác 0 là khuôn ĐANG MỞ, được vào.
    /// </summary>
    public enum DoorSignal
    {
        /// <summary>Không được vào (mã BUSY, mặc định 0): khuôn đóng, đang đóng, đang test hoặc chưa rõ.</summary>
        Closed,
        /// <summary>Khuôn mở, trống: robot vào bỏ hàng (mã EMPTY, mặc định 1).</summary>
        Empty,
        /// <summary>Khuôn mở, đã test xong: robot vào gắp ra (mã kết quả từng slot: PASS / REPAIR / FAIL / NAN).</summary>
        Results,
        /// <summary>Khuôn lỗi / mất kết nối (chế độ khuôn chồng, khuôn dưới): mã ERROR (mặc định 6). PLC phải coi là LỖI, KHÔNG được vào.</summary>
        Fault
    }
}
