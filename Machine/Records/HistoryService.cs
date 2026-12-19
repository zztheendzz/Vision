using Communication.Fixtures;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Vision.Runtime;
using Machine.Calibration;
using Machine.Cycle;
using History.service;
using History.Model;

namespace Machine.Records
{
    /// <summary>
    /// Điểm ghi lịch sử chung của app: %AppData%/VisionGraph/History/yyyy-MM-dd/data.db.
    /// Ghi chạy ở luồng nền, không chặn giao diện; lỗi ghi không làm dừng máy (xem <see cref="LastError"/>).
    /// </summary>
    public static class HistoryService
    {
        public static HistoryStore Store { get; } = new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "History"));

        public static string? LastError => Store.LastError;

        /// <summary>Vision quét được mã của một sản phẩm; verdict là kết luận cuối của lần chạy (OK / NG / ERROR).</summary>
        public static void Scan(string code, RunVerdict verdict)
            => Write(new HistoryRecord(DateTime.Now, code, HistoryKind.Scan, verdict.ToString().ToUpperInvariant()));

        /// <summary>Khuôn báo kết quả cho mã (PASS / FAIL / REPAIR / NAN / ERROR).</summary>
        public static void Fixture(string code, int fixtureNo, SlotState state)
            => Write(new HistoryRecord(DateTime.Now, code, HistoryKind.Fixture, state.ToString().ToUpperInvariant(), fixtureNo));

        /// <summary>Ghi một bản ghi lịch sử xuống kho trên luồng nền (không làm chậm vòng chạy).</summary>
        private static void Write(HistoryRecord record) => _ = Task.Run(() => Store.Record(record));
    }
}
