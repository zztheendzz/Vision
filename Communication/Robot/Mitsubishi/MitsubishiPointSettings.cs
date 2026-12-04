
using Communication.Common.Config;
using System;
using System.Collections.Generic;
using System.Text;

namespace Communication.Robot.Mitsubishi
{
    /// <summary>Đọc cấu hình điểm của robot từ DeviceConfig (dùng chung cho robot thật và giả lập).</summary>
    public static class MitsubishiPointSettings
    {
        public static RobotPointSettings Read(DeviceConfig d)
        {

            string target = d.GetString("TargetPoint").Trim();

            string axis = d.GetString("RzAxis").Trim().ToUpperInvariant();
            string host = d.GetString("PacketHost").Trim();

            return new RobotPointSettings(
                target,
                axis is "A" or "B" ? axis[0] : 'C');
        }
    }
}
