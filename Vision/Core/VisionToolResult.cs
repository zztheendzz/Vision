using HalconDotNet;

namespace Vision.Core
{
    /// <summary>
    /// Kết quả một lần chạy của một tool. SỞ HỮU mọi IDisposable bên trong (Dispose cùng nhau).
    /// QUY ƯỚC: tool chỉ Add object do chính nó tạo ra. Muốn đưa object lấy từ input ra output
    /// thì phải Clone/CopyObj trước.
    /// </summary>
    public class VisionToolResult : IDisposable
    {
        private readonly Dictionary<string, object?> _data = new();
        private bool _disposed;

        public ResultStatus Status { get; }
        public string Message { get; }

        /// <summary>Chỉ Ok mới cho các node phía sau chạy tiếp.</summary>
        public bool Success => Status == ResultStatus.Ok;

        /// <summary>True nếu kết quả do chế độ chạy thử tạo ra, không phải tác động thật.</summary>
        public bool IsSimulated { get; private set; }

        public Dictionary<string, string> Values { get; } = new();
        public List<HObject> DisplayObjects { get; } = new();
        public IReadOnlyDictionary<string, object?> All => _data;

        /// <summary>Tạo kết quả với trạng thái và thông báo (dùng các hàm Ok / NoResult / ... bên dưới).</summary>
        private VisionToolResult(ResultStatus status, string message)
        {
            Status = status;
            Message = message;
        }

        /// <summary>Kết quả chạy tốt.</summary>
        public static VisionToolResult Ok(string message = "") => new(ResultStatus.Ok, message);
        /// <summary>Chạy được nhưng không có kết quả (vd không thấy vật, không đọc được mã) → lượt NG.</summary>
        public static VisionToolResult NoResult(string message = "") => new(ResultStatus.NoResult, message);
        /// <summary>Lỗi cấu hình (thiếu tham số, sai kiểu ảnh...) → lượt lỗi.</summary>
        public static VisionToolResult ConfigError(string message) => new(ResultStatus.ConfigError, message);
        /// <summary>Lỗi hệ thống (HALCON, file...) → lượt lỗi.</summary>
        public static VisionToolResult SystemError(string message) => new(ResultStatus.SystemError, message);

        /// <summary>Đánh dấu kết quả là giả lập (không phải đo thật).</summary>
        public VisionToolResult MarkSimulated() { IsSimulated = true; return this; }

        /// <summary>Thêm một giá trị đầu ra theo tên cổng (viết nối tiếp được).</summary>
        public VisionToolResult Add<T>(string key, T value) { _data[key] = value; return this; }
        /// <summary>Thêm một hình (region, contour...) để vẽ lên ảnh kết quả (viết nối tiếp được).</summary>
        public VisionToolResult AddDisplay(HObject obj) { DisplayObjects.Add(obj); return this; }

        /// <summary>Lấy giá trị đầu ra theo tên cổng, đúng kiểu T; không có thì false.</summary>
        public bool TryGet<T>(string key, out T value)
        {
            if (_data.TryGetValue(key, out var obj) && obj is T t) { value = t; return true; }
            value = default!;
            return false;
        }

        /// <summary>Lấy giá trị đầu ra bắt buộc; không có hoặc sai kiểu thì ném lỗi.</summary>
        public T Get<T>(string key)
        {
            if (!_data.TryGetValue(key, out var obj))
                throw new KeyNotFoundException($"Không có data '{key}'.");
            if (obj is not T t)
                throw new InvalidCastException(
                    $"Data '{key}' là {obj?.GetType().Name ?? "null"}, không phải {typeof(T).Name}.");
            return t;
        }

        /// <summary>Giải phóng các hình HALCON dùng để vẽ (chỉ một lần).</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var o in DisplayObjects) o?.Dispose();
            DisplayObjects.Clear();
            foreach (var v in _data.Values)
                if (v is IDisposable d) d.Dispose();
            _data.Clear();
        }
    }
}
