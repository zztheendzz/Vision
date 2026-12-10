using System.Text.Json;

namespace Machine.Calibration
{
    /// <summary>Vị trí chuẩn của vật cho chụp tại vị trí cố định (tư thế đo được khi dạy).</summary>
    public sealed record FixedShotReference(bool Taught, double X, double Y, double Rz);

    /// <summary>
    /// Lưu / đọc vị trí chuẩn ra file (%AppData%\VisionGraph\fixed_shot_reference.json). Trước đây nằm trong AutoCalibrationViewModel.
    /// </summary>
    public static class FixedShotReferenceStore
    {
        public static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "fixed_shot_reference.json");

        /// <summary>
        /// null = chưa có file, đọc lỗi, hoặc số không hợp lệ: coi như chưa dạy, buộc dạy lại
        /// (an toàn hơn dùng số cũ không chắc đúng).
        /// </summary>
        public static FixedShotReference? Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                var file = JsonSerializer.Deserialize<FixedShotReference>(File.ReadAllText(FilePath));
                if (file == null || !double.IsFinite(file.X) || !double.IsFinite(file.Y) || !double.IsFinite(file.Rz)) return null;
                return file;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        /// <summary>null = đã lưu; ngược lại là lý do lỗi.</summary>
        public static string? Save(FixedShotReference reference)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(reference));
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ex.Message;
            }
        }
    }
}
