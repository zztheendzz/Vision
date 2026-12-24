using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace UI.Security
{
    /// <summary>
    /// Mật khẩu mở phần cài đặt (tab Graph, tab Debug, các cửa sổ cấu hình).
    /// Lưu ở %AppData%/VisionGraph/settings_access.json dưới dạng băm PBKDF2-SHA256 có muối, không lưu mật khẩu rõ.
    /// Quên mật khẩu: xóa file này rồi đặt lại. Chỉ chặn thao tác trong app, không bảo vệ các file cấu hình trên đĩa.
    /// </summary>
    public static class SettingsAccess
    {
        private const int Iterations = 100_000;

        private sealed class Data
        {
            public string Salt { get; set; } = "";
            public string Hash { get; set; } = "";
        }

        public static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "settings_access.json");

        /// <summary>
        /// Đã đặt mật khẩu chưa. Chỉ xét file có tồn tại: file hỏng vẫn tính là đã đặt (khóa), không cho đặt mật khẩu mới.
        /// </summary>
        public static bool IsConfigured => File.Exists(FilePath);

        /// <summary>Kiểm tra mật khẩu mới. Trả về lỗi, hoặc null nếu dùng được.</summary>
        public static string? Validate(string password, string confirm)
        {
            if (password.Length < 4) return "Mật khẩu cần ít nhất 4 ký tự.";
            if (password != confirm) return "Hai lần nhập không giống nhau.";
            return null;
        }

        /// <summary>Đặt (hoặc đổi) mật khẩu. Ném lỗi nếu không ghi được file.</summary>
        public static void Set(string password)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            var data = new Data { Salt = Convert.ToBase64String(salt), Hash = Convert.ToBase64String(Hash(password, salt)) };
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data));
        }

        /// <summary>Mật khẩu có đúng không. File hỏng hoặc không đọc được thì coi là sai.</summary>
        public static bool Check(string password)
        {
            try
            {
                var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath));
                if (data is not { Salt.Length: > 0, Hash.Length: > 0 }) return false;
                return CryptographicOperations.FixedTimeEquals(
                    Hash(password, Convert.FromBase64String(data.Salt)), Convert.FromBase64String(data.Hash));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or FormatException)
            {
                return false;
            }
        }

        private static byte[] Hash(string password, byte[] salt)
            => Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
    }
}
