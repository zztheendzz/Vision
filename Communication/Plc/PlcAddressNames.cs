using System;
using System.Collections.Generic;

namespace Communication.Plc
{
    /// <summary>
    /// Sổ tên địa chỉ PLC cho nhật ký: "M301" → "M301 [Bit kết quả OK]". Tầng trên (app) đặt nguồn tên một lần lúc khởi động
    /// (lấy từ cấu hình thiết bị và Bảng tín hiệu); sổ tự dựng lại tối đa mỗi 2 giây nên sửa cấu hình là nhật ký đổi theo.
    /// Lỗi khi dựng sổ không bao giờ làm hỏng việc đọc / ghi PLC: chỉ giữ sổ cũ.
    /// </summary>
    public static class PlcAddressNames
    {
        private static readonly object Gate = new();
        private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(2);
        private static Func<IReadOnlyDictionary<string, string>>? _source;
        private static IReadOnlyDictionary<string, string> _names = new Dictionary<string, string>();
        private static DateTime _builtAt = DateTime.MinValue;

        /// <summary>Đặt nguồn tên: hàm trả về bảng địa chỉ (đã chuẩn hóa, ví dụ "M301") → tên.</summary>
        public static void SetSource(Func<IReadOnlyDictionary<string, string>> source)
        {
            lock (Gate)
            {
                _source = source;
                _builtAt = DateTime.MinValue;
            }
        }

        /// <summary>Tên của địa chỉ, hoặc null nếu không có trong cấu hình.</summary>
        public static string? NameOf(string address)
        {
            string key = PlcAddress.TryParse(address, out var a, out _) ? a.ToString() : (address ?? "").Trim().ToUpperInvariant();
            IReadOnlyDictionary<string, string> names;
            lock (Gate)
            {
                if (_source != null && DateTime.UtcNow - _builtAt > MaxAge)
                {
                    try { _names = _source(); }
                    catch { /* cấu hình đang sửa dở: dùng sổ cũ */ }
                    _builtAt = DateTime.UtcNow;
                }
                names = _names;
            }
            return names.TryGetValue(key, out var name) ? name : null;
        }

        /// <summary>"M301 [Bit kết quả OK]"; địa chỉ không có tên thì giữ nguyên.</summary>
        public static string Describe(string address)
        {
            string? name = NameOf(address);
            return name == null ? address : $"{address} [{name}]";
        }
    }
}
