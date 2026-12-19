using Communication.Common;
using System;
using System.Collections.Generic;
using System.Text;

namespace Communication.Robot
{
    /// <summary>Bọc một robot để ghi nhật ký giao tiếp: mỗi lệnh gửi cho robot và kết quả (nhận hay lỗi).</summary>
    public sealed class TracingRobotDriver : IRobotDriver
    {
        private readonly IRobotDriver _inner;
        private readonly string _name;

        /// <summary>Bọc một robot thật để ghi nhật ký mọi lệnh gửi đi và trả lời nhận về.</summary>
        public TracingRobotDriver(IRobotDriver inner, string name)
        {
            _inner = inner;
            _name = name;
        }

        public bool IsConnected => _inner.IsConnected;
        public string Description => _inner.Description;
        public bool HasControl => _inner.HasControl;
        public RobotPointSettings PointSettings => _inner.PointSettings;
        public string PointProgramName => _inner.PointProgramName;

        /// <summary>Kết nối robot thật bên trong.</summary>
        public Task ConnectAsync(CancellationToken ct = default) => _inner.ConnectAsync(ct);
        /// <summary>Ngắt kết nối robot thật bên trong.</summary>
        public void Disconnect() => _inner.Disconnect();
        /// <summary>Giải phóng robot thật bên trong.</summary>
        public void Dispose() => _inner.Dispose();

        /// <summary>Kiểm tra giới hạn độ bù (chuyển cho robot thật, không ghi log).</summary>
        public string? ValidateOffset(double dxMm, double dyMm, double drzDeg) => _inner.ValidateOffset(dxMm, dyMm, drzDeg);

        /// <summary>Chiếm quyền điều khiển, có ghi log.</summary>
        public Task<RobotReply> TakeControlAsync(bool stopAndReset, CancellationToken ct = default)
            => Trace($"chiếm quyền điều khiển (dừng và reset = {stopAndReset})", () => _inner.TakeControlAsync(stopAndReset, ct));

        /// <summary>Trả quyền điều khiển, có ghi log.</summary>
        public Task<RobotReply> ReleaseControlAsync(CancellationToken ct = default)
            => Trace("trả quyền điều khiển", () => _inner.ReleaseControlAsync(ct));

        /// <summary>Dừng và reset chương trình, có ghi log.</summary>
        public Task<RobotReply> StopAndResetAsync(CancellationToken ct = default)
            => Trace("dừng và reset chương trình", () => _inner.StopAndResetAsync(ct));

        /// <summary>Bật / tắt servo, có ghi log.</summary>
        public Task<RobotReply> SetServoAsync(bool on, CancellationToken ct = default)
            => Trace($"servo {(on ? "ON" : "OFF")}", () => _inner.SetServoAsync(on, ct));

        /// <summary>Di chuyển tương đối, có ghi log.</summary>
        public Task<RobotReply> MoveRelativeAsync(double dxMm, double dyMm, double dzMm, double drzDeg, CancellationToken ct = default)
            => Trace($"di chuyển tương đối dX {dxMm:0.###} dY {dyMm:0.###} dZ {dzMm:0.###} dRz {drzDeg:0.###}",
                     () => _inner.MoveRelativeAsync(dxMm, dyMm, dzMm, drzDeg, ct));

        /// <summary>Di chuyển tới điểm, có ghi log.</summary>
        public Task<RobotReply> MoveToAsync(RobotPoint target, bool linear, bool enforceDistanceLimit = true, CancellationToken ct = default)
            => Trace($"di chuyển tới {target} ({(linear ? "thẳng" : "khớp")})", () => _inner.MoveToAsync(target, linear, enforceDistanceLimit, ct));

        /// <summary>Đặt tốc độ, có ghi log.</summary>
        public Task<RobotReply> SetSpeedAsync(int percent, CancellationToken ct = default)
            => Trace($"tốc độ {percent}%", () => _inner.SetSpeedAsync(percent, ct));

        /// <summary>Ghi điểm, có ghi log.</summary>
        public Task<RobotReply> WritePointAsync(string name, RobotPoint point, CancellationToken ct = default)
            => Trace($"ghi điểm {name} = {point}", () => _inner.WritePointAsync(name, point, ct));

        /// <summary>Đọc vị trí hiện tại, có ghi log.</summary>
        public async Task<RobotPointReply> GetCurrentPointAsync(CancellationToken ct = default)
        {
            var reply = await _inner.GetCurrentPointAsync(ct).ConfigureAwait(false);
            CommTrace.Write(_name, reply.Ok ? "ĐỌC" : "LỖI", reply.Ok ? $"vị trí hiện tại {reply.Point}" : $"đọc vị trí hiện tại: {reply.Error}");
            return reply;
        }

        /// <summary>Đọc điểm theo tên, có ghi log.</summary>
        public async Task<RobotPointReply> ReadPointAsync(string name, CancellationToken ct = default)
        {
            var reply = await _inner.ReadPointAsync(name, ct).ConfigureAwait(false);
            CommTrace.Write(_name, reply.Ok ? "ĐỌC" : "LỖI", reply.Ok ? $"điểm {name} = {reply.Point}" : $"đọc điểm {name}: {reply.Error}");
            return reply;
        }

        /// <summary>Đọc vị trí dạng chữ, có ghi log.</summary>
        public async Task<string> GetPositionTextAsync(CancellationToken ct = default)
        {
            string text = await _inner.GetPositionTextAsync(ct).ConfigureAwait(false);
            CommTrace.Write(_name, "ĐỌC", "vị trí: " + text);
            return text;
        }

        /// <summary>Đọc tất cả điểm của chương trình robot, có ghi log (kèm chữ gốc của từng điểm, giới hạn số dòng).</summary>
        public async Task<IReadOnlyList<RobotPointEntry>> ListPointsAsync(CancellationToken ct = default)
        {
            CommTrace.Write(_name, "LỆNH", "đọc tất cả điểm của chương trình");
            try
            {
                var list = await _inner.ListPointsAsync(ct).ConfigureAwait(false);
                CommTrace.Write(_name, "ĐỌC", $"danh sách điểm ({list.Count} điểm)");
                // Ghi chữ gốc robot trả về cho từng điểm để đối chiếu (giới hạn để nhật ký không bị tràn)
                foreach (var e in list.Take(300)) CommTrace.Write(_name, "ĐỌC", $"{e.Name}={e.Value}");
                return list;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CommTrace.Write(_name, "LỖI", "đọc danh sách điểm: " + ex.Message);
                throw;
            }
        }

        /// <summary>Khung ghi log chung: ghi "LỆNH", gọi robot, rồi ghi "NHẬN" hoặc "LỖI" theo trả lời.</summary>
        private async Task<RobotReply> Trace(string what, Func<Task<RobotReply>> call)
        {
            CommTrace.Write(_name, "LỆNH", what);
            try
            {
                var reply = await call().ConfigureAwait(false);
                CommTrace.Write(_name, reply.Accepted ? "NHẬN" : "LỖI",
                    reply.Accepted ? (reply.Raw.Length > 0 ? reply.Raw : "OK") : (reply.Error ?? "robot từ chối"));
                return reply;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CommTrace.Write(_name, "LỖI", $"{what}: {ex.Message}");
                throw;
            }
        }
    }
}
