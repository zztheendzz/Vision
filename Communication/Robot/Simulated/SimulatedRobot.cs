
using Communication.Common.Config;
using Communication.Robot.Mitsubishi;
using System.Globalization;

namespace Communication.Robot.Simulated
{
    /// <summary>Robot giả lập: nhận mọi lệnh, giữ vài điểm mẫu trong bộ nhớ và ghi lại lệnh cuối để xem.</summary>
    public sealed class SimulatedRobot : IRobotDriver
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, RobotPoint> _points = new(StringComparer.OrdinalIgnoreCase)
        {
            ["P1"] = new(300, 100, 50, 180, 0, 90, 7, 0),
            ["P2"] = new(250, -80, 50, 180, 0, 0, 7, 0),
            ["P3"] = new(200, 0, 100, 180, 0, -45, 7, 0),
        };
        private bool _connected;

        /// <summary>Tạo robot giả lập với giới hạn độ bù (mm, độ).</summary>
        public SimulatedRobot(RobotPointSettings settings, double maxOffsetMm = 50, double maxOffsetDeg = 30)
        {
            PointSettings = settings;
            _maxMm = maxOffsetMm;
            _maxDeg = maxOffsetDeg;
        }

        private readonly double _maxMm, _maxDeg;
        private double _maxMoveMm = 300;

        /// <summary>Tạo robot giả lập từ cấu hình thiết bị.</summary>
        public static SimulatedRobot FromConfig(DeviceConfig d) => new(
            MitsubishiPointSettings.Read(d), d.GetDouble("MaxOffsetMm", 50), d.GetDouble("MaxOffsetDeg", 30))
        { _maxMoveMm = d.GetDouble("MaxMoveMm", 300) };

        public RobotPointSettings PointSettings { get; }
        public string PointProgramName => "SIM";
        public bool HasControl { get; private set; }
        public bool ServoOn { get; private set; }
        private RobotPoint _position = new(300, 0, 200, 180, 0, 0, 7, 0);

        /// <summary>Giả lập di chuyển tương đối: kiểm tra quyền, servo, giới hạn độ bù rồi cộng vào vị trí.</summary>
        public Task<RobotReply> MoveRelativeAsync(double dx, double dy, double dz, double drz, CancellationToken ct = default)
        {
            if (!HasControl) return Task.FromResult(RobotReply.Fail("Chưa có quyền điều khiển."));
            if (!ServoOn) return Task.FromResult(RobotReply.Fail("Servo chưa bật."));
            string? invalid = ValidateOffset(dx, dy, drz);
            if (invalid != null) return Task.FromResult(RobotReply.Fail(invalid));
            _position = (_position with { X = _position.X + dx, Y = _position.Y + dy, Z = _position.Z + dz })
                .WithAxis(PointSettings.RzAxis, _position.GetAxis(PointSettings.RzAxis) + drz);
            LastCommand = $"MOVE REL ({dx:0.###},{dy:0.###},{dz:0.###},{drz:0.###})";
            return Task.FromResult(RobotReply.Ok($"Đã di chuyển (giả lập): {LastCommand}"));
        }

        /// <summary>Giả lập: trả vị trí hiện tại.</summary>
        public Task<RobotPointReply> GetCurrentPointAsync(CancellationToken ct = default)
            => Task.FromResult(_connected ? RobotPointReply.Success(_position) : RobotPointReply.Fail("Robot giả lập chưa kết nối."));

        /// <summary>Giả lập di chuyển tới điểm: kiểm tra quyền, servo và quãng đi tối đa rồi đặt vị trí mới.</summary>
        public Task<RobotReply> MoveToAsync(RobotPoint target, bool linear, bool enforceDistanceLimit = true, CancellationToken ct = default)
        {
            if (!HasControl) return Task.FromResult(RobotReply.Fail("Chưa có quyền điều khiển."));
            if (!ServoOn) return Task.FromResult(RobotReply.Fail("Servo chưa bật."));
            double dx = target.X - _position.X, dy = target.Y - _position.Y, dz = target.Z - _position.Z;
            double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (enforceDistanceLimit && distance > _maxMoveMm)
                return Task.FromResult(RobotReply.Fail($"Đích cách vị trí hiện tại {distance:0.#} mm, vượt giới hạn {_maxMoveMm:0.#} mm, không di chuyển."));
            _position = target;
            LastCommand = (linear ? "MVS " : "MOV ") + target.ToMelfa();
            return Task.FromResult(RobotReply.Ok($"Đã gửi (giả lập): {LastCommand}"));
        }

        /// <summary>Giả lập đặt tốc độ (chỉ báo OK nếu có quyền).</summary>
        public Task<RobotReply> SetSpeedAsync(int percent, CancellationToken ct = default)
            => Task.FromResult(HasControl ? RobotReply.Ok($"Đã đặt tốc độ {percent}% (giả lập)") : RobotReply.Fail("Chưa có quyền điều khiển."));

        /// <summary>Giả lập: vị trí hiện tại dạng chữ.</summary>
        public Task<string> GetPositionTextAsync(CancellationToken ct = default) => Task.FromResult(_position.ToString());

        /// <summary>Giả lập chiếm quyền điều khiển.</summary>
        public Task<RobotReply> TakeControlAsync(bool stopAndReset, CancellationToken ct = default)
        {
            if (!_connected) return Task.FromResult(RobotReply.Fail("Robot giả lập chưa kết nối."));
            HasControl = true;
            return Task.FromResult(RobotReply.Ok("Đã chiếm quyền điều khiển (giả lập)"));
        }

        /// <summary>Giả lập trả quyền điều khiển (tắt luôn servo).</summary>
        public Task<RobotReply> ReleaseControlAsync(CancellationToken ct = default)
        {
            HasControl = false; ServoOn = false;
            return Task.FromResult(RobotReply.Ok("Đã trả quyền điều khiển (giả lập)"));
        }

        /// <summary>Giả lập dừng + reset.</summary>
        public Task<RobotReply> StopAndResetAsync(CancellationToken ct = default)
            => Task.FromResult(HasControl ? RobotReply.Ok("Đã dừng + reset (giả lập)") : RobotReply.Fail("Chưa có quyền điều khiển."));

        /// <summary>Giả lập bật / tắt servo (cần có quyền).</summary>
        public Task<RobotReply> SetServoAsync(bool on, CancellationToken ct = default)
        {
            if (!HasControl) return Task.FromResult(RobotReply.Fail("Chưa có quyền điều khiển."));
            ServoOn = on;
            return Task.FromResult(RobotReply.Ok(on ? "Đã bật servo (giả lập)" : "Đã tắt servo (giả lập)"));
        }
        public bool IsConnected => _connected;
        public string Description => "Robot giả lập";
        /// <summary>Lệnh cuối cùng "gửi" tới robot (để kiểm thử / hiển thị).</summary>
        public string LastCommand { get; private set; } = "";

        /// <summary>Giả lập: coi như đã nối.</summary>
        public Task ConnectAsync(CancellationToken ct = default) { _connected = true; return Task.CompletedTask; }
        /// <summary>Giả lập: ngắt kết nối, mất quyền, tắt servo.</summary>
        public void Disconnect() { _connected = false; HasControl = false; ServoOn = false; }
        /// <summary>Giả lập: coi như đã ngắt kết nối.</summary>
        public void Dispose() => _connected = false;

        /// <summary>Kiểm tra độ bù trong giới hạn. Trả câu lỗi, hoặc null nếu hợp lệ.</summary>
        public string? ValidateOffset(double dx, double dy, double drz)
        {
            if (!double.IsFinite(dx) || !double.IsFinite(dy) || !double.IsFinite(drz)) return "Độ bù không phải số hợp lệ.";
            if (Math.Abs(dx) > _maxMm || Math.Abs(dy) > _maxMm) return $"Độ bù ({dx:0.###}, {dy:0.###}) mm vượt giới hạn ±{_maxMm} mm, không gửi.";
            if (Math.Abs(drz) > _maxDeg) return $"Góc bù {drz:0.###}° vượt giới hạn ±{_maxDeg}°, không gửi.";
            return null;
        }



        /// <summary>Giả lập: danh sách điểm đang có, sắp theo tên.</summary>
        public Task<IReadOnlyList<RobotPointEntry>> ListPointsAsync(CancellationToken ct = default)
        {
            if (!_connected) throw new InvalidOperationException("Robot giả lập chưa kết nối.");
            lock (_gate)
                return Task.FromResult<IReadOnlyList<RobotPointEntry>>(_points
                    .OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(k => new RobotPointEntry(k.Key, 'P', k.Value, k.Value.ToMelfa()))
                    .ToList());
        }

        /// <summary>Giả lập: đọc điểm theo tên.</summary>
        public Task<RobotPointReply> ReadPointAsync(string name, CancellationToken ct = default)
        {
            if (!_connected) return Task.FromResult(RobotPointReply.Fail("Robot giả lập chưa kết nối."));
            lock (_gate)
                return Task.FromResult(_points.TryGetValue(name, out var p)
                    ? RobotPointReply.Success(p)
                    : RobotPointReply.Fail($"Điểm {name} chưa có trong robot giả lập."));
        }

        /// <summary>Giả lập: ghi điểm theo tên.</summary>
        public Task<RobotReply> WritePointAsync(string name, RobotPoint point, CancellationToken ct = default)
        {
            if (!_connected) return Task.FromResult(RobotReply.Fail("Robot giả lập chưa kết nối."));
            if (!RobotPoint.IsValidName(name)) return Task.FromResult(RobotReply.Fail($"Tên điểm '{name}' không hợp lệ."));
            lock (_gate) _points[name] = point;
            LastCommand = $"{name}={point.ToMelfa()}";
            return Task.FromResult(RobotReply.Ok(LastCommand));
        }
    }
}
