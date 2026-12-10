using Communication.Camera;
using Communication.Common;
using Communication.Common.Config;
using Communication.Common.Transport;
using Communication.Fixtures;
using Communication.Plc;
using Communication.Robot;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HalconDotNet;
using System.Collections.ObjectModel;
using System.Globalization;
using UI.Common;
using UI.Run;
using UI.Devices.Camera;
using UI.Devices.Fixture;


namespace UI.Devices
{
    /// <summary>Phần PLC của DeviceViewModel: đọc / ghi thử địa chỉ.</summary>
    public partial class DeviceViewModel
    {
        // ---------- PLC: đọc thử ----------

        [ObservableProperty] private string _readAddress = "M1";

        [RelayCommand]
        private async Task ReadBitAsync()
        {
            if (!TryGetPlc(out var plc, out string address)) return;
            try
            {
                bool value = await plc.ReadBitAsync(address);
                Message = $"Đọc bit {address} = {(value ? 1 : 0)}";
            }
            catch (Exception ex)
            {
                Message = $"Đọc bit {address} lỗi: {ex.Message}";
            }
        }

        [RelayCommand]
        private async Task ReadWordAsync()
        {
            if (!TryGetPlc(out var plc, out string address)) return;
            try
            {
                short value = await plc.ReadWordAsync(address);
                Message = $"Đọc thanh ghi {address} = {value}";
            }
            catch (Exception ex)
            {
                Message = $"Đọc thanh ghi {address} lỗi: {ex.Message}";
            }
        }

        [RelayCommand]
        private Task WriteBitOnAsync() => WriteSimulatedBitAsync(true);

        [RelayCommand]
        private Task WriteBitOffAsync() => WriteSimulatedBitAsync(false);

        // Chỉ cho ghi vào PLC giả lập: ghi vào PLC thật từ ô thử có thể làm máy chạy ngoài ý muốn
        private async Task WriteSimulatedBitAsync(bool value)
        {
            if (!IsSimulatedPlc) { Message = "Chỉ ghi thử được với PLC chế độ Simulated"; return; }
            if (!TryGetPlc(out var plc, out string address)) return;
            try
            {
                await plc.WriteBitAsync(address, value);
                Message = $"Đã ghi bit {address} = {(value ? 1 : 0)}";
            }
            catch (Exception ex)
            {
                Message = $"Ghi bit {address} lỗi: {ex.Message}";
            }
        }

        private bool TryGetPlc(out IPlcDriver plc, out string address)
        {
            plc = null!;
            address = (ReadAddress ?? "").Trim();

            if (_owner.Manager.GetLink(Id) is not IPlcDriver driver || !driver.IsConnected)
            {
                Message = "Chưa kết nối PLC";
                return false;
            }
            if (address.Length == 0)
            {
                Message = "Nhập địa chỉ cần đọc, ví dụ M1 hoặc D100";
                return false;
            }
            plc = driver;
            return true;
        }
    }
}
