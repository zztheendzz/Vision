using Communication.Common;
using Communication.Common.Config;
using Communication.Fixtures;
using Machine.Records;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Machine.Fixture
{
    /// <summary>Bước của một mã đang gắn với một khuôn.</summary>
    public enum JobStep
    {
        /// <summary>Robot đã đặt hàng vào khuôn (M739), đã gắn mã; khuôn CHƯA đóng, chưa gửi START.</summary>
        // Đã đặt hàng, đã gắn mã, chưa đóng / chưa START
        Placed,
        /// <summary>Đã gắn mã và khuôn đã đóng, đang gửi START (nếu app tắt giữa chừng thì không biết START đã đi chưa).</summary>
        // Đã đóng khuôn, đã gắn mã, CHƯA xác nhận START
        Closed,
        /// <summary>Đã gửi START, đang chờ khuôn test xong.</summary>
        // Đã gửi START, khuôn đang test
        Started,
        /// <summary>Khuôn đã báo kết quả cuối (PASS / FAIL...), chờ robot gắp ra.</summary>
        // Đã có kết quả cuối (PASS / FAIL / NAN), chờ robot gắp ra
        Done,
        /// <summary>Không chắc START đã gửi hay khuôn không trả lời khi hỏi STATE: cần người kiểm tra.</summary>
        // Có sự cố (START lỗi, khuôn báo ERROR, không trả lời STATE...): chờ người kiểm tra
        NeedsCheck
    }

    public sealed class QueuedCode
    {
        // Mã QR
        public string Code { get; set; } = "";
        // Lúc vào hàng đợi
        public DateTime At { get; set; } = DateTime.Now;
    }

    public sealed class FixtureJob
    {
        // Số khuôn đang test mã này
        public int FixtureNo { get; set; }
        // Mã QR
        public string Code { get; set; } = "";
        // Đang ở bước nào (Placed / Closed / Started / Done / NeedsCheck)
        public JobStep Step { get; set; }
        // Kết quả slot khuôn báo
        public SlotState Result { get; set; } = SlotState.Unknown;
        // Thời điểm cập nhật gần nhất
        public DateTime At { get; set; } = DateTime.Now;
        // Ghi chú (lý do cần kiểm tra...)
        public string Note { get; set; } = "";

        // Đang chờ khuôn trả lời ASK lúc bật tự động (không lưu xuống file)
        [JsonIgnore] public bool AwaitingState { get; set; }
    }

    internal sealed class JobFile
    {
        // Hàng đợi mã chờ đưa vào khuôn
        public List<QueuedCode> Queue { get; set; } = new();
        // Mã đang test ở từng khuôn
        public List<FixtureJob> Jobs { get; set; } = new();
    }

    /// <summary>
    /// Mã QR do vision quét → khuôn test.
    ///  - Vision quét xong: mã vào HÀNG ĐỢI (theo thứ tự quét).
    ///  - Robot đặt hàng vào khuôn N (M739, số khuôn đọc từ D642): lấy NGAY mã ĐẦU hàng đợi gắn vào khuôn N (bước Placed).
    ///    Khuôn đóng xong: gửi một lần "START:&lt;mã&gt;" tới khuôn N. Người xác nhận khuôn trống → BỎ mã đó (không trả về hàng đợi).
    ///  - Khuôn báo kết quả: BUSY = đang test; PASS / FAIL... = xong; REPAIR = coi như chưa test, mã bị bỏ (sản phẩm quét lại khi test lại).
    ///  - Chưa có kết quả cuối thì không mở khuôn (khóa an toàn lúc chạy tự động).
    ///  - Khuôn báo xong (PASS / FAIL / REPAIR...): app tự mở khuôn cho robot gắp ra; robot gắp xong (bit có hàng PLC về 0), app kiểm trống rồi gỡ bản ghi.
    /// Mọi thay đổi ghi xuống file ngay (ghi tạm rồi đổi tên) để mất điện / app sập vẫn đọc lại được.
    /// Khi bật: hỏi STATE từng khuôn, kết quả quyết định bước tiếp; khuôn không trả lời thì giữ nguyên, đánh dấu cần kiểm tra.
    /// Hàng đợi đọc từ file chưa dùng được cho đến khi người dùng xác nhận.
    /// </summary>
    public sealed class TestJobQueue
    {
        // Cách ghi file JSON: có xuống dòng, enum ghi bằng chữ
        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        // Cấu hình (đọc ô 'Gửi START')
        private readonly DeviceCatalog _catalog;
        // Hàm gửi START cho khuôn số n kèm mã (FixtureSystem cung cấp); trả lỗi hoặc null
        private readonly Func<int, string, Task<string?>> _sendStart;
        // Hàm ghi log
        private readonly Action<string, string> _log;
        // Khóa: hàng đợi có thể bị gọi từ nhiều luồng (vision, bắt tay, giao diện)
        private readonly object _lock = new();
        // Đường dẫn file test_jobs.json
        private readonly string _path;
        // Hàng đợi mã (đầu danh sách = mã được lấy trước)
        private List<QueuedCode> _queue = new();
        // Mã đang test theo khuôn
        private List<FixtureJob> _jobs = new();

        // Khuôn đã test xong (PASS / FAIL / REPAIR...), hàng còn bên trong, chờ app mở và robot gắp ra. Hết khi robot báo gắp ra (bit có hàng PLC về 0).
        private readonly HashSet<int> _needPickOut = new();

        /// <summary>Có thay đổi (hàng đợi hoặc trạng thái): cửa sổ hiển thị tự làm mới. Có thể bắn từ luồng nền.</summary>
        // Bắn ra mỗi khi dữ liệu đổi (giao diện vẽ lại cửa sổ 'Mã test')
        public event Action? Changed;

        /// <param name="sendStart">Gửi START:&lt;mã&gt; cho khuôn số (số khuôn, mã); trả null nếu START_OK, ngược lại là lý do lỗi.
        /// Giao diện tự chuyển sang đúng luồng nếu cần.</param>
        /// <param name="log">Ghi nhật ký mã test: (loại: TEST / LỖI, nội dung).</param>
        public TestJobQueue(DeviceCatalog catalog, Func<int, string, Task<string?>> sendStart, Action<string, string> log, string? path = null)
        {
            _catalog = catalog;
            _sendStart = sendStart;
            _log = log;
            // Mặc định lưu ở %AppData%\VisionGraph\test_jobs.json
            _path = path ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "test_jobs.json");
            // Đọc lại hàng đợi đã lưu (để tắt app không mất mã đang chạy)
            Load();
        }

        public string FilePath => _path;

        /// <summary>
        /// Cài đặt khuôn test "Gửi START:mã cho khuôn sau khi đóng" (mặc định bật). Tắt (để thử): vẫn gắn mã và chạy chu trình như thường
        /// nhưng KHÔNG gửi START; mã coi như xong ngay để khuôn được mở cho robot gắp ra.
        /// </summary>
        // Có gửi START sau khi đóng không (ô cấu hình 'SendStart'; tắt = chế độ thử)
        public bool SendStart => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "SendStart") != "false";

        // ---------- Đọc ra ----------

        /// <summary>Bản sao danh sách mã QR đang chờ đưa vào khuôn (an toàn khi đọc từ luồng khác).</summary>
        public IReadOnlyList<QueuedCode> QueueSnapshot()
        {
            // Bản sao hàng đợi (an toàn khi đọc từ luồng khác)
            lock (_lock) return _queue.Select(q => new QueuedCode { Code = q.Code, At = q.At }).ToList();
        }

        /// <summary>Bản sao danh sách việc test đang chạy ở từng khuôn, sắp theo số khuôn.</summary>
        public IReadOnlyList<FixtureJob> JobsSnapshot()
        {
            lock (_lock)
                // Bản sao danh sách mã đang test, sắp theo số khuôn
                return _jobs.OrderBy(j => j.FixtureNo).Select(j => new FixtureJob
                {
                    FixtureNo = j.FixtureNo,
                    Code = j.Code,
                    Step = j.Step,
                    Result = j.Result,
                    At = j.At,
                    Note = j.Note
                }).ToList();
        }

        // ---------- Mã từ vision ----------

        /// <summary>Vision vừa quét được một mã: xếp vào cuối hàng đợi. Mã đã có trong hàng đợi hoặc đang gắn khuôn thì bỏ qua.</summary>
        public void Enqueue(string code)
        {
            // Bỏ dấu cách thừa; mã rỗng thì bỏ qua
            code = (code ?? "").Trim();
            if (code.Length == 0) return;

            string? duplicate;
            lock (_lock)
            {
                // Mã trùng: vẫn thêm vào hàng đợi, chỉ ghi lại đang trùng ở đâu để cảnh báo
                duplicate = _queue.Any(q => q.Code == code) ? "đã có trong hàng đợi"
                          : _jobs.FirstOrDefault(j => j.Code == code) is { } job ? $"đang ở khuôn {job.FixtureNo:00} ({job.Step})"
                          : null;
                // Thêm vào CUỐI hàng đợi rồi lưu file
                _queue.Add(new QueuedCode { Code = code });
                Save();
            }
            Log($"Vision quét mã {code}: vào hàng đợi");
            // Nhật ký giao tiếp (màn Tự động): mã vision vừa đọc
            CommTrace.Write("Vision", "MÃ", code + (duplicate != null ? $" (TRÙNG: {duplicate})" : ""));
            if (duplicate != null) _log("CẢNH BÁO", $"Mã {code} bị TRÙNG ({duplicate}): vẫn đưa vào hàng đợi");
            Changed?.Invoke();
        }

        /// <summary>Xóa một mã khỏi hàng chờ rồi lưu file.</summary>
        public void RemoveQueued(string code)
        {
            // Xóa MỘT mã (dòng đầu tiên khớp) khỏi hàng đợi rồi lưu
            lock (_lock)
            {
                int i = _queue.FindIndex(q => q.Code == code);
                if (i >= 0) _queue.RemoveAt(i);
                Save();
            }
            Changed?.Invoke();
        }

        /// <summary>Xóa bản ghi của một khuôn (người dùng kiểm tra xong, hoặc khuôn đã được dọn tay).</summary>
        public void ClearJob(int fixtureNo)
        {
            // Xóa mã đang test của khuôn (người dùng xử lý xong) và bỏ cờ chờ gắp ra
            lock (_lock) { _jobs.RemoveAll(j => j.FixtureNo == fixtureNo); _needPickOut.Remove(fixtureNo); Save(); }
            Changed?.Invoke();
        }

        /// <summary>Trả mã của khuôn về ĐẦU hàng đợi (người dùng báo hàng chưa test).</summary>
        public void ReturnToQueue(int fixtureNo)
        {
            lock (_lock)
            {
                // Đưa mã đang ở khuôn về ĐẦU hàng đợi (dùng lại cho khuôn khác)
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                if (job == null) return;
                _queue.Insert(0, new QueuedCode { Code = job.Code });
                _jobs.Remove(job);
                Save();
            }
            Changed?.Invoke();
        }

        // ---------- Robot đặt hàng: gắn mã ----------

        /// <summary>
        /// Gắn mã ĐẦU hàng đợi vào khuôn với bước cho trước (bên trong _lock). Mã cũ đã xong thì xóa; mã cũ chưa xong thì không gắn.
        /// Trả về (bản ghi, null) hoặc (null, lý do).
        /// </summary>
        private (FixtureJob? Job, string? Error) AssignLocked(int fixtureNo, JobStep step, string when)
        {
            // Mã cũ của khuôn này (nếu có)
            var old = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
            // Mã cũ chưa xong → không gắn mã mới (tránh lẫn mã)
            if (old != null && old.Step != JobStep.Done)
                return (null, $"Khuôn {fixtureNo:00} còn mã {old.Code} chưa xong ({old.Step}), không gắn mã mới");
            // Mã cũ đã xong → xóa đi
            if (old != null) _jobs.Remove(old);
            // Lấy mã ĐẦU TIÊN trong hàng đợi (mã quét sớm nhất chưa gắn)
            var next = _queue.FirstOrDefault();
            if (next == null) return (null, $"Khuôn {fixtureNo:00} {when} nhưng không có mã quét nào đang chờ");
            _queue.Remove(next);
            var job = new FixtureJob { FixtureNo = fixtureNo, Code = next.Code, Step = step, At = DateTime.Now };
            _jobs.Add(job);
            // Lưu ngay: app sập giữa chừng thì còn dấu vết
            Save();
            return (job, null);
        }

        /// <summary>
        /// Robot vừa đặt hàng vào khuôn (M739): gắn NGAY mã đầu hàng đợi vào khuôn, bước Placed (chưa đóng, chưa START).
        /// Trả về lý do nếu không gắn được (chỉ ghi nhật ký); null nếu đã gắn.
        /// </summary>
        public string? OnPlaced(int fixtureNo)
        {
            FixtureJob? job;
            string? error;
            lock (_lock) { (job, error) = AssignLocked(fixtureNo, JobStep.Placed, "robot đã đặt hàng"); }
            if (job == null) return error;
            Changed?.Invoke();
            Log($"Khuôn {fixtureNo:00}: robot đặt hàng, gắn mã {job.Code}");
            return null;
        }

        /// <summary>
        /// Người xác nhận khuôn KHÔNG có hàng: BỎ mã vừa gắn (bước Placed) – xóa bản ghi, KHÔNG trả về hàng đợi.
        /// Mã ở bước khác thì giữ nguyên.
        /// </summary>
        public void DropPlaced(int fixtureNo)
        {
            string? code = null;
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo && j.Step == JobStep.Placed);
                if (job == null) return;
                code = job.Code;
                _jobs.Remove(job);
                Save();
            }
            Log($"[LỖI] Khuôn {fixtureNo:00} không có hàng (người xác nhận): BỎ mã {code}", error: true);
            Changed?.Invoke();
        }

        /// <summary>Khuôn đang giữ mã đã đặt hàng mà chưa đóng / chưa START (bước Placed).</summary>
        public bool IsPlaced(int fixtureNo)
        {
            lock (_lock) return _jobs.Any(j => j.FixtureNo == fixtureNo && j.Step == JobStep.Placed);
        }

        // ---------- Khuôn đóng: gửi START ----------

        /// <summary>
        /// Khuôn đã đóng xong: dùng mã đã gắn lúc robot đặt hàng (bước Placed); chưa có thì gắn mã đầu hàng đợi lúc này. Gửi START một lần.
        /// Trả về lý do nếu không gắn / không gửi được (chỉ để ghi nhật ký, không dừng chạy tự động); null nếu đã gửi.
        /// </summary>
        public async Task<string?> OnClosedAsync(int fixtureNo)
        {
            FixtureJob job;
            lock (_lock)
            {
                // Mã đã gắn lúc robot đặt hàng → chuyển sang bước Closed; chưa có → gắn mã đầu hàng đợi bây giờ
                var placed = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo && j.Step == JobStep.Placed);
                if (placed != null)
                {
                    placed.Step = JobStep.Closed;
                    placed.At = DateTime.Now;
                    Save();                                      // lưu TRƯỚC khi gửi START
                    job = placed;
                }
                else
                {
                    var (assigned, assignError) = AssignLocked(fixtureNo, JobStep.Closed, "đã đóng");
                    if (assigned == null) return assignError;
                    job = assigned;
                }
            }
            Changed?.Invoke();

            // Chế độ thử (tắt gửi START): coi như test xong ngay
            if (!SendStart)
            {
                lock (_lock)
                {
                    job.Step = JobStep.Done;
                    job.Note = "Đang tắt gửi START (chế độ thử): không gửi START, coi như xong";
                    job.At = DateTime.Now;
                    // Đánh dấu khuôn cần mở cho robot gắp ra
                    _needPickOut.Add(fixtureNo);
                    Save();
                }
                Changed?.Invoke();
                Log($"Khuôn {fixtureNo:00} đóng: gắn mã {job.Code}, KHÔNG gửi START (đang tắt gửi START)");
                return null;
            }

            Log($"Khuôn {fixtureNo:00} đóng: gắn mã {job.Code}, gửi START");

            string? error = null;
            try
            {
                // Gửi lệnh START_xx kèm mã; null = khuôn trả START_OK
                error = await _sendStart(fixtureNo, job.Code);       // null = START_OK
            }
            catch (Exception ex) { error = ex.Message; }

            lock (_lock)
            {
                // START được → bước Started; lỗi → NeedsCheck (chờ người kiểm tra)
                if (error == null) { job.Step = JobStep.Started; job.Note = ""; }
                else { job.Step = JobStep.NeedsCheck; job.Note = "Gửi START lỗi: " + error; }
                job.At = DateTime.Now;
                Save();
            }
            Changed?.Invoke();
            if (error != null) Log($"[LỖI] START khuôn {fixtureNo:00} mã {job.Code}: {error}", error: true);
            return error == null ? null : $"START khuôn {fixtureNo:00}: {error}";
        }

        // ---------- Kết quả từ khuôn ----------

        /// <summary>Khuôn báo trạng thái slot (B / P / R / F / I / E). Gọi khi FixtureUnit báo SlotResult.</summary>
        public void OnSlotResult(int fixtureNo, SlotState state)
        {
            // Khuôn báo kết quả mà KHÔNG có mã (mất bản ghi, hàng do người đặt, lúc đặt hàng đợi trống...):
            // vẫn coi như có mã – đánh dấu chờ gắp ra để vòng bắt tay mở khuôn cho robot gắp bình thường
            if (state is SlotState.Pass or SlotState.Repair or SlotState.Fail or SlotState.Nan)
            {
                bool added;
                lock (_lock) added = !_jobs.Any(j => j.FixtureNo == fixtureNo) && _needPickOut.Add(fixtureNo);
                if (added)
                {
                    Log($"Khuôn {fixtureNo:00} báo {state.ToString().ToUpperInvariant()} nhưng không có mã: vẫn mở cho robot gắp ra");
                    Changed?.Invoke();
                    return;
                }
            }

            string? message = null;
            string? historyCode = null;
            lock (_lock)
            {
                // Tìm mã đang test ở khuôn này; không có thì bỏ qua (kết quả không có mã đã xử lý ở trên)
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                if (job == null) return;
                // Có kết quả rồi → không còn chờ trả lời ASK lúc bật
                job.AwaitingState = false;
                // Mã mới đặt hàng, chưa START: trạng thái khuôn báo là của lần trước → không áp vào mã này
                if (job.Step == JobStep.Placed) return;

                // Xử lý theo trạng thái slot khuôn báo
                switch (state)
                {
                    // BUSY: khuôn đang test → bước Started (nếu chưa xong)
                    case SlotState.Busy:
                        if (job.Step != JobStep.Done) { job.Step = JobStep.Started; job.Note = ""; }
                        break;

                    // REPAIR: bỏ mã, khuôn chờ robot gắp ra
                    case SlotState.Repair:
                        // Coi như chưa test: bỏ mã này (sản phẩm đưa lại sẽ được quét lại như sản phẩm mới),
                        // khuôn vẫn mở cho robot gắp sản phẩm ra
                        _jobs.Remove(job);
                        _needPickOut.Add(fixtureNo);
                        historyCode = job.Code;
                        message = $"Khuôn {fixtureNo:00} báo REPAIR: bỏ mã {job.Code}, coi như chưa test (quét lại khi test lại)";
                        break;

                    // ERROR: giữ khuôn đóng, chờ người kiểm tra
                    case SlotState.Error:
                        // Khuôn báo lỗi: app KHÔNG xử lý tự động (không mở, không báo PLC). Khuôn giữ đóng, chờ người kiểm tra
                        // trong cửa sổ 'Mã test'; các khuôn khác vẫn chạy.
                        job.Step = JobStep.NeedsCheck;
                        job.Result = state;
                        job.Note = "Khuôn báo ERROR: không tự xử lý, chờ người kiểm tra";
                        job.At = DateTime.Now;
                        historyCode = job.Code;
                        message = $"[LỖI] Khuôn {fixtureNo:00} mã {job.Code}: ERROR, giữ khuôn đóng, chờ người kiểm tra";
                        break;

                    // PASS / FAIL / NAN: test xong
                    case SlotState.Pass:
                    case SlotState.Fail:
                    case SlotState.Nan:
                        // Bước Done + ghi kết quả
                        job.Step = JobStep.Done;
                        job.Result = state;
                        job.Note = "";
                        job.At = DateTime.Now;
                        // Đánh dấu cần mở cho robot gắp ra (AutoOpen sẽ mở và ghi mã kết quả xuống D1001)
                        _needPickOut.Add(fixtureNo);
                        historyCode = job.Code;
                        message = $"Khuôn {fixtureNo:00} mã {job.Code}: {state.ToString().ToUpperInvariant()}";
                        break;

                    // Trạng thái khác (EMPTY, UNKNOWN...): không làm gì
                    default:
                        return;
                }
                // Lưu file sau mỗi thay đổi
                Save();
            }
            // Ghi lịch sử kết quả khuôn cho mã này
            if (historyCode != null) HistoryService.Fixture(historyCode, fixtureNo, state);       // lịch sử: kết quả cuối của khuôn
            if (message != null) Log(message, error: message.StartsWith("[LỖI]"));
            Changed?.Invoke();
        }

        /// <summary>Robot đã gắp hàng ra khỏi khuôn (bit có hàng PLC về 0): gỡ bản ghi đã xong, khuôn trở thành khuôn trống.</summary>
        public void OnPickedOut(int fixtureNo)
        {
            bool stillActive = false;
            lock (_lock)
            {
                // Robot đã gắp ra: bỏ cờ chờ gắp ra
                _needPickOut.Remove(fixtureNo);
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                if (job != null)
                {
                    // Mã đã xong → xóa bản ghi (khuôn trở thành khuôn trống); mã CHƯA xong → giữ lại để kiểm tra
                    if (job.Step == JobStep.Done) { _jobs.Remove(job); Save(); }
                    else stillActive = true;
                }
            }
            // Gắp ra khi chưa có kết quả là bất thường: ghi log lỗi
            if (stillActive) Log($"[LỖI] Robot gắp ra khỏi khuôn {fixtureNo:00} khi mã chưa có kết quả, giữ bản ghi để kiểm tra", error: true);
            Changed?.Invoke();
        }

        /// <summary>Khuôn đã test xong, hàng còn trong khuôn, cần mở cho robot gắp ra.</summary>
        public bool NeedsPickOut(int fixtureNo)
        {
            // Khuôn này có đang chờ robot gắp ra không
            lock (_lock) return _needPickOut.Contains(fixtureNo);
        }

        /// <summary>Khuôn đang có mã (đang test hoặc chờ kiểm tra), không phải khuôn trống.</summary>
        public bool HasJob(int fixtureNo)
        {
            // Khuôn này có đang giữ mã không
            lock (_lock) return _jobs.Any(j => j.FixtureNo == fixtureNo);
        }

        /// <summary>Mã của khuôn đang ở bước "cần kiểm tra" (ERROR, không trả lời STATE, không rõ START...): lý do; null nếu không.</summary>
        public string? CheckReason(int fixtureNo)
        {
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                // Mã cần kiểm tra → trả lý do (khóa an toàn dùng để chặn), không thì null
                return job?.Step == JobStep.NeedsCheck ? $"mã {job.Code} cần kiểm tra ({job.Note})" : null;
            }
        }

        /// <summary>Lý do chưa được mở khuôn (chưa có kết quả cuối); null nếu mở được.</summary>
        public string? OpenBlockReason(int fixtureNo)
        {
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                // Lý do không được mở theo bước của mã: chưa có kết quả / cần kiểm tra → chặn; còn lại (Done, không có mã) → được mở
                return job?.Step switch
                {
                    JobStep.Placed or JobStep.Closed or JobStep.Started => $"mã {job.Code} chưa có kết quả test, chưa được mở",
                    JobStep.NeedsCheck => $"mã {job.Code} cần kiểm tra ({job.Note}), chưa được mở; xử lý trong cửa sổ 'Mã test'",
                    _ => null
                };
            }
        }

        // ---------- Khôi phục khi bật ----------

        /// <summary>
        /// Hỏi trạng thái một khuôn khi bật tự động (gọi trên luồng giao diện):
        ///  - STATE (chỉ khi sendState = true): khuôn trả OPENED / CLOSED → biết khuôn đang mở hay đóng.
        ///  - ASK (không xóa lỗi): mỗi slot trả B / P / F / R / I / E → cập nhật bản ghi mã (qua OnSlotResult) và ghi D1001.
        /// ASK không trả lời / không nối được thì giữ nguyên mã, ghi chú cần kiểm tra, KHÔNG gửi lại START.
        /// </summary>
        public async Task ReconcileAsync(FixtureUnit fixture, bool sendState = true)
        {
            int no = fixture.FixtureNo;
            lock (_lock)
            {
                // Đánh dấu đang chờ khuôn trả lời ASK (dòng kết quả slot)
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == no);
                if (job != null) job.AwaitingState = true;
            }

            // STATE: khuôn đang mở / đóng (OPENED_{SS} / CLOSED_{SS})
            if (sendState) await fixture.RunCommandAsync(FixtureCommand.State);
            // ASK: đang test / có kết quả; mỗi dòng B / P / F / R... đi qua OnSlotResult và xóa cờ chờ
            await fixture.AskAsync(reset: false);

            string code;
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == no);
                // Đã có trả lời (cờ bị xóa) hoặc không có mã → xong
                if (job == null || !job.AwaitingState) return;
                job.AwaitingState = false;
                code = job.Code;
                // Không trả lời mà mã đang Closed / Started → chuyển NeedsCheck
                if (job.Step is JobStep.Closed or JobStep.Started)
                {
                    job.Step = JobStep.NeedsCheck;
                    job.Note = "Khuôn không trả lời ASK khi bật lại";
                }
                Save();
            }
            Log($"Khuôn {no:00} không trả lời ASK: giữ mã {code}, chờ kiểm tra", error: true);
            Changed?.Invoke();
        }

        // ---------- File ----------

        /// <summary>Đọc lại hàng chờ và các việc test từ file khi mở app (để tắt app không mất mã đang chạy).</summary>
        private void Load()
        {
            try
            {
                // Chưa có file → hàng đợi rỗng
                if (!File.Exists(_path)) return;
                // Đọc file JSON
                var file = JsonSerializer.Deserialize<JobFile>(File.ReadAllText(_path), Options);
                if (file == null) return;
                _queue = file.Queue;
                _jobs = file.Jobs;
                // Mã đã xong từ lần trước → vẫn cần mở cho robot gắp ra
                foreach (var j in _jobs.Where(j => j.Step == JobStep.Done)) _needPickOut.Add(j.FixtureNo);      // đã xong mà chưa gắp ra

                // Mã đang ở bước Closed (đã đóng, chưa rõ đã START chưa) → NeedsCheck
                foreach (var j in _jobs.Where(j => j.Step == JobStep.Closed))
                {
                    j.Step = JobStep.NeedsCheck;
                    j.Note = "App tắt khi đang gửi START, không rõ START đã đi chưa";
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // File hỏng: đổi tên thành .loi_<thời gian> để giữ lại, dùng hàng đợi rỗng
                try { File.Move(_path, _path + ".loi_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")); } catch { }
                _queue = new(); _jobs = new();
            }
        }

        /// <summary>Lưu hàng chờ và việc test xuống file test_jobs.json (ghi file tạm rồi thay file thật).</summary>
        private void Save()
        {
            try
            {
                // Tạo thư mục nếu chưa có
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                string tmp = _path + ".tmp";
                // Ghi ra file tạm trước
                File.WriteAllText(tmp, JsonSerializer.Serialize(new JobFile { Queue = _queue, Jobs = _jobs }, Options));
                // Rồi thay file thật (mất điện giữa chừng không hỏng file cũ)
                if (File.Exists(_path)) File.Replace(tmp, _path, null);
                else File.Move(tmp, _path);
            }
            catch (Exception ex)
            {
                // Không ghi được (ổ đầy, không có quyền...): chỉ ghi log
                _log("LỖI", "Không ghi được " + _path + ": " + ex.Message);
            }
        }

        /// <summary>Ghi log của hàng đợi test ("TEST" hoặc "LỖI").</summary>
        private void Log(string text, bool error = false) => _log(error ? "LỖI" : "TEST", text);
    }
}
