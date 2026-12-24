using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace UI.Security
{
    /// <summary>
    /// Mật khẩu mở phần cài đặt (tab Graph, tab Debug, các cửa sổ cấu hình).
    /// Lưu ở %AppData%/VisionGraph/settings_access.json dưới dạng băm PBKDF2-SHA256 có muối, không lưu mật khẩu rõ.
    /// Ngoài mật khẩu tự đặt, mật khẩu mặc định <see cref="DefaultPassword"/> luôn dùng được (kể cả khi đã đổi hoặc quên mật khẩu). Chỉ chặn thao tác trong app, không bảo vệ các file cấu hình trên đĩa.
    /// </summary>
    public static class SettingsAccess
    {
        /// <summary>Mật khẩu mặc định, luôn mở được. Muốn đổi thì sửa ở đây rồi build lại.</summary>
        private const string DefaultPassword = "123";

        private const int Iterations = 100_000;

        private sealed class Data
        {
            public string Salt { get; set; } = "";
            public string Hash { get; set; } = "";
        }

        public static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "settings_access.json");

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

        /// <summary>Đúng mật khẩu mặc định hoặc mật khẩu tự đặt. Chưa đặt / file hỏng thì chỉ mật khẩu mặc định dùng được.</summary>
        public static bool Check(string password)
        {
            if (password == DefaultPassword) return true;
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
