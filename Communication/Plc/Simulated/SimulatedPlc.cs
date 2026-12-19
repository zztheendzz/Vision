

namespace Communication.Plc.Simulated
{
    /// <summary>PLC giả lập trong bộ nhớ, dùng khi chưa có PLC thật hoặc khi kiểm thử.</summary>
    public sealed class SimulatedPlc : IPlcDriver
    {
        private readonly Dictionary<string, int> _mem = new(StringComparer.OrdinalIgnoreCase);
        private bool _connected;

        public bool IsConnected => _connected;
        public string Description => "PLC giả lập";

        /// <summary>Giả lập: coi như đã nối, không làm gì thật.</summary>
        public Task ConnectAsync(CancellationToken ct = default) { _connected = true; return Task.CompletedTask; }
        /// <summary>Giả lập: coi như đã ngắt kết nối.</summary>
        public void Disconnect() => _connected = false;
        /// <summary>Giả lập: coi như đã ngắt kết nối.</summary>
        public void Dispose() => _connected = false;

        /// <summary>Chưa "nối" PLC giả lập thì báo lỗi, giống PLC thật.</summary>
        private void Require() { if (!_connected) throw new InvalidOperationException("PLC giả lập chưa kết nối."); }

        /// <summary>Đọc bit trong bộ nhớ giả lập (chưa ghi bao giờ thì là 0).</summary>
        public Task<bool> ReadBitAsync(string address, CancellationToken ct = default)
        { Require(); return Task.FromResult(_mem.GetValueOrDefault(address) != 0); }

        /// <summary>Ghi bit vào bộ nhớ giả lập.</summary>
        public Task WriteBitAsync(string address, bool value, CancellationToken ct = default)
        { Require(); _mem[address] = value ? 1 : 0; return Task.CompletedTask; }

        /// <summary>Đọc thanh ghi trong bộ nhớ giả lập (chưa ghi bao giờ thì là 0).</summary>
        public Task<short> ReadWordAsync(string address, CancellationToken ct = default)
        { Require(); return Task.FromResult((short)_mem.GetValueOrDefault(address)); }

        /// <summary>Ghi thanh ghi vào bộ nhớ giả lập.</summary>
        public Task WriteWordAsync(string address, int value, CancellationToken ct = default)
        { Require(); _mem[address] = value; return Task.CompletedTask; }
    }
}
