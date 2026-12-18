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
        public static string? CloseBlockReason(FixtureUnit u)
        {
            if (u.IsOpen == false) return $"{u.Name}: khuôn đang đóng rồi";
            if (u.Slots.All(x => x.HasSample == null)) return $"{u.Name}: chưa biết có hàng không (chưa đọc được bit có hàng PLC)";
            if (!u.Slots.Any(x => x.HasSample == true)) return $"{u.Name}: không có hàng, không được đóng";
            return null;
        }

        /// <summary>
        /// Lý do không được mở, hoặc null nếu mở được. all: các khuôn đang bật (kể cả u). jobReason: lý do từ hàng đợi mã (null = không chặn).
        /// ignoreBelow: bỏ qua luật khuôn dưới (OPEN ALL xét riêng).
        /// </summary>
        public static string? OpenBlockReason(FixtureUnit u, IReadOnlyList<FixtureUnit> all, string? jobReason, bool ignoreBelow = false)
        {
            if (u.IsOpen == true) return $"{u.Name}: khuôn đang mở rồi";

            if (u.AutoFault != null) return $"{u.Name}: đang lỗi chờ xử lý ({u.AutoFault}), bấm Reset sau khi xử lý xong";

            if (jobReason != null) return $"{u.Name}: {jobReason}";              // mã chưa có kết quả cuối thì không mở

            var busy = u.Slots.FirstOrDefault(x => x.State == SlotState.Busy);
            if (busy != null) return $"{u.Name}: {busy.Title} đang test, chưa được mở";

            // Khuôn kề trên / kề dưới đang lỗi mở: không mở khuôn này
            foreach (var d in all)
            {
                if (d == u || !d.OpenFaulted) continue;
                bool neighbour = (u.BelowNo > 0 && d.FixtureNo == u.BelowNo) || (d.BelowNo > 0 && d.BelowNo == u.FixtureNo);
                if (neighbour) return $"{u.Name}: {d.Name} (khuôn {d.FixtureNo:00}) báo lỗi khi mở, khuôn kề trên / dưới không được mở";
            }

            string mode = u.OpenMode;

            // Chế độ 1 khuôn: khuôn ngay trên có bất thường → khuôn này (khuôn dưới) không được mở
            if (mode == DeviceSchemas.OpenModeSingle)
            {
                foreach (var up in all.Where(d => d != u && d.BelowNo > 0 && d.BelowNo == u.FixtureNo))
                {
                    string? why = up.Abnormality();
                    if (why != null)
                        return $"{u.Name}: khuôn trên ({up.Name}, khuôn {up.FixtureNo:00}) {why}, khuôn dưới không được mở";
                }
                foreach (var (name, no) in u.DisabledUppers())
                    return $"{u.Name}: khuôn trên ({name}, khuôn {no:00}) đang TẮT trong cấu hình, không biết tình trạng nên khuôn dưới không được mở. " +
                           "Không dùng khuôn đó nữa thì xóa ô 'Dưới' của nó";
            }

            if (mode != DeviceSchemas.OpenModeStacked)
            {
                // Chế độ 2 bên / 1 khuôn: trong phạm vi (cùng bên, hoặc cả hệ thống) chỉ 1 khuôn được mở
                foreach (var d in all)
                {
                    if (d == u) continue;
                    if (mode == DeviceSchemas.OpenModeSides && d.Side != u.Side) continue;
                    string scope = mode == DeviceSchemas.OpenModeSides ? $"bên {u.Side}" : "hệ thống";
                    if (d.IsOpen == true) return $"{u.Name}: {d.Name} (khuôn {d.FixtureNo:00}) đang mở, mỗi {scope} chỉ được mở 1 khuôn";
                    if (d.IsOpen == null) return $"{u.Name}: chưa biết {d.Name} (khuôn {d.FixtureNo:00}) đang mở hay đóng, kiểm trạng thái trước";
                }
                return null;
            }

            if (!ignoreBelow && u.BelowNo > 0)
            {
                var below = all.FirstOrDefault(d => d != u && d.FixtureNo == u.BelowNo);
                if (below != null)
                {
                    if (below.IsOpen == true) return $"{u.Name}: khuôn dưới ({below.Name}, khuôn {u.BelowNo:00}) đang mở, mở lên sẽ va chạm robot";
                    if (below.IsOpen == null) return $"{u.Name}: chưa biết khuôn dưới ({below.Name}) đang mở hay đóng, bấm 'Kiểm trạng thái' ở khuôn đó trước";
                }
            }
            return null;
        }
    }
}
