using System.IO;

namespace Vision.Core
{
    /// <summary>
    /// Thư mục dữ liệu của recipe đang mở: nằm CẠNH file recipe, cùng tên.
    ///   D:\Recipe\SP_A.vgraph
    ///   D:\Recipe\SP_A\models\fov1.shm, fov1.shm.ref.json   (mẫu Find Shape)
    ///   D:\Recipe\SP_A\calib\fov1.json                       (hiệu chuẩn Pixel→Robot / Pick / Place)
    /// Đường dẫn TƯƠNG ĐỐI trong node và bảng FOV tính theo thư mục này (không theo thư mục chạy app nữa);
    /// đường dẫn tuyệt đối dùng như cũ. Chép cả thư mục recipe sang máy khác là mang theo đủ mẫu và calib.
    /// Recipe chưa lưu lần nào thì chưa có thư mục: đường dẫn tương đối báo lỗi "lưu recipe trước".
    /// </summary>
    public static class RecipeData
    {
        public const string ModelsDir = "models";
        public const string CalibDir = "calib";

        private static volatile string? _root;

        /// <summary>Thư mục dữ liệu của recipe đang mở; null = recipe chưa lưu.</summary>
        public static string? Root => _root;

        public static string? ModelsFolder => _root == null ? null : Path.Combine(_root, ModelsDir);
        public static string? CalibFolder => _root == null ? null : Path.Combine(_root, CalibDir);

        /// <summary>Thư mục dữ liệu của một file recipe: cùng thư mục, cùng tên (bỏ đuôi).</summary>
        public static string RootFor(string recipePath)
        {
            string full = Path.GetFullPath(recipePath);
            return Path.Combine(Path.GetDirectoryName(full) ?? "", Path.GetFileNameWithoutExtension(full));
        }

        /// <summary>Gọi khi mở / lưu / tạo mới recipe (null = recipe chưa lưu).</summary>
        public static void SetRecipe(string? recipePath) => _root = recipePath == null ? null : RootFor(recipePath);

        /// <summary>
        /// Đổi đường dẫn (đã thay {FOV}) thành đường dẫn đầy đủ.
        /// Tuyệt đối: giữ nguyên. Tương đối: tính theo thư mục recipe.
        /// Đọc (forWrite = false): file chưa có trong thư mục recipe nhưng còn ở chỗ cũ (tính theo thư mục chạy app, recipe làm
        /// trước bản này) thì dùng file cũ; học mẫu / hiệu chuẩn lại sẽ ghi vào thư mục recipe.
        /// </summary>
        public static bool TryResolve(string path, bool forWrite, out string full, out string? error)
        {
            error = null;
            full = path;
            if (string.IsNullOrWhiteSpace(path)) { error = "Chưa đặt đường dẫn file"; return false; }
            if (Path.IsPathRooted(path)) { full = Path.GetFullPath(path); return true; }

            string? root = _root;
            if (root == null)
            {
                error = $"Đường dẫn '{path}' là đường dẫn tương đối, tính theo thư mục recipe, nhưng recipe chưa lưu. " +
                        "Lưu recipe trước (File > Lưu), hoặc nhập đường dẫn đầy đủ (vd D:\\...).";
                return false;
            }

            full = Path.GetFullPath(Path.Combine(root, path));
            if (!forWrite && !File.Exists(full))
            {
                string legacy = Path.GetFullPath(path);                  // chỗ cũ: theo thư mục chạy app
                if (File.Exists(legacy)) full = legacy;
            }
            return true;
        }

        /// <summary>Đường dẫn nằm trong thư mục recipe thì đổi thành tương đối (để lưu vào node); không thì giữ đầy đủ.</summary>
        public static string MakeRelative(string fullPath)
        {
            string? root = _root;
            if (root == null) return fullPath;
            string rel = Path.GetRelativePath(root, Path.GetFullPath(fullPath));
            return rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel) ? fullPath : rel;
        }

        /// <summary>Các file trong một thư mục con của recipe (vd "models", "*.shm"), trả đường dẫn tương đối "models\fov1.shm".</summary>
        public static IReadOnlyList<string> ListFiles(string subDir, string pattern)
        {
            string? root = _root;
            if (root == null) return Array.Empty<string>();
            string dir = Path.Combine(root, subDir);
            try
            {
                if (!Directory.Exists(dir)) return Array.Empty<string>();
                return Directory.GetFiles(dir, pattern, SearchOption.AllDirectories)
                                .Select(f => Path.GetRelativePath(root, f))
                                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                                .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// Lưu recipe sang chỗ mới (Lưu thành...): chép thư mục dữ liệu cũ sang thư mục mới để mẫu / calib đi theo.
        /// Thư mục mới đã có thì không chép. Trả về lỗi (null = xong hoặc không cần chép).
        /// </summary>
        public static string? CopyData(string oldRecipePath, string newRecipePath)
        {
            string from = RootFor(oldRecipePath), to = RootFor(newRecipePath);
            if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(from) || Directory.Exists(to))
                return null;
            try
            {
                foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                {
                    string target = Path.Combine(to, Path.GetRelativePath(from, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, overwrite: false);
                }
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ex.Message;
            }
        }
    }
}
