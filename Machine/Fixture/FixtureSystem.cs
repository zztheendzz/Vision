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
        // Cấu hình thiết bị (đọc danh sách khuôn, ô cấu hình chung)
        private readonly DeviceCatalog _catalog;
        // Bộ quản lý kết nối (khuôn dùng để lấy PLC đọc bit có hàng / ghi thanh ghi)
        private readonly DeviceManager _manager;
        // Hàm chạy việc trên luồng sở hữu khuôn (giao diện)
        private readonly Func<Func<Task>, Task> _invoke;
        // Hàm ghi log (nguồn, loại, nội dung)
        private readonly Action<string, string, string> _log;
        // Bảng khuôn theo Id thiết bị: mỗi thiết bị Khuôn trong cấu hình có một FixtureUnit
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
            // Tạo hàng đợi mã test; khi cần START thì gọi SendStartAsync của class này
            Jobs = new TestJobQueue(catalog, SendStartAsync, (kind, text) => log("Mã test", kind, text));
            // Tạo cổng nhận kết quả khuôn (TCP Split), giao dòng nhận được cho các khuôn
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
            // Đã có đối tượng khuôn cho thiết bị này thì dùng lại
            if (_units.TryGetValue(config.Id, out var unit)) return unit;
            // Chưa có thì tạo mới; truyền vào: danh sách khuôn đang bật (khóa an toàn), lý do chặn mở / cần kiểm từ hàng đợi mã
            unit = new FixtureUnit(config, _catalog, _manager, () => Enabled, no => Jobs.OpenBlockReason(no), no => Jobs.CheckReason(no));
            // Khi khuôn báo kết quả một slot → báo cho hàng đợi mã (cập nhật mã đang test ở khuôn đó)
            unit.SlotResult += (no, state) => Jobs.OnSlotResult(no, state);     // mã đang test ở khuôn: cập nhật bước / kết quả
            // Lưu vào bảng
            _units[config.Id] = unit;
            return unit;
        }

        /// <summary>Thiết bị khuôn bị xóa khỏi danh sách.</summary>
        // Xóa khuôn khỏi bảng (khi xóa thiết bị)
        public void Remove(Guid id) => _units.Remove(id);

        /// <summary>Mọi khuôn (bật hay không) còn trong danh sách thiết bị.</summary>
        public IReadOnlyList<FixtureUnit> All
            // Mọi khuôn còn trong cấu hình, sắp theo số khuôn
            => _units.Values.Where(u => _catalog.Devices.Any(d => d.Id == u.Id)).OrderBy(u => u.FixtureNo).ToList();

        /// <summary>Các khuôn đang Bật.</summary>
        // Chỉ khuôn đang BẬT trong cấu hình
        public IReadOnlyList<FixtureUnit> Enabled => All.Where(u => u.Config.Enabled).ToList();

        /// <summary>Khuôn đang Bật có số khuôn này, hoặc null.</summary>
        // Tìm khuôn đang bật theo số khuôn (vd 1 → khuôn 01)
        public FixtureUnit? Find(int fixtureNo) => Enabled.FirstOrDefault(u => u.FixtureNo == fixtureNo);

        /// <summary>Kết nối tới khuôn vừa mất: trạng thái chưa biết, báo PLC "không được vào".</summary>
        public void OnLinkLost(Guid id)
        {
            // Mất kết nối khuôn → đánh dấu khuôn mất kết nối (báo 0 cho PLC, không cho mở)
            if (_units.TryGetValue(id, out var unit)) unit.MarkLost();
        }

        // ---------- Lệnh chung ----------

        /// <summary>
        /// RESET một khuôn: gửi lệnh hỏi (ô "Quét khuôn – lệnh gửi", mặc định ASK); khuôn trả trạng thái từng slot,
        /// app cập nhật slot / mã đang test theo đó. null = đã nhận trả lời, ngược lại là lý do lỗi.
        /// </summary>
        // Reset một khuôn: hỏi lại trạng thái khuôn
        public Task<string?> ResetAsync(FixtureUnit unit) => unit.AskAsync();

        /// <summary>RESET mọi khuôn đang Bật và đang kết nối, lần lượt từng khuôn. Trả về (số khuôn được hỏi, các lỗi).</summary>
        public async Task<(int Asked, IReadOnlyList<string> Errors)> ResetAllAsync()
        {
            var errors = new List<string>();
            int asked = 0;
            // Hỏi lại trạng thái từng khuôn đang bật; gom lỗi để báo
            foreach (var unit in Enabled)
            {
                // Khuôn chưa kết nối: ghi lỗi, bỏ qua
                if (!unit.IsConnected) { errors.Add($"{unit.Name}: chưa kết nối"); continue; }
                asked++;
                // Hỏi trạng thái; lỗi thì ghi vào danh sách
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
            // Lệnh gửi chung (vd lệnh mọi khuôn cùng nhận): chọn 1 khuôn đang kết nối để gửi, ưu tiên khuôn đang chọn trên giao diện
            var all = All;
            var target = all.FirstOrDefault(u => u.Id == preferredId && u.IsConnected) ?? all.FirstOrDefault(u => u.IsConnected);
            if (target == null) return "Chưa có khuôn nào kết nối để gửi lệnh";
            // Gửi lệnh qua khuôn đó
            await target.RunCommandAsync(command);
            return null;
        }

        /// <summary>Gửi START:&lt;mã&gt; cho khuôn số (dùng cho hàng đợi mã). Gọi từ luồng nào cũng được.</summary>
        private async Task<string?> SendStartAsync(int fixtureNo, string code)
        {
            // Gửi START cho khuôn số fixtureNo kèm mã QR; chạy trên luồng sở hữu khuôn
            string? result = null;
            await _invoke(async () =>
            {
                // Tìm khuôn; không có thì trả lỗi, có thì gửi lệnh START_xx kèm mã
                var unit = Find(fixtureNo);
                result = unit == null ? $"không có khuôn số {fixtureNo:00} đang bật" : await unit.SendStartAsync(code);
            });
            return result;
        }

        /// <summary>Bắt tay robot – khuôn cho một lần bật tự động (AutoController bật / tắt).</summary>
        /// <param name="confirm">Hỏi người dùng Có / Không (vd PLC báo khuôn trống sau khi robot bỏ hàng); gọi trên luồng giao diện.</param>
        // Tạo vòng bắt tay robot – khuôn cho chạy tự động (confirm = hộp thoại hỏi có hàng, log = hàm ghi log)
        public FixtureHandshake CreateHandshake(Func<string, bool> confirm, Action<string> log)
            => new(_catalog, _manager, () => Enabled, Jobs, _invoke, confirm, log);

        /// <summary>Hủy: đóng cổng nghe kết quả khuôn.</summary>
        // Tắt app: đóng cổng nhận kết quả khuôn
        public void Dispose() => Inbound.Dispose();
    }
}
