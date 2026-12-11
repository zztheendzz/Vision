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
    /// </summary>
    public sealed partial class FilePathParameterViewModel : ParameterViewModel
    {
        private readonly string _subDir;
        private readonly string _pattern;
        private readonly string _template;      // gợi ý chung cho nhiều FOV
        private readonly string _filter;
        private string _text;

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
                string sample = _text.Replace("{FOV}", "1", StringComparison.OrdinalIgnoreCase);
                if (!RecipeData.TryResolve(sample, forWrite: false, out string full, out string? error)) return error ?? "";
                string fovNote = sample != _text ? " (ví dụ FOV 1)" : "";
                return (File.Exists(full) ? "→ " : "→ chưa có file: ") + full + fovNote;
            }
        }

        public FilePathParameterViewModel(VisionNode node, ParamDef definition) : base(node, definition)
        {
            bool model = definition.ChoicesKey == ParamChoices.ModelFiles;
            _subDir = model ? RecipeData.ModelsDir : RecipeData.CalibDir;
            _pattern = model ? "*.shm" : "*.json";
            _template = model ? @"models\fov{FOV}.shm" : @"calib\fov{FOV}.json";
            _filter = model ? "Mẫu Find Shape (*.shm)|*.shm|Tất cả|*.*" : "Hiệu chuẩn (*.json)|*.json|Tất cả|*.*";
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
            string? folder = RecipeData.Root == null ? null : Path.Combine(RecipeData.Root, _subDir);
            if (folder != null && Directory.Exists(folder)) dialog.InitialDirectory = folder;
            if (dialog.ShowDialog() != true) return;

            Text = RecipeData.MakeRelative(dialog.FileName);
            RefreshChoices();
        }

        private string Read() => Convert.ToString(Node.Parameters[Name], CultureInfo.InvariantCulture) ?? "";
    }
}
