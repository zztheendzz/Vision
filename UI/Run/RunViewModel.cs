using Communication.Camera;
using Communication.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HalconDotNet;
using Machine.Cycle;
using Machine.Fov;
using Machine.Run;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using UI.Common;
using Vision.Core;
using Vision.Execution;
using Vision.Geometry;
using Vision.Graph;
using Vision.Runtime;
using Vision.Services;
using Machine.Calibration;
using Machine.Records;
using UI.Devices;
using UI.Devices.Camera;
using UI.Devices.Fixture;
using UI.Devices.Plc;
using UI.Devices.Robot;
using UI.Graph;
using UI.Calibration;
using UI.Fov;
using UI.Main;
using UI.Services;

namespace UI.Run
{
    /// <summary>
    /// Chạy thử đồ thị ngay trên giao diện và hiển thị kết quả:
    ///  - màu/trạng thái từng node, bảng "Kết quả", log "Output";
    ///  - "Ảnh gốc" (ảnh của node nguồn) và "Ảnh xử lý" (kết quả của node đang chọn).
    ///
    /// SỞ HỮU: giữ GraphRunResult của lần chạy gần nhất cho đến khi chạy lần sau (hoặc đóng) để còn xem ảnh/vùng
    /// của bất kỳ node nào. Trước khi giải phóng, các khung xem được đặt về Empty.
    /// Khi đang chạy, đồ thị bị khóa (không thêm/xóa node, không nối dây).
    /// </summary>
    public partial class RunViewModel : ViewModelBase, IDisposable
    {
        private const int MaxLogChars = 60_000;

        // ================= PHỤ THUỘC =================

        private readonly GraphEditorViewModel _editor;
        private readonly IDialogService _dialogs;
        private readonly GraphRunner _runner;              // chạy đồ thị + kết luận + ghi độ bù + lưu (Machine)
        private readonly DeviceManager _devices;
        private readonly SynchronizationContext _ui;
        private readonly StringBuilder _log = new();

        // ================= TRẠNG THÁI =================

        private CancellationTokenSource? _cts;
        private GraphRunResult? _lastRun;
        private AutoRun? _auto;                     // ảnh chụp cài đặt lúc bật tự động; luồng nền của VisionCycle chỉ đọc cái này
        private FixtureHandshakeRunner? _fixtureHs;
        private VisionCycle? _cycle;                // khác null = đang tự động (kể cả đang tắt dở)

        // ================= THUỘC TÍNH HIỂN THỊ =================

        public ObservableCollection<NodeResultRowViewModel> Results { get; } = new();
        public bool HasResults => Results.Count > 0;

        [ObservableProperty] private ImageDisplay _original = ImageDisplay.Empty;
        [ObservableProperty] private ImageDisplay _processed = ImageDisplay.Empty;
        [ObservableProperty] private string _statusText = "Sẵn sàng";
        [ObservableProperty] private string _outputText = "";

        /// <summary>Đang chạy tự động (hardware trigger). Chỉ gán theo trạng thái của VisionCycle.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(AutoButtonText))]
        [NotifyCanExecuteChangedFor(nameof(RunOnceCommand))]
        [NotifyCanExecuteChangedFor(nameof(RunFromCameraCommand))]
        [NotifyCanExecuteChangedFor(nameof(TeachFromCameraCommand))]
        [NotifyCanExecuteChangedFor(nameof(TeachCommand))]
        [NotifyCanExecuteChangedFor(nameof(PreviewModelCommand))]
        private bool _isAuto;

        public string AutoButtonText => IsAuto ? "\u25A0 Dừng tự động" : "\u25B6 Tự động";

        /// <summary>Đang chạy tự động. MainWindow dùng để không cho đóng app khi đang chạy.</summary>
        public bool IsAutoRunning => _cycle != null;

        /// <summary>
        /// Cấu hình khuôn test; đặt thì chạy tự động còn chạy thêm bắt tay robot–khuôn (bit M739 / M740).
        /// </summary>
        public DeviceConfigViewModel? FixtureRoot { get; set; }

        /// <summary>
        /// Bảng FOV: mỗi số FOV gắn với camera, nhánh chạy, file mẫu, file hiệu chuẩn.
        /// Bảng trống thì chạy như cũ (mọi camera, mọi nhánh).
        /// </summary>
        public FovTable? FovTable { get; set; }

        /// <summary>Lưu ảnh và kết quả của mỗi lần "Chạy từ camera" vào ổ đĩa.</summary>
        [ObservableProperty] private bool _saveResults = true;

        /// <summary>
        /// Vị trí chụp (FOV) khi chạy / học mẫu bằng tay. Chạy tự động thì lấy số FOV từ PLC.
        /// Chọn file mẫu theo {FOV} trong đường dẫn.
        /// </summary>
        [ObservableProperty] private int _fov = 1;

        [ObservableProperty] private string _saveFolder = @"D:\VisionData";

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(RunOnceCommand))]
        [NotifyCanExecuteChangedFor(nameof(RunFromCameraCommand))]
        [NotifyCanExecuteChangedFor(nameof(TeachFromCameraCommand))]
        [NotifyCanExecuteChangedFor(nameof(TeachCommand))]
        [NotifyCanExecuteChangedFor(nameof(PreviewModelCommand))]
        [NotifyCanExecuteChangedFor(nameof(StopCommand))]
        private bool _isRunning;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsDryRun))]
        [NotifyPropertyChangedFor(nameof(IsLive))]
        [NotifyPropertyChangedFor(nameof(ModeText))]
        private RunMode _mode = RunMode.DryRun;

        public string ModeText => Mode == RunMode.Live ? "Chế độ: CHẠY THẬT" : "Chế độ: Chạy thử";

        // Hai thuộc tính này gắn hai chiều với nút bật/tắt ở thanh công cụ
        public bool IsDryRun
        {
            get => Mode == RunMode.DryRun;
            set
            {
                if (value)
                    Mode = RunMode.DryRun;
                else
                    OnPropertyChanged(nameof(IsDryRun));    // bấm lại nút đang bật: giữ nguyên
            }
        }

        public bool IsLive
        {
            get => Mode == RunMode.Live;
            set
            {
                if (!value)
                {
                    Mode = RunMode.DryRun;
                    return;
                }

                // Chạy thật có thể điều khiển robot/ghi file: luôn hỏi lại
                if (_dialogs.Confirm(
                        "Chạy THẬT sẽ tác động ra thiết bị bên ngoài (robot, ghi file...).\n" +
                        "Bạn chắc chắn muốn bật?"))
                {
                    Mode = RunMode.Live;
                }
                else
                {
                    OnPropertyChanged(nameof(IsLive));
                    OnPropertyChanged(nameof(IsDryRun));
                }
            }
        }

        // ================= KHỞI TẠO =================

        public RunViewModel(
            GraphEditorViewModel editor,
            IDialogService dialogs,
            OffsetDispatcher dispatcher,
            DeviceManager devices)
        {
            _devices = devices;
            Vision.Core.ParamChoices.Register(Vision.Core.ParamChoices.Cameras, () => _devices.CameraNames);
            _editor = editor;
            _dialogs = dialogs;
            _runner = new GraphRunner(dispatcher);
            _ui = SynchronizationContext.Current ?? new SynchronizationContext();

            Results.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasResults));

            // Chọn node khác thì khung "Ảnh xử lý" đổi theo
            _editor.SelectedNodeChanged += (_, _) => UpdateViewers();
        }

        /// <summary>Bỏ ảnh và kết quả của lần chạy trước (khi đổi sang graph khác).</summary>
        public void Reset()
        {
            ClearDisplay();
            Results.Clear();
            StatusText = "Sẵn sàng";
        }

        // ================= XEM MẪU / XÓA VẼ TAY =================

        /// <summary>
        /// true ngay sau một lần "Xem mẫu" thành công: khung ảnh xử lý hiện công cụ xóa vẽ tay.
        /// Học mẫu hoặc chạy lượt khác thì tắt.
        /// </summary>
        public bool PreviewActive { get; private set; }

        public event EventHandler? PreviewActiveChanged;

        private void SetPreviewActive(bool value)
        {
            if (PreviewActive == value) return;
            PreviewActive = value;
            PreviewActiveChanged?.Invoke(this, EventArgs.Empty);
        }

        // ================= LỆNH =================

        private const string TeachConfirmMessage =
            "Học mẫu sẽ GHI ĐÈ file mẫu hiện có của các tool học (vd FindShape).\n" +
            "Đặt vật đúng vị trí mẫu trước khi tiếp tục. Tiếp tục?";

        private bool CanRun() => !IsRunning && !IsAuto;
        private bool CanStop() => IsRunning;

        [RelayCommand(CanExecute = nameof(CanRun))]
        private Task RunOnceAsync()
            => UsesCamera()
                ? RunCoreAsync(Mode, GrabFromCamerasAsync)
                : RunCoreAsync(Mode);

        /// <summary>
        /// Chạy từ đầu đến một node (chỉ node đó và các node phía trước nó), luôn ở chế độ chạy thử,
        /// không lưu kết quả, không gửi robot. Node được chọn làm "Ảnh xử lý" để xem ngay kết quả.
        /// </summary>
        public Task RunToNodeAsync(NodeViewModel? node)
        {
            if (node == null || !CanRun()) return Task.CompletedTask;

            if (_editor.SelectedNode != node)
            {
                _editor.SelectedNodes.Clear();
                _editor.SelectedNodes.Add(node);
            }

            return UsesCamera()
                ? RunCoreAsync(RunMode.DryRun, GrabFromCamerasAsync, targetNode: node.Model.Id)
                : RunCoreAsync(RunMode.DryRun, targetNode: node.Model.Id);
        }

        /// <summary>
        /// Đồ thị có node "Camera Image" thì mọi lệnh chạy đều tự chụp ảnh từ camera trước
        /// (không cần nhớ bấm nút riêng).
        /// </summary>
        private bool UsesCamera() => _editor.Model.Nodes.Any(n => n.ToolName == "CameraImage");

        /// <summary>
        /// Học mẫu: chạy một lần ở chế độ Teach. Tool học (vd FindShape) tạo và ghi file mẫu;
        /// tool Action không tác động ra ngoài.
        /// </summary>
        [RelayCommand(CanExecute = nameof(CanRun))]
        private Task TeachAsync()
        {
            if (!_dialogs.Confirm(TeachConfirmMessage))
                return Task.CompletedTask;

            return UsesCamera()
                ? RunCoreAsync(RunMode.Teach, GrabFromCamerasAsync)
                : RunCoreAsync(RunMode.Teach);
        }

        /// <summary>
        /// Xem mẫu: học mẫu thử, vẽ đường viền lên ảnh nhưng KHÔNG ghi file mẫu. Dùng để chỉnh vùng xóa viền
        /// và ngưỡng tương phản của FindShape cho đến khi ưng, rồi mới bấm Học mẫu để lưu.
        /// </summary>
        [RelayCommand(CanExecute = nameof(CanRun))]
        private Task PreviewModelAsync()
            => UsesCamera()
                ? RunCoreAsync(RunMode.Teach, GrabFromCamerasAsync, previewOnly: true)
                : RunCoreAsync(RunMode.Teach, previewOnly: true);

        /// <summary>
        /// Chụp ảnh từ các camera đang kết nối rồi chạy đồ thị (node "Camera Image" nhận ảnh); xong thì lưu kết quả.
        /// </summary>
        [RelayCommand(CanExecute = nameof(CanRun))]
        private Task RunFromCameraAsync() => RunCoreAsync(Mode, GrabFromCamerasAsync);

        /// <summary>Học mẫu bằng ảnh vừa chụp từ camera (không lưu kết quả ra đĩa).</summary>
        [RelayCommand(CanExecute = nameof(CanRun))]
        private Task TeachFromCameraAsync()
        {
            if (!_dialogs.Confirm(TeachConfirmMessage))
                return Task.CompletedTask;

            return RunCoreAsync(RunMode.Teach, GrabFromCamerasAsync);
        }

        /// <summary>Dừng giữa các node (một node đang chạy dở thì chạy nốt rồi mới dừng).</summary>
        [RelayCommand(CanExecute = nameof(CanStop))]
        private void Stop() => _cts?.Cancel();

        // ================= CHỤP ẢNH =================

        /// <summary>
        /// Lớn hơn 0 khi hiệu chuẩn / chụp cố định đang chạy: mỗi lần chụp phải là ảnh chụp SAU lúc gọi
        /// (bỏ ngần này khung cũ ở chế độ liên tục, xả khung còn sót ở chế độ Software). 0 = như cũ.
        /// </summary>
        public int CaptureDiscardFrames { get; set; }

        /// <summary>Chụp một khung mới từ MỖI camera đang kết nối. Khóa là tên thiết bị; người gọi sở hữu các ảnh.</summary>
        private Task<Dictionary<string, HImage>> GrabFromCamerasAsync(CancellationToken ct)
            => GrabCamerasAsync(ct, null);

        /// <summary>Chụp song song các camera đang nối; onlyCamera có tên thì chỉ chụp camera đó (theo FOV).</summary>
        private async Task<Dictionary<string, HImage>> GrabCamerasAsync(CancellationToken ct, string? onlyCamera)
        {
            var cameras = _devices.ConnectedCameras();
            if (cameras.Count == 0)
                throw new InvalidOperationException(
                    "Chưa có camera nào được kết nối. Mở Cấu hình kết nối, tab Camera, tick Bật rồi bấm Kết nối.");

            if (!string.IsNullOrWhiteSpace(onlyCamera))
            {
                // Theo FOV: chỉ chụp đúng camera được gán
                cameras = cameras
                    .Where(c => string.Equals(c.Config.Name, onlyCamera.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (cameras.Count == 0)
                    throw new InvalidOperationException(
                        $"Camera '{onlyCamera}' (theo bảng FOV) chưa kết nối hoặc không đúng tên thiết bị.");
            }

            var images = new Dictionary<string, HImage>();

            // Chụp song song tất cả camera (mỗi camera tối đa 3 giây)
            var grabs = cameras
                .Select(c => (Name: c.Config.Name, Task: c.Camera.GrabNextAsync(3000, ct, CaptureDiscardFrames)))
                .ToList();

            try
            {
                foreach (var (name, task) in grabs)
                {
                    try
                    {
                        images[name] = await task;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new InvalidOperationException($"Không lấy được ảnh từ {name}: {ex.Message}", ex);
                    }
                }
                return images;
            }
            catch
            {
                foreach (var img in images.Values)
                    img.Dispose();

                // Camera còn đang chụp dở: ảnh về sau thì giải phóng luôn, không rò rỉ
                foreach (var (name, task) in grabs)
                {
                    if (images.ContainsKey(name)) continue;
                    _ = task.ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully) t.Result.Dispose();
                    });
                }
                throw;
            }
        }

        // ================= CHẠY MỘT LƯỢT =================

        /// <summary>
        /// Chạy một lượt. Trả về kết luận (Ok / Ng / Error); null nếu không chạy hoặc bị dừng.
        /// Dùng cho chạy tay, học mẫu, xem mẫu, chạy tới node. Chạy tự động KHÔNG đi qua đây (xem ProcessFrameAsync).
        /// interactive=false: không hiện hộp thoại báo lỗi, chỉ ghi log và trạng thái.
        /// </summary>
        private async Task<RunVerdict?> RunCoreAsync(
            RunMode mode,
            Func<CancellationToken, Task<Dictionary<string, HImage>>>? imageSource = null,
            bool interactive = true,
            int? fov = null,
            bool previewOnly = false,
            Guid? targetNode = null)
        {
            var graph = _editor.Model;
            if (graph.Nodes.Count == 0)
            {
                StatusText = "Đồ thị trống";
                return null;
            }

            IsRunning = true;
            _editor.IsLocked = true;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            ClearDisplay();                         // bỏ ảnh đang hiển thị rồi mới giải phóng kết quả cũ
            Results.Clear();
            _editor.ResetRunState();
            StatusText = "Đang chạy...";

            // Lượt nào cũng bỏ trạng thái "đang xem mẫu"; xem mẫu thành công thì bật lại ở dưới
            SetPreviewActive(false);

            // Bảng FOV: số FOV quyết định camera chụp, nhánh chạy, file mẫu và file hiệu chuẩn
            var plan = GraphRunner.Plan(
                graph, mode, fov ?? Fov, FovTable, _devices.CameraNames.FirstOrDefault(),
                targetNode, previewOnly);

            if (plan.Error != null)
            {
                StatusText = plan.Error;
                AppendLog("[FOV - LỖI] " + plan.Error);
                if (interactive) _dialogs.ShowError(plan.Error + ". Mở Công cụ > Bảng FOV để khai báo.");

                _cts.Dispose();
                _cts = null;
                IsRunning = false;
                _editor.IsLocked = IsAuto;
                return interactive ? null : RunVerdict.Error;
            }

            var options = plan.Options!;
            foreach (var w in plan.Warnings) AppendLog(w);

            // Chạy tay: chỉ chụp camera mà bảng FOV gán cho FOV này
            if (plan.OnlyCamera != null && imageSource != null)
            {
                string only = plan.OnlyCamera;
                imageSource = c => GrabCamerasAsync(c, only);
            }
            if (plan.FovNote != null) AppendLog(plan.FovNote);

            Dictionary<string, HImage>? sources = null;     // ảnh camera của lượt này (ta sở hữu, Dispose ở cuối)
            var startedAt = DateTime.Now;
            var logger = new UiLogger(PostLog);

            string title = previewOnly ? "Xem trước mẫu (không lưu)"
                         : mode == RunMode.Teach ? "Học mẫu"
                         : "Chạy";
            AppendLog($"--- {title} {DateTime.Now:HH:mm:ss} ({ModeName(mode)}), FOV {options.Fov} ---");

            var sw = Stopwatch.StartNew();
            RunVerdict? verdict = null;

            try
            {
                if (imageSource != null)
                {
                    StatusText = "Đang chụp ảnh từ camera...";
                    sources = await imageSource(ct);
                    StatusText = "Đang chạy...";
                }

                // 1. Chạy đồ thị (Machine.Run.GraphRunner, luồng nền)
                var run = await GraphRunner.ExecuteAsync(graph, options, sources, logger, OnNodeFinished, ct);

                _lastRun = run;
                sw.Stop();

                int bad = run.Nodes.Values.Count(n => n.Status != NodeStatus.Ok && !n.OffBranch);
                StatusText = bad == 0
                    ? $"Xong: {run.Nodes.Count} node, {sw.ElapsedMilliseconds} ms"
                    : $"Xong: {bad}/{run.Nodes.Count} node không thành công ({sw.ElapsedMilliseconds} ms)";
                AppendLog(StatusText);

                // Hiện ảnh NGAY, trước khi ghi PLC và lưu đĩa
                UpdateViewers();
                if (previewOnly && bad == 0) SetPreviewActive(true);

                // 2. Kết luận, lịch sử QR, ghi độ bù, lưu ảnh (Machine.Run.GraphRunner)
                var fin = await _runner.FinishAsync(
                    graph, run, mode,
                    fullRun: targetNode == null && !previewOnly,
                    images: sources,
                    startedAt: startedAt,
                    durationMs: sw.ElapsedMilliseconds,
                    saveFolder: SaveResults ? SaveFolder : null,
                    ct: ct);

                // 3. Phần giao diện: hàng đợi mã test, log, trạng thái, hộp thoại
                verdict = fin.Verdict;

                if (FixtureRoot != null)
                    foreach (var code in fin.OkCodes) FixtureRoot.Jobs.Enqueue(code);

                var (lines, suffix) = DescribeFinish(fin);
                foreach (var line in lines) AppendLog(line);
                StatusText += suffix;

                if (interactive && fin.DispatchReported && !fin.Dispatch.Success)
                    _dialogs.ShowError(fin.Dispatch.Message);
                // Lỗi lưu (ví dụ không có ổ D:) không làm hỏng kết quả chạy; báo để người dùng biết dữ liệu chưa được lưu
                if (interactive && fin.SaveError != null)
                    _dialogs.ShowError($"Không lưu được ảnh và kết quả vào '{SaveFolder}':\n{fin.SaveError}");
            }
            catch (OperationCanceledException)
            {
                verdict = null;
                StatusText = "Đã dừng";
                AppendLog("Đã dừng theo yêu cầu.");
            }
            catch (Exception ex)
            {
                verdict = RunVerdict.Error;
                StatusText = "Lỗi khi chạy";
                AppendLog($"[lỗi] {ex.Message}");
                if (interactive) _dialogs.ShowError(ex.Message);
            }
            finally
            {
                // GraphRunResult đã có bản copy riêng
                if (sources != null)
                    foreach (var image in sources.Values) image.Dispose();

                _cts?.Dispose();
                _cts = null;
                _editor.IsLocked = IsAuto;          // đang chạy tự động thì đồ thị vẫn bị khóa giữa các lượt
                IsRunning = false;
            }

            return verdict;
        }

        /// <summary>
        /// Chụp một ảnh từ camera đang nối, chạy đồ thị (chạy thử: không điều khiển thiết bị) rồi lấy Pose của
        /// node FindShape đầu tiên. Dùng cho hiệu chuẩn tự động và "chụp tại vị trí cố định". Trả null nếu không thấy vật.
        /// Ném InvalidOperationException nếu đang chạy, đồ thị không có FindShape, hoặc FindShape lỗi cấu hình/hệ thống.
        /// Không chạm vào bảng kết quả hay ảnh đang hiển thị.
        /// </summary>
        public async Task<Pose2D?> MeasurePoseAsync(CancellationToken ct)
        {
            if (IsRunning || IsAuto)
                throw new InvalidOperationException("Đồ thị đang chạy, chưa đo được lúc này.");

            var graph = _editor.Model;
            var node = graph.Nodes.FirstOrDefault(n => n.ToolName == "FindShape")
                       ?? throw new InvalidOperationException("Đồ thị không có node Find Shape để đo vị trí vật.");

            IsRunning = true;
            _editor.IsLocked = true;
            Dictionary<string, HImage>? sources = null;
            GraphRunResult? run = null;

            try
            {
                sources = await GrabFromCamerasAsync(ct);

                var options = new RunOptions { Mode = RunMode.DryRun, NeedDisplay = false };
                run = await GraphRunner.ExecuteAsync(graph, options, sources, new UiLogger(PostLog), null, ct);

                if (!run.Nodes.TryGetValue(node.Id, out var nodeRun) || nodeRun.Result == null)
                    throw new InvalidOperationException("Node Find Shape không chạy.");

                var status = nodeRun.Result.Status;
                if (status is ResultStatus.ConfigError or ResultStatus.SystemError)
                    throw new InvalidOperationException($"Find Shape bị lỗi: {nodeRun.Message}");
                if (status != ResultStatus.Ok)
                    return null;

                return nodeRun.Result.TryGet<Pose2D>("Pose", out var pose) ? pose : null;
            }
            finally
            {
                run?.Dispose();
                if (sources != null)
                    foreach (var image in sources.Values) image.Dispose();

                _editor.IsLocked = IsAuto;
                IsRunning = false;
            }
        }

        /// <summary>Dòng log và phần thêm vào thanh trạng thái sau bước "kết luận, ghi độ bù, lưu". Dùng chung chạy tay và tự động.</summary>
        private static (List<string> Lines, string StatusSuffix) DescribeFinish(RunFinish fin)
        {
            var lines = new List<string>();
            string suffix = "";

            if (fin.DispatchReported)
            {
                lines.Add((fin.Dispatch.Success ? "[robot] " : "[robot - LỖI] ") + fin.Dispatch.Message);
                suffix += fin.Dispatch.Success ? " | Robot: OK" : " | Robot: LỖI";
            }

            if (fin.SavedFolder != null)
            {
                lines.Add($"[lưu] {fin.SavedVerdict}: {fin.SavedFolder}");
                suffix += $" | Đã lưu ({fin.SavedVerdict})";
            }
            else if (fin.SaveError != null)
            {
                lines.Add($"[lưu - LỖI] {fin.SaveError}");
                suffix += " | LỖI lưu";
            }

            return (lines, suffix);
        }

        private static string ModeName(RunMode mode) => mode switch
        {
            RunMode.Live => "chạy thật",
            RunMode.Teach => "học mẫu",
            _ => "chạy thử"
        };

        // ================= CHẠY TỰ ĐỘNG (HARDWARE TRIGGER) =================

        [RelayCommand]
        private async Task ToggleAutoAsync()
        {
            if (_cycle != null)
            {
                await StopAutoAsync("Đã tắt chế độ tự động.");
                return;
            }
            if (IsRunning) return;

            if (_editor.Model.Nodes.Count == 0)
            {
                _dialogs.ShowError("Đồ thị trống, chưa có gì để chạy.");
                return;
            }
            if (FovTable == null)
            {
                _dialogs.ShowError("Chưa nạp bảng FOV.");
                return;
            }

            var plcs = _devices.ConnectedPlcs();
            if (plcs.Count == 0)
            {
                _dialogs.ShowError("Chưa có PLC nào kết nối.");
                return;
            }
            var (plcConfig, plc) = plcs[0];

            AutoSettings settings;
            try
            {
                settings = AutoSettings.FromConfig(plcConfig);
            }
            catch (Exception ex)
            {
                _dialogs.ShowError("Đọc cài đặt PLC lỗi: " + ex.Message);
                return;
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

            // Chụp lại cài đặt MỘT LẦN: lượt tự động chạy trên luồng nền, không đọc thuộc tính giao diện
            _auto = new AutoRun(
                _editor.Model,
                FovTable,
                _devices.CameraNames.FirstOrDefault(),
                SaveResults ? SaveFolder : null);

            var cycle = new VisionCycle(plc, cameras, settings, FovTable, ProcessFrameAsync, PostLog);
            cycle.StateChanged += OnCycleStateChanged;
            cycle.Faulted += OnCycleFaulted;

            string? error = cycle.Start(Mode);
            if (error != null)
            {
                cycle.StateChanged -= OnCycleStateChanged;
                cycle.Faulted -= OnCycleFaulted;
                _auto = null;
                _dialogs.ShowError("Chưa bật được tự động:\n\n" + error);
                return;
            }
            _cycle = cycle;
            _editor.IsLocked = true;                // khóa đồ thị ngay: luồng nền đang đọc nó

            if (FixtureRoot != null)
            {
                _fixtureHs ??= CreateFixtureHandshake(FixtureRoot);
                string? hsError = _fixtureHs.Start();
                if (hsError != null)
                {
                    await StopAutoAsync("Không bật được bắt tay robot–khuôn.");
                    _dialogs.ShowError("Bắt tay robot–khuôn: " + hsError);
                    return;
                }
            }

            StatusText = $"Tự động (chạy thật): chờ hardware trigger – {string.Join(", ", cameras.Select(c => c.Name))}";
            AppendLog($"--- Bật chạy tự động {DateTime.Now:HH:mm:ss} (hardware trigger, PLC {settings.PlcName}) ---");
        }

        private FixtureHandshakeRunner CreateFixtureHandshake(DeviceConfigViewModel root)
        {
            var hs = new FixtureHandshakeRunner(root, PostLog);
            hs.Stopped += reason => _ui.Post(async _ =>
            {
                if (_cycle == null) return;
                await StopAutoAsync("Tự động DỪNG (khuôn test): " + reason);
                _dialogs.ShowError("Bắt tay robot–khuôn đã dừng:\n" + reason);
            }, null);
            return hs;
        }

        /// <summary>Tắt tự động: chờ lượt đang chạy xong (VisionCycle lo), tắt bắt tay khuôn. Gọi trên UI thread.</summary>
        private async Task StopAutoAsync(string message)
        {
            var cycle = _cycle;
            _cycle = null;                          // từ đây ToggleAuto coi như đã tắt, không tắt hai lần
            _fixtureHs?.Stop();

            if (cycle != null)
            {
                StatusText = "Đang tắt tự động (chờ lượt đang chạy xong)...";
                await cycle.StopAsync();            // chờ lượt đang chạy (luồng nền) xong
                cycle.StateChanged -= OnCycleStateChanged;
                cycle.Faulted -= OnCycleFaulted;
            }
            _auto = null;

            IsAuto = false;
            if (!IsRunning) _editor.IsLocked = false;
            StatusText = message;
            AppendLog(message);
        }

        /// <summary>Bắn từ luồng nền: chỉ chuyển về UI thread. IsAuto lấy từ đây, không gán tay chỗ khác.</summary>
        private void OnCycleStateChanged(CycleState state) => _ui.Post(_ =>
        {
            IsAuto = state != CycleState.Stopped;
            if (!IsRunning) _editor.IsLocked = IsAuto;
        }, null);

        /// <summary>VisionCycle tự tắt vì lỗi (camera ngừng lấy ảnh, mất PLC...).</summary>
        private void OnCycleFaulted(string reason) => _ui.Post(async _ =>
        {
            await StopAutoAsync("Tự động DỪNG: " + reason);
            _dialogs.ShowError("Chế độ tự động đã dừng:\n" + reason);
        }, null);

        /// <summary>Cài đặt chụp lại lúc bật tự động (đồ thị đang khóa, bảng FOV, camera đầu, thư mục lưu).</summary>
        private sealed record AutoRun(VisionGraph Graph, FovTable? Table, string? FirstCamera, string? SaveFolder);

        /// <summary>
        /// FrameProcessor cho VisionCycle. Chạy trên LUỒNG NỀN của VisionCycle, KHÔNG qua UI thread:
        /// giao diện bận (vẽ ảnh, mở hộp thoại) không làm chậm Done. Giao diện chỉ nhận kết quả qua _ui.Post để hiển thị.
        /// Nhận quyền sở hữu image và luôn Dispose nó. GraphRunResult chạy xong được giao cho giao diện giữ để hiển thị.
        /// </summary>
        private async Task<FrameResult> ProcessFrameAsync(int fov, string camera, HImage image, CancellationToken ct)
        {
            var auto = _auto;
            var sources = new Dictionary<string, HImage> { [camera] = image };
            GraphRunResult? run = null;
            string status = "Lỗi khi chạy";

            try
            {
                if (auto == null) return new FrameResult(RunVerdict.Error, QrState.None);   // đang tắt dở

                // 1. Kế hoạch theo bảng FOV (VisionCycle đã kiểm FOV có trong bảng và đúng camera)
                var plan = GraphRunner.Plan(auto.Graph, RunMode.Live, fov, auto.Table, auto.FirstCamera);
                if (plan.Error != null)
                {
                    PostLog("[FOV - LỖI] " + plan.Error);
                    PostStatus(plan.Error);
                    return new FrameResult(RunVerdict.Error, QrState.None);
                }

                PostLog($"--- Chạy {DateTime.Now:HH:mm:ss} ({ModeName(RunMode.Live)}, tự động), FOV {fov}, camera '{camera}' ---");
                foreach (var w in plan.Warnings) PostLog(w);

                // Xóa màu node và bảng kết quả của lượt trước. Cùng hàng đợi Post với OnNodeFinished nên luôn chạy trước.
                _ui.Post(_ =>
                {
                    Results.Clear();
                    _editor.ResetRunState();
                    StatusText = $"Tự động: đang xử lý FOV {fov}...";
                }, null);

                // 2. Chạy đồ thị (luồng nền)
                var startedAt = DateTime.Now;
                var sw = Stopwatch.StartNew();
                run = await GraphRunner.ExecuteAsync(auto.Graph, plan.Options!, sources, new UiLogger(PostLog), OnNodeFinished, ct)
                                       .ConfigureAwait(false);
                sw.Stop();

                int bad = run.Nodes.Values.Count(n => n.Status != NodeStatus.Ok && !n.OffBranch);
                status = bad == 0
                    ? $"Tự động FOV {fov}: {run.Nodes.Count} node, {sw.ElapsedMilliseconds} ms"
                    : $"Tự động FOV {fov}: {bad}/{run.Nodes.Count} node không thành công ({sw.ElapsedMilliseconds} ms)";
                PostLog(status);

                // 3. Kết luận, lịch sử QR, ghi độ bù, lưu ảnh
                var fin = await _runner.FinishAsync(
                    auto.Graph, run, RunMode.Live,
                    fullRun: true,
                    images: sources,
                    startedAt: startedAt,
                    durationMs: sw.ElapsedMilliseconds,
                    saveFolder: auto.SaveFolder,
                    ct: ct).ConfigureAwait(false);

                var (lines, suffix) = DescribeFinish(fin);
                foreach (var line in lines) PostLog(line);
                status += suffix;

                if (fin.OkCodes.Count > 0)
                {
                    var codes = fin.OkCodes;
                    _ui.Post(_ =>
                    {
                        if (FixtureRoot != null)
                            foreach (var code in codes) FixtureRoot.Jobs.Enqueue(code);
                    }, null);
                }

                return new FrameResult(fin.Verdict, fin.Qr);
            }
            catch (OperationCanceledException)
            {
                status = "Đã dừng";
                PostLog("Lượt tự động bị hủy.");
                throw;                                // VisionCycle tự báo Err cho PLC
            }
            catch (Exception ex)
            {
                status = "Lỗi khi chạy";
                PostLog($"[lỗi] {ex.Message}");
                return new FrameResult(RunVerdict.Error, QrState.None);
            }
            finally
            {
                // Ảnh camera: GraphRunResult đã có bản copy riêng; ResultArchiver đã lưu xong
                image.Dispose();

                // Giao kết quả cho giao diện hiển thị; giao diện giữ và giải phóng khi có lượt mới
                if (run != null)
                {
                    var shown = run;
                    string text = status;
                    _ui.Post(_ => ShowAutoRun(shown, text), null);
                }
                else
                {
                    PostStatus(status);
                }
            }
        }

        /// <summary>Chỉ gọi trên UI thread: thay kết quả đang hiển thị bằng lượt tự động vừa xong.</summary>
        private void ShowAutoRun(GraphRunResult run, string status)
        {
            if (IsRunning)
            {
                // Hiếm: đang có lượt chạy tay giữ khung xem (không xảy ra khi tự động khóa nút chạy). Không chiếm khung, giải phóng luôn.
                run.Dispose();
                return;
            }
            ClearDisplay();                         // bỏ ảnh đang hiển thị rồi mới giải phóng kết quả cũ
            _lastRun = run;
            UpdateViewers();
            StatusText = status;
        }

        /// <summary>Gọi từ thread bất kỳ.</summary>
        private void PostStatus(string text) => _ui.Post(_ => StatusText = text, null);

        // ================= SỰ KIỆN NODE =================

        /// <summary>Có thể đến từ thread nền. Chuẩn bị chữ ở đây, rồi chuyển phần chạm giao diện về UI thread.</summary>
        private void OnNodeFinished(VisionNode node, NodeRun run)
        {
            var row = new NodeResultRowViewModel(node, run);
            _ui.Post(_ =>
            {
                _editor.UpdateNodeRun(node, run);
                Results.Add(row);
            }, null);
        }

        // ================= HIỂN THỊ =================

        private void UpdateViewers()
        {
            var run = _lastRun;
            if (run == null)
            {
                Original = ImageDisplay.Empty;
                Processed = ImageDisplay.Empty;
                return;
            }

            var order = _editor.Model.GetTopologicalOrder();

            // Ảnh gốc: ảnh của node đầu tiên (theo thứ tự chạy) chạy thành công và có ảnh
            HImage? original = null;
            string originalCaption = "";
            foreach (var n in order)
            {
                if (run.Nodes.TryGetValue(n.Id, out var nr)
                    && nr.Result is { Success: true } r
                    && FindImage(r) is { } img)
                {
                    original = img;
                    originalCaption = n.ToolName;
                    break;
                }
            }

            Original = original == null
                ? ImageDisplay.Empty
                : new ImageDisplay(original, Array.Empty<HObject>(), originalCaption);

            // Ảnh xử lý: node đang chọn; chưa chọn thì lấy node thành công cuối cùng
            var selected = _editor.SelectedNode?.Model
                           ?? order.LastOrDefault(n => run.Nodes.TryGetValue(n.Id, out var x)
                                                       && x.Status == NodeStatus.Ok);

            if (selected == null || !run.Nodes.TryGetValue(selected.Id, out var selRun))
            {
                Processed = ImageDisplay.Empty;
                return;
            }

            // Ảnh nền: ảnh do chính node trả ra; không có (vd Threshold chỉ trả vùng) thì dùng ảnh gốc.
            // Tool có thể đưa ảnh riêng để hiển thị (SelectByRoi: toàn ảnh thay vì ảnh đã thu hẹp miền) thì ưu tiên ảnh đó.
            HImage? background = selRun.Result?.DisplayObjects.OfType<HImage>().FirstOrDefault()
                                 ?? (selRun.Result != null ? FindImage(selRun.Result) : null)
                                 ?? original;

            // Vẽ chồng: các đối tượng hiển thị của node (loại ảnh, vì ảnh đã là nền)
            IReadOnlyList<HObject> overlays = selRun.Result == null
                ? Array.Empty<HObject>()
                : selRun.Result.DisplayObjects.Where(o => o is not HImage).ToList();

            string caption = $"{selected.ToolName} - {(selRun.Status == NodeStatus.Ok ? "OK" : selRun.Message)}";
            Processed = new ImageDisplay(background, overlays, caption);
        }

        private static HImage? FindImage(VisionToolResult result)
            => result.All.Values.OfType<HImage>().FirstOrDefault();

        /// <summary>Đặt các khung xem về trống RỒI mới giải phóng kết quả cũ (khung không được giữ đối tượng đã bị Dispose).</summary>
        private void ClearDisplay()
        {
            Original = ImageDisplay.Empty;
            Processed = ImageDisplay.Empty;
            _lastRun?.Dispose();
            _lastRun = null;
        }

        // ================= LOG =================

        /// <summary>Gọi từ thread bất kỳ.</summary>
        private void PostLog(string message) => _ui.Post(_ => AppendLog(message), null);

        /// <summary>Chỉ gọi trên UI thread.</summary>
        private void AppendLog(string message)
        {
            _log.AppendLine(message);
            if (_log.Length > MaxLogChars)
                _log.Remove(0, _log.Length - MaxLogChars / 2);      // giữ nửa cuối
            OutputText = _log.ToString();
        }

        // ================= GIẢI PHÓNG =================

        public void Dispose()
        {
            // Cố tắt tự động (trả trigger camera). Tối đa 3 s: không treo lúc đóng app.
            var cycle = _cycle;
            _cycle = null;
            if (cycle != null)
            {
                try { Task.Run(() => cycle.StopAsync()).Wait(TimeSpan.FromSeconds(3)); }
                catch { }
            }
            _fixtureHs?.Dispose();
            _cts?.Cancel();
            ClearDisplay();
        }
    }
}