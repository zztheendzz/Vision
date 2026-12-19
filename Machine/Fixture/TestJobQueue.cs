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
        /// <summary>Đã gắn mã và khuôn đã đóng, đang gửi START (nếu app tắt giữa chừng thì không biết START đã đi chưa).</summary>
        Closed,
        /// <summary>Đã gửi START, đang chờ khuôn test xong.</summary>
        Started,
        /// <summary>Khuôn đã báo kết quả cuối (PASS / FAIL...), chờ robot gắp ra.</summary>
        Done,
        /// <summary>Không chắc START đã gửi hay khuôn không trả lời khi hỏi STATE: cần người kiểm tra.</summary>
        NeedsCheck
    }

    public sealed class QueuedCode
    {
        public string Code { get; set; } = "";
        public DateTime At { get; set; } = DateTime.Now;

        /// <summary>false: mã đọc từ file sau lần tắt app, chờ người dùng xác nhận mới được gắn vào khuôn.</summary>
        public bool Confirmed { get; set; } = true;
    }

    public sealed class FixtureJob
    {
        public int FixtureNo { get; set; }
        public string Code { get; set; } = "";
        public JobStep Step { get; set; }
        public SlotState Result { get; set; } = SlotState.Unknown;
        public DateTime At { get; set; } = DateTime.Now;
        public string Note { get; set; } = "";

        [JsonIgnore] public bool AwaitingState { get; set; }
    }

    internal sealed class JobFile
    {
        public List<QueuedCode> Queue { get; set; } = new();
        public List<FixtureJob> Jobs { get; set; } = new();
    }

    /// <summary>
    /// Mã QR do vision quét → khuôn test.
    ///  - Vision quét xong: mã vào HÀNG ĐỢI (theo thứ tự quét).
    ///  - Robot đặt hàng vào khuôn N (số khuôn đọc từ D642) và khuôn đóng xong: lấy mã ĐẦU hàng đợi gắn vào khuôn N,
    ///    gửi một lần "START:&lt;mã&gt;" tới khuôn N (không chờ trả lời, không gửi lại).
    ///  - Khuôn báo kết quả: BUSY = đang test; PASS / FAIL... = xong; REPAIR = coi như chưa test, mã bị bỏ (sản phẩm quét lại khi test lại).
    ///  - Chưa có kết quả cuối thì không mở khuôn (khóa an toàn lúc chạy tự động).
    ///  - Khuôn báo xong (PASS / FAIL / REPAIR...): app tự mở khuôn cho robot gắp ra; robot gắp xong (bit có hàng PLC về 0), app kiểm trống rồi gỡ bản ghi.
    /// Mọi thay đổi ghi xuống file ngay (ghi tạm rồi đổi tên) để mất điện / app sập vẫn đọc lại được.
    /// Khi bật: hỏi STATE từng khuôn, kết quả quyết định bước tiếp; khuôn không trả lời thì giữ nguyên, đánh dấu cần kiểm tra.
    /// Hàng đợi đọc từ file chưa dùng được cho đến khi người dùng xác nhận.
    /// </summary>
    public sealed class TestJobQueue
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly DeviceCatalog _catalog;
        private readonly Func<int, string, Task<string?>> _sendStart;
        private readonly Action<string, string> _log;
        private readonly object _lock = new();
        private readonly string _path;
        private List<QueuedCode> _queue = new();
        private List<FixtureJob> _jobs = new();

        // Khuôn đã test xong (PASS / FAIL / REPAIR...), hàng còn bên trong, chờ app mở và robot gắp ra. Hết khi robot báo gắp ra (bit có hàng PLC về 0).
        private readonly HashSet<int> _needPickOut = new();

        /// <summary>Có thay đổi (hàng đợi hoặc trạng thái): cửa sổ hiển thị tự làm mới. Có thể bắn từ luồng nền.</summary>
        public event Action? Changed;

        /// <param name="sendStart">Gửi START:&lt;mã&gt; cho khuôn số (số khuôn, mã); trả null nếu START_OK, ngược lại là lý do lỗi.
        /// Giao diện tự chuyển sang đúng luồng nếu cần.</param>
        /// <param name="log">Ghi nhật ký mã test: (loại: TEST / LỖI, nội dung).</param>
        public TestJobQueue(DeviceCatalog catalog, Func<int, string, Task<string?>> sendStart, Action<string, string> log, string? path = null)
        {
            _catalog = catalog;
            _sendStart = sendStart;
            _log = log;
            _path = path ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "test_jobs.json");
            Load();
        }

        public string FilePath => _path;

        /// <summary>
        /// Cài đặt khuôn test "Gửi START:mã cho khuôn sau khi đóng" (mặc định bật). Tắt (để thử): vẫn gắn mã và chạy chu trình như thường
        /// nhưng KHÔNG gửi START; mã coi như xong ngay để khuôn được mở cho robot gắp ra.
        /// </summary>
        public bool SendStart => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, "SendStart") != "false";

        // ---------- Đọc ra ----------

        /// <summary>Bản sao danh sách mã QR đang chờ đưa vào khuôn (an toàn khi đọc từ luồng khác).</summary>
        public IReadOnlyList<QueuedCode> QueueSnapshot()
        {
            lock (_lock) return _queue.Select(q => new QueuedCode { Code = q.Code, At = q.At, Confirmed = q.Confirmed }).ToList();
        }

        /// <summary>Bản sao danh sách việc test đang chạy ở từng khuôn, sắp theo số khuôn.</summary>
        public IReadOnlyList<FixtureJob> JobsSnapshot()
        {
            lock (_lock)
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

        /// <summary>Có mã đọc từ file đang chờ xác nhận không.</summary>
        public bool HasUnconfirmed { get { lock (_lock) return _queue.Any(q => !q.Confirmed); } }

        // ---------- Mã từ vision ----------

        /// <summary>Vision vừa quét được một mã: xếp vào cuối hàng đợi. Mã đã có trong hàng đợi hoặc đang gắn khuôn thì bỏ qua.</summary>
        public void Enqueue(string code)
        {
            code = (code ?? "").Trim();
            if (code.Length == 0) return;

            bool added;
            lock (_lock)
            {
                added = !_queue.Any(q => q.Code == code) && !_jobs.Any(j => j.Code == code);
                if (added) { _queue.Add(new QueuedCode { Code = code }); Save(); }
            }
            Log(added ? $"Vision quét mã {code}: vào hàng đợi" : $"Mã {code} đã có trong hàng đợi / đang test, bỏ qua");
            if (added) Changed?.Invoke();
        }

        /// <summary>Xác nhận mọi mã đang chờ (cho phép đưa vào khuôn) rồi lưu file.</summary>
        public void ConfirmAll()
        {
            lock (_lock) { foreach (var q in _queue) q.Confirmed = true; Save(); }
            Changed?.Invoke();
        }

        /// <summary>Xóa một mã khỏi hàng chờ rồi lưu file.</summary>
        public void RemoveQueued(string code)
        {
            lock (_lock) { _queue.RemoveAll(q => q.Code == code); Save(); }
            Changed?.Invoke();
        }

        /// <summary>Xóa bản ghi của một khuôn (người dùng kiểm tra xong, hoặc khuôn đã được dọn tay).</summary>
        public void ClearJob(int fixtureNo)
        {
            lock (_lock) { _jobs.RemoveAll(j => j.FixtureNo == fixtureNo); _needPickOut.Remove(fixtureNo); Save(); }
            Changed?.Invoke();
        }

        /// <summary>Trả mã của khuôn về ĐẦU hàng đợi (người dùng báo hàng chưa test).</summary>
        public void ReturnToQueue(int fixtureNo)
        {
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                if (job == null) return;
                _queue.Insert(0, new QueuedCode { Code = job.Code });
                _jobs.Remove(job);
                Save();
            }
            Changed?.Invoke();
        }

        // ---------- Khuôn đóng: gắn mã, gửi START ----------

        /// <summary>
        /// Robot đã đặt hàng và khuôn đã đóng xong: gắn mã đầu hàng đợi vào khuôn rồi gửi START một lần.
        /// Trả về lý do nếu không gắn / không gửi được (chỉ để ghi nhật ký, không dừng chạy tự động); null nếu đã gửi.
        /// </summary>
        public async Task<string?> OnClosedAsync(int fixtureNo)
        {
            FixtureJob job;
            lock (_lock)
            {
                var old = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                if (old != null && old.Step != JobStep.Done)
                    return $"Khuôn {fixtureNo:00} còn mã {old.Code} chưa xong ({old.Step}), không gắn mã mới";
                if (old != null) _jobs.Remove(old);

                var next = _queue.FirstOrDefault(q => q.Confirmed);
                if (next == null)
                    return _queue.Count > 0
                        ? $"Khuôn {fixtureNo:00} đã đóng nhưng các mã trong hàng đợi chưa được xác nhận (mở cửa sổ 'Mã test')"
                        : $"Khuôn {fixtureNo:00} đã đóng nhưng không có mã quét nào đang chờ";
                _queue.Remove(next);

                job = new FixtureJob { FixtureNo = fixtureNo, Code = next.Code, Step = JobStep.Closed, At = DateTime.Now };
                _jobs.Add(job);
                Save();                                          // ghi trước khi gửi: crash giữa chừng thì còn dấu vết
            }
            Changed?.Invoke();

            if (!SendStart)
            {
                lock (_lock)
                {
                    job.Step = JobStep.Done;
                    job.Note = "Đang tắt gửi START (chế độ thử): không gửi START, coi như xong";
                    job.At = DateTime.Now;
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
                error = await _sendStart(fixtureNo, job.Code);       // null = START_OK
            }
            catch (Exception ex) { error = ex.Message; }

            lock (_lock)
            {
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
            string? message = null;
            string? historyCode = null;
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                if (job == null) return;
                job.AwaitingState = false;

                switch (state)
                {
                    case SlotState.Busy:
                        if (job.Step != JobStep.Done) { job.Step = JobStep.Started; job.Note = ""; }
                        break;

                    case SlotState.Repair:
                        // Coi như chưa test: bỏ mã này (sản phẩm đưa lại sẽ được quét lại như sản phẩm mới),
                        // khuôn vẫn mở cho robot gắp sản phẩm ra
                        _jobs.Remove(job);
                        _needPickOut.Add(fixtureNo);
                        historyCode = job.Code;
                        message = $"Khuôn {fixtureNo:00} báo REPAIR: bỏ mã {job.Code}, coi như chưa test (quét lại khi test lại)";
                        break;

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

                    case SlotState.Pass:
                    case SlotState.Fail:
                    case SlotState.Nan:
                        job.Step = JobStep.Done;
                        job.Result = state;
                        job.Note = "";
                        job.At = DateTime.Now;
                        _needPickOut.Add(fixtureNo);
                        historyCode = job.Code;
                        message = $"Khuôn {fixtureNo:00} mã {job.Code}: {state.ToString().ToUpperInvariant()}";
                        break;

                    default:
                        return;
                }
                Save();
            }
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
                _needPickOut.Remove(fixtureNo);
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                if (job != null)
                {
                    if (job.Step == JobStep.Done) { _jobs.Remove(job); Save(); }
                    else stillActive = true;
                }
            }
            if (stillActive) Log($"[LỖI] Robot gắp ra khỏi khuôn {fixtureNo:00} khi mã chưa có kết quả, giữ bản ghi để kiểm tra", error: true);
            Changed?.Invoke();
        }

        /// <summary>Khuôn đã test xong, hàng còn trong khuôn, cần mở cho robot gắp ra.</summary>
        public bool NeedsPickOut(int fixtureNo)
        {
            lock (_lock) return _needPickOut.Contains(fixtureNo);
        }

        /// <summary>Bước của mã đang gắn với khuôn, hoặc null nếu khuôn không có mã.</summary>
        public JobStep? StepOf(int fixtureNo)
        {
            lock (_lock) return _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo)?.Step;
        }

        /// <summary>Khuôn đang có mã (đang test hoặc chờ kiểm tra), không phải khuôn trống.</summary>
        public bool HasJob(int fixtureNo)
        {
            lock (_lock) return _jobs.Any(j => j.FixtureNo == fixtureNo);
        }

        /// <summary>Số mã đã xác nhận đang chờ trong hàng đợi (mỗi mã cần một khuôn trống để robot bỏ vào).</summary>
        public int ConfirmedQueueCount()
        {
            lock (_lock) return _queue.Count(q => q.Confirmed);
        }

        /// <summary>Mã của khuôn đang ở bước "cần kiểm tra" (ERROR, không trả lời STATE, không rõ START...): lý do; null nếu không.</summary>
        public string? CheckReason(int fixtureNo)
        {
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                return job?.Step == JobStep.NeedsCheck ? $"mã {job.Code} cần kiểm tra ({job.Note})" : null;
            }
        }

        /// <summary>Lý do chưa được mở khuôn (chưa có kết quả cuối); null nếu mở được.</summary>
        public string? OpenBlockReason(int fixtureNo)
        {
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == fixtureNo);
                return job?.Step switch
                {
                    JobStep.Closed or JobStep.Started => $"mã {job.Code} chưa có kết quả test, chưa được mở",
                    JobStep.NeedsCheck => $"mã {job.Code} cần kiểm tra ({job.Note}), chưa được mở; xử lý trong cửa sổ 'Mã test'",
                    _ => null
                };
            }
        }

        // ---------- Khôi phục khi bật ----------

        /// <summary>
        /// Hỏi STATE một khuôn. Trả lời B/P/F/R cập nhật bản ghi (qua OnSlotResult). Không trả lời / không nối được thì
        /// giữ nguyên, ghi chú cần kiểm tra, KHÔNG gửi lại START. Gọi trên luồng giao diện.
        /// </summary>
        public async Task ReconcileAsync(FixtureUnit fixture)
        {
            int no = fixture.FixtureNo;
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == no);
                if (job != null) job.AwaitingState = true;
            }

            await fixture.RunCommandAsync(FixtureCommand.State);

            string code;
            lock (_lock)
            {
                var job = _jobs.FirstOrDefault(j => j.FixtureNo == no);
                if (job == null || !job.AwaitingState) return;
                job.AwaitingState = false;
                code = job.Code;
                if (job.Step is JobStep.Closed or JobStep.Started)
                {
                    job.Step = JobStep.NeedsCheck;
                    job.Note = "Khuôn không trả lời STATE khi bật lại";
                }
                Save();
            }
            Log($"Khuôn {no:00} không trả lời STATE: giữ mã {code}, chờ kiểm tra", error: true);
            Changed?.Invoke();
        }

        // ---------- File ----------

        /// <summary>Đọc lại hàng chờ và các việc test từ file khi mở app (để tắt app không mất mã đang chạy).</summary>
        private void Load()
        {
            try
            {
                if (!File.Exists(_path)) return;
                var file = JsonSerializer.Deserialize<JobFile>(File.ReadAllText(_path), Options);
                if (file == null) return;
                _queue = file.Queue;
                foreach (var q in _queue) q.Confirmed = false;           // sau lần tắt app: chờ người dùng xác nhận
                _jobs = file.Jobs;
                foreach (var j in _jobs.Where(j => j.Step == JobStep.Done)) _needPickOut.Add(j.FixtureNo);      // đã xong mà chưa gắp ra

                // Bước Closed còn lại từ lần trước: không biết START đã đi chưa
                foreach (var j in _jobs.Where(j => j.Step == JobStep.Closed))
                {
                    j.Step = JobStep.NeedsCheck;
                    j.Note = "App tắt khi đang gửi START, không rõ START đã đi chưa";
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                try { File.Move(_path, _path + ".loi_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")); } catch { }
                _queue = new(); _jobs = new();
            }
        }

        /// <summary>Lưu hàng chờ và việc test xuống file test_jobs.json (ghi file tạm rồi thay file thật).</summary>
        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                string tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(new JobFile { Queue = _queue, Jobs = _jobs }, Options));
                if (File.Exists(_path)) File.Replace(tmp, _path, null);
                else File.Move(tmp, _path);
            }
            catch (Exception ex)
            {
                _log("LỖI", "Không ghi được " + _path + ": " + ex.Message);
            }
        }

        /// <summary>Ghi log của hàng đợi test ("TEST" hoặc "LỖI").</summary>
        private void Log(string text, bool error = false) => _log(error ? "LỖI" : "TEST", text);
    }
}
