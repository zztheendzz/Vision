namespace Machine.Fixture
{
    /// <summary>
    /// Trạng thái cửa khuôn app đang ghi nhận, kèm mã đã ghi vào thanh ghi kết quả slot (D1001...).
    /// D1001 chỉ là THÔNG TIN kết quả cho PLC; robot được vào khuôn hay không do bit cho phép vào
    /// (Hs.EnableBaseBit, M1161 + số khuôn − 1, FixtureHandshake) quyết định.
    /// </summary>
    public enum DoorSignal
    {
        /// <summary>D1001 = mã BUSY (mặc định 0): chưa có kết quả – khuôn đóng, đang test, chưa rõ, hoặc robot đã gắp ra.</summary>
        Closed,
        /// <summary>Khuôn mở, trống, chờ robot bỏ hàng. Chạy tự động CHỈ ghi nhận trên app (MarkDoor), không ghi mã EMPTY xuống D1001 (giữ 0).</summary>
        Empty,
        /// <summary>Khuôn đã test xong: D1001 = mã kết quả từng slot (PASS 2 / REPAIR 3 / FAIL 4 / NAN 5).</summary>
        Results,
        /// <summary>Khuôn lỗi / mất kết nối / chưa rõ trạng thái: D1001 = mã ERROR (mặc định 6) để PLC biết khuôn đang lỗi.</summary>
        Fault
    }
}
