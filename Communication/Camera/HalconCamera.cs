using Communication.Common.Config;
using HalconDotNet;
namespace Communication.Camera
{
    /// <summary>
    /// Lớp quản lý Camera sử dụng giao thức GigE Vision thông qua HALCON .NET (`HalconDotNet`).
    /// Hỗ trợ kết nối, ngắt kết nối, chụp ảnh liên tục (Live view), cấu hình thông số và Trigger.
    /// </summary>
    public sealed class HalconCamera : ICameraDriver
    {
        // Handle kết nối framegrabber của HALCON (đại diện cho camera đang mở)
        private HTuple _hAcqHandle = null;

        // Dùng để hủy token của luồng chụp ảnh ngầm (Background Task)
        private CancellationTokenSource _cts = null;

        // Task chạy vòng lặp chụp ảnh liên tục
        private Task _grabTask = null;

        // Cờ đánh dấu trạng thái đang chạy chụp ảnh (volatile để đảm bảo tính đồng bộ giữa các luồng)
        private volatile bool _isGrabbing = false;

        // Cờ đánh dấu đối tượng đã được giải phóng tài nguyên (Dispose Pattern)
        private bool _disposed = false;

        // Khóa đồng bộ luồng (Thread Synchronization Lock) để bảo vệ truy xuất _hAcqHandle
        private readonly object _lockObj = new object();

        /// <summary>Tên / ID camera truyền cho OpenFramegrabber ("default" = camera đầu tiên).</summary>
        public string DeviceId { get; set; } = "default";

        // Sự kiện bắn ra khi chụp được một ảnh mới (truyền HObject đi, người nhận tự Dispose)
        public event EventHandler<HObject> OnImageGrabbed;

        // Sự kiện thông báo lỗi xảy ra trong quá trình hoạt động
        public event EventHandler<string> OnError;

        /// <summary>
        /// Kiểm tra xem camera đã mở kết nối hay chưa.
        /// </summary>
        public bool IsConnected
        {
            get { lock (_lockObj) { return _hAcqHandle != null && !_linkLost; } }
        }

        // ---------- Phát hiện mất kết nối (rút dây mạng, camera tắt nguồn) ----------
        // Có handle chưa chắc camera còn sống: HALCON giữ handle cho tới khi ta đóng. Nên có ba nguồn báo mất:
        //  1. vòng chụp gặp lỗi không phải "timeout"; 2. chế độ chụp liên tục mà quá LiveTimeoutSeconds không có ảnh;
        //  3. luồng giám sát 2 giây/lần đọc thử vài thông số của camera, đọc cái nào cũng lỗi.

        private volatile bool _linkLost;
        private System.Threading.Timer _watchdog;


        /// <summary>Lý do mất kết nối gần nhất (rỗng nếu còn nối).</summary>
        public string LostReason { get; private set; } = "";

        /// <summary>> 0: đang chụp liên tục mà quá chừng này giây không có ảnh thì coi là mất kết nối. 0 = không dùng (chế độ trigger).</summary>


        private void MarkLost(string reason)
        {
            if (_linkLost) return;
            LostReason = reason;
            _linkLost = true;
            OnError?.Invoke(this, "Mất kết nối camera: " + reason);
        }

        private static readonly string[] ProbeParams = { "Width", "Height", "PixelFormat", "ExposureTime" };

        private void WatchdogTick()
        {
            if (_linkLost || _disposed) return;


            if (!System.Threading.Monitor.TryEnter(_lockObj, 300)) return;     // đang bận việc khác: bỏ lượt này
            try
            {
                if (_hAcqHandle == null) return;
                string lastError = "";
                foreach (string name in ProbeParams)
                {
                    try { HOperatorSet.GetFramegrabberParam(_hAcqHandle, name, out _); return; }   // đọc được một cái là còn sống
                    catch (HalconException ex) { lastError = ex.Message; }
                }
                MarkLost("camera không trả lời (" + lastError + ")");
            }
            finally { System.Threading.Monitor.Exit(_lockObj); }
        }

        private void StartWatchdog()
        {

            _watchdog?.Dispose();
            _watchdog = new System.Threading.Timer(_ => { try { WatchdogTick(); } catch { } }, null, 2000, 2000);
        }

        /// <summary>Camera có đang chụp liên tục không.</summary>
        public bool IsGrabbing => _isGrabbing;

        public string Description => $"GigE Vision {DeviceId}" + (Warnings.Length > 0 ? " – " + Warnings : "");

        public HalconCamera() { }

        /// <summary>Tạo camera từ cấu hình thiết bị (Thiết bị, Phơi sáng, Gain, Kiểu trigger).</summary>
        public static HalconCamera FromConfig(DeviceConfig d) => new(d.GetString("DeviceId"))
        {
            ExposureUs = d.GetDouble("Exposure", 5000),
            Gain = d.GetDouble("Gain", 0),
            TriggerMode = d.GetString("Trigger"),
            HardwareLine = string.IsNullOrWhiteSpace(d.GetString("TriggerLine")) ? "Line0" : d.GetString("TriggerLine").Trim(),
            StrobeLine = d.GetString("StrobeLine").Trim(),
            StrobeDurationUs = d.GetInt("StrobeDurationUs", 0),
            GammaRaw = ParseOptional(d.GetString("CamGamma")),
            ContrastRaw = ParseOptional(d.GetString("CamContrast")),
            FrameRate = ParseOptional(d.GetString("CamFrameRate"))
        };

        private static double? ParseOptional(string? text)
            => double.TryParse(text?.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
               && double.IsFinite(v) ? v : null;

        public HalconCamera(string deviceId) { DeviceId = string.IsNullOrWhiteSpace(deviceId) ? "default" : deviceId; }

        // ---- Phần nối với hệ thống cấu hình (IDeviceLink) ----

        /// <summary>Cấu hình áp dụng ngay sau khi nối (lấy từ ô nhập trong màn hình cấu hình).</summary>
        public double? ExposureUs { get; set; }
        public double? Gain { get; set; }
        /// <summary>Gamma, Contrast (số gốc của camera) và FPS đã lưu từ thanh trượt; null = không đặt khi nối.</summary>
        public double? GammaRaw { get; set; }
        public double? ContrastRaw { get; set; }
        public double? FrameRate { get; set; }
        /// <summary>"Liên tục" (TriggerMode Off, camera đã chạy ổn ở dự án cũ), "Software" hoặc "Hardware".</summary>
        public string TriggerMode { get; set; } = "Liên tục";
        public string HardwareLine { get; set; } = "Line0";
        /// <summary>Chân output nối đèn ("Line1"...); rỗng hoặc "Không dùng" = app không đụng tới strobe.</summary>
        public string StrobeLine { get; set; } = "";
        /// <summary>Độ dài xung đèn (µs); 0 = bằng thời gian phơi sáng.</summary>
        public int StrobeDurationUs { get; set; }

        // Nguồn trigger đã áp xuống camera lần gần nhất
        private string _appliedSource = "";

        /// <summary>Ghi chú sau khi nối: tham số nào không áp dụng được (nối vẫn thành công).</summary>
        public string Warnings { get; private set; } = string.Empty;

        public Task ConnectAsync(CancellationToken ct = default) => Task.Run(() =>
        {
            LastError = string.Empty;
            string connectError = string.Empty;
            void Capture(object? s, string m) => connectError = m;
            OnError += Capture;
            bool ok;
            try { ok = Connect(DeviceId); }
            finally { OnError -= Capture; }
            if (!ok) throw new IOException(connectError.Length > 0 ? connectError : "Không mở được camera " + DeviceId);

            var warn = new List<string>();
            if (ExposureUs is double e && !SetExposureTime(e)) warn.Add("Exposure");
            if (Gain is double g && g >= 1 && !SetGain(g)) warn.Add("Gain");
            if (GammaRaw is double gm && !SetNumericParam("Gamma", gm, integer: true, "Gamma")) warn.Add("Gamma");
            if (ContrastRaw is double ct && !SetNumericParam("Contrast", ct, integer: true, "Tương phản")) warn.Add("Tương phản");
            if (FrameRate is double fr && fr > 0 && !SetFrameRate(fr)) warn.Add("FPS");

            if (!ConfigureStrobe()) warn.Add("Đèn (strobe): " + LastError);

            bool useTrigger = TriggerMode != "Liên tục";
            if (!ConfigureTrigger(useTrigger, TriggerMode != "Hardware", HardwareLine)) warn.Add("Trigger: " + LastError);
            Warnings = warn.Count == 0 ? "" : "Chưa áp dụng được: " + string.Join("; ", warn);
        }, ct);

        #region Scan / Connect / Disconnect

        /// <summary>
        /// Quét tất cả Camera GigE Vision đang kết nối trong mạng LAN.
        /// </summary>
        /// <returns>Danh sách tên/địa chỉ các camera tìm thấy.</returns>
        /// <summary>Camera tìm thấy: Id để ghi vào ô "Thiết bị" (đưa cho OpenFramegrabber), Display để người dùng chọn.</summary>
        public sealed record FoundCamera(string Id, string Display);

        /// <summary>Quét camera và tách chuỗi HALCON ("| device:... | unique_name:... |") thành Id + tên dễ đọc (model, serial/unique_name).</summary>
        public static List<FoundCamera> ScanCameraInfos(out string error)
        {
            var found = new List<FoundCamera>();
            foreach (string raw in ScanCameras(out error))
            {
                var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string seg in raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int colon = seg.IndexOf(':');
                    if (colon > 0) parts[seg[..colon].Trim()] = seg[(colon + 1)..].Trim();
                }

                string id = parts.TryGetValue("unique_name", out var u) && u.Length > 0 ? u : raw;
                string model = parts.TryGetValue("device", out var d) ? d : parts.TryGetValue("model", out var m) ? m : "";
                string display = model.Length > 0 && model != id ? $"{model}  [{id}]" : id;
                found.Add(new FoundCamera(id, display));
            }
            return found;
        }

        public static List<string> ScanCameras(out string error)
        {
            error = null;
            var cameraList = new List<string>();
            try
            {
                // Gọi hàm HALCON để lấy thông tin các thiết bị GigEVision2
                HOperatorSet.InfoFramegrabber("GigEVision2", "device", out HTuple information, out HTuple valueList);

                for (int i = 0; i < valueList.Length; i++)
                {
                    string deviceName = valueList[i].S;
                    if (!string.IsNullOrWhiteSpace(deviceName))
                        cameraList.Add(deviceName);
                }
            }
            catch (HalconException ex)
            {
                error = $"Lỗi quét Camera: {ex.Message}";
            }

            return cameraList;
        }

        /// <summary>
        /// Mở kết nối tới một camera cụ thể.
        /// </summary>
        /// <param name="cameraName">Tên hoặc ID của camera (mặc định là "default").</param>
        /// <returns>True nếu kết nối thành công, ngược lại False.</returns>
        public bool Connect(string cameraName = "default")
        {
            // Ngắt kết nối cũ NGOÀI khối lock (vì bên trong Disconnect -> StopGrabbing có gọi Task.Wait,
            // nếu giữ lock sẽ dẫn đến tình trạng GrabLoop bị kẹt không lấy được lock -> gây treo ứng dụng).
            bool hasOldHandle; lock (_lockObj) { hasOldHandle = _hAcqHandle != null; }
            if (hasOldHandle) Disconnect();

            lock (_lockObj)
            {
                try
                {
                    _linkLost = false;
                    LostReason = "";
                    string deviceToOpen = string.IsNullOrEmpty(cameraName) ? "default" : cameraName;

                    // Mở kết nối Framegrabber với giao thức GigEVision2
                    HOperatorSet.OpenFramegrabber(
                        "GigEVision2",
                        0, 0, 0, 0, 0, 0,
                        "default",
                        -1,
                        "default",
                        -1,
                        "false",
                        "default",
                        deviceToOpen,
                        0,
                        -1,
                        out _hAcqHandle
                    );

                    StartWatchdog();
                    return true;
                }
                catch (HalconException ex)
                {
                    _hAcqHandle = null;
                    OnError?.Invoke(this, $"Lỗi OpenFramegrabber (DeviceId đang dùng: '{(string.IsNullOrEmpty(cameraName) ? "default" : cameraName)}'): {ex.Message}. {DescribeFoundCameras()}");
                    return false;
                }
                catch (Exception ex)
                {
                    _hAcqHandle = null;
                    OnError?.Invoke(this, $"Lỗi không xác định khi kết nối Camera: {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>
        /// Khi mở camera thất bại: liệt kê những camera HALCON (GigEVision2) thấy, để phân biệt
        /// "không thấy camera" (IP / subnet / tường lửa) với "thấy nhưng không mở được" (đang bị chương trình khác giữ).
        /// </summary>
        private static string DescribeFoundCameras()
        {
            var list = ScanCameras(out string scanError);
            if (scanError != null) return scanError;
            return list.Count == 0
                ? "HALCON không thấy camera GigE nào (kiểm tra IP cùng subnet với card mạng, tường lửa cho chương trình này)."
                : "HALCON thấy: " + string.Join(" | ", list) +
                  ". Camera có trong danh sách nhưng không mở được: thường do chương trình khác (SDK / viewer của hãng) đang giữ camera, hoặc DeviceId sai.";
        }

        /// <summary>
        /// Ngắt kết nối camera, đồng thời dừng quá trình chụp ảnh và giải phóng handle.
        /// </summary>
        public void Disconnect()
        {
            _watchdog?.Dispose();
            _watchdog = null;

            // Dừng chụp ảnh trước khi đóng kết nối
            StopGrabbing();

            lock (_lockObj)
            {
                if (_hAcqHandle != null)
                {
                    try { HOperatorSet.CloseFramegrabber(_hAcqHandle); }
                    catch (HalconException) { }
                    finally { _hAcqHandle = null; }
                }
            }
        }

        #endregion

        #region Grabbing

        /// <summary>
        /// Bắt đầu quá trình chụp ảnh liên tục (Live acquisition) trên một luồng nền (Background Task).
        /// </summary>
        public void StartGrabbing()
        {
            lock (_lockObj)
            {
                // Nếu chưa kết nối hoặc đang chụp rồi thì bỏ qua
                if (_hAcqHandle == null || _isGrabbing) return;


                _cts = new CancellationTokenSource();
                _isGrabbing = true;

                var token = _cts.Token;

                // Chạy vòng lặp chụp ảnh bất đồng bộ
                _grabTask = Task.Run(() => GrabLoop(token));
            }
        }

        /// <summary>
        /// Dừng quá trình chụp ảnh liên tục và đợi luồng kết thúc an toàn.
        /// </summary>
        public void StopGrabbing()
        {
            CancellationTokenSource cts;
            Task task;
            lock (_lockObj)
            {
                cts = _cts;
                task = _grabTask;
                _cts = null;
                _grabTask = null;
                _isGrabbing = false;
            }

            if (cts == null) return;

            try { cts.Cancel(); } catch { }
            try { task?.Wait(2000); } catch { } // Đợi tối đa 2 giây để task kết thúc
            cts.Dispose();
        }

        /// <summary>
        /// Vòng lặp chính thực hiện việc lấy ảnh liên tục từ camera.
        /// </summary>
        /// <param name="token">Token dùng để hủy vòng lặp.</param>
        private void GrabLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                HTuple localHandle;
                lock (_lockObj) { localHandle = _hAcqHandle; }
                if (localHandle == null) break;

                HObject image = null;
                try
                {
                    // Lấy ảnh bất đồng bộ với timeout 500ms (giúp vòng lặp có thể thoát được khi có yêu cầu Cancel)
                    // tham số cuối -1 : để tắt việc kiểm tra ảnh cũ : giữa 2 lần trigger nếu cách nhau quá xa có thể bị coi là ảnh cũ và ảnh bị bỏ
                    HOperatorSet.GrabImageAsync(out image, localHandle, -1);

                    if (image != null && image.IsInitialized())
                    {

                        // Mỗi người nhận sự kiện được một bản Clone RIÊNG (người nhận tự Dispose bản của mình), để
                        // nhiều nơi cùng nghe (xem trước, chạy đồ thị...) mà không Dispose nhầm ảnh của nhau.
                        var handlers = OnImageGrabbed;
                        if (handlers != null)
                        {
                            foreach (EventHandler<HObject> h in handlers.GetInvocationList())
                            {
                                HObject copy = image.Clone();
                                try { h(this, copy); }
                                catch (Exception ex)
                                {
                                    copy.Dispose();
                                    OnError?.Invoke(this, $"Lỗi xử lý ảnh: {ex.Message}");
                                }
                            }
                        }
                    }
                }
                catch (HalconException ex)
                {
                    // Nếu đã có yêu cầu hủy thì bỏ qua lỗi timeout khi đang đóng
                    if (token.IsCancellationRequested) break;

                    // Nếu là lỗi Timeout (chưa có frame hoặc chưa kích hoạt trigger) thì bỏ qua, tiếp tục vòng lặp
                    if (ex.Message.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;

                    MarkLost("lỗi khi chụp: " + ex.Message);
                    break;
                }
                catch (Exception ex)
                {
                    // Đảm bảo lỗi từ hàm xử lý bên ngoài (Subscriber) không làm chết vòng lặp ngầm
                    OnError?.Invoke(this, $"Lỗi xử lý ảnh: {ex.Message}");
                }
                finally
                {
                    // Giải phóng bộ nhớ đệm ảnh tại chỗ của vòng lặp
                    image?.Dispose();
                }
            }

            if (!token.IsCancellationRequested)
                _isGrabbing = false;   // Đặt lại cờ nếu vòng lặp tự thoát do lỗi phần cứng/mất kết nối
        }

        #endregion

        #region Camera Parameters

        /// <summary>
        /// Hàm tiện ích dùng để giới hạn giá trị (Clamp) nằm trong khoảng [min, max].
        /// </summary>
        private static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));

        // Khóa riêng cho việc set tham số nhằm tránh việc nhiều lệnh Stop/Start grab chồng chéo khi kéo thanh trượt (Slider)
        private readonly object _paramGate = new object();

        /// <summary>
        /// Thiết lập tham số cho camera. Ưu tiên set trực tiếp không dừng live, 
        /// nếu camera từ chối khi đang acquire thì sẽ tự động dừng grab -> set -> chạy lại.
        /// </summary>
        private bool SetParam(string name, HTuple value, string label)
        {
            lock (_paramGate)
            {
                // 1. Thử áp dụng trực tiếp khi đang chạy (không bị khựng khung hình live)
                if (TryApply(name, value, label, out string error)) return true;

                // 2. Nếu camera từ chối khi đang acquisition -> dừng grab, thực hiện set lại, sau đó chạy lại
                if (_isGrabbing)
                {
                    StopGrabbing();   // Gọi NGOÀI _lockObj để tránh deadlock
                    try
                    {
                        if (TryApply(name, value, label, out error)) return true;
                    }
                    finally
                    {
                        StartGrabbing();
                    }
                }

                OnError?.Invoke(this, $"Không thể chỉnh {label}: {error}");
                return false;
            }
        }

        /// <summary>
        /// Hàm hỗ trợ gọi lệnh Set và Get lại tham số từ phần cứng HALCON để kiểm tra.
        /// </summary>
        private bool TryApply(string name, HTuple value, string label, out string error)
        {
            error = string.Empty;
            lock (_lockObj)
            {
                if (_hAcqHandle == null)
                {
                    error = "Camera chưa kết nối";
                    return false;
                }

                try
                {
                    HOperatorSet.SetFramegrabberParam(_hAcqHandle, name, value);
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, name, out HTuple actual);
                    System.Diagnostics.Debug.WriteLine($"{label}: yêu cầu {value}, thực tế {actual}");
                    return true;
                }
                catch (HalconException ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }

        // --- Các phương thức cấu hình thông số cụ thể ---

        // Thời gian phơi sáng (ExposureTime): 0..300000 µs
        public bool SetExposureTime(double us)
            => SetParam("ExposureTime", new HTuple(Clamp(us, 0, 300000)), "Exposure");

        // Độ khuếch đại (Gain): 1..8
        public bool SetGain(double gain)
            => SetParam("Gain", new HTuple(Clamp(gain, 1.0, 8.0)), "Gain");

        // Độ tương phản Gamma: 0..255
        public bool SetGamma(int raw)
            => SetParam("Gamma", new HTuple((int)Clamp(raw, 0, 255)), "Gamma");

        // Độ tương phản Contrast: 0..200
        public bool SetContrast(int raw)
            => SetParam("Contrast", new HTuple((int)Clamp(raw, 0, 200)), "Contrast");

        /// <summary>
        /// Đọc giá trị hiện tại và khoảng cho phép (min, max) của một tham số số của camera ("ExposureTime", "Gain"...).
        /// Trả false nếu camera không có tham số này hoặc không báo khoảng giá trị.
        /// </summary>
        public bool TryReadNumericParam(string name, out double current, out double min, out double max)
        {
            current = min = max = 0;
            lock (_lockObj)
            {
                if (_hAcqHandle == null) return false;
                try
                {
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, name, out HTuple value);
                    double[] c = value.ToDArr();
                    if (c.Length == 0) return false;

                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, name + "_range", out HTuple range);
                    double[] r = range.ToDArr();
                    if (r.Length < 2) return false;

                    current = c[0];
                    min = r[0];
                    max = r[1];
                    return max > min;
                }
                catch (Exception)
                {
                    return false;      // không hỗ trợ, hoặc kiểu giá trị không phải số
                }
            }
        }

        /// <summary>
        /// Đặt một tham số số của camera theo giá trị gốc của camera (không cắt khoảng). Camera từ chối thì trả false và báo lỗi qua OnError.
        /// <paramref name="integer"/> = true với tham số nguyên (Gamma, Contrast trên nhiều camera): làm tròn rồi gửi số nguyên.
        /// </summary>
        public bool SetNumericParam(string name, double value, bool integer, string label)
            => SetParam(name, integer ? new HTuple((int)Math.Round(value)) : new HTuple(value), label);

        /// <summary>
        /// Thiết lập tốc độ khung hình (Frame Rate / FPS).
        /// </summary>
        public bool SetFrameRate(double fps)
        {
            bool wasGrabbing = _isGrabbing;
            if (wasGrabbing) StopGrabbing();

            try
            {
                lock (_lockObj)
                {
                    if (_hAcqHandle == null) return false;

                    // Kích hoạt cho phép chỉnh frame rate (bỏ qua ngoại lệ nếu camera không hỗ trợ tính năng này)
                    TrySet("AcquisitionFrameRateEnable", "true");

                    HOperatorSet.SetFramegrabberParam(_hAcqHandle, "AcquisitionFrameRate", fps);
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, "AcquisitionFrameRate", out HTuple actual);
                    System.Diagnostics.Debug.WriteLine($"FrameRate: yêu cầu {fps}, thực tế {actual}");
                }
                return true;
            }
            catch (HalconException ex)
            {
                OnError?.Invoke(this, $"Không thể chỉnh Frame Rate: {ex.Message}");
                return false;
            }
            finally
            {
                if (wasGrabbing) StartGrabbing();
            }
        }

        /// <summary>
        /// Chỉ gọi trong khối lock. Bỏ qua ngoại lệ nếu tham số không được camera hỗ trợ.
        /// </summary>
        private void TrySet(string name, HTuple value)
        {
            try { HOperatorSet.SetFramegrabberParam(_hAcqHandle, name, value); }
            catch (HalconException ex)
            {
                System.Diagnostics.Debug.WriteLine($"TrySet bỏ qua '{name}'={value}: {ex.Message}");
            }
        }

        #endregion

        #region Trigger

        /// <summary>Thông báo lỗi gần nhất của thao tác Trigger (dùng để hiển thị lên ViewModel/UI).</summary>
        public string LastError { get; private set; } = string.Empty;

        /// <summary>
        /// Đọc một tham số dạng chuỗi từ camera một cách an toàn.
        /// </summary>
        private string ReadParam(string name)
        {
            try
            {
                HOperatorSet.GetFramegrabberParam(_hAcqHandle, name, out HTuple v);
                return v.ToString();
            }
            catch (HalconException ex)
            {
                return $"(lỗi: {ex.Message})";
            }
        }

        /// <summary>
        /// Cấu hình chế độ chụp Trigger cho camera.
        /// </summary>
        /// <param name="useTrigger">True nếu bật Trigger, False nếu chạy liên tục (Free-run).</param>
        /// <param name="isSoftwareTrigger">True nếu dùng Software Trigger, False nếu dùng Hardware Trigger.</param>
        /// <param name="hardwareLine">Tên cổng tín hiệu cứng nếu dùng Hardware Trigger (mặc định "Line0").</param>
        public bool ConfigureTrigger(bool useTrigger, bool isSoftwareTrigger = true, string hardwareLine = "Line0")
        {
            bool wasGrabbing = _isGrabbing;
            StopGrabbing();   // Dừng vòng lặp chụp bên ngoài khối lock

            try
            {
                lock (_lockObj)
                {
                    if (_hAcqHandle == null)
                    {
                        LastError = "Camera chưa kết nối";
                        return false;
                    }

                    // Dừng acquisition ở tầng HALCON trước khi đổi trigger (đang acquire thì camera khóa các tham số trigger)
                    TrySet("do_abort_grab", 1);

                    string wanted = useTrigger ? "On" : "Off";
                    try
                    {
                        // 1. Chọn loại trigger "chụp 1 khung" (TriggerMode/Source là của selector này)
                        SelectFrameTrigger();

                        // 2. Mode TRƯỚC: Hik khóa TriggerSource khi TriggerMode = Off
                        HOperatorSet.SetFramegrabberParam(_hAcqHandle, "TriggerMode", wanted);

                        if (useTrigger)
                        {
                            // 3. Source SAU khi Mode = On
                            string wantedSource = isSoftwareTrigger ? "Software" : hardwareLine;
                            HOperatorSet.SetFramegrabberParam(_hAcqHandle, "TriggerSource", wantedSource);
                            if (!isSoftwareTrigger) TrySet("TriggerActivation", "RisingEdge");   // không hỗ trợ thì bỏ qua

                            string actualSource = ReadParam("TriggerSource").Trim('"');
                            if (!string.Equals(actualSource, wantedSource, StringComparison.OrdinalIgnoreCase))
                            {
                                LastError = $"TriggerSource yêu cầu '{wantedSource}' nhưng camera trả về '{actualSource}'. " +
                                            $"Giá trị hợp lệ: {ReadParam("TriggerSource_values")}";
                                OnError?.Invoke(this, LastError);
                                return false;
                            }
                            _appliedSource = wantedSource;
                        }
                    }
                    catch (HalconException ex)
                    {
                        LastError = $"Set Trigger ('{wanted}', nguồn '{(isSoftwareTrigger ? "Software" : hardwareLine)}') lỗi: {ex.Message}. " +
                                    $"Selector {ReadParam("TriggerSelector")}, TriggerMode {ReadParam("TriggerMode_values")}, " +
                                    $"TriggerSource {ReadParam("TriggerSource_values")}";
                        OnError?.Invoke(this, LastError);
                        return false;
                    }

                    // 4. Đọc lại TriggerMode thực tế để xác nhận
                    string actual = ReadParam("TriggerMode");
                    System.Diagnostics.Debug.WriteLine($"TriggerMode: yêu cầu {wanted}, thực tế {actual}");

                    if (!string.Equals(actual.Trim('"'), wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        LastError = $"TriggerMode yêu cầu '{wanted}' nhưng camera trả về '{actual}'. " +
                                    $"Giá trị hợp lệ: {ReadParam("TriggerMode_values")}";
                        OnError?.Invoke(this, LastError);
                        return false;
                    }
                }

                LastError = string.Empty;
                return true;              // ← hai dòng này có lẽ đã bị xóa mất
            }
            finally
            {
                if (wasGrabbing) StartGrabbing();
            }
        }
        /// <summary>
        /// Bật strobe trên chân output nối đèn để đèn chớp theo MỖI lần phơi sáng (Liên tục, Software và Hardware trigger).
        /// Không bật thì đèn chỉ sáng khi chạy Liên tục/Live (nếu được bật từ chỗ khác), chụp bằng trigger sẽ ra ảnh tối.
        /// Áp lại mỗi lần kết nối nên không phụ thuộc UserSet trong camera. Trả về false nếu camera không nhận StrobeEnable.
        /// </summary>
        public bool ConfigureStrobe()
        {
            string line = StrobeLine?.Trim() ?? "";
            if (line.Length == 0 || line == "Không dùng") return true;

            // Chân đang dùng nhận Hardware trigger thì không được đổi sang Strobe (sẽ mất trigger)
            if (string.Equals(line, HardwareLine?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                LastError = $"{line} đang là chân nhận Hardware trigger, không dùng làm chân đèn được. " +
                            "Chọn chân đèn khác (xem trong MVS đèn nối chân nào) hoặc chọn \"Không dùng\".";
                OnError?.Invoke(this, LastError);
                return false;
            }

            bool wasGrabbing = _isGrabbing;
            StopGrabbing();   // đang chụp thì một số camera khóa tham số I/O
            try
            {
                lock (_lockObj)
                {
                    if (_hAcqHandle == null) { LastError = "Camera chưa kết nối"; return false; }
                    try
                    {
                        // LineSelector phải đặt trước: các tham số bên dưới áp cho line đang chọn
                        HOperatorSet.SetFramegrabberParam(_hAcqHandle, "LineSelector", line);
                        TrySet("LineMode", "Strobe");                    // chân chỉ-output thì đã là Strobe, đặt lỗi cũng bỏ qua
                        TrySet("LineInverter", "false");
                        TrySet("LineSource", "ExposureStartActive");
                        TrySet("StrobeLineDelay", 0);
                        TrySet("StrobeLinePreDelay", 0);
                        TrySet("StrobeLineDuration", Math.Max(0, StrobeDurationUs));
                        HOperatorSet.SetFramegrabberParam(_hAcqHandle, "StrobeEnable", "true");
                    }
                    catch (HalconException ex)
                    {
                        LastError = $"Không bật được strobe trên {line}: {ex.Message}. " +
                                    $"LineSelector {ReadParam("LineSelector_values")}, LineSource {ReadParam("LineSource_values")}";
                        OnError?.Invoke(this, LastError);
                        return false;
                    }

                    // Đọc lại để chắc camera đã nhận
                    string enabled = ReadParam("StrobeEnable").Trim('"');
                    System.Diagnostics.Debug.WriteLine($"Strobe {line}: StrobeEnable={enabled}, LineSource={ReadParam("LineSource")}, Duration={ReadParam("StrobeLineDuration")}");
                    if (!(enabled.Equals("true", StringComparison.OrdinalIgnoreCase) || enabled == "1"))
                    {
                        LastError = $"Đặt StrobeEnable trên {line} nhưng camera trả về '{enabled}'";
                        OnError?.Invoke(this, LastError);
                        return false;
                    }
                }
                LastError = string.Empty;
                return true;
            }
            finally
            {
                if (wasGrabbing) StartGrabbing();
            }
        }

        /// <summary>Chọn TriggerSelector chụp 1 khung. Camera không có selector (đời cũ) thì bỏ qua.</summary>
        private void SelectFrameTrigger()
        {
            foreach (var selector in new[] { "FrameStart", "FrameBurstStart" })
            {
                try
                {
                    HOperatorSet.SetFramegrabberParam(_hAcqHandle, "TriggerSelector", selector);
                    return;
                }
                catch (HalconException) { /* thử giá trị tiếp */ }
            }
        }
        /// <summary>
        /// Đổi kiểu trigger đang dùng ("Liên tục", "Software" hoặc "Hardware") rồi áp xuống camera. Đã đúng kiểu thì không làm gì.
        /// Thành công thì cập nhật <see cref="TriggerMode"/>; lỗi thì để nguyên và xem <see cref="LastError"/>.
        /// </summary>
        public bool SetTriggerMode(string mode)
        {
            // Đúng kiểu và (với Hardware) đúng line đã áp xuống camera thì không làm gì
            if (string.Equals(TriggerMode, mode, StringComparison.Ordinal) &&
                (mode != "Hardware" || string.Equals(_appliedSource, HardwareLine, StringComparison.OrdinalIgnoreCase))) return true;
            bool ok = mode switch
            {
                "Software" => ConfigureTrigger(true, true, HardwareLine),
                "Hardware" => ConfigureTrigger(true, false, HardwareLine),
                _ => ConfigureTrigger(false)
            };
            if (ok) TriggerMode = mode;
            return ok;
        }

        /// <summary>
        /// Lấy MỘT khung ảnh mới (chụp sau lúc gọi). Người gọi sở hữu HImage trả về và phải Dispose.
        /// Nếu vòng chụp chưa chạy thì tự bật rồi tắt lại sau khi lấy xong; đang chạy (xem trực tiếp) thì dùng luôn.
        /// Trigger Software: tự gửi lệnh chụp. Hardware: chờ tín hiệu phần cứng đến hết thời gian chờ.
        /// </summary>
        /// <param name="discardFrames">
        /// 0 = lấy khung đầu tiên về (như cũ). Lớn hơn 0 = cần ảnh THẬT SỰ chụp sau lúc gọi (hiệu chuẩn):
        /// chế độ "Liên tục" bỏ ngần này khung đầu (khung cũ còn trong hàng đợi của driver);
        /// chế độ Software chờ xả hết khung còn sót rồi mới gửi lệnh trigger và nhận đúng khung sau lệnh.
        /// </param>
        public async Task<HImage> GrabNextAsync(int timeoutMs = 3000, CancellationToken ct = default, int discardFrames = 0)
        {
            if (!IsConnected) throw new InvalidOperationException("Camera chưa kết nối.");

            bool software = TriggerMode == "Software";
            bool flush = discardFrames > 0;
            int skip = (!software && flush) ? discardFrames : 0;
            // Software + xả: khung nào về trước lệnh trigger đều bỏ. Không xả: nhận khung đầu như cũ.
            int accepting = (software && flush) ? 0 : 1;

            var tcs = new TaskCompletionSource<HImage>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(object? sender, HObject frame)
            {
                HImage img = null;
                try
                {
                    if (Volatile.Read(ref accepting) == 0) return;            // finally giải phóng khung
                    if (Interlocked.Decrement(ref skip) >= 0) return;          // khung cũ trong hàng đợi: bỏ
                    img = new HImage(frame);
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
                finally { frame.Dispose(); }
                if (img != null && !tcs.TrySetResult(img)) img.Dispose();   // khung thứ hai trở đi: bỏ
            }

            bool startedHere = !_isGrabbing;
            OnImageGrabbed += Handler;
            try
            {
                if (startedHere) StartGrabbing();

                if (software)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);   // để vòng chụp kịp chờ khung
                    if (flush)
                    {
                        await Task.Delay(150, ct).ConfigureAwait(false);   // xả khung còn sót trước khi gửi lệnh
                        Volatile.Write(ref accepting, 1);
                    }
                    if (!TriggerSoftware()) throw new InvalidOperationException(LastError);
                }

                var finished = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
                if (finished != tcs.Task)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException($"Camera {DeviceId} không gửi ảnh trong {timeoutMs} ms.");
                }
                return await tcs.Task.ConfigureAwait(false);
            }
            catch
            {
                if (tcs.Task.IsCompletedSuccessfully) tcs.Task.Result.Dispose();   // ảnh về sát lúc lỗi: không rò rỉ
                throw;
            }
            finally
            {
                OnImageGrabbed -= Handler;
                if (startedHere) StopGrabbing();
            }
        }

        /// <summary>
        /// Chờ khung kế tiếp do camera tự chụp (Hardware trigger), KHÔNG giới hạn thời gian; chỉ dừng khi ct bị hủy.
        /// Không gửi lệnh trigger nào. Người gọi sở hữu ảnh trả về.
        /// </summary>
        public async Task<HImage> WaitNextFrameAsync(CancellationToken ct)
        {
            if (!IsConnected) throw new InvalidOperationException("Camera chưa kết nối.");

            var tcs = new TaskCompletionSource<HImage>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Handler(object? sender, HObject frame)
            {
                HImage img = null;
                try { img = new HImage(frame); }
                catch (Exception ex) { tcs.TrySetException(ex); }
                finally { frame.Dispose(); }
                if (img != null && !tcs.TrySetResult(img)) img.Dispose();
            }

            bool startedHere = !_isGrabbing;
            OnImageGrabbed += Handler;
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            try
            {
                if (startedHere) StartGrabbing();
                return await tcs.Task.ConfigureAwait(false);
            }
            catch
            {
                if (tcs.Task.IsCompletedSuccessfully) tcs.Task.Result.Dispose();
                throw;
            }
            finally
            {
                OnImageGrabbed -= Handler;
                if (startedHere) StopGrabbing();
            }
        }

        /// <summary>
        /// Gửi một lệnh Software Trigger để camera chụp một ảnh (cần đang ở TriggerMode=On, Source=Software
        /// và vòng chụp đang chạy: ảnh sẽ về qua sự kiện OnImageGrabbed).
        /// </summary>
        public bool TriggerSoftware()
        {
            lock (_lockObj)
            {
                if (_hAcqHandle == null)
                {
                    LastError = "Camera chưa kết nối";
                    return false;
                }
                try
                {
                    HOperatorSet.SetFramegrabberParam(_hAcqHandle, "TriggerSoftware", "execute");
                    return true;
                }
                catch (HalconException ex)
                {
                    LastError = $"Software trigger lỗi: {ex.Message}";
                    OnError?.Invoke(this, LastError);
                    return false;
                }
            }
        }

        /// <summary>
        /// Hiển thị hộp thoại chứa các thông số liên quan đến Trigger để phục vụ chẩn đoán lỗi (Debug).
        /// </summary>
        public string DebugTrigger()
        {
            lock (_lockObj)
            {
                if (_hAcqHandle == null)
                {
                    return "Camera chưa được kết nối!";
                }

                return $"TriggerMode={ReadParam("TriggerMode")}\n" +
                    $"TriggerMode_values={ReadParam("TriggerMode_values")}\n" +
                    $"TriggerActivation={ReadParam("TriggerActivation")}\n" +
                    $"TriggerActivation_values={ReadParam("TriggerActivation_values")}\n" +
                    $"TriggerSource={ReadParam("TriggerSource")}\n" +
                    $"TriggerSource_values={ReadParam("TriggerSource_values")}\n" +
                    $"AcquisitionMode={ReadParam("AcquisitionMode")}\n" +
                    $"AcquisitionMode_values={ReadParam("AcquisitionMode_values")}\n" +
                    $"TriggerSoftware={ReadParam("TriggerSoftware")}\n" +
                    $"TriggerDelay={ReadParam("TriggerDelay")}";
            }
        }

        #endregion

        #region Debug

        /// <summary>
        /// In ra danh sách toàn bộ các thông số được hỗ trợ bởi thiết bị GenICam (GenICam Device Parameters).
        /// </summary>
        public string PrintSupportedParameters()
        {
            lock (_lockObj)
            {
                if (_hAcqHandle == null)
                {
                    return "Camera chưa được kết nối!";
                }

                try
                {
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, "available_param_names", out HTuple deviceParams);

                    // Danh sách trả về có thể chứa tên trùng lặp (ví dụ: StreamThreadPriority...), thực hiện lọc trùng
                    var names = new List<string>();
                    for (int i = 0; i < deviceParams.Length; i++)
                        names.Add(deviceParams[i].S);

                    return string.Join("\n", names.Distinct());
                }
                catch (HalconException ex)
                {
                    return $"Lỗi truy vấn: {ex.Message}";
                }
            }
        }

        /// <summary>
        /// In ra thông tin chi tiết một số tham số phổ biến như Gamma, Exposure, Gain, PixelFormat kèm theo phạm vi giá trị hợp lệ của chúng.
        /// </summary>
        public string DebugGamma()
        {
            lock (_lockObj)
            {
                if (_hAcqHandle == null)
                {
                    return "Camera chưa được kết nối!";
                }

                try
                {
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, "Gamma", out HTuple g0);
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, "Gamma_range", out HTuple range);
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, "ExposureAuto", out HTuple ea);
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, "PixelFormat", out HTuple pf);
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, "Gain_range", out HTuple gr);
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, "Contrast_range", out HTuple cr);
                    HOperatorSet.GetFramegrabberParam(_hAcqHandle, "ExposureTime_range", out HTuple er);

                    return ($"Gamma={g0}, range={range}\n" +
                        $"ExposureAuto={ea}, PixelFormat={pf}\n" +
                        $"Gain_range={gr}\n" +
                        $"Contrast_range={cr}\n" +
                        $"ExposureTime_range={er}");
                }
                catch (HalconException ex)
                {
                    return $"Lỗi truy vấn: {ex.Message}";
                }
            }
        }

        #endregion

        #region Dispose

        // Thực hiện giao diện IDisposable tiêu chuẩn để giải phóng tài nguyên an toàn
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    // Ngắt kết nối và giải phóng toàn bộ tài nguyên liên quan camera
                    Disconnect();
                }
                _disposed = true;
            }
        }

        #endregion
    }
}