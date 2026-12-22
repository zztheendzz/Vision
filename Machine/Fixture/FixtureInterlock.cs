using Communication.Fixtures;

namespace Machine.Fixture
{
    /// <summary>
    /// Khóa an toàn đóng / mở khuôn (chỉ áp cho chạy tự động; bấm tay không bị chặn).
    ///  Đóng: chỉ khi khuôn đang mở và có hàng (bit có hàng PLC M1001, hoặc người dùng xác nhận).
    ///  Mở:   không mở khi đang lỗi chờ xử lý, có slot đang test (BUSY) hoặc mã chưa có kết quả cuối.
    ///  Khuôn chồng (mỗi chồng chỉ mở trên HOẶC dưới; quan hệ trên / dưới khai ở ô 'Dưới' của khuôn trên):
    ///   - Mở khuôn TRÊN: chỉ chặn khi khuôn dưới ĐANG MỞ (hoạt động bình thường). Khuôn dưới lỗi, mất kết nối,
    ///     chưa rõ mở / đóng, bị tắt → khuôn trên vẫn chạy bình thường; app báo PLC mã ERROR vào thanh ghi khuôn dưới
    ///     (FixtureHandshake.ReportFaultsAsync).
    ///   - Mở khuôn DƯỚI: khuôn trên đang mở, hoặc có BẤT KỲ bất thường nào (mất kết nối, chưa rõ mở / đóng, lỗi mở,
    ///     lỗi chờ xử lý, mã cần kiểm tra, báo ERROR, đang bị tắt) → không mở.
    ///  (Chế độ "2 bên A/B" và "1 khuôn" đã bỏ khỏi code; bản lưu ở Docs/DaBo/CheDoMoKhuon_2Ben_1Khuon.md)
    /// </summary>
    public static class FixtureInterlock
    {
        /// <summary>Lý do không được đóng, hoặc null nếu đóng được.</summary>
        public static string? CloseBlockReason(FixtureUnit u)
        {
            // Đã đóng rồi thì không đóng nữa
            if (u.IsOpen == false) return $"{u.Name}: khuôn đang đóng rồi";
            // Chưa slot nào biết có hàng hay không (chưa đọc được M1001) → chưa cho đóng
            if (u.Slots.All(x => x.HasSample == null)) return $"{u.Name}: chưa biết có hàng không (chưa đọc được bit có hàng PLC)";
            // Không slot nào có hàng → không cho đóng (tránh đóng khuôn rỗng)
            if (!u.Slots.Any(x => x.HasSample == true)) return $"{u.Name}: không có hàng, không được đóng";
            // Qua hết các điều kiện → được đóng
            return null;
        }

        /// <summary>
        /// Lý do không được mở, hoặc null nếu mở được. all: các khuôn đang bật (kể cả u). jobReason: lý do từ hàng đợi mã (null = không chặn).
        /// </summary>
        public static string? OpenBlockReason(FixtureUnit u, IReadOnlyList<FixtureUnit> all, string? jobReason)
        {
            // Đã mở rồi thì không mở nữa
            if (u.IsOpen == true) return $"{u.Name}: khuôn đang mở rồi";

            // Khuôn đang 'lỗi chờ xử lý' → không mở (chờ người bấm Reset khuôn)
            if (u.AutoFault != null) return $"{u.Name}: đang lỗi chờ xử lý ({u.AutoFault}), bấm Reset sau khi xử lý xong";

            // Hàng đợi mã báo chưa được mở (vd mã đang test chưa có kết quả cuối)
            if (jobReason != null) return $"{u.Name}: {jobReason}";              // mã chưa có kết quả cuối thì không mở

            // Tìm slot đang test (BUSY)
            var busy = u.Slots.FirstOrDefault(x => x.State == SlotState.Busy);
            // Có slot đang test → không mở
            if (busy != null) return $"{u.Name}: {busy.Title} đang test, chưa được mở";

            // KHUÔN CHỒNG: mỗi chồng chỉ mở trên HOẶC dưới
            {
                // (a) Khuôn này là khuôn TRÊN (ô 'Dưới' có số): chỉ chặn khi khuôn dưới ĐANG MỞ (hoạt động bình thường)
                if (u.BelowNo > 0)
                {
                    // Tìm khuôn dưới theo số trong ô 'Dưới' (chỉ trong các khuôn đang bật)
                    var below = all.FirstOrDefault(d => d != u && d.FixtureNo == u.BelowNo);
                    // Khuôn dưới đang mở → mở khuôn trên sẽ va robot → không mở
                    if (below != null && below.IsOpen == true && below.IsConnected)
                        return $"{u.Name}: khuôn dưới ({below.Name}, khuôn {u.BelowNo:00}) đang mở, mở lên sẽ va chạm robot";
                    // Còn lại (khuôn dưới đóng, lỗi, mất kết nối, chưa rõ, bị tắt): khuôn trên chạy bình thường.
                    // Khuôn dưới lỗi / mất kết nối đã được báo PLC mã ERROR (FixtureHandshake.ReportFaultsAsync)
                }

                // (b) Khuôn này là khuôn DƯỚI (khuôn khác có ô 'Dưới' = số khuôn này): khuôn trên phải đóng và không bất thường
                foreach (var up in all.Where(d => d != u && d.BelowNo > 0 && d.BelowNo == u.FixtureNo))
                {
                    // Khuôn trên đang mở → không mở thêm khuôn dưới (mỗi chồng chỉ mở trên HOẶC dưới)
                    if (up.IsOpen == true)
                        return $"{u.Name}: khuôn trên ({up.Name}, khuôn {up.FixtureNo:00}) đang mở, mỗi chồng chỉ được mở khuôn trên HOẶC khuôn dưới";
                    // Khuôn trên có bất thường (mất kết nối, lỗi, chưa rõ trạng thái, lỗi mở, cần kiểm, ERROR) → không mở khuôn dưới
                    string? why = up.Abnormality();
                    if (why != null)
                        return $"{u.Name}: khuôn trên ({up.Name}, khuôn {up.FixtureNo:00}) {why}, khuôn dưới không được mở";
                }
                // Khuôn trên đang TẮT trong cấu hình (app không theo dõi được) → không mở khuôn dưới
                foreach (var (name, no) in u.DisabledUppers())
                    return $"{u.Name}: khuôn trên ({name}, khuôn {no:00}) đang TẮT trong cấu hình, không biết tình trạng nên khuôn dưới không được mở. " +
                           "Không dùng khuôn đó nữa thì xóa ô 'Dưới' của nó";
            }
            // Qua hết → được mở
            return null;
        }
    }
}
