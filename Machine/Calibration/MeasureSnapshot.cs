using HalconDotNet;
using Vision.Execution;
using Vision.Geometry;

namespace Machine.Calibration
{
    /// <summary>
    /// Kết quả MỘT lần đo để hiển thị: ảnh vừa chụp + hình do node Find Shape đưa ra (viền model tìm được, vùng tìm).
    /// SỞ HỮU ảnh và lượt chạy đồ thị (các hình vẽ chồng thuộc về lượt chạy đó): bên nhận phải Dispose khi không vẽ nữa.
    /// </summary>
    public sealed class MeasureSnapshot : IDisposable
    {
        private GraphRunResult? _run;      // giữ sống để Overlays còn dùng được
        private bool _disposed;

        public int Fov { get; }
        public string? Camera { get; }

        /// <summary>Bản sao ảnh vừa chụp (null nếu không lấy được).</summary>
        public HImage? Image { get; private set; }

        /// <summary>Hình của node Find Shape (theo thứ tự tool đưa ra: viền model trước, rồi vùng tìm). Thuộc về lượt chạy.</summary>
        public IReadOnlyList<HObject> Overlays { get; }

        /// <summary>Tư thế vật tìm được; null = không thấy / lỗi.</summary>
        public Pose2D? Pose { get; }

        /// <summary>Tên node Find Shape đã dùng (rỗng nếu chưa chọn được node).</summary>
        public string NodeLabel { get; }

        /// <summary>Trạng thái ngắn: "OK", "không thấy vật", hoặc lời báo lỗi.</summary>
        public string Message { get; }

        internal MeasureSnapshot(int fov, string? camera, HImage? image, GraphRunResult? run,
                                 IReadOnlyList<HObject> overlays, Pose2D? pose, string nodeLabel, string message)
        {
            Fov = fov;
            Camera = camera;
            Image = image;
            _run = run;
            Overlays = overlays;
            Pose = pose;
            NodeLabel = nodeLabel;
            Message = message;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _run?.Dispose();
            _run = null;
            Image?.Dispose();
            Image = null;
        }
    }
}
