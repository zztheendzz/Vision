using Communication.Camera;
using Communication.Common;
using Machine.Fov;
using Vision.Core;

namespace Machine.Cycle
{
    /// <summary>
    /// Bật / tắt chạy tự động (hardware trigger). Gom phần "dựng chu kỳ" trước đây nằm trong RunViewModel:
    ///   - kiểm tra có bảng FOV, có PLC đang nối, đọc AutoSettings từ cấu hình PLC;
    ///   - đặt line trigger cứng cho từng camera theo cài đặt HIỆN TẠI;
    ///   - tạo VisionCycle, bật, chuyển tiếp sự kiện ra ngoài; tắt thì chờ lượt đang chạy xong.
    ///
    /// Không dùng WPF: sự kiện bắn từ luồng nền, giao diện tự chuyển về UI thread.
    /// Việc xử lý MỘT ảnh (chạy đồ thị) do người gọi đưa vào qua FrameProcessor.
    /// </summary>
    public sealed class AutoController
    {
        private readonly DeviceManager _devices;
        private readonly Action<string> _log;
        private VisionCycle? _cycle;               // khác null = đang tự động (kể cả đang tắt dở)

        public AutoController(DeviceManager devices, Action<string> log)
        {
            _devices = devices;
            _log = log;
        }

        /// <summary>Đang chạy tự động (từ lúc Start thành công tới lúc gọi Stop).</summary>
        public bool IsRunning => _cycle != null;

        /// <summary>Tên PLC đang dùng (rỗng khi chưa chạy), để ghi log.</summary>
        public string PlcName { get; private set; } = "";

        /// <summary>Tên các camera đang chờ trigger cứng (rỗng khi chưa chạy).</summary>
        public IReadOnlyList<string> CameraNames { get; private set; } = Array.Empty<string>();

        /// <summary>Chuyển tiếp VisionCycle.StateChanged. Bắn từ luồng nền.</summary>
        public event Action<CycleState>? StateChanged;

        /// <summary>Chuyển tiếp VisionCycle.Faulted: chu kỳ tự tắt vì lỗi. Bắn từ luồng nền.</summary>
        public event Action<string>? Faulted;

        /// <summary>
        /// Bật tự động. Trả về null nếu bật được; ngược lại là câu báo lỗi để hiện cho người dùng (chưa bật gì).
        /// Gọi trên UI thread (không chờ gì lâu).
        /// </summary>
        public string? Start(RunMode mode, FovTable? table, FrameProcessor process)
        {
            if (_cycle != null) return "Đang chạy tự động.";
            if (table == null) return "Chưa nạp bảng FOV.";

            var plcs = _devices.ConnectedPlcs();
            if (plcs.Count == 0) return "Chưa có PLC nào kết nối.";
            var (plcConfig, plc) = plcs[0];

            AutoSettings settings;
            try
            {
                settings = AutoSettings.FromConfig(plcConfig);
            }
            catch (Exception ex)
            {
                return "Đọc cài đặt PLC lỗi: " + ex.Message;
            }

            // Line trigger lấy theo cài đặt HIỆN TẠI của từng camera (không phải lúc kết nối),
            // để đổi line trong cài đặt xong bật tự động là dùng line mới, không cần kết nối lại.
            var connected = _devices.ConnectedCameras();
            foreach (var (config, camera) in connected)
            {
                string line = config.GetString("TriggerLine").Trim();
                camera.HardwareLine = line.Length > 0 ? line : "Line0";
            }

            var cameras = connected
                .Select(c => (Name: c.Config.Name, Camera: (ICameraDriver)c.Camera))
                .ToList();

            var cycle = new VisionCycle(plc, cameras, settings, table, process, _log);
            cycle.StateChanged += OnStateChanged;
            cycle.Faulted += OnFaulted;

            string? error = cycle.Start(mode);
            if (error != null)
            {
                cycle.StateChanged -= OnStateChanged;
                cycle.Faulted -= OnFaulted;
                return "Chưa bật được tự động:\n\n" + error;
            }

            _cycle = cycle;
            PlcName = settings.PlcName;
            CameraNames = cameras.Select(c => c.Name).ToList();
            return null;
        }

        /// <summary>
        /// Tắt tự động: chờ lượt đang chạy xong (VisionCycle lo, tối đa vài giây), trả chế độ trigger cũ cho camera.
        /// Gọi nhiều lần không sao: lần sau không làm gì.
        /// </summary>
        public async Task StopAsync()
        {
            var cycle = _cycle;
            _cycle = null;                          // từ đây coi như đã tắt, không tắt hai lần
            if (cycle == null) return;

            try
            {
                await cycle.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                cycle.StateChanged -= OnStateChanged;
                cycle.Faulted -= OnFaulted;
                PlcName = "";
                CameraNames = Array.Empty<string>();
            }
        }

        /// <summary>Tắt khi đóng app: chờ tối đa timeout rồi thôi, không treo lúc thoát.</summary>
        public void Stop(TimeSpan timeout)
        {
            if (_cycle == null) return;
            try { Task.Run(StopAsync).Wait(timeout); }
            catch { /* thoát app: bỏ qua */ }
        }

        private void OnStateChanged(CycleState state) => StateChanged?.Invoke(state);
        private void OnFaulted(string reason) => Faulted?.Invoke(reason);
    }
}