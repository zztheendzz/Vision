using Communication.Camera;
using Communication.Common;
using Machine.Fixture;
using Machine.Fov;
using Machine.Signals;
using Vision.Core;

namespace Machine.Cycle
{
    /// <summary>
    /// Bật / tắt chạy tự động (hardware trigger). Gom phần "dựng chu kỳ" trước đây nằm trong RunViewModel:
    ///   - kiểm tra có bảng FOV, có PLC đang nối, đọc AutoSettings từ cấu hình PLC;
    ///   - đặt line trigger cứng cho từng camera theo cài đặt HIỆN TẠI;
    ///   - tạo VisionCycle, bật, chuyển tiếp sự kiện ra ngoài; tắt thì chờ lượt đang chạy xong;
    ///   - bật / tắt luôn bắt tay robot – khuôn test (FixtureHandshake) nếu có: tự động là CẢ MÁY, không bật riêng từng phần.
    ///
    /// Không dùng WPF: sự kiện bắn từ luồng nền, giao diện tự chuyển về UI thread.
    /// Việc xử lý MỘT ảnh (chạy đồ thị) do người gọi đưa vào qua FrameProcessor.
    /// </summary>
    public sealed class AutoController
    {
        private readonly DeviceManager _devices;
        private readonly Action<string> _log;
        private VisionCycle? _cycle;               // khác null = đang tự động (kể cả đang tắt dở)
        private FixtureHandshake? _fixtures;       // bắt tay robot – khuôn đang chạy cùng (null = máy không có / chưa đặt bit)
        private Communication.Plc.IPlcDriver? _plc; // PLC chính lúc đang tự động (để ghi bit báo tự động về 0 khi tắt)
        private string _autoOnBit = "";            // bit báo đang chạy tự động (vd L1000); rỗng = không dùng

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

        /// <summary>Chuyển tiếp VisionCycle.Faulted, hoặc bắt tay khuôn dừng vì lỗi: tự động phải tắt. Bắn từ luồng nền.</summary>
        public event Action<string>? Faulted;

        /// <summary>Chuyển tiếp VisionCycle.Notice: thông báo cho người vận hành, tự động vẫn chạy (không có ảnh, FOV sai...). Bắn từ luồng nền.</summary>
        public event Action<string>? Notice;

        /// <summary>
        /// Bật tự động. Trả về null nếu bật được; ngược lại là câu báo lỗi để hiện cho người dùng (chưa bật gì).
        /// Gọi trên UI thread (không chờ gì lâu).
        /// </summary>
        /// <param name="fixtures">Bắt tay robot – khuôn chạy cùng (null nếu máy không có khuôn test). Bật SAU vòng vision;
        /// không bật được thì tắt lại vòng vision và báo lỗi.</param>
        public string? Start(FovTable? table, FrameProcessor process, FixtureHandshake? fixtures = null)
        {
            if (_cycle != null) return "Đang chạy tự động.";
            if (table == null) return "Chưa nạp bảng FOV.";

            // PLC chính của máy (cùng PLC với ghi độ bù và bắt tay khuôn)
            if (MachinePlc.Find(_devices) is not { } main) return MachinePlc.MissingText(_devices);
            var (plcConfig, plc) = main;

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
            cycle.Notice += OnNotice;

            string? error = cycle.Start();
            if (error != null)
            {
                cycle.StateChanged -= OnStateChanged;
                cycle.Faulted -= OnFaulted;
                cycle.Notice -= OnNotice;
                return "Chưa bật được tự động:\n\n" + error;
            }

            _cycle = cycle;
            PlcName = settings.PlcName;
            CameraNames = cameras.Select(c => c.Name).ToList();

            if (fixtures != null)
            {
                string? fxError = fixtures.Start();
                if (fxError != null)
                {
                    _ = StopAsync();                // tắt lại vòng vision vừa bật (trả trigger camera)
                    return "Bắt tay robot – khuôn: " + fxError;
                }
                if (fixtures.IsRunning)
                {
                    _fixtures = fixtures;
                    fixtures.Stopped += OnFixturesStopped;
                }
            }

            // Mọi phần đã bật: báo PLC đang chạy tự động (vd L1000 = 1). Không ghi được → tắt lại, báo lỗi
            _plc = plc;
            _autoOnBit = settings.AutoOnBit;
            if (_autoOnBit.Length > 0)
            {
                try
                {
                    string bit = _autoOnBit;
                    // Task.Run: ghi ở luồng nền rồi chờ (tránh treo khi chờ trên luồng giao diện)
                    Task.Run(() => plc.WriteBitAsync(bit, true)).GetAwaiter().GetResult();
                    _log($"[tự động] Đã bật {_autoOnBit} = 1 (báo PLC đang chạy tự động).");
                }
                catch (Exception ex)
                {
                    _ = StopAsync();
                    return $"Không ghi được bit báo tự động {_autoOnBit} = 1: {ex.Message}";
                }
            }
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

            // Báo PLC hết tự động TRƯỚC (vd L1000 = 0), rồi mới tắt các phần. Lỗi chỉ ghi log
            var plc = _plc;
            string autoOnBit = _autoOnBit;
            _plc = null;
            _autoOnBit = "";
            if (plc != null && autoOnBit.Length > 0)
            {
                try
                {
                    await plc.WriteBitAsync(autoOnBit, false).ConfigureAwait(false);
                    _log($"[tự động] Đã hạ {autoOnBit} = 0 (tắt tự động).");
                }
                catch (Exception ex) { _log($"[tự động - LỖI] Không hạ được bit báo tự động {autoOnBit}: {ex.Message}"); }
            }

            var fixtures = _fixtures;               // tắt bắt tay khuôn trước (nó tự báo PLC "không được vào" cho mọi khuôn)
            _fixtures = null;
            if (fixtures != null)
            {
                fixtures.Stopped -= OnFixturesStopped;
                fixtures.Stop();
            }

            if (cycle == null) return;

            try
            {
                await cycle.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                cycle.StateChanged -= OnStateChanged;
                cycle.Faulted -= OnFaulted;
                cycle.Notice -= OnNotice;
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
        private void OnNotice(string text) => Notice?.Invoke(text);

        private void OnFixturesStopped(string reason)
        {
            if (_cycle != null) Faulted?.Invoke("Bắt tay robot – khuôn đã dừng: " + reason);
        }
    }
}