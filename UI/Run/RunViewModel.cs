using Communication.Camera;
using Communication.Common;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HalconDotNet;
using Communication.Common.Config;
using Machine.Cycle;
using Machine.Fixture;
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
using Vision.Helpers;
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
        /// <summary>Log chỉ giữ chừng này dòng gần nhất; quá thì bỏ dòng cũ nhất.</summary>
        private const int MaxLogLines = 200;

        // ================= PHỤ THUỘC =================

        private readonly GraphEditorViewModel _editor;
        private readonly IDialogService _dialogs;
        private readonly GraphRunner _runner;              // chạy đồ thị + kết luận + ghi độ bù + lưu (Machine)
        private readonly CameraCapture _capture;           // chụp ảnh mới từ các camera đang nối (Machine)
        private readonly DeviceManager _devices;
        private readonly SynchronizationContext _ui;
        private readonly Queue<string> _log = new();

        // ================= TRẠNG THÁI =================

        private CancellationTokenSource? _cts;
        private GraphRunResult? _lastRun;
        private AutoFrameProcessor? _autoProc;      // xử lý ảnh khi tự động (Machine.Run); chụp cài đặt lúc bật, chạy trên luồng nền
        private readonly AutoController _autoCtl;   // bật/tắt chu kỳ tự động (Machine)

        // ================= THUỘC TÍNH HIỂN THỊ =================

        public ObservableCollection<NodeResultRowViewModel> Results { get; } = new();
        public bool HasResults => Results.Count > 0;

        [ObservableProperty] private ImageDisplay _original = ImageDisplay.Empty;
        [ObservableProperty] private ImageDisplay _processed = ImageDisplay.Empty;

        /// <summary>Tab Debug: ảnh của lượt vừa chạy + vẽ chồng kết quả MỌI node + nhãn OK / NG + tâm và hướng vật.</summary>
        [ObservableProperty] private ImageDisplay _debugDisplay = ImageDisplay.Empty;
        private readonly List<HObject> _debugOwned = new();        // dấu tâm / mũi tên do tab Debug tự tạo: tự giải phóng
        private GraphRunResult? _debugFor;                         // lượt chạy đang vẽ ở tab Debug (đổi node chọn thì không vẽ lại)
        [ObservableProperty] private string _statusText = "Sẵn sàng";

        /// <summary>
        /// Thông báo của chạy tự động cần người vận hành thấy (bit chụp = 1 mà không có ảnh, FOV sai...): hiện đỏ trên thanh trạng thái.
        /// Giữ tới thông báo sau, hoặc tới khi bật / tắt tự động.
        /// </summary>
        [ObservableProperty] private string _autoNotice = "";
        [ObservableProperty] private string _outputText = "";

        /// <summary>Đang chạy tự động (hardware trigger). Chỉ gán theo trạng thái của VisionCycle.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(AutoButtonText))]
        [NotifyPropertyChangedFor(nameof(ModeText))]
        [NotifyCanExecuteChangedFor(nameof(RunOnceCommand))]
        [NotifyCanExecuteChangedFor(nameof(RunFromCameraCommand))]
        [NotifyCanExecuteChangedFor(nameof(TeachFromCameraCommand))]
        [NotifyCanExecuteChangedFor(nameof(TeachCommand))]
        [NotifyCanExecuteChangedFor(nameof(PreviewModelCommand))]
        private bool _isAuto;

        public string AutoButtonText => IsAuto ? "\u25A0 Dừng tự động" : "\u25B6 Tự động";

        /// <summary>Đang chạy tự động. MainWindow dùng để không cho đóng app khi đang chạy.</summary>
        public bool IsAutoRunning => _autoCtl.IsRunning;

        /// <summary>
        /// Cấu hình khuôn test; đặt thì chạy tự động còn chạy thêm bắt tay robot–khuôn (bit M740 / D642, bit có hàng M1001).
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

        /// <summary>
        /// Chỉ còn 3 kiểu chạy, không còn công tắc Chạy thử / Chạy thật:
        ///  - Chạy vision (Chạy vision, Chạy từ camera, Chạy tới node): luôn chạy thử, KHÔNG đụng PLC / robot.
        ///  - Học mẫu: như cũ.
        ///  - Tự động: luôn chạy thật (đọc FOV, ghi độ bù, báo bit cho PLC); hỏi xác nhận khi bật.
        /// </summary>
        public string ModeText => IsAuto ? "Chế độ: TỰ ĐỘNG" : "Chế độ: Chạy vision";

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
            _capture = new CameraCapture(devices);
            _autoCtl = new AutoController(devices, PostLog);
            _autoCtl.StateChanged += OnCycleStateChanged;
            _autoCtl.Faulted += OnCycleFaulted;
            _autoCtl.Notice += text => _ui.Post(_ => AutoNotice = $"⚠ {DateTime.Now:HH:mm:ss} {text}", null);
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
                ? RunCoreAsync(RunMode.DryRun, GrabFromCamerasAsync)
                : RunCoreAsync(RunMode.DryRun);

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
        /// Xem mẫu lại ngay sau mỗi nét tẩy / hoàn tác / làm lại: dùng LẠI ảnh của lần chụp trước (không chụp ảnh mới),
        /// giữ ảnh đang hiển thị tới khi có kết quả mới (không nháy trống), không hiện hộp thoại (lỗi chỉ ghi log).
        /// Chưa có ảnh chụp nào thì chụp như nút Xem mẫu.
        /// </summary>
        public Task RefreshPreviewAsync()
        {
            if (!CanRun()) return Task.CompletedTask;
            if (!UsesCamera())
                return RunCoreAsync(RunMode.Teach, interactive: false, previewOnly: true, keepDisplay: true);
            if (_lastImages == null || _lastImages.Count == 0)
                return RunCoreAsync(RunMode.Teach, GrabFromCamerasAsync, interactive: false, previewOnly: true, keepDisplay: true);
            return RunCoreAsync(RunMode.Teach, ReuseLastImagesAsync, interactive: false, previewOnly: true,
                                keepDisplay: true, reuseImages: true);
        }

        /// <summary>Bản sao ảnh của lần chụp trước (ảnh đầu vào của lượt chạy tay / xem mẫu gần nhất).</summary>
        private Dictionary<string, HImage>? _lastImages;

        private Task<Dictionary<string, HImage>> ReuseLastImagesAsync(CancellationToken ct)
            => Task.FromResult(_lastImages!.ToDictionary(p => p.Key, p => p.Value.CopyImage()));

        private void RememberImages(Dictionary<string, HImage> sources)
        {
            if (_lastImages != null) foreach (var image in _lastImages.Values) image.Dispose();
            _lastImages = sources.ToDictionary(p => p.Key, p => p.Value.CopyImage());
        }

        /// <summary>
        /// Chụp ảnh từ các camera đang kết nối rồi chạy đồ thị (node "Camera Image" nhận ảnh); xong thì lưu kết quả.
        /// </summary>
        [RelayCommand(CanExecute = nameof(CanRun))]
        private Task RunFromCameraAsync() => RunCoreAsync(RunMode.DryRun, GrabFromCamerasAsync);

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

        /// <summary>Chụp song song các camera đang nối; onlyCamera có tên thì chỉ chụp camera đó (theo FOV). Machine.Run.CameraCapture làm.</summary>
        private Task<Dictionary<string, HImage>> GrabCamerasAsync(CancellationToken ct, string? onlyCamera)
            => _capture.GrabAsync(onlyCamera, CaptureDiscardFrames, ct);

        // ================= CHẠY MỘT LƯỢT =================

        /// <summary>
        /// Chạy một lượt. Trả về kết luận (Ok / Ng / Error); null nếu không chạy hoặc bị dừng.
        /// Dùng cho chạy tay, học mẫu, xem mẫu, chạy tới node. Chạy tự động KHÔNG đi qua đây (xem Machine.Run.AutoFrameProcessor).
        /// interactive=false: không hiện hộp thoại báo lỗi, chỉ ghi log và trạng thái.
        /// </summary>
        private async Task<RunVerdict?> RunCoreAsync(
            RunMode mode,
            Func<CancellationToken, Task<Dictionary<string, HImage>>>? imageSource = null,
            bool interactive = true,
            int? fov = null,
            bool previewOnly = false,
            Guid? targetNode = null,
            bool keepDisplay = false,
            bool reuseImages = false)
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

            // keepDisplay (xem mẫu lại sau nét tẩy): giữ ảnh đang hiển thị, có kết quả mới mới thay và giải phóng cái cũ
            var previousRun = keepDisplay ? _lastRun : null;
            if (!keepDisplay) ClearDisplay();       // bỏ ảnh đang hiển thị rồi mới giải phóng kết quả cũ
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

            // Chạy tay mà không có camera nào kết nối: không chụp, vẫn chạy để debug nhánh ảnh file (LoadImage).
            // Node Camera Image tự báo "không có ảnh camera". Chạy tự động và calib không đi qua đây nên vẫn bắt buộc camera.
            if (imageSource != null && !reuseImages && _devices.ConnectedCameras().Count == 0)
            {
                imageSource = null;
                AppendLog("[cảnh báo] Không có camera kết nối: không chụp, chỉ chạy các nhánh ảnh file (LoadImage). Node Camera Image sẽ báo không có ảnh.");
            }

            // Chạy tay: chỉ chụp camera mà bảng FOV gán cho FOV này
            if (plan.OnlyCamera != null && imageSource != null && !reuseImages)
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
                    if (!reuseImages) RememberImages(sources);     // giữ bản sao để xem mẫu lại sau nét tẩy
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
                if (previousRun != null && previousRun != run) previousRun.Dispose();    // khung xem đã sang kết quả mới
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

                var (lines, suffix) = RunFinishText.Describe(fin);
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
        /// Đo vị trí vật theo FOV, dùng cho hiệu chuẩn tự động, chụp tại vị trí cố định và dạy vị trí chuẩn.
        /// Lập kế hoạch như chạy tay (GraphRunner.Plan): chỉ chụp camera mà bảng FOV gán cho FOV này,
        /// dùng file mẫu riêng của FOV đó, chạy thử (DryRun, không ghi PLC), rồi lấy Pose của node Find Shape
        /// NẰM TRÊN NHÁNH camera đó. Bảng FOV trống thì như cũ: chụp mọi camera, mọi nhánh.
        /// Trả null nếu không thấy vật. Ném InvalidOperationException nếu đang chạy, FOV chưa khai báo / đang tắt,
        /// nhánh không có Find Shape, hoặc Find Shape lỗi cấu hình/hệ thống.
        /// Không chạm vào bảng kết quả hay ảnh đang hiển thị.
        /// </summary>
        /// <param name="onMeasured">Nhận ảnh chụp + hình model tìm được của mỗi lần đo (để hiển thị); bên nhận sở hữu và phải Dispose. Null = không cần.</param>
        public async Task<Pose2D?> MeasurePoseAsync(int fov, CancellationToken ct, Action<MeasureSnapshot>? onMeasured = null)
        {
            if (IsRunning || IsAuto)
                throw new InvalidOperationException("Đồ thị đang chạy, chưa đo được lúc này.");

            IsRunning = true;
            _editor.IsLocked = true;
            try
            {
                // Logic đo ở Machine.Calibration.PoseMeasurer; ở đây chỉ khóa đồ thị trong lúc đo
                return await PoseMeasurer.MeasureAsync(
                    _editor.Model, fov, FovTable, _devices.CameraNames.FirstOrDefault(),
                    (onlyCamera, c) => GrabCamerasAsync(c, onlyCamera),
                    new UiLogger(PostLog), PostLog, ct, onMeasured);
            }
            finally
            {
                _editor.IsLocked = IsAuto;
                IsRunning = false;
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
            if (_autoCtl.IsRunning)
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

            // Tự động luôn chạy thật: tác động ra PLC / robot nên hỏi lại một lần
            if (!_dialogs.Confirm(
                    "Chạy TỰ ĐỘNG sẽ tác động ra thiết bị bên ngoài:\n" +
                    "đọc FOV, ghi độ bù, báo kết quả cho PLC, robot chạy theo.\n\n" +
                    "Bạn chắc chắn muốn bật?"))
                return;

            // Chụp lại cài đặt MỘT LẦN: lượt tự động chạy trên luồng nền, không đọc thuộc tính giao diện
            // (xử lý ảnh ở Machine.Run.AutoFrameProcessor; ở đây chỉ nối phần hiển thị)
            var proc = new AutoFrameProcessor(
                _runner,
                _editor.Model,
                FovTable,
                _devices.CameraNames.FirstOrDefault(),
                SaveResults ? SaveFolder : null,
                new UiLogger(PostLog),
                PostLog,
                OnNodeFinished);
            // Xóa màu node và bảng kết quả của lượt trước. Cùng hàng đợi Post với OnNodeFinished nên luôn chạy trước.
            proc.Starting += fov => _ui.Post(_ =>
            {
                Results.Clear();
                _editor.ResetRunState();
                StatusText = $"Tự động: đang xử lý FOV {fov}...";
            }, null);
            // Giao kết quả cho giao diện hiển thị; giao diện giữ và giải phóng khi có lượt mới
            proc.Finished += (run, status) =>
            {
                if (run != null) _ui.Post(_ => ShowAutoRun(run, status), null);
                else PostStatus(status);
            };
            proc.OkCodes += codes => _ui.Post(_ =>
            {
                if (FixtureRoot != null)
                    foreach (var code in codes) FixtureRoot.Jobs.Enqueue(code);
            }, null);
            _autoProc = proc;
            AutoNotice = "";

            // Kiểm tra PLC / bảng FOV / camera, đặt line trigger, bật VisionCycle và bắt tay robot – khuôn (Machine.Cycle.AutoController)
            string? error = _autoCtl.Start(FovTable, proc.ProcessAsync, CreateFixtureHandshake());
            if (error != null)
            {
                _autoProc = null;
                _dialogs.ShowError(error);
                return;
            }
            _editor.IsLocked = true;                // khóa đồ thị ngay: luồng nền đang đọc nó

            StatusText = $"Tự động (chạy thật): chờ hardware trigger – {string.Join(", ", _autoCtl.CameraNames)}";
            AppendLog($"--- Bật chạy tự động {DateTime.Now:HH:mm:ss} (hardware trigger, PLC {_autoCtl.PlcName}) ---");
        }

        /// <summary>
        /// Bắt tay robot – khuôn cho lượt tự động này (null nếu chưa nối danh sách thiết bị); Machine.Fixture.FixtureSystem tạo.
        /// Dừng vì lỗi thì AutoController báo qua Faulted.
        /// </summary>
        private FixtureHandshake? CreateFixtureHandshake() => FixtureRoot?.Fixtures.CreateHandshake(_dialogs.Confirm, PostLog);

        /// <summary>Tắt tự động: chờ lượt đang chạy xong (VisionCycle lo), tắt bắt tay khuôn. Gọi trên UI thread.</summary>
        private async Task StopAutoAsync(string message)
        {
            bool wasRunning = _autoCtl.IsRunning;

            if (wasRunning)
            {
                StatusText = "Đang tắt tự động (chờ lượt đang chạy xong)...";
                await _autoCtl.StopAsync();         // chờ lượt đang chạy (luồng nền) xong; gọi hai lần cũng không sao
            }
            var proc = _autoProc;
            if (proc != null)
            {
                proc.Close();                       // ảnh đến muộn (nếu có) trả Error, không chạy đồ thị
                StatusText = "Đang tắt tự động (chờ lưu ảnh lượt cuối)...";
                await proc.FlushAsync();            // lượt cuối lưu xong và đã giao kết quả rồi mới coi là tắt xong
            }
            _autoProc = null;

            IsAuto = false;
            AutoNotice = "";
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

        /// <summary>Chu kỳ tự động tự tắt vì lỗi (camera ngừng lấy ảnh, mất PLC...). Bắn từ luồng nền.</summary>
        private void OnCycleFaulted(string reason) => _ui.Post(async _ =>
        {
            await StopAutoAsync("Tự động DỪNG: " + reason);
            _dialogs.ShowError("Chế độ tự động đã dừng:\n" + reason);
        }, null);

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
                ClearDebug();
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

            BuildDebug(run, original);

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
            ClearDebug();
            _lastRun?.Dispose();
            _lastRun = null;
        }

        // ================= TAB DEBUG =================

        // Màu lần lượt cho từng node chạy tốt (node lỗi luôn vẽ đỏ, tâm / hướng vật luôn tím)
        private static readonly string[] DebugColors = { "green", "cyan", "yellow", "orange", "blue", "spring green" };

        /// <summary>
        /// Dựng hình cho tab Debug từ lượt chạy: ảnh nền = ảnh gốc của lượt; vẽ chồng viền / vùng của MỌI node đã chạy
        /// (bỏ node ngoài nhánh), dấu + ở tâm và mũi tên hướng của mỗi vật tìm được (cổng Pose), nhãn OK / NG to ở góc trên trái.
        /// Chỉ gọi trên UI thread. Cùng một lượt thì không dựng lại (đổi node đang chọn không ảnh hưởng tab này).
        /// </summary>
        private void BuildDebug(GraphRunResult run, HImage? background)
        {
            if (ReferenceEquals(_debugFor, run)) return;
            ClearDebug();
            _debugFor = run;
            if (background == null) return;

            var graph = _editor.Model;
            var overlays = new List<HObject>();
            var colors = new List<string>();
            var texts = new List<OverlayText>();

            background.GetImageSize(out int width, out int _);
            double arrowLen = Math.Max(40, width * 0.06);       // độ dài mũi tên hướng: 6% bề ngang ảnh
            int colorIndex = 0;
            var failed = new List<string>();

            foreach (var node in graph.GetTopologicalOrder())
            {
                if (!run.Nodes.TryGetValue(node.Id, out var nr) || nr.OffBranch) continue;   // node ngoài nhánh: không vẽ
                if (nr.Status != NodeStatus.Ok || nr.Result is not { Success: true })
                    failed.Add($"{node.ToolName}: {nr.Message}");
                if (nr.Result == null) continue;

                var result = nr.Result;
                string color = result.Success ? DebugColors[colorIndex++ % DebugColors.Length] : "red";

                // Viền / vùng do node đưa ra để hiển thị (ảnh thì bỏ, vì ảnh đã là nền)
                foreach (var obj in result.DisplayObjects)
                {
                    if (obj == null || obj is HImage || !obj.IsInitialized()) continue;
                    overlays.Add(obj);
                    colors.Add(color);
                }

                // Vật tìm được (cổng ra Pose): dấu + ở tâm, mũi tên theo hướng góc, chữ tọa độ.
                // Có cả Reference (tâm model lúc học mẫu): vẽ tâm model trước (nằm dưới) + đoạn nối + độ lệch để so trực quan.
                if (result.Success && result.All.TryGetValue("Pose", out var value) && value is Pose2D pose && pose.IsFinite)
                {
                    if (result.All.TryGetValue("Reference", out var refValue) && refValue is Pose2D reference && reference.IsFinite)
                        AddReferenceMarks(pose, reference, arrowLen, overlays, colors, texts);
                    AddPoseMarks(node.ToolName, pose, arrowLen, overlays, colors, texts);
                }
            }

            // Nhãn kết luận to ở góc trên trái (cùng luật kết luận với lúc báo PLC)
            var (verdict, message) = CycleRecordBuilder.Evaluate(graph, run);
            string verdictColor = verdict switch { RunVerdict.Ok => "green", RunVerdict.Ng => "red", _ => "orange" };
            texts.Insert(0, new OverlayText(verdict.ToString().ToUpperInvariant(), 10, 10, verdictColor, Size: 32, InWindow: true));
            if (verdict != RunVerdict.Ok && !string.IsNullOrWhiteSpace(message))
                texts.Insert(1, new OverlayText(message, 70, 10, verdictColor, Size: 12, InWindow: true));

            string caption = failed.Count == 0
                ? $"{verdict.ToString().ToUpperInvariant()} – mọi node chạy tốt"
                : $"{verdict.ToString().ToUpperInvariant()} – {failed.Count} node không thành công: {string.Join(" | ", failed)}";
            DebugDisplay = new ImageDisplay(background, overlays, caption, colors, texts);
        }

        /// <summary>Thêm dấu + ở tâm vật, mũi tên chỉ hướng góc và dòng chữ tọa độ (pixel) cho một tư thế vật.</summary>
        private void AddPoseMarks(string name, Pose2D pose, double arrowLen,
                                  List<HObject> overlays, List<string> colors, List<OverlayText> texts)
        {
            const string color = "magenta";
            try
            {
                var (cross, arrow) = HalconHelper.GenPoseMarks(pose.Row, pose.Column, pose.AngleDeg, arrowLen);
                _debugOwned.Add(cross);
                overlays.Add(cross);
                colors.Add(color);

                _debugOwned.Add(arrow);
                overlays.Add(arrow);
                colors.Add(color);
            }
            catch (HalconException)
            {
                // Không dựng được hình (hiếm): bỏ qua dấu, vẫn ghi chữ
            }

            texts.Add(new OverlayText($"{name}: hàng {pose.Row:F1}, cột {pose.Column:F1}, góc {pose.AngleDeg:F2}°",
                                      pose.Row + arrowLen * 0.6, pose.Column + arrowLen * 0.6, color));
        }

        /// <summary>
        /// Tâm model (tư thế vật lúc học mẫu): dấu + và mũi tên xanh dương nhạt, đoạn nối vàng từ tâm model tới tâm hiện tại,
        /// và dòng chữ độ lệch (pixel, độ) để so trực quan. Gắp đúng như lúc dạy thì hai dấu trùng nhau.
        /// </summary>
        private void AddReferenceMarks(Pose2D pose, Pose2D reference, double arrowLen,
                                       List<HObject> overlays, List<string> colors, List<OverlayText> texts)
        {
            const string refColor = "#7fc8ff";          // xanh dương nhạt (mã màu: tên màu Halcon khác nhau theo phiên bản)
            double dRow = pose.Row - reference.Row;
            double dCol = pose.Column - reference.Column;
            double dist = Math.Sqrt(dRow * dRow + dCol * dCol);
            double dAngle = Pose2D.NormalizeAngle(pose.AngleDeg - reference.AngleDeg);
            try
            {
                var (cross, arrow) = HalconHelper.GenPoseMarks(reference.Row, reference.Column, reference.AngleDeg, arrowLen);
                _debugOwned.Add(cross);
                overlays.Add(cross);
                colors.Add(refColor);

                _debugOwned.Add(arrow);
                overlays.Add(arrow);
                colors.Add(refColor);

                if (dist >= 0.5)      // lệch quá nhỏ thì đoạn nối chỉ là một chấm: bỏ
                {
                    var link = new HXLDCont(new HTuple(reference.Row, pose.Row), new HTuple(reference.Column, pose.Column));
                    _debugOwned.Add(link);
                    overlays.Add(link);
                    colors.Add("yellow");
                }
            }
            catch (HalconException)
            {
                // Không dựng được hình (hiếm): bỏ qua dấu, vẫn ghi chữ
            }

            texts.Add(new OverlayText($"tâm model: hàng {reference.Row:F1}, cột {reference.Column:F1}, góc {reference.AngleDeg:F2}°",
                                      reference.Row - arrowLen * 0.9, reference.Column + arrowLen * 0.6, refColor));
            texts.Add(new OverlayText($"lệch: Δhàng {dRow:+0.0;-0.0;0.0}  Δcột {dCol:+0.0;-0.0;0.0} px ({dist:F1} px)  Δgóc {dAngle:+0.00;-0.00;0.00}°",
                                      pose.Row + arrowLen * 1.0, pose.Column + arrowLen * 0.6, "yellow"));
        }

        /// <summary>Đặt tab Debug về trống RỒI mới giải phóng các hình tab này tự tạo.</summary>
        private void ClearDebug()
        {
            DebugDisplay = ImageDisplay.Empty;
            foreach (var obj in _debugOwned) obj.Dispose();
            _debugOwned.Clear();
            _debugFor = null;
        }

        // ================= LOG =================

        /// <summary>Gọi từ thread bất kỳ.</summary>
        private void PostLog(string message) => _ui.Post(_ => AppendLog(message), null);

        /// <summary>
        /// Chỉ gọi trên UI thread. Mỗi dòng có giờ ghi (HH:mm:ss.fff) ở đầu; dòng trống giữ nguyên.
        /// Giữ tối đa <see cref="MaxLogLines"/> dòng gần nhất, quá thì xóa dòng cũ nhất.
        /// </summary>
        private void AppendLog(string message)
        {
            _log.Enqueue(string.IsNullOrEmpty(message) ? "" : $"{DateTime.Now:HH:mm:ss.fff}  {message}");
            while (_log.Count > MaxLogLines) _log.Dequeue();
            OutputText = string.Join(Environment.NewLine, _log) + Environment.NewLine;
        }

        // ================= GIẢI PHÓNG =================

        public void Dispose()
        {
            // Cố tắt tự động (trả trigger camera). Tối đa 3 s: không treo lúc đóng app.
            _autoCtl.Stop(TimeSpan.FromSeconds(3));
            _cts?.Cancel();
            ClearDisplay();
            if (_lastImages != null) foreach (var image in _lastImages.Values) image.Dispose();
            _lastImages = null;
        }
    }
}