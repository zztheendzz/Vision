using System;
using System.Collections.Generic;
using System.Text;

namespace Vision.Core
{
    /// <summary>
    /// Danh sách lựa chọn động cho tham số kiểu chuỗi (ParamDef.ChoicesKey). Nơi chứa dữ liệu (cấu hình thiết bị...) đăng ký
    /// một hàm trả về danh sách; bảng thuộc tính đọc lại mỗi lần chọn node nên luôn thấy tên mới.
    /// </summary>
    public static class ParamChoices
    {
        public const string Cameras = "Cameras";

        /// <summary>File mẫu Find Shape: ô chọn file (danh sách file .shm trong thư mục recipe + nút ...).</summary>
        public const string ModelFiles = "ModelFiles";

        /// <summary>File hiệu chuẩn (Pixel→Robot, Pick, Place): ô chọn file (.json trong thư mục recipe + nút ...).</summary>
        public const string CalibrationFiles = "CalibrationFiles";

        /// <summary>File ảnh (Load Image): ô chọn file (ảnh cùng thư mục với file đang chọn + nút ...), lưu đường dẫn đầy đủ.</summary>
        public const string ImageFiles = "ImageFiles";

        private static readonly Dictionary<string, Func<IReadOnlyList<string>>> Providers = new();

        /// <summary>Đăng ký nguồn danh sách lựa chọn cho một tham số (vd danh sách tên camera).</summary>
        public static void Register(string key, Func<IReadOnlyList<string>> provider)
        {
            lock (Providers) Providers[key] = provider;
        }

        /// <summary>Lấy danh sách lựa chọn của một tham số; chưa đăng ký hoặc lỗi thì danh sách rỗng.</summary>
        public static IReadOnlyList<string> Get(string key)
        {
            Func<IReadOnlyList<string>>? p;
            lock (Providers) Providers.TryGetValue(key, out p);
            try { return p?.Invoke() ?? Array.Empty<string>(); }
            catch { return Array.Empty<string>(); }
        }
    }
}
