using Communication.Common;
using Communication.Common.Config;
using Communication.Plc;

namespace Machine.Signals
{
    /// <summary>
    /// Chọn PLC chính của máy: MỘT chỗ dùng chung cho vòng vision (D600, bit chụp M310, bit OK / NG theo FOV), ghi độ bù (D80–D87),
    /// bắt tay robot – khuôn (M740, D642, bit có hàng M1001) và ghi độ bù khi chụp cố định.
    /// Trước đây vòng vision và bắt tay khuôn lấy PLC đầu tiên đang nối, còn ghi độ bù lấy "PLC nguồn" của robot:
    /// máy có 2 PLC thì có thể đọc FOV ở PLC này mà ghi độ bù sang PLC kia.
    ///
    /// Quy tắc: robot đầu tiên đang Bật có chọn "PLC nguồn" → dùng PLC đó (phải đang nối, không thì null).
    /// Không có robot / robot chưa chọn → PLC đầu tiên đang nối.
    /// </summary>
    public static class MachinePlc
    {
        /// <summary>Cấu hình robot dùng để chọn PLC và đọc cài đặt ghi độ bù (robot đầu tiên đang Bật).</summary>
        public static DeviceConfig? Robot(DeviceManager devices)
            => devices.RobotConfigs.FirstOrDefault(c => c.Enabled);

        /// <summary>PLC chính (cấu hình + driver), null nếu không có PLC phù hợp đang nối.</summary>
        public static (DeviceConfig Config, IPlcDriver Driver)? Find(DeviceManager devices)
        {
            var plcs = devices.ConnectedPlcs();
            var robot = Robot(devices);
            if (robot?.SourcePlcId is Guid id)
            {
                foreach (var p in plcs)
                    if (p.Config.Id == id) return p;
                return null;                       // robot đã chọn PLC nhưng PLC đó chưa nối: không lấy PLC khác thay
            }
            return plcs.Count > 0 ? plcs[0] : null;
        }

        /// <summary>Chỉ driver của PLC chính.</summary>
        public static IPlcDriver? Driver(DeviceManager devices) => Find(devices)?.Driver;

        /// <summary>Câu báo lỗi khi không có PLC chính.</summary>
        public static string MissingText(DeviceManager devices)
        {
            var robot = Robot(devices);
            return robot?.SourcePlcId != null
                ? $"PLC nguồn của robot '{robot.Name}' chưa kết nối."
                : "Chưa có PLC nào kết nối.";
        }
    }
}
