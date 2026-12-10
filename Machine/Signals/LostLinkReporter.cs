using Communication.Common;
using Communication.Common.Config;

namespace Machine.Signals
{
    /// <summary>
    /// Báo mất kết nối thiết bị lên PLC bằng bit (1 = có thiết bị loại đó đang mất, 0 = bình thường).
    /// Mỗi PLC đang nối có địa chỉ riêng (ô RobotLostBit, CameraLostBit, ScannerLostBit, FixtureLostBit; trống = không báo).
    /// Chỉ ghi khi giá trị đổi; PLC vừa mất rồi nối lại thì ghi lại từ đầu. Trước đây nằm trong DeviceConfigViewModel.
    /// Gọi từ một luồng (giao diện, theo chu kỳ); gọi chồng khi lượt trước chưa xong thì bỏ qua.
    /// </summary>
    public sealed class LostLinkReporter
    {
        private static readonly (DeviceType Type, string Field)[] LostBits =
        {
            (DeviceType.Robot, "RobotLostBit"), (DeviceType.Camera, "CameraLostBit"),
            (DeviceType.Scanner, "ScannerLostBit"), (DeviceType.Fixture, "FixtureLostBit"),
        };

        private readonly DeviceManager _manager;
        private readonly Action<string, string, string> _log;
        private readonly Dictionary<string, bool> _written = new();   // "plcId|địa chỉ" → giá trị đã ghi
        private bool _busy;

        /// <param name="log">(nguồn, loại, nội dung).</param>
        public LostLinkReporter(DeviceManager manager, Action<string, string, string> log)
        {
            _manager = manager;
            _log = log;
        }

        /// <param name="lostTypes">Các loại thiết bị đang có ít nhất một thiết bị Bật mà mất kết nối.</param>
        public async Task ReportAsync(IReadOnlyCollection<DeviceType> lostTypes)
        {
            if (_busy) return;
            _busy = true;
            try
            {
                var plcs = _manager.ConnectedPlcs();
                var plcIds = plcs.Select(p => p.Config.Id).ToHashSet();
                foreach (string key in _written.Keys.Where(k => !plcIds.Contains(Guid.Parse(k.Split('|')[0]))).ToList())
                    _written.Remove(key);                      // PLC vừa mất / nối lại: ghi lại từ đầu

                foreach (var (cfg, plc) in plcs)
                    foreach (var (type, field) in LostBits)
                    {
                        string address = cfg.GetString(field).Trim();
                        if (address.Length == 0) continue;
                        bool value = lostTypes.Contains(type);
                        string key = $"{cfg.Id}|{address}";
                        if (_written.TryGetValue(key, out bool last) && last == value) continue;
                        try
                        {
                            await plc.WriteBitAsync(address, value);
                            _written[key] = value;
                            _log(cfg.Name, "PLC", $"Báo mất kết nối {type}: {address} = {(value ? 1 : 0)}");
                        }
                        catch (Exception ex)
                        {
                            _log(cfg.Name, "LỖI", $"Không ghi được bit mất kết nối {address}: {ex.Message}");
                        }
                    }
            }
            finally { _busy = false; }
        }
    }
}
