using Communication.Common.Config;
using Communication.Common.Transport;
using Communication.Fixtures;

namespace Machine.Fixture
{
    /// <summary>
    /// Cổng nhận của khuôn test (chế độ TCP Split, mặc định cổng 5002). Trước đây nằm trong DeviceConfigViewModel.
    ///   - Sync(): mở / tắt / mở lại máy chủ nghe theo cấu hình (chế độ, cổng, ký tự kết thúc, có khuôn nào Bật).
    ///   - Có dòng về: đưa cho khuôn có số khớp. Kết quả slot (P_01_02...) trước, không khớp thì thử trả lời lệnh
    ///     (OPEN_01_OK, YES_01, START_OK...).
    /// Các khuôn hiện chạy trên luồng giao diện, nên việc đưa dòng cho khuôn chạy qua <c>post</c> (người tạo truyền vào).
    /// </summary>
    public sealed class FixtureInbound : IDisposable
    {
        private readonly DeviceCatalog _catalog;
        private readonly Func<IReadOnlyList<FixtureUnit>> _fixtures;
        private readonly Action<Action> _post;
        private readonly Action<string, string> _log;

        private FixtureListener? _listener;
        private string _key = "";                  // cổng + ký tự kết thúc đang dùng (hoặc đã thử mà lỗi)

        /// <param name="fixtures">Mọi khuôn test (bật hay không). Chỉ gọi bên trong <paramref name="post"/>.</param>
        /// <param name="post">Chạy một việc trên luồng sở hữu các khuôn (luồng giao diện), không chờ.</param>
        /// <param name="log">Ghi nhật ký khuôn: (loại, nội dung).</param>
        public FixtureInbound(DeviceCatalog catalog, Func<IReadOnlyList<FixtureUnit>> fixtures, Action<Action> post, Action<string, string> log)
        {
            _catalog = catalog;
            _fixtures = fixtures;
            _post = post;
            _log = log;
        }

        /// <summary>Tình trạng cổng nhận để hiện ở tab Khuôn test: đang nghe, hoặc lý do chưa mở.</summary>
        public string Status { get; private set; } = "Cổng nhận: chưa kiểm tra";

        /// <summary>Status vừa đổi.</summary>
        public event Action<string>? StatusChanged;

        /// <summary>
        /// Đã xử lý xong một dòng nhận được (remote, dòng, có khớp khuôn nào không). Bắn trên luồng của <c>post</c>.
        /// Giao diện dùng để đưa khuôn lạ vào bảng quét.
        /// </summary>
        public event Action<string, string, bool>? LineHandled;

        /// <summary>
        /// Giữ máy chủ nghe đúng với cấu hình: chạy khi chế độ là TCP Split và có khuôn đang Bật, tắt khi không còn.
        /// Gọi định kỳ; đổi cổng hoặc ký tự kết thúc thì nghe lại. Cổng bị chiếm chỉ báo lỗi một lần cho tới khi cấu hình đổi.
        /// </summary>
        public void Sync()
        {
            try { SyncCore(); }
            catch (Exception ex) { SetStatus("Cổng nhận: lỗi " + ex.Message); }
        }

        /// <summary>Bật / tắt cổng nghe kết quả khuôn (chế độ "TCP Split") cho đúng với cấu hình hiện tại.</summary>
        private void SyncCore()
        {
            string mode = _catalog.GetGroupValue(DeviceType.Fixture, DeviceSchemas.KeyMode);
            bool anyEnabled = _catalog.Devices.Any(d => d.Type == DeviceType.Fixture && d.Enabled);
            bool want = mode == "TCP Split" && anyEnabled;

            string key = "";
            int port = 0;
            string term = "";
            if (want)
            {
                term = _catalog.GetGroupValue(DeviceType.Fixture, DeviceSchemas.KeyRx);
                int.TryParse(_catalog.GetGroupValue(DeviceType.Fixture, "ListenPort"), out port);
                key = $"{port}|{term}";
            }
            else
            {
                SetStatus(mode != "TCP Split"
                    ? $"Cổng nhận: chưa mở (chế độ khuôn test là '{mode}', cần 'TCP Split')"
                    : "Cổng nhận: chưa mở (chưa có khuôn nào được tick Bật)");
            }

            if (key == _key) return;

            _listener?.Dispose();
            _listener = null;
            _key = key;
            if (!want || port <= 0) return;

            try
            {
                // Trả lời CLOSE (CLOSE_01_OK / CLOSE_01_ERROR) kết thúc \r, \n hay \r\n đều nhận; dòng khác theo ký tự kết thúc đã đặt
                var protocol = new FixtureProtocol(k => _catalog.GetGroupValueOrDefault(DeviceType.Fixture, k));
                var listener = new FixtureListener(port, Escapes.ToBytes(term), line => protocol.IsReplyOf(FixtureCommand.Close, line));
                listener.LineReceived += OnLine;
                listener.Info += text => _log("INFO", text);
                listener.Start();
                _listener = listener;
                SetStatus($"Cổng nhận: đang nghe cổng {port}");
                _log("INFO", $"Đang nghe cổng {port}");
            }
            catch (Exception ex)
            {
                SetStatus($"Cổng nhận: KHÔNG nghe được cổng {port} ({ex.Message})");
                _log("LỖI", $"Không nghe được cổng {port}: {ex.Message}");
            }
        }

        /// <summary>Có dòng từ khuôn gửi về (luồng của máy chủ nghe): chuyển sang luồng của khuôn rồi xử lý.</summary>
        private void OnLine(string remote, string line) => _post(() => Handle(remote, line));

        /// <summary>Xử lý một dòng khuôn gửi tới: đưa cho từng khuôn xem có phải dòng của nó không; không khuôn nào nhận thì ghi log.</summary>
        private void Handle(string remote, string line)
        {
            _log("NHẬN", $"{remote}: {line}");
            var fixtures = _fixtures();
            bool handled = fixtures.Any(f => f.ApplyLine(line));                 // kết quả slot: P_01_02...
            if (!handled)
                foreach (var f in fixtures) handled |= f.TryApplyReply(line);    // trả lời lệnh: OPEN_01_OK, YES_01, OPENED_01, OPEN_ALL_OK...
            LineHandled?.Invoke(remote, line, handled);
            if (!handled) _log("INFO", "Dòng này không khớp mẫu kết quả hay trả lời lệnh nào, hoặc số khuôn không có trong danh sách");
        }

        /// <summary>Đổi dòng trạng thái của cổng nghe và báo ra giao diện (chỉ khi thay đổi).</summary>
        private void SetStatus(string text)
        {
            if (Status == text) return;
            Status = text;
            StatusChanged?.Invoke(text);
        }

        /// <summary>Hủy: đóng cổng nghe.</summary>
        public void Dispose()
        {
            _listener?.Dispose();
            _listener = null;
            _key = "";
        }
    }
}
