using System;
using System.Collections.Generic;
using System.Text;

namespace Communication.Camera
{
    /// <summary>
    /// Tên các chế độ trigger, đúng với chữ HalconCamera đang dùng.
    /// Dùng hằng này thay cho gõ tay "Hardware" để gõ sai là báo lỗi lúc build.
    /// </summary>
    public static class CameraTriggerModes
    {
        public const string Continuous = "Liên tục";
        public const string Software = "Software";
        public const string Hardware = "Hardware";
    }
}
