
using Communication.Common;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;

namespace Communication.Plc
{
    /// <summary>
    /// Bọc một PLC để ghi nhật ký giao tiếp: mọi lần GHI đều được ghi; ĐỌC chỉ ghi lần đầu và khi giá trị đổi
    /// (app đọc bit yêu cầu chụp mỗi vài chục ms, ghi hết sẽ ngập). Lỗi luôn được ghi.
    /// </summary>
    public sealed class TracingPlcDriver : IPlcDriver, IProbeable
    {
        private readonly IPlcDriver _inner;
        private readonly string _name;
        private readonly ConcurrentDictionary<string, string> _lastRead = new();

        /// <summary>Bọc một PLC thật để ghi nhật ký mọi lần đọc/ghi (tên PLC hiện trong log).</summary>
        public TracingPlcDriver(IPlcDriver inner, string name)
        {
            _inner = inner;
            _name = name;
        }

        public bool IsConnected => _inner.IsConnected;
        public string Description => _inner.Description;
        /// <summary>Kết nối PLC thật bên trong.</summary>
        public Task ConnectAsync(CancellationToken ct = default) => _inner.ConnectAsync(ct);

        /// <summary>Ngắt kết nối và quên các giá trị đã đọc (lần nối sau ghi log lại từ đầu).</summary>
        public void Disconnect()
        {
            _lastRead.Clear();
            _inner.Disconnect();
        }

        /// <summary>Giải phóng PLC thật bên trong.</summary>
        public void Dispose() => _inner.Dispose();

        /// <summary>Hỏi thăm PLC thật (nếu nó hỗ trợ); không hỗ trợ thì bỏ qua.</summary>
        public Task<string?> ProbeAsync(CancellationToken ct = default)
            => _inner is IProbeable p ? p.ProbeAsync(ct) : Task.FromResult<string?>(null);

        /// <summary>Đọc bit; chỉ ghi log khi giá trị đổi so với lần đọc trước (tránh log tràn). Lỗi thì ghi log rồi ném tiếp.</summary>
        public async Task<bool> ReadBitAsync(string address, CancellationToken ct = default)
        {
            try
            {
                bool value = await _inner.ReadBitAsync(address, ct).ConfigureAwait(false);
                NoteRead(address, value ? "1" : "0");
                return value;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Error("đọc bit " + PlcAddressNames.Describe(address), ex); throw; }
        }

        /// <summary>Đọc thanh ghi; chỉ ghi log khi giá trị đổi. Lỗi thì ghi log rồi ném tiếp.</summary>
        public async Task<short> ReadWordAsync(string address, CancellationToken ct = default)
        {
            try
            {
                short value = await _inner.ReadWordAsync(address, ct).ConfigureAwait(false);
                NoteRead(address, value.ToString());
                return value;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Error("đọc thanh ghi " + PlcAddressNames.Describe(address), ex); throw; }
        }

        /// <summary>Ghi bit và ghi log "GHI". Lỗi thì ghi log rồi ném tiếp.</summary>
        public async Task WriteBitAsync(string address, bool value, CancellationToken ct = default)
        {
            try
            {
                await _inner.WriteBitAsync(address, value, ct).ConfigureAwait(false);
                CommTrace.Write(_name, "GHI", $"{PlcAddressNames.Describe(address)} = {(value ? 1 : 0)}");
                _lastRead[address] = value ? "1" : "0";
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Error($"ghi bit {PlcAddressNames.Describe(address)} = {(value ? 1 : 0)}", ex); throw; }
        }

        /// <summary>Ghi thanh ghi và ghi log "GHI". Lỗi thì ghi log rồi ném tiếp.</summary>
        public async Task WriteWordAsync(string address, int value, CancellationToken ct = default)
        {
            try
            {
                await _inner.WriteWordAsync(address, value, ct).ConfigureAwait(false);
                CommTrace.Write(_name, "GHI", $"{PlcAddressNames.Describe(address)} = {value}");
                _lastRead[address] = value.ToString();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Error($"ghi thanh ghi {PlcAddressNames.Describe(address)} = {value}", ex); throw; }
        }

        /// <summary>Ghi log một lần đọc, nhưng chỉ khi giá trị khác lần trước (kèm giá trị cũ → mới).</summary>
        private void NoteRead(string address, string value)
        {
            if (_lastRead.TryGetValue(address, out var old) && old == value) return;
            _lastRead[address] = value;
            string shown = PlcAddressNames.Describe(address);
            CommTrace.Write(_name, "ĐỌC", old == null ? $"{shown} = {value}" : $"{shown} = {value} (trước đó {old})");
        }

        /// <summary>Ghi log lỗi đọc/ghi PLC.</summary>
        private void Error(string what, Exception ex) => CommTrace.Write(_name, "LỖI", $"{what}: {ex.Message}");
    }
}
