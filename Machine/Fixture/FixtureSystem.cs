using Communication.Common;
using Communication.Common.Config;
using Communication.Fixtures;

namespace Machine.Fixture
{
    /// <summary>
    /// Toàn bộ phần khuôn test của máy, không phụ thuộc giao diện:
    ///   - Các khuôn (FixtureUnit), mỗi thiết bị khuôn trong danh sách một cái.
    ///   - Hàng đợi mã test (TestJobQueue): kết quả slot của khuôn tự chuyển vào đây.
    ///   - Cổng nhận 5002 (FixtureInbound).
    ///   - Tạo bắt tay robot – khuôn (FixtureHandshake) cho mỗi lần bật tự động.
    ///   - Lệnh chung: RESET (ASK) một khuôn / mọi khuôn, OPEN ALL / CLOSE ALL, mất kết nối khuôn.
    /// Các khuôn chạy trên MỘT luồng sở hữu (hiện là luồng giao diện, do người tạo đưa vào qua <c>post</c> / <c>invoke</c>):
    /// mọi việc đụng tới trạng thái khuôn đều chuyển về luồng đó để không chạy chồng.
    /// </summary>
    public sealed class FixtureSystem : IDisposable
    {
        private readonly DeviceCatalog _catalog;
        private readonly DeviceManager _manager;
        private readonly Func<Func<Task>, Task> _invoke;
        private readonly Action<string, string, string> _log;
        private readonly Dictionary<Guid, FixtureUnit> _units = new();

        /// <param name="post">Chạy một việc trên luồng sở hữu các khuôn, không chờ.</param>
        /// <param name="invoke">Chạy một việc trên luồng sở hữu các khuôn và chờ nó xong (đang ở luồng đó thì chạy luôn).</param>
        /// <param name="log">Nhật ký khuôn: (nguồn, loại, nội dung).</param>
        public FixtureSystem(DeviceCatalog catalog, DeviceManager manager, Action<Action> post, Func<Func<Task>, Task> invoke,
                             Action<string, string, string> log)
        {
            _catalog = catalog;
            _manager = manager;
            _invoke = invoke;
            _log = log;
            Jobs = new TestJobQueue(catalog, SendStartAsync, (kind, text) => log("Mã test", kind, text));
            Inbound = new FixtureInbound(catalog, () => All, post, (kind, text) => log("Cổng nhận", kind, text));
        }

        /// <summary>Hàng đợi mã QR → khuôn test.</summary>
        public TestJobQueue Jobs { get; }

        /// <summary>Cổng nhận 5002.</summary>
        public FixtureInbound Inbound { get; }

        // ---------- Danh sách khuôn (gọi trên luồng sở hữu) ----------

        /// <summary>Khuôn của một thiết bị trong danh sách; tạo mới nếu chưa có.</summary>
        public FixtureUnit GetOrCreate(DeviceConfig config)
        {
            if (_units.TryGetValue(config.Id, out var unit)) return unit;
            unit = new FixtureUnit(config, _catalog, _manager, () => Enabled, no => Jobs.OpenBlockReason(no), no => Jobs.CheckReason(no));
            unit.SlotResult += (no, state) => Jobs.OnSlotResult(no, state);     // mã đang test ở khuôn: cập nhật bước / kết quả
            _units[config.Id] = unit;
            return unit;
        }

        /// <summary>Thiết bị khuôn bị xóa khỏi danh sách.</summary>
        public void Remove(Guid id) => _units.Remove(id);

        /// <summary>Mọi khuôn (bật hay không) còn trong danh sách thiết bị.</summary>
        public IReadOnlyList<FixtureUnit> All
            => _units.Values.Where(u => _catalog.Devices.Any(d => d.Id == u.Id)).OrderBy(u => u.FixtureNo).ToList();

        /// <summary>Các khuôn đang Bật.</summary>
        public IReadOnlyList<FixtureUnit> Enabled => All.Where(u => u.Config.Enabled).ToList();

        /// <summary>Khuôn đang Bật có số khuôn này, hoặc null.</summary>
        public FixtureUnit? Find(int fixtureNo) => Enabled.FirstOrDefault(u => u.FixtureNo == fixtureNo);

        /// <summary>Kết nối tới khuôn vừa mất: trạng thái chưa biết, báo PLC "không được vào".</summary>
        public void OnLinkLost(Guid id)
        {
            if (_units.TryGetValue(id, out var unit)) unit.MarkLost();
        }

        // ---------- Lệnh chung ----------

        /// <summary>
        /// RESET một khuôn: gửi lệnh hỏi (ô "Quét khuôn – lệnh gửi", mặc định ASK); khuôn trả trạng thái từng slot,
        /// app cập nhật slot / mã đang test theo đó. null = đã nhận trả lời, ngược lại là lý do lỗi.
        /// </summary>
        public Task<string?> ResetAsync(FixtureUnit unit) => unit.AskAsync();

        /// <summary>RESET mọi khuôn đang Bật và đang kết nối, lần lượt từng khuôn. Trả về (số khuôn được hỏi, các lỗi).</summary>
        public async Task<(int Asked, IReadOnlyList<string> Errors)> ResetAllAsync()
        {
            var errors = new List<string>();
            int asked = 0;
            foreach (var unit in Enabled)
            {
                if (!unit.IsConnected) { errors.Add($"{unit.Name}: chưa kết nối"); continue; }
                asked++;
                string? error = await unit.AskAsync();
                if (error != null) errors.Add($"{unit.Name}: {error}");
            }
            _log("Khuôn", "INFO", $"RESET tất cả: đã hỏi {asked} khuôn" + (errors.Count > 0 ? $", lỗi: {string.Join("; ", errors)}" : ""));
            return (asked, errors);
        }

        /// <summary>
        /// OPEN ALL / CLOSE ALL không có số khuôn: gửi qua khuôn ưu tiên (nếu đang nối), không thì khuôn đã nối đầu tiên.
        /// null = đã gửi, ngược lại là lý do không gửi được.
        /// </summary>
        public async Task<string?> RunAllAsync(FixtureCommand command, Guid? preferredId)
        {
            var all = All;
            var target = all.FirstOrDefault(u => u.Id == preferredId && u.IsConnected) ?? all.FirstOrDefault(u => u.IsConnected);
            if (target == null) return "Chưa có khuôn nào kết nối để gửi lệnh";
            await target.RunCommandAsync(command);
            return null;
        }

        /// <summary>Gửi START:&lt;mã&gt; cho khuôn số (dùng cho hàng đợi mã). Gọi từ luồng nào cũng được.</summary>
        private async Task<string?> SendStartAsync(int fixtureNo, string code)
        {
            string? result = null;
            await _invoke(async () =>
            {
                var unit = Find(fixtureNo);
                result = unit == null ? $"không có khuôn số {fixtureNo:00} đang bật" : await unit.SendStartAsync(code);
            });
            return result;
        }

        /// <summary>Bắt tay robot – khuôn cho một lần bật tự động (AutoController bật / tắt).</summary>
        /// <param name="confirm">Hỏi người dùng Có / Không (vd PLC báo khuôn trống sau khi robot bỏ hàng); gọi trên luồng giao diện.</param>
        public FixtureHandshake CreateHandshake(Func<string, bool> confirm, Action<string> log)
            => new(_catalog, _manager, () => Enabled, Jobs, _invoke, confirm, log);

        /// <summary>Hủy: đóng cổng nghe kết quả khuôn.</summary>
        public void Dispose() => Inbound.Dispose();
    }
}
