using Communication.Common;
using HalconDotNet;

namespace Machine.Run
{
    /// <summary>
    /// Chụp ảnh MỚI từ các camera đang kết nối, song song, cho chạy tay / học mẫu / hiệu chuẩn.
    /// (Chạy tự động không dùng lớp này: ảnh đến từ hardware trigger qua VisionCycle.)
    ///
    /// Trả về từ điển tên thiết bị → ảnh; NGƯỜI GỌI sở hữu các ảnh và phải Dispose.
    /// Lỗi ở bất kỳ camera nào: giải phóng mọi ảnh đã lấy (kể cả ảnh về muộn) rồi ném lỗi, không rò rỉ.
    /// </summary>
    public sealed class CameraCapture
    {
        private readonly DeviceManager _devices;

        /// <summary>Tạo bộ chụp ảnh từ camera đang nối.</summary>
        public CameraCapture(DeviceManager devices) => _devices = devices;

        /// <param name="onlyCamera">Có tên (theo bảng FOV) thì chỉ chụp camera đó; rỗng / null = mọi camera đang nối.</param>
        /// <param name="discardFrames">
        /// 0 = lấy khung đầu tiên. Lớn hơn 0 (hiệu chuẩn, chụp cố định) = ảnh phải chụp SAU lúc gọi:
        /// bỏ ngần này khung cũ ở chế độ liên tục, xả khung còn sót ở chế độ Software.
        /// </param>
        /// <param name="timeoutMs">Thời gian chờ tối đa cho mỗi camera.</param>
        public async Task<Dictionary<string, HImage>> GrabAsync(
            string? onlyCamera, int discardFrames, CancellationToken ct, int timeoutMs = 3000)
        {
            var cameras = _devices.ConnectedCameras();
            if (cameras.Count == 0)
                throw new InvalidOperationException(
                    "Chưa có camera nào được kết nối. Mở Cấu hình kết nối, tab Camera, tick Bật rồi bấm Kết nối.");

            if (!string.IsNullOrWhiteSpace(onlyCamera))
            {
                // Theo FOV: chỉ chụp đúng camera được gán
                cameras = cameras
                    .Where(c => string.Equals(c.Config.Name, onlyCamera.Trim(), StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (cameras.Count == 0)
                    throw new InvalidOperationException(
                        $"Camera '{onlyCamera}' (theo bảng FOV) chưa kết nối hoặc không đúng tên thiết bị.");
            }

            var images = new Dictionary<string, HImage>();

            // Chụp song song tất cả camera
            var grabs = cameras
                .Select(c => (Name: c.Config.Name, Task: c.Camera.GrabNextAsync(timeoutMs, ct, discardFrames)))
                .ToList();

            try
            {
                foreach (var (name, task) in grabs)
                {
                    try
                    {
                        images[name] = await task.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new InvalidOperationException($"Không lấy được ảnh từ {name}: {ex.Message}", ex);
                    }
                }
                return images;
            }
            catch
            {
                foreach (var img in images.Values)
                    img.Dispose();

                // Camera còn đang chụp dở: ảnh về sau thì giải phóng luôn, không rò rỉ
                foreach (var (name, task) in grabs)
                {
                    if (images.ContainsKey(name)) continue;
                    _ = task.ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully) t.Result.Dispose();
                    }, TaskScheduler.Default);
                }
                throw;
            }
        }
    }
}
