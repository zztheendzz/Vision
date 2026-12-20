using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using Vision.Core;
using Vision.Graph;

namespace UI.Properties
{
    /// <summary>
    /// Ô đường dẫn file (mẫu Find Shape, hiệu chuẩn Pixel→Robot / Pick / Place): gõ tay, chọn trong danh sách file có sẵn
    /// trong thư mục recipe, hoặc bấm "..." để chọn file. File nằm trong thư mục recipe thì lưu thành đường dẫn tương đối.
    /// Ảnh (Load Image, chỉ để chạy tay / debug): lưu đường dẫn ĐẦY ĐỦ (Load Image đọc thẳng file, không tính theo recipe);
    /// danh sách gợi ý là các ảnh cùng thư mục với file đang chọn, để đổi nhanh sang ảnh khác.
    /// </summary>
    public sealed partial class FilePathParameterViewModel : ParameterViewModel
    {
        private readonly string _subDir;
        private readonly string _pattern;
        private readonly string _template;      // gợi ý chung cho nhiều FOV
        private readonly string _filter;
        private readonly bool _image;           // Load Image: đường dẫn đầy đủ, gợi ý ảnh cùng thư mục
        private string _text;

        private const int MaxImageChoices = 300;
        private static readonly string[] ImageExtensions = { ".bmp", ".png", ".jpg", ".jpeg", ".tif", ".tiff" };

        /// <summary>Chú thích của ô nhập.</summary>
        public string InputToolTip => _image
            ? "Chọn ảnh cùng thư mục với ảnh đang chọn, hoặc bấm ... để chọn file"
            : "Chọn file có sẵn trong thư mục recipe, hoặc gõ đường dẫn ({FOV} = số FOV)";

        /// <summary>Gợi ý: mẫu chung có {FOV} + các file đang có trong thư mục recipe.</summary>
        public ObservableCollection<string> Choices { get; } = new();

        public string Text
        {
            get => _text;
            set
            {
                if (SetProperty(ref _text, value ?? ""))
                {
                    TrySetValue(_text);
                    OnPropertyChanged(nameof(Hint));
                }
            }
        }

        /// <summary>Đường dẫn đầy đủ sẽ dùng (FOV thay bằng 1 để xem), và file đã có hay chưa.</summary>
        public string Hint
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_text)) return "";
                if (_image) return File.Exists(_text) ? "" : "→ chưa có file: " + _text;
                string sample = _text.Replace("{FOV}", "1", StringComparison.OrdinalIgnoreCase);
                if (!RecipeData.TryResolve(sample, forWrite: false, out string full, out string? error)) return error ?? "";
                string fovNote = sample != _text ? " (ví dụ FOV 1)" : "";
                return (File.Exists(full) ? "→ " : "→ chưa có file: ") + full + fovNote;
            }
        }

        public FilePathParameterViewModel(VisionNode node, ParamDef definition) : base(node, definition)
        {
            _image = definition.ChoicesKey == ParamChoices.ImageFiles;
            bool model = definition.ChoicesKey == ParamChoices.ModelFiles;
            _subDir = model ? RecipeData.ModelsDir : RecipeData.CalibDir;
            _pattern = model ? "*.shm" : "*.json";
            _template = model ? @"models\fov{FOV}.shm" : @"calib\fov{FOV}.json";
            _filter = _image ? "Ảnh (*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff)|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff|Tất cả|*.*"
                    : model ? "Mẫu Find Shape (*.shm)|*.shm|Tất cả|*.*"
                    : "Hiệu chuẩn (*.json)|*.json|Tất cả|*.*";
            _text = Read();
            RefreshChoices();
        }

        public override void Reload()
        {
            SetProperty(ref _text, Read(), nameof(Text));      // gán trường: không ghi ngược vào node
            ErrorMessage = "";
            RefreshChoices();
            OnPropertyChanged(nameof(Hint));
        }

        /// <summary>Đọc lại danh sách file trong thư mục recipe (gọi khi mở danh sách).</summary>
        [RelayCommand]
        private void RefreshChoices()
        {
            if (_image)
            {
                RefreshImageChoices();
                return;
            }

            var list = new List<string> { _template };
            foreach (string f in RecipeData.ListFiles(_subDir, _pattern))
                if (!f.EndsWith(".ref.json", StringComparison.OrdinalIgnoreCase)           // file tư thế đi kèm mẫu, không phải calib
                    && !list.Contains(f, StringComparer.OrdinalIgnoreCase))
                    list.Add(f);
            if (_text.Length > 0 && !list.Contains(_text, StringComparer.OrdinalIgnoreCase)) list.Add(_text);

            Choices.Clear();
            foreach (string c in list) Choices.Add(c);
        }

        /// <summary>Chọn file bằng hộp thoại; file trong thư mục recipe lưu thành đường dẫn tương đối.</summary>
        [RelayCommand]
        private void Browse()
        {
            var dialog = new OpenFileDialog { Title = $"Chọn file cho {Name}", Filter = _filter };
            string? folder = _image
                ? CurrentFolder()
                : RecipeData.Root == null ? null : Path.Combine(RecipeData.Root, _subDir);
            if (folder != null && Directory.Exists(folder)) dialog.InitialDirectory = folder;
            if (dialog.ShowDialog() != true) return;

            Text = _image ? dialog.FileName : RecipeData.MakeRelative(dialog.FileName);
            RefreshChoices();
        }

        /// <summary>Thư mục của ảnh đang chọn (null nếu chưa chọn hoặc thư mục không còn).</summary>
        private string? CurrentFolder()
        {
            try
            {
                string? dir = string.IsNullOrWhiteSpace(_text) ? null : Path.GetDirectoryName(_text.Trim());
                return dir != null && Directory.Exists(dir) ? dir : null;
            }
            catch (ArgumentException) { return null; }      // đường dẫn gõ dở có ký tự lạ
        }

        /// <summary>Gợi ý: các ảnh cùng thư mục với ảnh đang chọn (tên sắp xếp), tối đa MaxImageChoices file.</summary>
        private void RefreshImageChoices()
        {
            var list = new List<string>();
            string? folder = CurrentFolder();
            if (folder != null)
            {
                try
                {
                    list.AddRange(Directory.EnumerateFiles(folder)
                        .Where(f => ImageExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .Take(MaxImageChoices));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Không đọc được thư mục: chỉ giữ đường dẫn đang có
                }
            }
            if (_text.Length > 0 && !list.Contains(_text, StringComparer.OrdinalIgnoreCase)) list.Insert(0, _text);

            Choices.Clear();
            foreach (string c in list) Choices.Add(c);
        }

        private string Read() => Convert.ToString(Node.Parameters[Name], CultureInfo.InvariantCulture) ?? "";
    }
}
