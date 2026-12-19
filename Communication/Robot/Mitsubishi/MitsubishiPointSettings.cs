
using Communication.Common.Config;
using System;
using System.Collections.Generic;
using System.Text;

namespace Communication.Robot.Mitsubishi
{
    /// <summary>Đọc cấu hình điểm của robot từ DeviceConfig (dùng chung cho robot thật và giả lập).</summary>
    public static class MitsubishiPointSettings
    {
        /// <summary>Đọc cài đặt điểm robot từ cấu hình: trục xoay quanh Z là A, B hay C (mặc định C).</summary>
        public static RobotPointSettings Read(DeviceConfig d)
        {
            string axis = d.GetString("RzAxis").Trim().ToUpperInvariant();
            return new RobotPointSettings(axis is "A" or "B" ? axis[0] : 'C');
        }
    }
}
