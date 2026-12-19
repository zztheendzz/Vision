
using Communication.Common;
using HalconDotNet;
using System;
using System.Collections.Generic;
using System.Text;

namespace Communication.Camera
{
    /// <summary>
    /// Những gì luồng máy (Machine) cần ở một camera. Không hơn.
    /// HalconCamera implement interface này; sau này camera giả (test) hoặc SDK Hik cũng chỉ cần implement nó.
    /// </summary>
    public interface ICameraDriver : IDeviceLink
    {
        /// <summary>
        /// Có ảnh mới. MỖI người nghe nhận một bản sao RIÊNG và PHẢI tự Dispose bản của mình
        /// (kể cả khi bỏ ảnh đó), nếu không sẽ rò bộ nhớ Halcon.
        /// </summary>
        event EventHandler<HObject> OnImageGrabbed;
        /// <summary>Chân đầu vào trên camera dùng cho hardware trigger (vd "Line0"). Mỗi camera một chân riêng.</summary>
        string HardwareLine { get; }
        /// <summary>Acquisition đang chạy (vòng lấy ảnh đang chờ khung).</summary>
        bool IsGrabbing { get; }

        /// <summary>Chế độ trigger đang áp: xem CameraTriggerModes.</summary>
        string TriggerMode { get; }

        /// <summary>Lý do lỗi gần nhất (dùng khi SetTriggerMode trả về false).</summary>
        string LastError { get; }

        /// <summary>Đổi chế độ trigger. false = không đổi được, xem LastError.</summary>
        bool SetTriggerMode(string mode);

        /// <summary>Bắt đầu chụp liên tục (ảnh về qua sự kiện).</summary>
        void StartGrabbing();
        /// <summary>Dừng chụp liên tục.</summary>
        void StopGrabbing();
    }
}
