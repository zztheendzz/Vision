using Communication.Camera;
using Communication.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HalconDotNet;
using Machine.Cycle;
using Machine.Fov;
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
using Vision.Tools.Bases;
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
        private readonly OffsetDispatcher _dispatcher;
        private readonly DeviceManager _devices;
        private readonly SynchronizationContext _ui;
        private readonly StringBuilder _log = new();

        // ================= TRẠNG THÁI =================

        private CancellationTokenSource? _cts;
        private GraphRunResult? _lastRun;
        private QrState _lastQr;                    // kết quả đọc mã của lượt vừa chạy
        private FixtureHandshakeRunner? _fixtureHs;
        private VisionCycle? _cycle;                // khác null = đang tự động (kể cả đang tắt dở)
        private long _cycleId;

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
            _dispatcher = dispatcher;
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

        // ================= MÃ QR =================

        /// <summary>Mọi node ReadCode chạy xong có mã thì đưa mã vào hàng đợi của bộ quản lý mã test.</summary>
        private void EnqueueScannedCodes(VisionGraph graph, GraphRunResult run)
        {
            if (FixtureRoot == null) return;

            foreach (var node in graph.Nodes.Where(n => n.ToolName == "ReadCode"))
            {
                if (!run.Nodes.TryGetValue(node.Id, out var nr)
                    || nr.Status != NodeStatus.Ok
                    || nr.OffBranch
                    || nr.Result == null)
                    continue;

                if (nr.Result.Values.TryGetValue("Text", out var text) && !string.IsNullOrWhiteSpace(text))
                    FixtureRoot.Jobs.Enqueue(text);
            }
        }

        /// <summary>Chạy thật: mỗi mã QR đọc được ghi vào lịch sử cùng kết luận cuối của lần chạy (OK / NG / ERROR).</summary>
        private static void RecordScans(VisionGraph graph, GraphRunResult run, RunVerdict verdict)
        {
            foreach (var node in graph.Nodes.Where(n => n.ToolName == "ReadCode"))
            {
                if (!run.Nodes.TryGetValue(node.Id, out var nr)
                    || nr.Status != NodeStatus.Ok
                    || nr.OffBranch
                    || nr.Result == null)
                    continue;

                if (nr.Result.Values.TryGetValue("Text", out var text) && !string.IsNullOrWhiteSpace(text))
                    HistoryService.Scan(text, verdict);
            }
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
        /// interactive=false (chạy tự động): không hiện hộp thoại báo lỗi, chỉ ghi log và trạng thái.
        /// imagesProvided=true (tự động): imageSource trả ảnh hardware trigger có sẵn, KHÔNG chụp lại theo FOV.
        /// </summary>
        private async Task<RunVerdict?> RunCoreAsync(
            RunMode mode,
            Func<CancellationToken, Task<Dictionary<string, HImage>>>? imageSource = null,
            bool interactive = true,
            int? fov = null,
            bool previewOnly = false,
            Guid? targetNode = null,
            bool imagesProvided = false)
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

            var options = new RunOptions
            {
                Mode = mode,
                NeedDisplay = true,
                Fov = fov ?? Fov,
                TargetNodeId = targetNode
            };

            // Lượt nào cũng bỏ trạng thái "đang xem mẫu"; xem mẫu thành công thì bật lại ở dưới
            SetPreviewActive(false);

            // Bảng FOV: số FOV quyết định camera chụp, nhánh chạy, file mẫu và file hiệu chuẩn
            if (FovTable is { Entries.Count: > 0 } table && options.Fov >= 0)
            {
                var entry = table.Find(options.Fov);
                if (entry == null || !entry.Enabled)
                {
                    string why = entry == null
                        ? $"FOV {options.Fov} chưa có trong bảng FOV"
                        : $"FOV {options.Fov} đang bị tắt trong bảng FOV";

                    StatusText = why;
                    AppendLog("[FOV - LỖI] " + why);
                    if (interactive) _dialogs.ShowError(why + ". Mở Công cụ > Bảng FOV để khai báo.");

                    IsRunning = false;
                    _editor.IsLocked = IsAuto;
                    return interactive ? null : RunVerdict.Error;
                }

                options.ActiveCamera = entry.Camera;
                options.FirstCamera = _devices.CameraNames.FirstOrDefault();
                foreach (var n in entry.Nodes)
                    options.NodePaths[n.NodeId] = (n.ModelPath, n.CalibrationPath);

                var present = _editor.Model.Nodes.Select(x => x.Id).ToHashSet();
                foreach (var n in entry.Nodes.Where(n => !present.Contains(n.NodeId)))
                    AppendLog($"[FOV {entry.Fov} - CẢNH BÁO] Node '{n.Label}' trong bảng FOV không còn trong recipe này, bỏ qua dòng đó.");

                // Ảnh đã có sẵn (tự động, hardware trigger): KHÔNG chụp lại. Kiểm tra đúng camera do VisionCycle làm.
                // Chạy tay: chỉ chụp camera mà bảng FOV gán cho FOV này.
                if (imageSource != null && !imagesProvided)
                    imageSource = c => GrabCamerasAsync(c, entry.Camera);

                AppendLog($"[FOV {entry.Fov}] camera '{entry.Camera}', {entry.Nodes.Count} node có đường dẫn riêng");
            }

            if (previewOnly)
            {
                // Chỉ xem trước: các node FindShape tạo mẫu và vẽ viền nhưng không ghi file (chỉ cho lượt này)
                foreach (var shapeNode in graph.Nodes.Where(n => n.ToolName == "FindShape"))
                    options.SetParameter(shapeNode, "PreviewOnly", true);
            }

            Dictionary<string, HImage>? sources = null;     // ảnh camera của lượt này (ta sở hữu, Dispose ở cuối)
            var startedAt = DateTime.Now;
            var logger = new UiLogger(PostLog);
            var executor = new GraphExecutor(logger);
            executor.NodeFinished += OnNodeFinished;

            string title = previewOnly ? "Xem trước mẫu (không lưu)"
                         : mode == RunMode.Teach ? "Học mẫu"
                         : "Chạy";
            AppendLog($"--- {title} {DateTime.Now:HH:mm:ss} ({ModeName(mode)}), FOV {options.Fov} ---");

            var sw = Stopwatch.StartNew();
            RunVerdict? verdict = null;
            _lastQr = QrState.None;

            try
            {
                if (imageSource != null)
                {
                    StatusText = "Đang chụp ảnh từ camera...";
                    sources = await imageSource(ct);
                    SeedImages(options, sources);
                    StatusText = "Đang chạy...";
                }

                var run = await Task.Run(() =>
                {
                    InitializeTools(graph, options, logger, ct);
                    return executor.Run(graph, options, ct);
                }, ct);

                _lastRun = run;
                sw.Stop();

                int bad = run.Nodes.Values.Count(n => n.Status != NodeStatus.Ok && !n.OffBranch);
                StatusText = bad == 0
                    ? $"Xong: {run.Nodes.Count} node, {sw.ElapsedMilliseconds} ms"
                    : $"Xong: {bad}/{run.Nodes.Count} node không thành công ({sw.ElapsedMilliseconds} ms)";
                AppendLog(StatusText);

                UpdateViewers();
                if (previewOnly && bad == 0) SetPreviewActive(true);

                verdict = CycleRecordBuilder.Evaluate(graph, run).Verdict;
                _lastQr = CycleRecordBuilder.EvaluateQr(graph, run);

                // Chạy thật: mọi mã QR đọc được ghi vào lịch sử;
                // riêng lần chạy OK thì mã vào hàng đợi mã test (robot sắp gắp bỏ vào khuôn)
                if (mode == RunMode.Live && targetNode == null && !previewOnly)
                {
                    RecordScans(graph, run, verdict ?? RunVerdict.Error);
                    if (verdict == RunVerdict.Ok) EnqueueScannedCodes(graph, run);
                }

                // Chạy thật: gửi độ bù (hoặc NG) cho robot. Chạy thử / học mẫu thì bộ gửi tự bỏ qua.
                var sent = await _dispatcher.DispatchAsync(graph, run, mode, ct);
                if (mode == RunMode.Live || sent.Attempted)
                {
                    AppendLog((sent.Success ? "[robot] " : "[robot - LỖI] ") + sent.Message);
                    StatusText += sent.Success ? " | Robot: OK" : " | Robot: LỖI";

                    if (!sent.Success)
                    {
                        verdict = RunVerdict.Error;         // robot không nhận độ bù: PLC phải biết là có sự cố
                        if (interactive) _dialogs.ShowError(sent.Message);
                    }
                }

                // Lưu ảnh và kết quả (chỉ khi chạy từ camera, không lưu lúc học mẫu)
                if (sources != null && mode != RunMode.Teach && SaveResults && targetNode == null)
                {
                    await SaveCycleAsync(
                        graph, run, sources, mode, startedAt, sw.ElapsedMilliseconds,
                        robotMessage: sent.Attempted ? sent.Message : null,
                        interactive: interactive);
                }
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

                executor.NodeFinished -= OnNodeFinished;
                _cts?.Dispose();
                _cts = null;
                _editor.IsLocked = IsAuto;          // đang chạy tự động thì đồ thị vẫn bị khóa giữa các lượt
                IsRunning = false;
            }

            return verdict;
        }

        /// <summary>Đưa ảnh camera vào RunOptions: node Camera Image chọn theo tên camera; camera đầu tiên cũng là "Image".</summary>
        private static void SeedImages(RunOptions options, Dictionary<string, HImage> sources)
        {
            bool first = true;
            foreach (var (name, image) in sources)
            {
                options.SetSeed("Image@" + name, image);
                if (first) options.SetSeed("Image", image);
                first = false;
            }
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
                SeedImages(options, sources);

                var logger = new UiLogger(PostLog);
                var executor = new GraphExecutor(logger);
                run = await Task.Run(() =>
                {
                    InitializeTools(graph, options, logger, ct);
                    return executor.Run(graph, options, ct);
                }, ct);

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

        private async Task SaveCycleAsync(
            VisionGraph graph,
            GraphRunResult run,
            Dictionary<string, HImage> sources,
            RunMode mode,
            DateTime startedAt,
            long durationMs,
            string? robotMessage,
            bool interactive)
        {
            try
            {
                var record = CycleRecordBuilder.Build(
                    graph, run, ++_cycleId, startedAt, durationMs, mode,
                    extraMessage: robotMessage);

                var archiver = new ResultArchiver(SaveFolder);
                string folder = await Task.Run(() => archiver.Save(record, graph, run, sources));

                AppendLog($"[lưu] {record.Verdict}: {folder}");
                StatusText += $" | Đã lưu ({record.Verdict})";
            }
            catch (Exception ex)
            {
                // Lỗi lưu (ví dụ không có ổ D:) không làm hỏng kết quả chạy; báo để người dùng biết dữ liệu chưa được lưu
                AppendLog($"[lưu - LỖI] {ex.Message}");
                StatusText += " | LỖI lưu";
                if (interactive)
                    _dialogs.ShowError($"Không lưu được ảnh và kết quả vào '{SaveFolder}':\n{ex.Message}");
            }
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

            var cycle = new VisionCycle(plc, cameras, settings, FovTable, ProcessFrameAsync, PostLog);
            cycle.StateChanged += OnCycleStateChanged;
            cycle.Faulted += OnCycleFaulted;

            string? error = cycle.Start(Mode);
            if (error != null)
            {
                cycle.StateChanged -= OnCycleStateChanged;
                cycle.Faulted -= OnCycleFaulted;
                _dialogs.ShowError("Chưa bật được tự động:\n\n" + error);
                return;
            }
            _cycle = cycle;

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
                await cycle.StopAsync();            // KHÔNG .Wait(): lượt đang chạy cần UI thread để chạy nốt
                cycle.StateChanged -= OnCycleStateChanged;
                cycle.Faulted -= OnCycleFaulted;
            }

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

        /// <summary>
        /// FrameProcessor cho VisionCycle: chạy đồ thị với ảnh hardware trigger vừa về (trên UI thread, như chạy tay).
        /// Nhận quyền sở hữu image: RunCoreAsync lấy ảnh thì RunCoreAsync Dispose; không lấy (return sớm) thì ở đây Dispose.
        /// </summary>
        private async Task<FrameResult> ProcessFrameAsync(int fov, string camera, HImage image, CancellationToken ct)
        {
            bool taken = false;

            Task<Dictionary<string, HImage>> Source(CancellationToken _)
            {
                taken = true;
                return Task.FromResult(new Dictionary<string, HImage> { [camera] = image });
            }

            try
            {
                var dispatcher = System.Windows.Application.Current.Dispatcher;
                RunVerdict? verdict = await await dispatcher.InvokeAsync(async () =>
                {
                    // VisionCycle hủy (tắt khi lượt kẹt quá lâu) → hủy luôn lượt đồ thị đang chạy
                    using var link = ct.Register(() =>
                    {
                        try { _cts?.Cancel(); }
                        catch (ObjectDisposedException) { }
                    });

                    return await RunCoreAsync(
                        RunMode.Live, Source,
                        interactive: false,
                        fov: fov,
                        imagesProvided: true);
                });

                return verdict == null
                    ? new FrameResult(RunVerdict.Error, QrState.None)   // bị dừng giữa chừng: báo lỗi cho PLC
                    : new FrameResult(verdict.Value, _lastQr);
            }
            finally
            {
                if (!taken) image.Dispose();        // RunCoreAsync return sớm (đồ thị trống, FOV lỗi) mà chưa lấy ảnh
            }
        }

        // ================= KHỞI TẠO TOOL / SỰ KIỆN NODE =================

        /// <summary>Nạp tài nguyên cho các tool cần (shape model...). Chạy trên thread nền.</summary>
        private static void InitializeTools(VisionGraph graph, RunOptions options, IVisionLogger logger, CancellationToken ct)
        {
            var context = new ToolContext(options.Mode, ct, logger, options.NeedDisplay);

            foreach (var node in graph.Nodes)
            {
                ct.ThrowIfCancellationRequested();

                // Tool đã nạp rồi thì giữ nguyên (mẫu shape, hiệu chuẩn):
                // Initialize sẽ Release trước nên gọi lại mỗi chu kỳ là bỏ cache và đọc lại file
                if (node.Tool is StatefulToolBase { IsInitialized: true }) continue;

                try
                {
                    node.Tool.Initialize(context);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Node '{node.ToolName}' không khởi tạo được: {ex.Message}", ex);
                }
            }
        }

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
