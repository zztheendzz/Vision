using History.Model;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace History.service
{
    /// <summary>
    /// Lịch sử chạy và quét sản phẩm. Mỗi ngày một thư mục <c>yyyy-MM-dd</c> chứa một file <c>data.db</c> (SQLite, bật WAL).
    /// Ghi không bao giờ ném lỗi ra ngoài (lịch sử hỏng không được làm dừng máy): lỗi nằm ở <see cref="LastError"/>.
    /// Tìm kiếm mở lần lượt các file của khoảng ngày được chọn; số lần quét và số lần Repair tính trong khoảng ngày đó.
    /// Muốn xóa lịch sử cũ thì xóa thư mục của ngày đó.
    /// </summary>
    public sealed class HistoryStore
    {
        public const string DbFileName = "data.db";
        public const string RepairResult = "REPAIR";

        private readonly string _root;
        private readonly object _lock = new();

        public HistoryStore(string rootDirectory) => _root = rootDirectory;

        public string RootDirectory => _root;

        /// <summary>Lỗi ghi gần nhất (null = chưa có lỗi hoặc đã ghi được lại).</summary>
        public string? LastError { get; private set; }

        public string DayDirectory(DateTime day) => Path.Combine(_root, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        public string DayFile(DateTime day) => Path.Combine(DayDirectory(day), DbFileName);

        // ---------- Ghi ----------

        /// <summary>Ghi một sự kiện vào file của ngày chứa <c>record.Time</c>. Trả về false nếu ghi lỗi (xem LastError).</summary>
        public bool Record(HistoryRecord record)
        {
            string code = (record.Code ?? "").Trim();
            if (code.Length == 0) return false;

            lock (_lock)
            {
                try
                {
                    Directory.CreateDirectory(DayDirectory(record.Time));
                    using var db = Open(DayFile(record.Time), create: true);
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "INSERT INTO events (time, code, kind, result, fixture_no, note) VALUES ($t, $c, $k, $r, $f, $n)";
                    cmd.Parameters.AddWithValue("$t", record.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                    cmd.Parameters.AddWithValue("$c", code);
                    cmd.Parameters.AddWithValue("$k", (int)record.Kind);
                    cmd.Parameters.AddWithValue("$r", (record.Result ?? "").Trim().ToUpperInvariant());
                    cmd.Parameters.AddWithValue("$f", record.FixtureNo);
                    cmd.Parameters.AddWithValue("$n", record.Note ?? "");
                    cmd.ExecuteNonQuery();
                    LastError = null;
                    return true;
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                {
                    LastError = ex.Message;
                    return false;
                }
            }
        }

        // ---------- Tìm ----------

        /// <summary>Mọi ngày trong khoảng có file dữ liệu, ngày cũ trước.</summary>
        public IReadOnlyList<DateTime> Days(DateTime from, DateTime to)
        {
            var days = new List<DateTime>();
            if (to < from) return days;
            for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
                if (File.Exists(DayFile(d))) days.Add(d);
            return days;
        }

        /// <summary>Tìm các mã theo điều kiện, tóm tắt từng mã (số lần quét, số lần Repair, kết quả gần nhất). Mới nhất trước.</summary>
        public IReadOnlyList<CodeSummary> Search(HistoryQuery query)
        {
            string text = (query.CodeContains ?? "").Trim();
            string result = (query.Result ?? "").Trim().ToUpperInvariant();

            var byCode = new Dictionary<string, List<HistoryRecord>>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in ReadDays(query.FromDate, query.ToDate, text))
            {
                if (!byCode.TryGetValue(record.Code, out var list)) byCode[record.Code] = list = new List<HistoryRecord>();
                list.Add(record);
            }

            var summaries = new List<CodeSummary>();
            foreach (var (code, events) in byCode)
            {
                if (result.Length > 0 && !events.Any(e => e.Result == result)) continue;

                var ordered = events.OrderBy(e => e.Time).ToList();
                var last = ordered[^1];
                int lastFixture = ordered.LastOrDefault(e => e.Kind == HistoryKind.Fixture)?.FixtureNo ?? 0;
                summaries.Add(new CodeSummary(
                    code,
                    ScanCount: ordered.Count(e => e.Kind == HistoryKind.Scan),
                    RepairCount: ordered.Count(e => e.Kind == HistoryKind.Fixture && e.Result == RepairResult),
                    LastResult: last.Result,
                    LastKind: last.Kind,
                    LastFixtureNo: lastFixture,
                    LastTime: last.Time,
                    FirstTime: ordered[0].Time));
            }

            return summaries.OrderByDescending(s => s.LastTime).Take(Math.Max(1, query.MaxCodes)).ToList();
        }

        /// <summary>Toàn bộ sự kiện của một mã (đúng mã, không phân biệt hoa thường) trong khoảng ngày, cũ trước.</summary>
        public IReadOnlyList<HistoryRecord> Events(string code, DateTime from, DateTime to)
        {
            code = (code ?? "").Trim();
            if (code.Length == 0) return Array.Empty<HistoryRecord>();
            return ReadDays(from, to, code).Where(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase))
                                           .OrderBy(r => r.Time).ToList();
        }

        private IEnumerable<HistoryRecord> ReadDays(DateTime from, DateTime to, string codeContains)
        {
            foreach (var day in Days(from, to))
            {
                List<HistoryRecord> rows;
                lock (_lock)
                {
                    try { rows = ReadDay(DayFile(day), codeContains); }
                    catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                    {
                        LastError = $"Không đọc được {DayFile(day)}: {ex.Message}";
                        continue;
                    }
                }
                foreach (var r in rows) yield return r;
            }
        }

        private static List<HistoryRecord> ReadDay(string file, string codeContains)
        {
            var rows = new List<HistoryRecord>();
            using var db = Open(file, create: false);
            using var cmd = db.CreateCommand();
            if (codeContains.Length > 0)
            {
                cmd.CommandText = "SELECT time, code, kind, result, fixture_no, note FROM events WHERE code LIKE $p ESCAPE '\\' ORDER BY time";
                cmd.Parameters.AddWithValue("$p", "%" + EscapeLike(codeContains) + "%");
            }
            else
            {
                cmd.CommandText = "SELECT time, code, kind, result, fixture_no, note FROM events ORDER BY time";
            }

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!DateTime.TryParseExact(reader.GetString(0), "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
                                            DateTimeStyles.None, out var time)) continue;
                rows.Add(new HistoryRecord(time, reader.GetString(1), (HistoryKind)reader.GetInt32(2),
                                           reader.GetString(3), reader.GetInt32(4), reader.GetString(5)));
            }
            return rows;
        }

        internal static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

        private static SqliteConnection Open(string file, bool create)
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = file,
                Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
                Pooling = false          // đóng là nhả file ngay, người dùng xóa thư mục ngày cũ được
            };
            var db = new SqliteConnection(builder.ToString());
            db.Open();
            if (create)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText =
                    "PRAGMA journal_mode=WAL;" +
                    "CREATE TABLE IF NOT EXISTS events (" +
                    " id INTEGER PRIMARY KEY AUTOINCREMENT," +
                    " time TEXT NOT NULL," +
                    " code TEXT NOT NULL," +
                    " kind INTEGER NOT NULL," +
                    " result TEXT NOT NULL," +
                    " fixture_no INTEGER NOT NULL DEFAULT 0," +
                    " note TEXT NOT NULL DEFAULT '');" +
                    "CREATE INDEX IF NOT EXISTS ix_events_code ON events(code);";
                cmd.ExecuteNonQuery();
            }
            return db;
        }
    }
}
