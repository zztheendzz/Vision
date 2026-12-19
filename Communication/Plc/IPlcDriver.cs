using Communication.Common;

namespace Communication.Plc
{
    public interface IPlcDriver : IDeviceLink
    {
        /// <summary>Đọc một bit (vd M310). Trả true khi bit = 1.</summary>
        Task<bool> ReadBitAsync(string address, CancellationToken ct = default);
        /// <summary>Ghi một bit (true = 1, false = 0).</summary>
        Task WriteBitAsync(string address, bool value, CancellationToken ct = default);
        /// <summary>Đọc một thanh ghi 16 bit có dấu (vd D600).</summary>
        Task<short> ReadWordAsync(string address, CancellationToken ct = default);
        /// <summary>Ghi một thanh ghi 16 bit (giá trị phải trong khoảng -32768..32767).</summary>
        Task WriteWordAsync(string address, int value, CancellationToken ct = default);
    }
}
