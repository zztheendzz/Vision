using Vision.Core;
using Vision.Graph;

namespace Machine.Fov
{
    /// <summary>
    /// Kiểm tra file mẫu (Find Shape) và file hiệu chuẩn (Pixel→Robot / Pick / Place) của recipe đang mở có đủ không,
    /// theo từng FOV đang bật trong bảng FOV (đường dẫn riêng của bảng FOV trước, không có thì đường dẫn trong node).
    /// Dùng khi mở recipe / mở lại app để báo sớm file thiếu, thay vì đợi lúc chạy mới lỗi.
    /// </summary>
    public static class RecipeFileCheck
    {
        /// <summary>Các dòng "FOV n – node: đường dẫn" của file chưa có. Rỗng = đủ.</summary>
        public static IReadOnlyList<string> FindMissing(VisionGraph graph, FovTable? table)
        {
            var missing = new List<string>();
            var fovs = table?.Entries.Where(e => e.Enabled).ToList() ?? new List<FovEntry>();

            foreach (var node in graph.Nodes)
            {
                string? key = node.Parameters.ContainsKey("ModelPath") ? "ModelPath"
                            : node.Parameters.ContainsKey("CalibrationPath") ? "CalibrationPath" : null;
                if (key == null) continue;
                string own = node.Parameters[key]?.ToString() ?? "";
                string label = string.IsNullOrWhiteSpace(node.Description) ? node.ToolName : node.Description.Trim();

                if (fovs.Count == 0)
                {
                    if (own.Contains("{FOV}", StringComparison.OrdinalIgnoreCase)) continue;   // chưa có bảng FOV: không biết số FOV
                    Check(own, $"{label}", missing);
                    continue;
                }

                foreach (var entry in fovs)
                {
                    var row = entry.Nodes.FirstOrDefault(n => n.NodeId == node.Id);
                    string over = key == "ModelPath" ? row?.ModelPath ?? "" : row?.CalibrationPath ?? "";
                    string path = (string.IsNullOrWhiteSpace(over) ? own : over)
                                  .Replace("{FOV}", entry.Fov.ToString(), StringComparison.OrdinalIgnoreCase);
                    Check(path, $"FOV {entry.Fov} – {label}", missing);
                }
            }
            return missing.Distinct().ToList();
        }

        /// <summary>Kiểm tra một đường dẫn file trong công thức: trống, sai hoặc file không tồn tại thì thêm vào danh sách thiếu.</summary>
        private static void Check(string path, string label, List<string> missing)
        {
            if (string.IsNullOrWhiteSpace(path)) { missing.Add($"{label}: chưa đặt đường dẫn"); return; }
            if (!RecipeData.TryResolve(path, forWrite: false, out string full, out string? error)) { missing.Add($"{label}: {error}"); return; }
            if (!File.Exists(full)) missing.Add($"{label}: {full}");
        }
    }
}
