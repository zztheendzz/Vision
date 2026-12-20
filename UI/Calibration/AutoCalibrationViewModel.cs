using Communication.Common;
using Communication.Plc;
using Communication.Robot;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Machine.Signals;
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using HalconDotNet;
using UI.Common;
using Vision.Calibration;
using Vision.Core;
using Vision.Geometry;
using Vision.Helpers;
using Machine.Calibration;
using Machine.Cycle;
using Machine.Records;
using UI.Devices;
using UI.Run;
using UI.Fov;
using UI.Main;

namespace UI.Calibration
{
    /// <summary>
    /// Hai chức năng điều khiển robot kết hợp camera:
    ///  1. Hiệu chuẩn tự động (robot cầm mốc/vật đi qua lưới điểm, tự ghi calibration.json).
    ///  2. Chụp tại vị trí cố định (tới điểm chụp, đo vật, tính độ bù so với vị trí chuẩn, ghi vào thanh ghi PLC;
    ///     không ghi gì vào robot).
    /// Chỉ làm phần giao diện: kiểm tra đầu vào, hỏi xác nhận, gọi AutoCalibrator / FixedShotPicker, hiện kết quả.
    /// </summary>
    public partial class AutoCalibrationViewModel : ViewModelBase
    {
        private const int MaxLogChars = 40_000;

        private readonly DeviceManager _devices;
        private readonly RunViewModel _run;
        private readonly IDialogService _dialogs;
        private readonly OffsetDispatcher _offsets;
        private readonly IProgress<string> _progress;
        private readonly IProgress<CaptureSample> _captureProgress;
        private readonly Action<CaptureSample> _onSample;
        private readonly IProgress<MeasureSnapshot> _shotProgress;
        private readonly StringBuilder _log = new();
        private CancellationTokenSource? _cts;

        // ---------- Dùng chung ----------
        [ObservableProperty, NotifyPropertyChangedFor(nameof(ResolvedCalibrationPath))] private string _calibrationPath = @"calib\fov{FOV}.json";

        /// <summary>
        /// Vị trí chụp (FOV) đang hiệu chuẩn / đo thử. Đường dẫn file có {FOV} (vd calib/fov{FOV}.json) được thay bằng số này,
        /// nên mỗi FOV có file calib riêng, khớp với CalibrationPath của các node Pixel→Robot / Pick / Place Compensation.
        /// </summary>
        [ObservableProperty, NotifyPropertyChangedFor(nameof(ResolvedCalibrationPath))] private int _fov = 1;

        /// <summary>Các FOV chọn được trong danh sách (1 đến 8, khớp bảng FOV trong bản đồ tín hiệu PLC).</summary>
        public IReadOnlyList<int> FovChoices { get; } = new[] { 1, 2, 3, 4, 5, 6, 7, 8 };

        /// <summary>
        /// Đường dẫn file hiệu chuẩn thật: thay {FOV}, tương đối thì tính theo thư mục recipe (cạnh file .vgraph),
        /// giống các node Pixel→Robot / Pick / Place. Recipe chưa lưu: giữ nguyên chữ (lúc lưu / đọc sẽ báo lỗi).
        /// </summary>
        public string ResolvedCalibrationPath => ResolveCalibration(forWrite: false);

        private string ResolveCalibration(bool forWrite)
        {
            string path = CalibrationPath.Replace("{FOV}", Fov.ToString(), StringComparison.OrdinalIgnoreCase);
            return RecipeData.TryResolve(path, forWrite, out string full, out _) ? full : path;
        }

        /// <summary>Đo theo FOV đang chọn ở ô FOV: đúng camera, đúng mẫu theo bảng FOV.</summary>
        private Task<Pose2D?> MeasureAtFov(CancellationToken ct) => _run.MeasurePoseAsync(Fov, ct, _shotProgress.Report);

        // ---------- Ảnh lần chụp gần nhất ----------
        /// <summary>Ảnh vừa chụp + viền model tìm được + dấu tâm / hướng vật. Cập nhật sau MỖI lần đo (cả khi lấy trung bình).</summary>
        [ObservableProperty] private ImageDisplay _shotDisplay = ImageDisplay.Empty;

        private MeasureSnapshot? _shot;                    // sở hữu ảnh + hình đang hiển thị
        private List<HObject> _shotMarks = new();          // dấu + và mũi tên tự tạo cho ảnh đang hiển thị

        /// <summary>
        /// Hiện một lần đo (chạy trên UI thread nhờ Progress). Đặt hình mới RỒI mới giải phóng hình cũ:
        /// khung xem không được giữ đối tượng đã bị Dispose.
        /// </summary>
        private void ShowShot(MeasureSnapshot snapshot)
        {
            var oldShot = _shot;
            var oldMarks = _shotMarks;
            _shot = snapshot;
            _shotMarks = new List<HObject>();

            ShotDisplay = BuildShotDisplay(snapshot, _shotMarks);

            foreach (var mark in oldMarks) mark.Dispose();
            oldShot?.Dispose();
        }

        private static ImageDisplay BuildShotDisplay(MeasureSnapshot shot, List<HObject> marks)
        {
            string caption = $"FOV {shot.Fov}" +
                             (string.IsNullOrEmpty(shot.Camera) ? "" : $" – {shot.Camera}") +
                             (string.IsNullOrEmpty(shot.NodeLabel) ? "" : $" – {shot.NodeLabel}") +
                             $": {shot.Message}";
            if (shot.Image == null)
                return new ImageDisplay(null, Array.Empty<HObject>(), caption);

            var overlays = new List<HObject>();
            var colors = new List<string>();
            var texts = new List<OverlayText>();

            // Hình của Find Shape: hình đầu là viền model tìm được (xanh lá), còn lại là vùng tìm (đỏ)
            for (int i = 0; i < shot.Overlays.Count; i++)
            {
                overlays.Add(shot.Overlays[i]);
                colors.Add(i == 0 ? "green" : "red");
            }

            bool found = shot.Pose is { IsFinite: true };
            if (found)
            {
                var pose = shot.Pose!.Value;
                try
                {
                    shot.Image.GetImageSize(out int width, out int _);
                    double arrowLen = Math.Max(40, width * 0.06);      // giống tab Debug: 6% bề ngang ảnh
                    var (cross, arrow) = HalconHelper.GenPoseMarks(pose.Row, pose.Column, pose.AngleDeg, arrowLen);
                    marks.Add(cross);
                    marks.Add(arrow);
                    overlays.Add(cross); colors.Add("magenta");
                    overlays.Add(arrow); colors.Add("magenta");
                    texts.Add(new OverlayText($"hàng {pose.Row:F1}, cột {pose.Column:F1}, góc {pose.AngleDeg:F2}°",
                                              pose.Row + arrowLen * 0.6, pose.Column + arrowLen * 0.6, "magenta"));
                }
                catch (HalconException)
                {
                    // Không dựng được dấu (hiếm): vẫn hiện ảnh và viền model
                }
            }

            texts.Insert(0, new OverlayText(found ? "OK" : "KHÔNG THẤY VẬT", 10, 10, found ? "green" : "red", Size: 28, InWindow: true));
            if (!found && shot.Message != "không thấy vật")
                texts.Insert(1, new OverlayText(shot.Message, 60, 10, "red", Size: 12, InWindow: true));

            return new ImageDisplay(shot.Image, overlays, caption, colors, texts);
        }
        /// <summary>Bảng các lần chụp: tọa độ robot và tọa độ ảnh tương ứng. Xóa khi bắt đầu lượt mới.</summary>
        public System.Collections.ObjectModel.ObservableCollection<CaptureRow> Captures { get; } = new();

        private void AddCapture(CaptureSample s)
            => Captures.Add(new CaptureRow(Captures.Count + 1, s));

        [RelayCommand]
        private void ClearCaptures() => Captures.Clear();

        [RelayCommand]
        private void CopyCaptures()
        {
            var sb = new StringBuilder("STT\tGiai đoạn\tRobot X\tRobot Y\tRobot Rz\tẢnh Row\tẢnh Col\tẢnh góc\tGhi chú\n");
            foreach (var r in Captures)
                sb.AppendLine(string.Join('\t', r.No, r.Phase, r.RobotX, r.RobotY, r.RobotRz, r.PixelRow, r.PixelColumn, r.PixelAngle, r.Note));
            try { System.Windows.Clipboard.SetText(sb.ToString()); StatusText = $"Đã chép {Captures.Count} dòng vào clipboard"; }
            catch (Exception ex) { StatusText = "Không chép được: " + ex.Message; }
        }

        [ObservableProperty] private string _logText = "";
        [ObservableProperty] private string _statusText = "Sẵn sàng";

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(StartCalibrationCommand))]
        [NotifyCanExecuteChangedFor(nameof(ShootAndSendCommand))]
        [NotifyCanExecuteChangedFor(nameof(TeachReferenceCommand))]
        [NotifyCanExecuteChangedFor(nameof(StopCommand))]
        private bool _isBusy;

        // ---------- Chế độ chụp (dùng cho cả hai chức năng) ----------
        /// <summary>Hai chế độ chụp. Tên trùng với kiểu trigger của camera: đổi chế độ thì kiểu trigger đổi theo trong lúc chạy.</summary>
        public IReadOnlyList<string> CaptureModes { get; } = new[] { "Software", "Liên tục" };

        /// <summary>
        /// Software: gửi lệnh trigger sau khi robot dừng, nhận đúng khung sau lệnh.
        /// Liên tục: camera chạy tự do, bỏ <see cref="DiscardFrames"/> khung đầu (cũ) rồi lấy khung kế tiếp.
        /// </summary>
        [ObservableProperty] private string _captureMode = "Software";

        /// <summary>Chế độ Liên tục: số khung cũ bỏ trước khi lấy ảnh đo.</summary>
        [ObservableProperty] private int _discardFrames = 3;

        private bool _loadingCapture;
        private static string CapturePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "calib_capture.json");
        private sealed record CaptureFile(string Mode, int Discard);

        partial void OnCaptureModeChanged(string value) => SaveCapture();
        partial void OnDiscardFramesChanged(int value) => SaveCapture();

        private void LoadCapture()
        {
            try
            {
                if (!File.Exists(CapturePath)) return;
                var file = JsonSerializer.Deserialize<CaptureFile>(File.ReadAllText(CapturePath));
                if (file == null) return;
                _loadingCapture = true;
                if (CaptureModes.Contains(file.Mode)) CaptureMode = file.Mode;
                DiscardFrames = Math.Clamp(file.Discard, 0, 20);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            finally { _loadingCapture = false; }
        }

        private void SaveCapture()
        {
            if (_loadingCapture) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CapturePath)!);
                File.WriteAllText(CapturePath, JsonSerializer.Serialize(new CaptureFile(CaptureMode, DiscardFrames)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppendLog("[cảnh báo] Không lưu được chế độ chụp: " + ex.Message);
            }
        }

        private sealed class CaptureScope : IDisposable
        {
            private readonly List<Action> _undo;
            private readonly RunViewModel _run;
            public CaptureScope(List<Action> undo, RunViewModel run) { _undo = undo; _run = run; }
            public void Dispose()
            {
                _run.CaptureDiscardFrames = 0;
                foreach (var undo in _undo) { try { undo(); } catch { } }
            }
        }

        /// <summary>
        /// Đặt các camera đang nối sang kiểu trigger của chế độ chụp đã chọn và bật chế độ "ảnh phải chụp sau lúc gọi".
        /// Dispose sẽ trả camera về kiểu trigger cũ. Không đặt được thì ném lỗi (không chạy với trigger sai).
        /// </summary>
        private CaptureScope BeginCaptureMode()
        {
            string mode = CaptureMode;
            var undo = new List<Action>();
            try
            {
                foreach (var (config, camera) in _devices.ConnectedCameras())
                {
                    string before = camera.TriggerMode;
                    if (before == mode) continue;
                    if (!camera.SetTriggerMode(mode))
                        throw new InvalidOperationException($"Camera {config.Name}: không đặt được kiểu trigger {mode}: {camera.LastError}");
                    undo.Add(() => camera.SetTriggerMode(before));
                    AppendLog($"Camera {config.Name}: đổi trigger {before} → {mode} trong lúc chạy (sẽ trả lại sau).");
                }
            }
            catch
            {
                foreach (var u in undo) { try { u(); } catch { } }
                throw;
            }
            _run.CaptureDiscardFrames = mode == "Software" ? 1 : Math.Max(1, DiscardFrames);
            AppendLog($"Chế độ chụp: {mode}" + (mode == "Liên tục" ? $", bỏ {_run.CaptureDiscardFrames} khung cũ trước mỗi ảnh." : ", xả khung cũ rồi gửi trigger."));
            return new CaptureScope(undo, _run);
        }

        // ---------- 1. Hiệu chuẩn tự động ----------
        /// <summary>Tên điểm tâm trong robot. Để trống = dùng đúng vị trí hiện tại của robot làm tâm.</summary>
        [ObservableProperty] private string _centerPoint = "";
        [ObservableProperty] private int _countX = 3;
        [ObservableProperty] private int _countY = 3;
        [ObservableProperty] private double _stepMm = 5;
        /// <summary>Các góc xoay (kiểm tra dấu góc VÀ calib xoay: tìm khoảng cách mốc tới trục xoay robot), cách nhau bằng dấu phẩy, dùng dấu chấm thập phân. Để trống = bỏ qua.</summary>
        [ObservableProperty] private string _rotationsText = "-3, -1.5, 1.5, 3";
        [ObservableProperty] private int _calSpeedPercent = 10;
        [ObservableProperty] private int _calSettleMs = 1000;
        [ObservableProperty] private double _maxRmsMm = 0.3;
        [ObservableProperty] private int _minValidPoints = 6;
        /// <summary>Sai số lớn nhất của một điểm lưới (mm). 0 = không kiểm tra. Vượt thì không lưu và báo lại.</summary>
        [ObservableProperty] private double _maxErrorMm = 0.6;
        /// <summary>Sai số RMS tối đa của calib xoay (mm). Vượt thì không dùng kết quả xoay và báo lại.</summary>
        [ObservableProperty] private double _maxRotationRmsMm = 0.3;
        /// <summary>Lệch góc tối đa giữa góc robot xoay và góc đo từ ảnh (độ). Vượt thì báo lại.</summary>
        [ObservableProperty] private double _maxAngleErrorDeg = 1.0;
        /// <summary>Số lần chụp + đo tại mỗi điểm lưới, lấy trung bình để giảm nhiễu đo (1 = một lần). Chậm hơn tương ứng.</summary>
        [ObservableProperty] private int _averages = 3;

        // ---------- 2. Chụp tại vị trí cố định ----------
        /// <summary>Điểm chụp. Để trống = máy đang ở sẵn vị trí chụp (không cần robot kết nối, không di chuyển).</summary>
        [ObservableProperty] private string _shotPoint = "";
        [ObservableProperty] private bool _invertRz;
        [ObservableProperty] private int _shotSpeedPercent = 20;
        [ObservableProperty] private int _shotSettleMs = 500;
        /// <summary>Tắt = chỉ đo và báo kết quả, không ghi gì vào PLC (để thử).</summary>
        [ObservableProperty] private bool _sendToPlc = true;
        /// <summary>Bật = ghi vào nhóm thanh ghi Calib ĐẶT (Pos.Calib.*); tắt = nhóm Calib GẮP (Pos.CalibPick.*).</summary>
        [ObservableProperty] private bool _useCalibPlaceGroup;

        // Tư thế chuẩn: vị trí vật (hệ robot) lúc dạy điểm gắp / đặt. Độ bù = tư thế đo được trừ tư thế chuẩn.
        [ObservableProperty] private bool _referenceTaught;
        [ObservableProperty] private double _refX;
        [ObservableProperty] private double _refY;
        [ObservableProperty] private double _refRz;

        private bool _loadingReference;

        partial void OnReferenceTaughtChanged(bool value) => SaveReference();
        partial void OnRefXChanged(double value) => SaveReference();
        partial void OnRefYChanged(double value) => SaveReference();
        partial void OnRefRzChanged(double value) => SaveReference();

        /// <summary>Đọc vị trí chuẩn đã lưu (Machine.Calibration.FixedShotReferenceStore). Không đọc được: coi như chưa dạy.</summary>
        private void LoadReference()
        {
            if (FixedShotReferenceStore.Load() is not { } file) return;
            _loadingReference = true;
            try { RefX = file.X; RefY = file.Y; RefRz = file.Rz; ReferenceTaught = file.Taught; }
            finally { _loadingReference = false; }
        }

        private void SaveReference()
        {
            if (_loadingReference) return;
            string? error = FixedShotReferenceStore.Save(new FixedShotReference(ReferenceTaught, RefX, RefY, RefRz));
            if (error != null) AppendLog("[cảnh báo] Không lưu được vị trí chuẩn: " + error);
        }

        /// <param name="offsets">Ghi độ bù xuống PLC (dùng chung với chạy tự động: cùng PLC, cùng giới hạn an toàn).</param>
        public AutoCalibrationViewModel(DeviceManager devices, RunViewModel run, IDialogService dialogs, OffsetDispatcher offsets)
        {
            _devices = devices;
            _run = run;
            _dialogs = dialogs;
            _offsets = offsets;
            _progress = new Progress<string>(AppendLog);       // tạo trên UI thread: báo tiến độ tự về UI thread
            _captureProgress = new Progress<CaptureSample>(AddCapture);
            _onSample = _captureProgress.Report;
            _shotProgress = new Progress<MeasureSnapshot>(ShowShot);   // tạo trên UI thread: ảnh đo tự về UI thread
            LoadReference();
            LoadCapture();
        }

        // ================= LỆNH =================

        private bool CanStart() => !IsBusy;
        private bool CanStop() => IsBusy;

        [RelayCommand(CanExecute = nameof(CanStop))]
        private void Stop() => _cts?.Cancel();

        /// <summary>Đang chạy thì cửa sổ không được đóng.</summary>
        public bool CanClose => !IsBusy;

        [RelayCommand(CanExecute = nameof(CanStart))]
        private async Task StartCalibrationAsync()
        {
            var robot = FirstRobot();
            if (robot == null) return;

            if (!TryParseRotations(RotationsText, out var rotations, out string? rotError))
            {
                _dialogs.ShowError(rotError!);
                return;
            }

            IsBusy = true;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            try
            {
                // Tâm: điểm có tên hoặc vị trí hiện tại
                RobotPoint center;
                if (string.IsNullOrWhiteSpace(CenterPoint))
                {
                    var cur = await robot.GetCurrentPointAsync(ct);
                    if (!cur.Ok) { _dialogs.ShowError("Không đọc được vị trí hiện tại của robot: " + cur.Error); return; }
                    center = cur.Point;
                }
                else
                {
                    if (!RobotPoint.IsValidName(CenterPoint)) { _dialogs.ShowError("Tên 'Điểm tâm' không hợp lệ."); return; }
                    var read = await robot.ReadPointAsync(CenterPoint.Trim(), ct);
                    if (!read.Ok) { _dialogs.ShowError($"Không đọc được điểm {CenterPoint}: {read.Error}"); return; }
                    center = read.Point;
                }

                var plan = new AutoCalibrationPlan(center, CountX, CountY, StepMm, rotations,
                    CalSpeedPercent, CalSettleMs, MaxRmsMm, MinValidPoints, robot.PointSettings.RzAxis,
                    MaxErrorMm, MaxRotationRmsMm, MaxAngleErrorDeg, Averages);

                string? invalid = AutoCalibrator.Validate(plan);
                if (invalid != null) { _dialogs.ShowError(invalid); return; }

                var grid = AutoCalibrator.BuildGrid(plan);
                double halfX = (CountX - 1) * StepMm / 2, halfY = (CountY - 1) * StepMm / 2;
                if (!_dialogs.Confirm(
                        $"Robot sẽ TỰ DI CHUYỂN qua {grid.Count} điểm quanh tâm X {center.X:F1}, Y {center.Y:F1}\n" +
                        $"(±{halfX:F1} mm theo X, ±{halfY:F1} mm theo Y), tốc độ {CalSpeedPercent} %" +
                        (rotations.Count > 0 ? $", rồi xoay {robot.PointSettings.RzAxis} để kiểm tra dấu góc." : ".") +
                        "\n\nĐảm bảo: mốc đang được cầm chắc, quanh robot không có vật cản, tay đặt gần nút dừng khẩn.\nTiếp tục?"))
                    return;

                Captures.Clear();
                StatusText = "Đang hiệu chuẩn tự động...";
                AppendLog($"=== Hiệu chuẩn tự động {DateTime.Now:HH:mm:ss} ===");

                using var captureScope = BeginCaptureMode();
                var result = await AutoCalibrator.RunAsync(robot, MeasureAtFov, plan, _progress, ct, _onSample);

                foreach (string w in result.Warnings) AppendLog("[cảnh báo] " + w);
                AppendLog((result.Success ? "[xong] " : "[không lưu] ") + result.Message);

                if (!result.Success || result.Data == null)
                {
                    StatusText = "Hiệu chuẩn không thành công";
                    _dialogs.ShowError(result.Message);
                    return;
                }

                SaveCalibration(result.Data);
                StatusText = result.Warnings.Count > 0
                    ? $"Đã lưu hiệu chuẩn FOV {Fov}: RMS {result.Data.RmsMm:F3} mm, có {result.Warnings.Count} cảnh báo vượt ngưỡng"
                    : $"Đã lưu hiệu chuẩn: RMS {result.Data.RmsMm:F3} mm";
                _dialogs.ShowInfo(
                    $"{result.Message}\nĐã lưu (FOV {Fov}): {Path.GetFullPath(ResolvedCalibrationPath)}" +
                    (result.Warnings.Count > 0 ? "\n\nCẢNH BÁO:\n- " + string.Join("\n- ", result.Warnings) : ""));
            }
            catch (OperationCanceledException)
            {
                StatusText = "Đã dừng";
                AppendLog("Đã dừng theo yêu cầu.");
            }
            catch (Exception ex)
            {
                StatusText = "Lỗi";
                AppendLog("[lỗi] " + ex.Message);
                _dialogs.ShowError(ex.Message);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                IsBusy = false;
            }
        }

        private FixedShotOptions BuildShotOptions(IRobotDriver? robot, bool useReference)
            => new(ShotPoint.Trim(), ResolvedCalibrationPath, InvertRz, robot?.PointSettings.RzAxis ?? 'C',
                   ShotSettleMs, ShotSpeedPercent,
                   useReference && ReferenceTaught ? new RobotPose(RefX, RefY, RefRz) : null);

        private string ShotMoveText(FixedShotOptions options)
            => string.IsNullOrWhiteSpace(options.ShotPoint)
                ? "Robot KHÔNG di chuyển (coi như máy đang ở vị trí chụp)."
                : $"Robot sẽ TỰ DI CHUYỂN tới điểm chụp {options.ShotPoint} (tốc độ {ShotSpeedPercent} %).";

        [RelayCommand(CanExecute = nameof(CanStart))]
        private async Task ShootAndSendAsync()
        {
            var robot = TryGetRobot();
            var options = BuildShotOptions(robot, useReference: true);

            if (SendToPlc && !ReferenceTaught)
            {
                _dialogs.ShowError("Chưa dạy vị trí chuẩn của vật. Đặt vật đúng vị trí dạy điểm gắp / đặt, rồi bấm " +
                                   "'Lấy vị trí vật hiện tại làm chuẩn'. Nếu không, độ bù sẽ sai.");
                return;
            }

            string group = UseCalibPlaceGroup ? "Calib ĐẶT (Pos.Calib)" : "Calib GẮP (Pos.CalibPick)";
            string sendText = SendToPlc
                ? $"Sau khi đo sẽ GHI độ bù vào thanh ghi PLC, nhóm {group}. Không ghi gì vào robot."
                : "Chỉ đo và báo kết quả, KHÔNG ghi vào PLC.";
            if (!_dialogs.Confirm($"{ShotMoveText(options)}\n{sendText}\n\nĐảm bảo quanh robot không có vật cản. Tiếp tục?")) return;

            IsBusy = true;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            try
            {
                StatusText = "Đang chụp tại vị trí cố định...";
                AppendLog($"=== Chụp tại vị trí cố định {DateTime.Now:HH:mm:ss} ===");

                OffsetSender? send = null;
                if (SendToPlc) send = SendOffsetToPlcAsync;
                using var captureScope = BeginCaptureMode();
                var result = await FixedShotPicker.RunAsync(robot, MeasureAtFov, options, send, _progress, ct, _onSample);

                AppendLog((result.Success ? "[xong] " : "[không gửi] ") + result.Message);
                StatusText = result.Success ? "Xong" : "Không thành công";
                if (!result.Success) _dialogs.ShowError(result.Message);
            }
            catch (OperationCanceledException)
            {
                StatusText = "Đã dừng";
                AppendLog("Đã dừng theo yêu cầu.");
            }
            catch (Exception ex)
            {
                StatusText = "Lỗi";
                AppendLog("[lỗi] " + ex.Message);
                _dialogs.ShowError(ex.Message);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                IsBusy = false;
            }
        }

        /// <summary>Đo vật ở vị trí hiện tại và lưu làm tư thế chuẩn (vật đang đúng vị trí dạy điểm gắp / đặt).</summary>
        [RelayCommand(CanExecute = nameof(CanStart))]
        private async Task TeachReferenceAsync()
        {
            var robot = TryGetRobot();
            var options = BuildShotOptions(robot, useReference: false);

            if (!_dialogs.Confirm(
                    "Dạy vị trí chuẩn: vật PHẢI đang nằm đúng vị trí mà điểm gắp / đặt trong robot (PLC) đã được dạy.\n\n" +
                    ShotMoveText(options) + "\nTư thế đo được sẽ thay vị trí chuẩn cũ. Tiếp tục?"))
                return;

            IsBusy = true;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            try
            {
                StatusText = "Đang dạy vị trí chuẩn...";
                AppendLog($"=== Dạy vị trí chuẩn {DateTime.Now:HH:mm:ss} ===");

                using var captureScope = BeginCaptureMode();
                var result = await FixedShotPicker.MeasureAsync(robot, MeasureAtFov, options, _progress, ct, _onSample);
                if (!result.Success || result.Pose is not { } pose)
                {
                    AppendLog("[không lưu] " + result.Message);
                    StatusText = "Không thành công";
                    _dialogs.ShowError(result.Message);
                    return;
                }

                RefX = pose.X; RefY = pose.Y; RefRz = pose.Rz;
                ReferenceTaught = true;
                AppendLog($"[xong] Đã lưu vị trí chuẩn: {pose}");
                StatusText = "Đã dạy vị trí chuẩn";
            }
            catch (OperationCanceledException)
            {
                StatusText = "Đã dừng";
                AppendLog("Đã dừng theo yêu cầu.");
            }
            catch (Exception ex)
            {
                StatusText = "Lỗi";
                AppendLog("[lỗi] " + ex.Message);
                _dialogs.ShowError(ex.Message);
            }
            finally
            {
                _cts?.Dispose();
                _cts = null;
                IsBusy = false;
            }
        }

        /// <summary>Ghi độ bù vào thanh ghi PLC (nhóm đặt hoặc gắp): Machine.Cycle.OffsetDispatcher.WriteOneAsync.</summary>
        private Task<(bool Ok, string Message)> SendOffsetToPlcAsync(RobotOffset offset, CancellationToken ct)
            => _offsets.WriteOneAsync(offset, place: UseCalibPlaceGroup, ct);

        // ================= HỖ TRỢ =================

        /// <summary>Robot đang nối (nếu có), không báo lỗi: tab 2 chỉ cần robot khi có điểm chụp.</summary>
        private IRobotDriver? TryGetRobot()
        {
            var robots = _devices.ConnectedRobots();
            return robots.Count == 0 ? null : robots[0].Driver;
        }

        private IRobotDriver? FirstRobot()
        {
            var robots = _devices.ConnectedRobots();
            if (robots.Count == 0)
            {
                _dialogs.ShowError("Robot chưa kết nối. Mở Cấu hình thiết bị, tab Robot, bấm Kết nối.");
                return null;
            }
            if (robots.Count > 1) AppendLog($"Có {robots.Count} robot đang nối, dùng '{robots[0].Config.Name}'.");
            return robots[0].Driver;
        }

        /// <summary>Lưu calibration.json; file cũ (nếu có) được sao thành .bak trước khi thay.</summary>
        private void SaveCalibration(CalibrationData data)
        {
            if (string.IsNullOrWhiteSpace(CalibrationPath))
                throw new InvalidOperationException("Chưa nhập đường dẫn file hiệu chuẩn.");

            string path = CalibrationPath.Replace("{FOV}", Fov.ToString(), StringComparison.OrdinalIgnoreCase);
            if (!RecipeData.TryResolve(path, forWrite: true, out path, out string? error))
                throw new InvalidOperationException(error);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
                File.Copy(path, path + ".bak", overwrite: true);
            CalibrationStore.Save(data, path);
        }

        private static bool TryParseRotations(string text, out List<double> angles, out string? error)
        {
            angles = new List<double>();
            error = null;
            if (string.IsNullOrWhiteSpace(text)) return true;

            foreach (string part in text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
                {
                    error = $"Góc xoay kiểm tra '{part}' không phải số. Dùng dấu chấm thập phân, phân cách bằng dấu phẩy.";
                    return false;
                }
                angles.Add(v);
            }
            return true;
        }

        private void AppendLog(string message)
        {
            _log.AppendLine(message);
            if (_log.Length > MaxLogChars) _log.Remove(0, _log.Length - MaxLogChars / 2);
            LogText = _log.ToString();
        }
    }
}
