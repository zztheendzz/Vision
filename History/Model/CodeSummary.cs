using System;
using System.Collections.Generic;
using System.Text;

namespace History.Model
{
    /// <summary>Loại sự kiện trong lịch sử.</summary>
    public enum HistoryKind
    {
        /// <summary>Vision quét được mã của một sản phẩm; kết quả là kết luận cuối của lần chạy (OK / NG / ERROR).</summary>
        Scan = 0,

        /// <summary>Khuôn test báo kết quả cho mã (PASS / FAIL / REPAIR / NAN / ERROR).</summary>
        Fixture = 1
    }

    /// <summary>Một dòng lịch sử.</summary>
    public sealed record HistoryRecord(DateTime Time, string Code, HistoryKind Kind, string Result, int FixtureNo = 0, string Note = "");

    /// <summary>Điều kiện tìm. Ngày tính theo giờ máy, gồm cả ngày đầu và ngày cuối.</summary>
    public sealed class HistoryQuery
    {
        public DateTime FromDate { get; set; } = DateTime.Today.AddDays(-29);
        public DateTime ToDate { get; set; } = DateTime.Today;

        /// <summary>Một phần của mã (không phân biệt hoa thường). Trống = mọi mã.</summary>
        public string CodeContains { get; set; } = "";

        /// <summary>Chỉ lấy mã có ít nhất một sự kiện mang kết quả này (ví dụ "OK", "FAIL", "REPAIR"). Trống = mọi kết quả.</summary>
        public string Result { get; set; } = "";

        /// <summary>Số mã tối đa trả về (mới nhất trước).</summary>
        public int MaxCodes { get; set; } = 1000;
    }

    /// <summary>Tóm tắt một mã trong khoảng ngày đang tìm.</summary>
    public sealed record CodeSummary(
        string Code,
        int ScanCount,
        int RepairCount,
        string LastResult,
        HistoryKind LastKind,
        int LastFixtureNo,
        DateTime LastTime,
        DateTime FirstTime);

}
