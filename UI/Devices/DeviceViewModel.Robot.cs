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
    /// <summary>Phần robot của DeviceViewModel: danh sách điểm, quyền điều khiển giữa PLC và app, nhích.</summary>
    public partial class DeviceViewModel
    {
        // ---------- Robot: danh sách điểm, chọn điểm cần bù ----------

        [ObservableProperty] private string? _selectedPoint;
        public ObservableCollection<string> RobotPoints { get; } = new();

        partial void OnSelectedPointChanged(string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            var field = Fields.FirstOrDefault(f => f.Def.Key == "TargetPoint");
            if (field != null) field.Text = value;          // ghi vào cấu hình + đánh dấu đã sửa
        }

        private bool TryGetRobot(out IRobotDriver robot)
        {
            robot = null!;
            if (_owner.Manager.GetLink(Id) is not IRobotDriver driver || !driver.IsConnected)
            {
                Message = "Chưa kết nối robot";
                return false;
            }
            robot = driver;
            return true;
        }

        // Điều khiển robot: chiếm/trả quyền, dừng + reset, servo
        private async Task ControlAsync(Func<IRobotDriver, Task<RobotReply>> action)
        {
            if (!TryGetRobot(out var robot)) return;
            var reply = await action(robot);
            Message = reply.Accepted ? reply.Raw : reply.Error ?? "Lệnh điều khiển thất bại";
        }

        // ---------- Quyền điều khiển robot giữa PLC và app ----------
        // Một bit trên PLC nguồn (mặc định M305): 1 = PLC điều khiển robot, 0 = app điều khiển robot.

        private string AuthorityBit => Config.GetString("IoEnaBit").Trim();

        /// <summary>Ghi bit quyền (false = app giữ quyền, true = trả PLC). Không có PLC nguồn / chưa đặt địa chỉ thì bỏ qua.</summary>
        private async Task<string?> WriteAuthorityAsync(bool plcControls)
        {
            string bit = AuthorityBit;
            var plc = _owner.Manager.PlcFor(Config);
            if (bit.Length == 0 || plc == null) return null;
            try
            {
                await plc.WriteBitAsync(bit, plcControls);
                return $"bit quyền {bit} = {(plcControls ? 1 : 0)} ({(plcControls ? "PLC" : "app")} điều khiển)";
            }
            catch (Exception ex) { return $"không ghi được bit quyền {bit}: {ex.Message}"; }
        }

        /// <summary>Trước khi app điều khiển robot: nếu PLC đang giữ quyền (bit = 1) thì từ chối. Không có PLC / không đặt bit thì cho qua.</summary>
        private async Task<bool> EnsureAppControlAsync()
        {
            string bit = AuthorityBit;
            var plc = _owner.Manager.PlcFor(Config);
            if (bit.Length == 0 || plc == null) return true;
            try
            {
                if (!await plc.ReadBitAsync(bit)) return true;
                Message = $"PLC đang điều khiển robot ({bit} = 1). Bấm 'Chiếm quyền' để app điều khiển";
                return false;
            }
            catch (Exception ex)
            {
                Message = $"Không đọc được bit quyền {bit}: {ex.Message}";
                return false;
            }
        }

        [RelayCommand]
        private async Task TakeControlAsync()
        {
            await ControlAsync(r => r.TakeControlAsync(stopAndReset: true));
            string? note = await WriteAuthorityAsync(plcControls: false);
            if (note != null) Message += "; " + note;
        }

        [RelayCommand]
        private async Task ReleaseControlAsync()
        {
            await ControlAsync(r => r.ReleaseControlAsync());
            string? note = await WriteAuthorityAsync(plcControls: true);
            if (note != null) Message += "; " + note;
        }
        [RelayCommand] private Task StopAndResetAsync() => ControlAsync(r => r.StopAndResetAsync());
        [RelayCommand] private Task ServoOnAsync() => ControlAsync(r => r.SetServoAsync(true));
        [RelayCommand] private Task ServoOffAsync() => ControlAsync(r => r.SetServoAsync(false));

        // Điều khiển thủ công: nhích X, Y, Z, Rz theo bước đã chọn
        public double[] JogStepsMm { get; } = { 0.1, 0.5, 1, 5, 10, 20 };
        public double[] JogStepsDeg { get; } = { 0.1, 0.5, 1, 5, 10 };
        [ObservableProperty] private double _jogStepMm = 1;
        [ObservableProperty] private double _jogStepDeg = 1;
        [ObservableProperty] private int _speedPercent = 10;
        [ObservableProperty] private string _positionText = "";

        // Điều khiển theo tọa độ: nhập X, Y, Z, A, B, C rồi di chuyển tới đó
        [ObservableProperty] private double _targetX;
        [ObservableProperty] private double _targetY;
        [ObservableProperty] private double _targetZ;
        [ObservableProperty] private double _targetA;
        [ObservableProperty] private double _targetB;
        [ObservableProperty] private double _targetC;
        [ObservableProperty] private bool _moveLinear = true;
        private int _targetFlag1 = 7, _targetFlag2;      // cờ cấu hình lấy từ vị trí/điểm đã điền, tay robot không đổi tư thế
        private bool _targetFilled;                       // đã điền các ô từ robot chưa (tránh đi tới Z = 0 do chưa nhập)

        private async Task<bool> FillTargetFromCurrentAsync(IRobotDriver robot)
        {
            var r = await robot.GetCurrentPointAsync();
            if (!r.Ok) { Message = "Đọc vị trí hiện tại lỗi: " + r.Error; return false; }

            TargetX = r.Point.X; TargetY = r.Point.Y; TargetZ = r.Point.Z;
            TargetA = r.Point.A; TargetB = r.Point.B; TargetC = r.Point.C;
            _targetFlag1 = r.Point.Flag1; _targetFlag2 = r.Point.Flag2;
            _targetFilled = true;
            // Hiện cả chữ gốc robot trả về để đối chiếu cờ khi gặp lỗi 2810 (cờ tư thế không khớp)
            string rawText = await robot.GetPositionTextAsync();
            PositionText = $"{r.Point}\nLệnh sẽ gửi: {r.Point.ToMelfa()}\nChữ gốc từ robot: {rawText}";
            return true;
        }

        /// <summary>Điền các ô tọa độ bằng vị trí hiện tại của robot (rồi sửa lại số cần đổi).</summary>
        [RelayCommand]
        private async Task FillCurrentPositionAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            if (await FillTargetFromCurrentAsync(robot))
                Message = "Đã điền vị trí hiện tại, sửa số cần đổi rồi bấm Di chuyển";
        }

        [RelayCommand]
        private async Task MoveToCoordinatesAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            if (!await EnsureAppControlAsync()) return;

            // Chưa điền các ô từ robot thì điền sẵn rồi dừng, để không gửi nhầm đích Z = 0
            // Người dùng tự gõ số vào các ô thì coi như đã nhập (cờ giữ mặc định 7,0 nếu chưa điền từ robot)
            bool typed = TargetX != 0 || TargetY != 0 || TargetZ != 0 || TargetA != 0 || TargetB != 0 || TargetC != 0;
            if (!_targetFilled && !typed)
            {
                if (await FillTargetFromCurrentAsync(robot))
                    Message = "Các ô chưa có số: đã điền vị trí hiện tại. Sửa số cần đổi rồi bấm Di chuyển lại";
                return;
            }

            var target = new RobotPoint(TargetX, TargetY, TargetZ, TargetA, TargetB, TargetC, _targetFlag1, _targetFlag2);
            string how = MoveLinear ? "đường thẳng (MVS)" : "nội suy khớp (MOV, đường đi có thể cong)";
            if (!_owner.Dialogs.Confirm($"Robot sẽ chuyển động thật tới:\n{target}\nKiểu: {how}\nTốc độ: {SpeedPercent}%\n\nChắc chắn vùng làm việc trống và tay đang gần nút dừng khẩn?"))
                return;

            var speed = await robot.SetSpeedAsync(SpeedPercent);
            if (!speed.Accepted) { Message = speed.Error ?? "Không đặt được tốc độ"; return; }

            var reply = await robot.MoveToAsync(target, MoveLinear);
            Message = reply.Accepted ? reply.Raw : reply.Error ?? "Lệnh di chuyển thất bại";
            if (reply.Accepted)
            {
                await Task.Delay(600);
                PositionText = await robot.GetPositionTextAsync();
            }
        }

        /// <summary>Đi tới điểm đã chọn trong danh sách điểm của chương trình (điểm đã dạy sẵn).</summary>
        [RelayCommand]
        private async Task GoToPointAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            if (!await EnsureAppControlAsync()) return;
            string name = (SelectedPoint ?? "").Trim();
            if (name.Length == 0) { Message = "Chọn một điểm trong danh sách trước (bấm 'Đọc danh sách điểm')"; return; }

            var read = await robot.ReadPointAsync(name);
            if (!read.Ok) { Message = $"Đọc điểm {name} lỗi: {read.Error}"; return; }

            string distanceText = "";
            var now = await robot.GetCurrentPointAsync();
            if (now.Ok)
            {
                double dx = read.Point.X - now.Point.X, dy = read.Point.Y - now.Point.Y, dz = read.Point.Z - now.Point.Z;
                distanceText = $"\nCách vị trí hiện tại: {Math.Sqrt(dx * dx + dy * dy + dz * dz):0.#} mm";
            }

            string how = MoveLinear ? "đường thẳng (MVS)" : "nội suy khớp (MOV, đường đi có thể cong)";
            if (!_owner.Dialogs.Confirm(
                    $"Robot sẽ chuyển động thật tới điểm {name}:\n{read.Point}{distanceText}\nKiểu: {how}\nTốc độ: {SpeedPercent}%\n\nChắc chắn vùng làm việc trống và tay đang gần nút dừng khẩn?"))
                return;

            var speed = await robot.SetSpeedAsync(SpeedPercent);
            if (!speed.Accepted) { Message = speed.Error ?? "Không đặt được tốc độ"; return; }

            // Điểm đã dạy sẵn: không áp giới hạn khoảng cách (đã xác nhận ở trên)
            var reply = await robot.MoveToAsync(read.Point, MoveLinear, enforceDistanceLimit: false);
            Message = reply.Accepted ? $"Đi tới {name}: {reply.Raw}" : reply.Error ?? "Lệnh di chuyển thất bại";
            if (reply.Accepted)
            {
                await Task.Delay(600);
                PositionText = await robot.GetPositionTextAsync();
            }
        }

        /// <summary>Điền tọa độ của điểm đã chọn vào các ô "Di chuyển tới tọa độ" để xem hoặc sửa trước khi đi.</summary>
        [RelayCommand]
        private async Task FillFromPointAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            string name = (SelectedPoint ?? "").Trim();
            if (name.Length == 0) { Message = "Chọn một điểm trong danh sách trước"; return; }

            var read = await robot.ReadPointAsync(name);
            if (!read.Ok) { Message = $"Đọc điểm {name} lỗi: {read.Error}"; return; }

            TargetX = read.Point.X; TargetY = read.Point.Y; TargetZ = read.Point.Z;
            TargetA = read.Point.A; TargetB = read.Point.B; TargetC = read.Point.C;
            _targetFlag1 = read.Point.Flag1; _targetFlag2 = read.Point.Flag2;
            _targetFilled = true;
            Message = $"Đã điền tọa độ của {name} vào các ô, sửa nếu cần rồi bấm Di chuyển";
        }

        // Gửi thử độ lệch theo cách đã chọn (điểm trung gian hoặc gói tin) để kiểm tra phía robot nhận đúng
        [ObservableProperty] private double _testDx = 1;
        [ObservableProperty] private double _testDy;
        [ObservableProperty] private double _testDrz;



        // ---------- Nhích liên tục: giữ nút để chạy, thả nút thì dừng ----------

        [ObservableProperty] private int _jogRepeatMs = 150;
        private CancellationTokenSource? _jogCts;

        /// <summary>
        /// Bắt đầu nhích theo trục: axis "X+", "X-", "Y+", "Y-", "Z+", "Z-", "R+", "R-" (R = xoay Rz).
        /// Bấm nhanh = một bước; giữ nút quá 0,35 s thì lặp liên tục mỗi "Lặp (ms)" cho đến khi gọi StopJog (thả nút).
        /// </summary>
        public void StartJog(string? axis)
        {
            StopJog();
            if (string.IsNullOrEmpty(axis) || axis.Length != 2) return;
            var cts = new CancellationTokenSource();
            _jogCts = cts;
            _ = JogLoopAsync(axis, cts.Token);
        }

        /// <summary>Dừng nhích (thả nút, mất focus, đóng cửa sổ). Gọi nhiều lần cũng an toàn.</summary>
        public void StopJog()
        {
            var cts = _jogCts;
            _jogCts = null;
            try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        }

        private async Task JogLoopAsync(string axis, CancellationToken ct)
        {
            IRobotDriver? robot = null;
            try
            {
                if (!TryGetRobot(out var r)) return;
                robot = r;
                if (!await EnsureAppControlAsync()) return;

                double sign = axis[1] == '-' ? -1 : 1;
                double dx = 0, dy = 0, dz = 0, drz = 0;
                switch (char.ToUpperInvariant(axis[0]))
                {
                    case 'X': dx = sign * JogStepMm; break;
                    case 'Y': dy = sign * JogStepMm; break;
                    case 'Z': dz = sign * JogStepMm; break;
                    case 'R': drz = sign * JogStepDeg; break;
                    default: return;
                }

                // Đặt tốc độ một lần (mặc định 10 %), không đặt lại ở mỗi bước để chuyển động liền mạch
                var speed = await robot.SetSpeedAsync(SpeedPercent);
                if (!speed.Accepted) { Message = speed.Error ?? "Không đặt được tốc độ"; return; }

                int repeatMs = Math.Clamp(JogRepeatMs, 50, 2000);
                int wait = 350;                                  // lần đầu chờ xem người dùng có giữ nút không
                while (!ct.IsCancellationRequested)
                {
                    var reply = await robot.MoveRelativeAsync(dx, dy, dz, drz);
                    if (!reply.Accepted) { Message = reply.Error ?? "Lệnh di chuyển thất bại"; return; }
                    Message = reply.Raw;

                    await Task.Delay(wait, ct);
                    wait = repeatMs;
                }
            }
            catch (OperationCanceledException)
            {
                // Thả nút: bình thường
            }
            catch (Exception ex)
            {
                Message = "Lỗi nhích robot: " + ex.Message;
            }
            finally
            {
                // Robot cần chút thời gian để dừng hẳn rồi mới đọc vị trí cuối
                if (robot != null)
                {
                    try { await Task.Delay(400); PositionText = await robot.GetPositionTextAsync(); }
                    catch (Exception) { /* mất kết nối: bỏ qua */ }
                }
            }
        }

        [RelayCommand]
        private async Task RefreshPositionAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            PositionText = await robot.GetPositionTextAsync();
        }

        [RelayCommand]
        private async Task ApplySpeedAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            var reply = await robot.SetSpeedAsync(SpeedPercent);
            Message = reply.Accepted ? reply.Raw : reply.Error ?? "Không đặt được tốc độ";
        }

        [RelayCommand]
        private async Task ReadPointListAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            Message = "Đang đọc danh sách điểm từ robot...";
            try
            {
                var names = await robot.ListPointsAsync();
                RobotPoints.Clear();
                foreach (var n in names) RobotPoints.Add(n);

                // Giữ điểm đã chọn trước đó nếu vẫn còn trong danh sách
                string current = Config.GetString("TargetPoint");
                SelectedPoint = names.Contains(current) ? current : null;
                Message = $"Thấy {names.Count} điểm. Chọn điểm cần bù trong danh sách.";
            }
            catch (Exception ex)
            {
                Message = $"Đọc danh sách điểm lỗi: {ex.Message}";
            }
        }

        /// <summary>Thử đường ghi điểm an toàn: đọc điểm rồi ghi lại đúng giá trị đó (điểm không đổi). Thành công nghĩa là ghi điểm hoạt động.</summary>
        [RelayCommand]
        private async Task WritePointBackAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            string name = (SelectedPoint ?? Config.GetString("TargetPoint")).Trim();
            if (name.Length == 0) { Message = "Chọn một điểm trước"; return; }

            var read = await robot.ReadPointAsync(name);
            if (!read.Ok) { Message = $"Đọc điểm {name} lỗi: {read.Error}"; return; }

            var write = await robot.WritePointAsync(name, read.Point);
            Message = write.Accepted
                ? $"Ghi lại {name} thành công ({read.Point.ToMelfa()}), điểm không đổi"
                : $"Ghi điểm {name} lỗi: {write.Error}";
        }

        [RelayCommand]
        private async Task ShowPointAsync()
        {
            if (!TryGetRobot(out var robot)) return;
            string name = SelectedPoint ?? Config.GetString("TargetPoint");
            if (string.IsNullOrWhiteSpace(name)) { Message = "Chọn một điểm trước"; return; }

            var reply = await robot.ReadPointAsync(name.Trim());
            Message = reply.Ok ? $"{name} = {reply.Point}" : $"Đọc điểm {name} lỗi: {reply.Error}";
        }
    }
}
