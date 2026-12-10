using Communication.Camera;
using Communication.Common;
using Communication.Common.Config;
using Communication.Common.Transport;
using Communication.Fixtures;
using Communication.Plc;
using Communication.Robot;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HalconDotNet;
using System.Collections.ObjectModel;
using System.Globalization;
using UI.Common;
using UI.Run;
using UI.Devices.Camera;
using UI.Devices.Fixture;


namespace UI.Devices
{
    /// <summary>Phần camera của DeviceViewModel: quét, xem trực tiếp, chụp, chỉnh thông số.</summary>
    public partial class DeviceViewModel
    {
        // ---------- Camera: quét, xem trực tiếp, chụp ----------

        /// <summary>Ảnh đang xem trước. Ảnh thuộc về ViewModel này: nó tự Dispose khi thay ảnh mới hoặc ngắt kết nối.</summary>
        [ObservableProperty] private ImageDisplay _preview = ImageDisplay.Empty;
        [ObservableProperty] private bool _isLive;
        [ObservableProperty] private HalconCamera.FoundCamera? _selectedFound;

        public ObservableCollection<HalconCamera.FoundCamera> FoundCameras { get; } = new();

        private HalconCamera? _camera;
        private int _framePending;     // 1 = giao diện còn đang vẽ ảnh trước, bỏ khung mới để không dồn hàng đợi
        private int _frameCount;

        partial void OnSelectedFoundChanged(HalconCamera.FoundCamera? value)
        {
            if (value == null) return;
            var field = Fields.FirstOrDefault(f => f.Def.Key == "DeviceId");
            if (field != null) field.Text = value.Id;         // ghi vào cấu hình + đánh dấu đã sửa
        }

        [RelayCommand]
        private async Task ScanCamerasAsync()
        {
            Message = "Đang quét camera...";
            var (list, error) = await Task.Run(() =>
            {
                var l = HalconCamera.ScanCameraInfos(out string? e);
                return (l, e);
            });

            FoundCameras.Clear();
            foreach (var cam in list) FoundCameras.Add(cam);
            SelectedFound = list.FirstOrDefault(c => c.Id == Config.GetString("DeviceId"));
            Message = error ?? (list.Count == 0 ? "Không thấy camera nào" : $"Thấy {list.Count} camera");
        }

        private void AttachCamera()
        {
            if (!IsCamera) return;
            DetachCamera();
            _camera = _owner.Manager.GetLink(Id) as HalconCamera;
            if (_camera == null) return;
            _camera.OnImageGrabbed += OnFrame;
            _camera.OnError += OnCameraError;
            _ = ReadCameraParamsAsync();               // nạp khoảng giá trị và giá trị thật của camera vào thanh trượt
        }


        // ---------- Camera: chỉnh thông số ảnh / camera khi xem trực tiếp ----------

        /// <summary>Các thông số chỉnh bằng thanh trượt. Tên theo camera GenICam; camera không có thì ô bị khóa.</summary>
        public ObservableCollection<CameraParamViewModel> CameraParams { get; } = new();

        private CameraParamViewModel? _exposureParam;
        private CameraParamViewModel? _gainParam;

        private void BuildCameraParams()
        {
            _exposureParam = new CameraParamViewModel("ExposureTime", "Phơi sáng", "µs",
                v => _camera?.SetNumericParam("ExposureTime", v, integer: false, "Phơi sáng") ?? false);
            _gainParam = new CameraParamViewModel("Gain", "Gain", "",
                v => _camera?.SetNumericParam("Gain", v, integer: false, "Gain") ?? false);
            var gamma = new CameraParamViewModel("Gamma", "Gamma", "",
                v => _camera?.SetNumericParam("Gamma", v, integer: true, "Gamma") ?? false);
            var contrast = new CameraParamViewModel("Contrast", "Tương phản", "",
                v => _camera?.SetNumericParam("Contrast", v, integer: true, "Tương phản") ?? false);
            var fps = new CameraParamViewModel("AcquisitionFrameRate", "Tốc độ khung hình", "fps",
                v => _camera?.SetFrameRate(v) ?? false);

            // Mỗi lần chỉnh xong thì ghi vào cấu hình và lưu luôn, để mở lại app vẫn còn
            foreach (var (param, key) in new[] { (_exposureParam, "Exposure"), (_gainParam, "Gain"), (gamma, "CamGamma"), (contrast, "CamContrast"), (fps, "CamFrameRate") })
            {
                CameraParams.Add(param);
                string k = key;
                param.Applied += v => PersistCameraParam(k, v);
            }
        }

        private void PersistCameraParam(string key, double value)
        {
            var field = Fields.FirstOrDefault(f => f.Def.Key == key);
            if (field == null) return;
            field.Text = value.ToString("0.###", CultureInfo.InvariantCulture);   // đánh dấu đã sửa
            _owner.TrySaveQuietly();
        }

        /// <summary>Đọc lại khoảng giá trị và giá trị hiện tại của từng thông số từ camera.</summary>
        [RelayCommand]
        private async Task ReadCameraParamsAsync()
        {
            var camera = _camera;
            if (camera == null || !camera.IsConnected) { Message = "Chưa kết nối camera"; return; }

            var items = CameraParams.ToList();
            var results = await Task.Run(() => items.Select(p =>
            {
                bool ok = camera.TryReadNumericParam(p.HalconName, out double current, out double min, out double max);
                return (Param: p, Ok: ok, Current: current, Min: min, Max: max);
            }).ToList());

            foreach (var r in results) r.Param.Load(r.Ok, r.Current, r.Min, r.Max);

            int count = results.Count(r => r.Ok);
            Message = count == 0
                ? "Camera không trả về khoảng giá trị của thông số nào"
                : $"Đọc được {count}/{results.Count} thông số của camera";
        }

        /// <summary>Ghi cả 5 thông số hiện tại vào cấu hình rồi lưu (thanh trượt cũng tự ghi mỗi lần chỉnh).</summary>
        [RelayCommand]
        private void SaveCameraParamsToConfig()
        {
            int saved = 0;
            var keys = new[] { "Exposure", "Gain", "CamGamma", "CamContrast", "CamFrameRate" };
            for (int i = 0; i < CameraParams.Count && i < keys.Length; i++)
            {
                var param = CameraParams[i];
                if (!param.IsSupported) continue;
                var field = Fields.FirstOrDefault(f => f.Def.Key == keys[i]);
                if (field == null) continue;
                field.Text = param.Value.ToString("0.###", CultureInfo.InvariantCulture);
                saved++;
            }

            if (saved == 0) { Message = "Chưa có giá trị để ghi (camera chưa kết nối hoặc không báo khoảng giá trị)"; return; }
            Message = _owner.TrySaveQuietly()
                ? $"Đã lưu {saved} thông số camera vào cấu hình"
                : "Đã ghi vào cấu hình nhưng chưa lưu được (còn ô cấu hình sai). Bấm Lưu cấu hình sau khi sửa.";
        }

        private void DetachCamera()
        {
            if (_camera != null)
            {
                _camera.OnImageGrabbed -= OnFrame;
                _camera.OnError -= OnCameraError;
                try { _camera.StopGrabbing(); } catch { }
                _camera = null;
            }
            SetLive(false);
            ClearPreview();
            RunOnUi(() => { foreach (var p in CameraParams) p.Load(false, 0, 0, 0); });
        }

        private void SetLive(bool live)
        {
            void Apply() => IsLive = live;
            RunOnUi(Apply);
        }

        private void OnCameraError(object? sender, string message) => RunOnUi(() => Message = message);

        // Chạy trên luồng chụp của camera. Người nhận sự kiện phải Dispose ảnh.
        private void OnFrame(object? sender, HObject frame)
        {
            if (Interlocked.Exchange(ref _framePending, 1) == 1)
            {
                frame.Dispose();                           // giao diện chưa kịp vẽ khung trước: bỏ khung này
                return;
            }

            HImage image;
            try { image = new HImage(frame); }
            catch { frame.Dispose(); Interlocked.Exchange(ref _framePending, 0); return; }
            frame.Dispose();

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null)
            {
                image.Dispose();
                Interlocked.Exchange(ref _framePending, 0);
                return;
            }

            dispatcher.BeginInvoke(new Action(() =>
            {
                var old = Preview.Image;
                _frameCount++;
                Preview = new ImageDisplay(image, Array.Empty<HObject>(), $"khung {_frameCount}");
                old?.Dispose();                            // khung cũ đã được thay, an toàn để giải phóng
                Interlocked.Exchange(ref _framePending, 0);
            }));
        }

        private void ClearPreview()
        {
            RunOnUi(() =>
            {
                var old = Preview.Image;
                Preview = ImageDisplay.Empty;              // đặt lại trước, rồi mới giải phóng ảnh
                old?.Dispose();
                _frameCount = 0;
                Interlocked.Exchange(ref _framePending, 0);
            });
        }

        [RelayCommand]
        private void ToggleLive()
        {
            if (_camera == null || !_camera.IsConnected) { Message = "Chưa kết nối camera"; return; }

            if (IsLive)
            {
                _camera.StopGrabbing();
                IsLive = false;
                RestoreTestTrigger();
                Message = "Đã dừng xem trực tiếp";
                return;
            }

            _camera.StartGrabbing();
            IsLive = true;
            Message = Config.GetString("Trigger") == "Liên tục"
                ? "Đang xem trực tiếp"
                : "Đang chờ trigger: bấm Chụp để lấy ảnh (Software) hoặc cấp tín hiệu (Hardware)";
        }

        // Thử chụp hardware: tạm chuyển camera sang Hardware (kể cả khi cấu hình đang Liên tục/Software); dừng xem thì trả về kiểu đã cấu hình
        private bool _testTriggerChanged;

        private void RestoreTestTrigger()
        {
            if (!_testTriggerChanged || _camera == null) return;
            _testTriggerChanged = false;
            if (_camera.IsConnected) _camera.SetTriggerMode(Config.GetString("Trigger"));
        }

        [RelayCommand]
        private void SnapHardware()
        {
            if (_camera == null || !_camera.IsConnected) { Message = "Chưa kết nối camera"; return; }

            if (IsLive) { _camera.StopGrabbing(); IsLive = false; }   // đang chụp thì camera khóa không cho đổi trigger

            string cfgMode = Config.GetString("Trigger");
            string cfgLine = Config.GetString("TriggerLine");
            _camera.HardwareLine = string.IsNullOrWhiteSpace(cfgLine) ? "Line0" : cfgLine.Trim();   // line vừa đổi trong cài đặt
            if (!_camera.SetTriggerMode("Hardware")) { Message = "Không bật được Hardware trigger: " + _camera.LastError; return; }
            _testTriggerChanged = _testTriggerChanged || cfgMode != "Hardware";

            _camera.StartGrabbing();
            IsLive = true;
            Message = $"Đang chờ tín hiệu trigger phần cứng trên {_camera.HardwareLine}: cấp tín hiệu để chụp. Bấm Dừng xem để thoát.";
        }

        [RelayCommand]
        private void Snap()
        {
            if (_camera == null || !_camera.IsConnected) { Message = "Chưa kết nối camera"; return; }

            if (!IsLive)
            {
                _camera.StartGrabbing();
                IsLive = true;
            }

            string mode = Config.GetString("Trigger");
            if (mode == "Software")
                Message = _camera.TriggerSoftware() ? "Đã gửi lệnh chụp" : _camera.LastError;
            else if (mode == "Hardware")
                Message = "Đang chờ tín hiệu trigger phần cứng";
            else
                Message = "Camera đang chạy liên tục";
        }
    }
}
