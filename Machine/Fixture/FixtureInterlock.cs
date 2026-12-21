using Communication.Common.Config;
using Communication.Fixtures;

namespace Machine.Fixture
{
    /// <summary>
    /// Khóa an toàn đóng / mở khuôn (chỉ áp cho chạy tự động; bấm tay không bị chặn).
    ///  Đóng: chỉ khi khuôn đang mở và có hàng (bit có hàng PLC M1001, hoặc người dùng xác nhận).
    ///  Mở:   không mở khi có slot đang test (BUSY) hoặc mã chưa có kết quả cuối; khuôn kề vừa lỗi khi mở thì không mở.
    ///  Chế độ khuôn chồng: khuôn trên không mở khi khuôn ngay dưới đang mở (hoặc chưa rõ) - va chạm robot.
    ///  Chế độ 2 bên A/B: mỗi bên 1 khuôn mở. Chế độ 1 khuôn: toàn hệ thống 1 khuôn mở; thêm: khuôn ngay trên
    ///  (khuôn có ô "Dưới" = số khuôn này) có BẤT KỲ bất thường nào (mất kết nối, chưa rõ mở / đóng, lỗi mở, lỗi chờ xử lý,
    ///  mã cần kiểm tra, báo ERROR, đang bị tắt) thì khuôn dưới không được mở.
    /// </summary>
    public static class FixtureInterlock
    {
        /// <summary>Lý do không được đóng, hoặc null nếu đóng được.</summary>
        // Lý do KHÔNG được đóng khuôn u (dùng cho lệnh đóng bấm tay); null = được đóng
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
        /// ignoreBelow: bỏ qua luật khuôn dưới (OPEN ALL xét riêng).
        /// </summary>
        // Lý do KHÔNG được mở khuôn u; null = được mở. all = mọi khuôn; jobReason = lý do từ hàng đợi mã; ignoreBelow = bỏ kiểm khuôn dưới
        public static string? OpenBlockReason(FixtureUnit u, IReadOnlyList<FixtureUnit> all, string? jobReason, bool ignoreBelow = false)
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

            // Khuôn kề trên / kề dưới đang lỗi mở: không mở khuôn này
            // Xét mọi khuôn khác: khuôn KỀ TRÊN hoặc KỀ DƯỚI đang lỗi khi mở thì khuôn này không được mở
            foreach (var d in all)
            {
                // Bỏ qua chính nó và khuôn không lỗi mở
                if (d == u || !d.OpenFaulted) continue;
                // Kề nhau: khuôn này nằm trên d (BelowNo của u = d), hoặc d nằm trên khuôn này (BelowNo của d = u)
                bool neighbour = (u.BelowNo > 0 && d.FixtureNo == u.BelowNo) || (d.BelowNo > 0 && d.BelowNo == u.FixtureNo);
                if (neighbour) return $"{u.Name}: {d.Name} (khuôn {d.FixtureNo:00}) báo lỗi khi mở, khuôn kề trên / dưới không được mở";
            }

            // Chế độ mở của khuôn (cấu hình): khuôn chồng / 2 bên A-B / 1 khuôn
            string mode = u.OpenMode;

            // Chế độ 1 khuôn: khuôn ngay trên có bất thường → khuôn này (khuôn dưới) không được mở
            // CHẾ ĐỘ 1 KHUÔN: kiểm thêm khuôn ngay phía trên
            if (mode == DeviceSchemas.OpenModeSingle)
            {
                // Khuôn trên = khuôn có ô 'Dưới' trỏ tới khuôn này
                foreach (var up in all.Where(d => d != u && d.BelowNo > 0 && d.BelowNo == u.FixtureNo))
                {
                    // Khuôn trên có bất thường gì không (mất kết nối, lỗi, chưa rõ trạng thái, slot lỗi, cần kiểm, ...)
                    string? why = up.Abnormality();
                    // Có bất thường → khuôn dưới (khuôn này) không được mở
                    if (why != null)
                        return $"{u.Name}: khuôn trên ({up.Name}, khuôn {up.FixtureNo:00}) {why}, khuôn dưới không được mở";
                }
                // Khuôn trên đang TẮT trong cấu hình (app không theo dõi được) → cũng không cho mở khuôn dưới
                foreach (var (name, no) in u.DisabledUppers())
                    return $"{u.Name}: khuôn trên ({name}, khuôn {no:00}) đang TẮT trong cấu hình, không biết tình trạng nên khuôn dưới không được mở. " +
                           "Không dùng khuôn đó nữa thì xóa ô 'Dưới' của nó";
            }

            // CHẾ ĐỘ 2 BÊN hoặc 1 KHUÔN: mỗi phạm vi chỉ được mở 1 khuôn
            if (mode != DeviceSchemas.OpenModeStacked)
            {
                // Chế độ 2 bên / 1 khuôn: trong phạm vi (cùng bên, hoặc cả hệ thống) chỉ 1 khuôn được mở
                // Xét mọi khuôn khác
                foreach (var d in all)
                {
                    if (d == u) continue;
                    // Chế độ 2 bên: chỉ xét khuôn cùng bên (A với A, B với B)
                    if (mode == DeviceSchemas.OpenModeSides && d.Side != u.Side) continue;
                    // Tên phạm vi để ghi vào câu báo lỗi
                    string scope = mode == DeviceSchemas.OpenModeSides ? $"bên {u.Side}" : "hệ thống";
                    // Có khuôn khác trong phạm vi đang mở → không mở thêm
                    if (d.IsOpen == true) return $"{u.Name}: {d.Name} (khuôn {d.FixtureNo:00}) đang mở, mỗi {scope} chỉ được mở 1 khuôn";
                    // Có khuôn chưa rõ mở / đóng → không mở (an toàn)
                    if (d.IsOpen == null) return $"{u.Name}: chưa biết {d.Name} (khuôn {d.FixtureNo:00}) đang mở hay đóng, kiểm trạng thái trước";
                }
                // Không vướng gì → được mở
                return null;
            }

            // CHẾ ĐỘ KHUÔN CHỒNG: khuôn này có khuôn dưới thì kiểm khuôn dưới (trừ khi gọi với ignoreBelow)
            if (!ignoreBelow && u.BelowNo > 0)
            {
                // Tìm khuôn dưới theo số trong ô 'Dưới'
                var below = all.FirstOrDefault(d => d != u && d.FixtureNo == u.BelowNo);
                if (below != null)
                {
                    // Khuôn dưới đang mở → mở khuôn trên sẽ va robot → không mở
                    if (below.IsOpen == true) return $"{u.Name}: khuôn dưới ({below.Name}, khuôn {u.BelowNo:00}) đang mở, mở lên sẽ va chạm robot";
                    // Không biết khuôn dưới mở hay đóng → không mở
                    if (below.IsOpen == null) return $"{u.Name}: chưa biết khuôn dưới ({below.Name}) đang mở hay đóng, bấm 'Kiểm trạng thái' ở khuôn đó trước";
                }
            }
            // Qua hết → được mở
            return null;
        }
    }
}
