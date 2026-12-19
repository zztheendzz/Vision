using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Machine.Calibration;
using Machine.Cycle;

namespace Machine.Records
{
    public enum HistoryAccessResult
    {
        /// <summary>Sai mật khẩu.</summary>
        Wrong,

        /// <summary>Mật khẩu giả: app báo "chưa hoàn thiện", không cho xem nội dung.</summary>
        Decoy,

        /// <summary>Mật khẩu thật: xem được lịch sử.</summary>
        Real
    }

    /// <summary>
    /// Hai mật khẩu xem lịch sử sản phẩm: mật khẩu thật mở nội dung, mật khẩu giả chỉ báo "chưa hoàn thiện".
    /// Lưu ở %AppData%/VisionGraph/history_access.json dưới dạng băm PBKDF2-SHA256 có muối, không lưu mật khẩu rõ.
    /// Lưu ý: chỉ chặn người xem trong app; file lịch sử trên đĩa không được mã hóa.
    /// </summary>
    public static class HistoryAccess
    {
        private const int Iterations = 100_000;

        private sealed class Data
        {
            public string Salt { get; set; } = "";
            public string Real { get; set; } = "";
            public string Decoy { get; set; } = "";
        }

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "history_access.json");

        /// <summary>Đọc file mật khẩu xem lịch sử; không có hoặc hỏng thì null.</summary>
        private static Data? Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath));
                return data is { Salt.Length: > 0, Real.Length: > 0, Decoy.Length: > 0 } ? data : null;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
        }

        /// <summary>Đã đặt mật khẩu chưa.</summary>
        public static bool IsConfigured => Load() != null;

        /// <summary>Kiểm tra mật khẩu đặt vào không hợp lệ. Trả về lỗi, hoặc null nếu dùng được.</summary>
        public static string? Validate(string real, string decoy)
        {
            if (real.Length < 4 || decoy.Length < 4) return "Mỗi mật khẩu cần ít nhất 4 ký tự.";
            if (real == decoy) return "Hai mật khẩu phải khác nhau.";
            return null;
        }

        /// <summary>Đặt (hoặc đổi) hai mật khẩu. Ném lỗi nếu không ghi được file.</summary>
        public static void Set(string real, string decoy)
        {
            string? error = Validate(real, decoy);
            if (error != null) throw new ArgumentException(error);

            byte[] salt = RandomNumberGenerator.GetBytes(16);
            var data = new Data
            {
                Salt = Convert.ToBase64String(salt),
                Real = Hash(real, salt),
                Decoy = Hash(decoy, salt)
            };
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }

        /// <summary>Kiểm tra mật khẩu xem lịch sử: đúng mật khẩu thật, mật khẩu phụ, hay sai.</summary>
        public static HistoryAccessResult Check(string password)
        {
            var data = Load();
            if (data == null || string.IsNullOrEmpty(password)) return HistoryAccessResult.Wrong;

            byte[] salt = Convert.FromBase64String(data.Salt);
            string hash = Hash(password, salt);
            bool real = Same(hash, data.Real);
            bool decoy = Same(hash, data.Decoy);
            return real ? HistoryAccessResult.Real : decoy ? HistoryAccessResult.Decoy : HistoryAccessResult.Wrong;
        }

        /// <summary>Băm mật khẩu kèm salt (PBKDF2) để so sánh, không lưu mật khẩu gốc.</summary>
        private static string Hash(string password, byte[] salt)
            => Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32));

        /// <summary>So hai chuỗi băm với thời gian cố định (chống dò mật khẩu theo thời gian).</summary>
        private static bool Same(string a, string b)
            => CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));
    }
}
