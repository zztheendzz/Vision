using HalconDotNet;
using System;
using System.Collections.Generic;
using System.Text;
using UI.Calibration;
using UI.Devices;
using UI.Common;
using UI.Fov;
using UI.Main;

namespace UI.Run
{
    /// <summary>
    /// Thứ cần vẽ lên một khung xem ảnh: ảnh nền + các đối tượng vẽ chồng (vùng, đường viền...).
    /// KHÔNG sở hữu gì: ảnh và đối tượng thuộc về kết quả chạy (GraphRunResult) do RunViewModel giữ.
    /// Chỉ vẽ trong lúc kết quả đó còn sống; trước khi RunViewModel giải phóng kết quả, nó đặt lại về Empty.
    /// </summary>
    /// Colors: màu riêng cho từng đối tượng vẽ chồng (cùng thứ tự với Overlays); null = dùng bảng màu xoay vòng của khung xem.
    /// Texts: chữ vẽ lên ảnh (vd nhãn OK / NG, tọa độ vật); null = không có.
    public sealed record ImageDisplay(HImage? Image, IReadOnlyList<HObject> Overlays, string Caption,
                                      IReadOnlyList<string>? Colors = null, IReadOnlyList<OverlayText>? Texts = null)
    {
        public static readonly ImageDisplay Empty = new(null, Array.Empty<HObject>(), "");
    }

    /// <summary>
    /// Một dòng chữ vẽ lên khung xem ảnh.
    /// InWindow = true: Row / Column tính theo pixel của KHUNG (đứng yên khi phóng to, dùng cho nhãn OK / NG ở góc);
    /// false: tính theo pixel của ẢNH (chữ đi theo vật). Size: cỡ chữ (pixel màn hình).
    /// </summary>
    public sealed record OverlayText(string Text, double Row, double Column, string Color, int Size = 12, bool InWindow = false);
}
