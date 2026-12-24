
using Communication.Common.Config;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Machine.Fov;
using System.IO;
using System.Text;
using UI.Common;
using Vision.Calibration;
using Vision.Core;
using Vision.Graph;
using Vision.Project;
using Machine.Calibration;
using Machine.Cycle;
using Machine.Records;
using UI.Devices;
using UI.Devices.Camera;
using UI.Devices.Fixture;
using UI.Devices.Plc;
using UI.Devices.Robot;
using UI.Graph;
using UI.Roi;
using UI.Calibration;
using UI.Run;
using UI.Properties;
using UI.Toolbox;
using UI.Fov;

namespace UI.Main
{
    /// <summary>Gom các ViewModel và nối chúng với nhau.</summary>
    public partial class MainViewModel : ViewModelBase, IDisposable
    {
        private const string RecipeFilter = "Recipe (*.vgraph)|*.vgraph|JSON|*.json|Tất cả|*.*";
        private readonly IDialogService _dialogs;

        private string? _recipePath;
        private bool _isDirty;

        /// <summary>Tiêu đề cửa sổ: tên file, dấu * nếu có thay đổi chưa lưu.</summary>
        [ObservableProperty] private string _title = "Vision Graph";

        /// <summary>
        /// Đã nhập đúng mật khẩu cài đặt. false (lúc mở app): ẩn tab Graph / Debug, khóa recipe, học mẫu và các cửa sổ cấu hình.
        /// </summary>
        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(NewRecipeCommand))]
        [NotifyCanExecuteChangedFor(nameof(OpenRecipeCommand))]
        [NotifyCanExecuteChangedFor(nameof(SaveCurrentRecipeCommand))]
        [NotifyCanExecuteChangedFor(nameof(SaveRecipeAsCommand))]
        [NotifyCanExecuteChangedFor(nameof(CalibrateFromCsvCommand))]
        private bool _isUnlocked;

        private bool CanEditSettings() => IsUnlocked;

        public GraphEditorViewModel Editor { get; }
        public ToolboxViewModel Toolbox { get; }
        public PropertyPanelViewModel Properties { get; }

        /// <summary>Chạy thử đồ thị, hiển thị ảnh và kết quả.</summary>
        public FovTable FovTable { get; } = new();

        public RunViewModel Run { get; }

        /// <summary>Vẽ/chỉnh ROI của node đang chọn ngay trên ảnh.</summary>
        public RoiEditorViewModel Roi { get; }

        /// <summary>Danh sách thiết bị (robot, PLC, PC, scanner...) và trạng thái kết nối.</summary>
        public DeviceConfigViewModel Devices { get; }

        /// <summary>Hiệu chuẩn tự động bằng robot và chụp tại vị trí cố định.</summary>
        public AutoCalibrationViewModel AutoCal { get; }

        /// <summary>Bản đồ tín hiệu PLC của máy (địa chỉ bit / thanh ghi, sửa trên giao diện).</summary>
        public PlcMapViewModel PlcMap { get; }

        /// <summary>Màn Tự động: ô trạng thái từng khuôn + nút Reset, log, ảnh vừa xử lý.</summary>
        public UI.Run.AutoScreenViewModel Auto { get; }

        /// <summary>Tạo file hiệu chuẩn camera - robot từ file CSV các cặp điểm.</summary>
        public IRelayCommand CalibrateFromCsvCommand { get; }

        public MainViewModel(IDialogService dialogs)
        {
            _dialogs = dialogs;
            CalibrateFromCsvCommand = new RelayCommand(CalibrateFromCsv, CanEditSettings);

            Devices = new DeviceConfigViewModel(new DeviceConfigStore(), dialogs);
            Editor = new GraphEditorViewModel(BuildDemoGraph(), dialogs);
            Toolbox = new ToolboxViewModel();
            Properties = new PropertyPanelViewModel();
            FovTable.Load();
            var offsets = new OffsetDispatcher(Devices.Manager, () => PlcMap?.Map);     // ghi độ bù: dùng chung chạy tự động và chụp cố định
            Run = new RunViewModel(Editor, dialogs, offsets, Devices.Manager) { FixtureRoot = Devices, FovTable = FovTable };
            Roi = new RoiEditorViewModel(Editor, Properties);
            AutoCal = new AutoCalibrationViewModel(Devices.Manager, Run, dialogs, offsets);
            PlcMap = new PlcMapViewModel(Devices.Manager, dialogs);
            PlcMap.AttachDevices(Devices);          // địa chỉ PLC trong cấu hình thiết bị cũng sửa ở cửa sổ Bảng tín hiệu
            Auto = new UI.Run.AutoScreenViewModel(Devices.Fixtures, Run);     // màn Tự động: đọc khuôn + hàng đợi mã mỗi 500 ms

            // Nhật ký PLC ghi kèm tên bit / thanh ghi: "M311 [FOV 1 OK] = 1", "D600 [Thanh ghi FOV] = 2"
            Communication.Plc.PlcAddressNames.SetSource(() => Machine.Signals.PlcAddressBook.Build(Devices.Catalog, PlcMap.Map, FovTable));

            // Chọn node nào trên đồ thị thì bảng thuộc tính hiển thị tham số của node đó
            Editor.SelectedNodeChanged += (_, _) => Properties.Node = Editor.SelectedNode;

            // Sửa tham số, thêm/xóa node, nối dây... đều đánh dấu "chưa lưu"
            Editor.RunToNodeRequested += async (_, node) => await Run.RunToNodeAsync(node);
            Run.PreviewActiveChanged += (_, _) => Roi.PreviewActive = Run.PreviewActive;

            // Tẩy trên "Xem mẫu" kiểu Paint: mỗi nét tẩy / hoàn tác / làm lại → xem mẫu lại ngay trên cùng ảnh;
            // nét tẩy lúc đang xem mẫu lại thì giữ lại, chạy xong áp tiếp (rồi lại xem mẫu lại)
            Roi.SketchChanged += (_, _) => { if (Roi.PreviewActive) _ = Run.RefreshPreviewAsync(); };
            Run.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(RunViewModel.IsRunning) && !Run.IsRunning) Roi.FlushPendingSketch();
            };
            Properties.ParameterEdited += (_, _) => MarkDirty();
            Properties.DescriptionEdited += (_, _) => MarkDirty();
            Editor.Nodes.CollectionChanged += (_, _) => MarkDirty();
            Editor.Connections.CollectionChanged += (_, _) => MarkDirty();

            _isDirty = false;
            UpdateTitle();

            OpenLastRecipe();                       // mở lại recipe dùng lần trước (đồ thị, mẫu, calib, điểm dạy Pick / Place)
        }

        // ================= RECIPE (lưu / mở) =================

        /// <summary>File nhớ recipe dùng lần cuối: %AppData%\VisionGraph\last_recipe.txt.</summary>
        private static string LastRecipeFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "last_recipe.txt");

        private static void RememberRecipe(string? path)
        {
            if (path == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LastRecipeFile)!);
                File.WriteAllText(LastRecipeFile, Path.GetFullPath(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* không nhớ được: lần sau mở tay */ }
        }

        /// <summary>
        /// Mở lại recipe dùng lần trước khi mở app. Đồ thị, tham số (điểm dạy Pick / Place...) nằm trong recipe;
        /// mẫu và calib nạp theo đường dẫn (thư mục recipe / bảng FOV) ở lần chạy đầu. File thiếu thì báo ngay.
        /// </summary>
        private void OpenLastRecipe()
        {
            string? path;
            try { path = File.Exists(LastRecipeFile) ? File.ReadAllText(LastRecipeFile).Trim() : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { path = null; }
            if (string.IsNullOrEmpty(path)) return;
            if (!File.Exists(path))
            {
                _dialogs.ShowInfo($"Không thấy recipe dùng lần trước:\n{path}\n\nMở recipe khác bằng File > Mở.");
                return;
            }
            LoadRecipe(path);
        }

        /// <summary>Mở một file recipe; báo lưu ý khi mở và file mẫu / calib còn thiếu.</summary>
        private void LoadRecipe(string path)
        {
            try
            {
                var loaded = GraphSerializer.Load(path);       // đủ hoặc không: lỗi thì graph hiện tại không bị đụng
                ReplaceGraph(loaded.Graph, path);
                RememberRecipe(path);

                var notes = loaded.Warnings.ToList();
                var missing = RecipeFileCheck.FindMissing(Editor.Model, FovTable);
                if (missing.Count > 0)
                    notes.Add("Chưa có file mẫu / hiệu chuẩn (học mẫu hoặc hiệu chuẩn lại, hoặc chọn file ở bảng thuộc tính):\n   " +
                              string.Join("\n   ", missing.Take(20)) + (missing.Count > 20 ? $"\n   ... và {missing.Count - 20} file khác" : ""));
                if (notes.Count > 0)
                    _dialogs.ShowInfo($"Đã mở {Path.GetFileName(path)}, có lưu ý:\n - " + string.Join("\n - ", notes));
            }
            catch (RecipeException ex)
            {
                _dialogs.ShowError("Không mở được recipe:\n" + ex.Message);
            }
            catch (IOException ex)
            {
                _dialogs.ShowError("Không đọc được file: " + ex.Message);
            }
        }

        private void MarkDirty()
        {
            if (_isDirty) return;
            _isDirty = true;
            UpdateTitle();
        }

        private void UpdateTitle()
        {
            string name = _recipePath == null ? "Chưa đặt tên" : Path.GetFileName(_recipePath);
            Title = $"Vision Graph - {name}{(_isDirty ? " *" : "")}";
        }

        /// <summary>
        /// Có thay đổi chưa lưu thì hỏi Lưu / Không lưu / Hủy.
        /// Trả về false nếu người dùng Hủy hoặc việc lưu không xong (đừng làm gì tiếp).
        /// </summary>
        public bool ConfirmDiscardOrSave()
        {
            if (!_isDirty) return true;

            return _dialogs.ConfirmYesNoCancel("Recipe có thay đổi chưa lưu. Lưu lại trước khi tiếp tục?") switch
            {
                true => SaveRecipe(),
                false => true,
                null => false
            };
        }

        [RelayCommand(CanExecute = nameof(CanEditSettings))]
        private void NewRecipe()
        {
            if (Run.IsRunning) return;
            if (!ConfirmDiscardOrSave()) return;

            ReplaceGraph(new VisionGraph(), null);
        }

        [RelayCommand(CanExecute = nameof(CanEditSettings))]
        private void OpenRecipe()
        {
            if (Run.IsRunning) return;
            if (!ConfirmDiscardOrSave()) return;

            string? path = _dialogs.PickOpenFile("Mở recipe", RecipeFilter);
            if (path == null) return;
            LoadRecipe(path);
        }

        [RelayCommand(CanExecute = nameof(CanEditSettings))]
        private void SaveCurrentRecipe() => SaveRecipe();

        [RelayCommand(CanExecute = nameof(CanEditSettings))]
        private void SaveRecipeAs() => SaveRecipe(forcePrompt: true);

        private bool SaveRecipe(bool forcePrompt = false)
        {
            if (Run.IsRunning) return false;

            string? path = _recipePath;
            if (path == null || forcePrompt)
            {
                path = _dialogs.PickSaveFile("Lưu recipe", RecipeFilter, "recipe.vgraph");
                if (path == null) return false;
            }

            try
            {
                GraphSerializer.Save(Editor.Model, path, Path.GetFileNameWithoutExtension(path));

                // Lưu sang chỗ mới (Lưu thành...): chép thư mục dữ liệu (mẫu, calib) của recipe cũ theo
                if (_recipePath != null && !string.Equals(Path.GetFullPath(_recipePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                {
                    string? copyError = RecipeData.CopyData(_recipePath, path);
                    if (copyError != null)
                        _dialogs.ShowError($"Đã lưu recipe nhưng chưa chép được thư mục mẫu / calib sang chỗ mới: {copyError}");
                }

                _recipePath = path;
                RecipeData.SetRecipe(path);
                Directory.CreateDirectory(Path.Combine(RecipeData.Root!, RecipeData.ModelsDir));
                Directory.CreateDirectory(Path.Combine(RecipeData.Root!, RecipeData.CalibDir));
                RememberRecipe(path);
                _isDirty = false;
                UpdateTitle();
                Properties.ReloadValues();               // ô đường dẫn file: cập nhật thư mục recipe mới
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _dialogs.ShowError("Không lưu được: " + ex.Message);
                return false;
            }
        }

        private void ReplaceGraph(VisionGraph graph, string? path)
        {
            var old = Editor.Model;
            Properties.Node = null;
            Run.Reset();                       // bỏ ảnh/kết quả của graph cũ trước khi giải phóng nó
            Editor.Load(graph);
            old.Dispose();

            _recipePath = path;
            RecipeData.SetRecipe(path);              // đường dẫn tương đối (mẫu, calib) tính theo thư mục cạnh recipe này
            _isDirty = false;
            UpdateTitle();
        }

        private void CalibrateFromCsv()
        {
            string? csv = _dialogs.PickOpenFile(
                "Chọn file CSV các cặp điểm (pixelX, pixelY, robotX, robotY)",
                "CSV|*.csv;*.txt|Tất cả|*.*");
            if (csv == null) return;

            try
            {
                var points = CalibrationStore.ReadCsv(csv);
                var data = CalibrationStore.Create(points);

                string? target = _dialogs.PickSaveFile("Lưu file hiệu chuẩn (nên lưu vào thư mục calib của recipe)", "JSON|*.json", "fov1.json");
                if (target == null) return;
                CalibrationStore.Save(data, target);

                var affine = data.ToAffine();
                _dialogs.ShowInfo(
                    $"Đã lưu hiệu chuẩn từ {data.PointCount} điểm.\n" +
                    $"Sai số trung bình (RMS): {data.RmsMm:F3} mm\n" +
                    $"Sai số lớn nhất: {data.MaxErrorMm:F3} mm\n" +
                    $"Tỉ lệ: {affine.MillimetersPerPixel:F4} mm/pixel" +
                    (data.RmsMm > 0.5 ? "\n\nSai số khá lớn: kiểm tra lại các điểm đo hoặc thêm điểm." : ""));
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or IOException)
            {
                _dialogs.ShowError(ex.Message);
            }
        }

        private static VisionGraph BuildDemoGraph()
        {
            var g = new VisionGraph();
            // rẽ nhánh
            return g;
        }

        public void Dispose()
        {
            Run.Dispose();         // dừng lần chạy dở, giải phóng ảnh và kết quả
            Devices.Dispose();     // ngắt mọi kết nối
            Editor.Model.Dispose();
        }
    }
}
