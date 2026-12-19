using Communication.Common;
using Communication.Common.Config;

namespace Machine.Signals
{
    /// <summary>
    /// Quyền điều khiển robot giữa PLC và app: một bit trên PLC nguồn của robot (ô IoEnaBit, mặc định M305).
    /// 1 = PLC điều khiển robot, 0 = app điều khiển robot. Trống địa chỉ / không có PLC thì bỏ qua (cho qua).
    /// Trước đây nằm trong DeviceViewModel.Robot.
    /// </summary>
    public static class RobotAuthority
    {
        /// <summary>Địa chỉ bit trả quyền robot cho PLC (ô IoEnaBit, vd M305) của robot này.</summary>
        private static string Bit(DeviceConfig robot) => robot.GetString("IoEnaBit").Trim();

        /// <summary>
        /// Ghi bit quyền (false = app giữ quyền, true = trả PLC).
        /// Trả câu ghi chú để hiện (đã ghi gì / lỗi gì); null nếu không đặt bit hoặc không có PLC.
        /// </summary>
        public static async Task<string?> WriteAsync(DeviceManager devices, DeviceConfig robot, bool plcControls)
        {
            string bit = Bit(robot);
            var plc = devices.PlcFor(robot);
            if (bit.Length == 0 || plc == null) return null;
            try
            {
                await plc.WriteBitAsync(bit, plcControls);
                return $"bit quyền {bit} = {(plcControls ? 1 : 0)} ({(plcControls ? "PLC" : "app")} điều khiển)";
            }
            catch (Exception ex) { return $"không ghi được bit quyền {bit}: {ex.Message}"; }
        }

        /// <summary>
        /// Trước khi app điều khiển robot: PLC đang giữ quyền (bit = 1) thì không cho.
        /// null = cho phép (kể cả không có PLC / không đặt bit); ngược lại là lý do từ chối.
        /// </summary>
        public static async Task<string?> WhyAppCannotControlAsync(DeviceManager devices, DeviceConfig robot)
        {
            string bit = Bit(robot);
            var plc = devices.PlcFor(robot);
            if (bit.Length == 0 || plc == null) return null;
            try
            {
                if (!await plc.ReadBitAsync(bit)) return null;
                return $"PLC đang điều khiển robot ({bit} = 1). Bấm 'Chiếm quyền' để app điều khiển";
            }
            catch (Exception ex)
            {
                return $"Không đọc được bit quyền {bit}: {ex.Message}";
            }
        }
    }
}
