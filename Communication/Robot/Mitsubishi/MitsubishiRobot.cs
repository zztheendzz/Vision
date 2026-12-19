
using Communication.Common;
using Communication.Common.Config;
using Communication.Common.Transport;
using Melfa.Robot;   // Melfa.Robot 0.1.22.6 (CHƯA kiểm chứng namespace / tên lớp: chỉnh trong phần "GỌI THƯ VIỆN" bên dưới)
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Communication.Robot.Mitsubishi
{
    /// <summary>
    /// Robot Mitsubishi MELFA qua Melfa.Robot (R-protocol; cổng Ethernet của bộ điều khiển đặt chế độ Server).
    /// Mọi lời gọi tới thư viện nằm gọn trong 4 hàm ở phần "GỌI THƯ VIỆN" để dễ sửa khi API thật khác.
    /// "Accepted" chỉ có nghĩa là lệnh đã gửi mà không lỗi, KHÔNG có nghĩa robot đã thực hiện xong.
    /// Độ bù được ghi vào một biến điểm trung gian; điểm đã bù có thể ghi đè lên điểm đã chọn. Các lệnh ghi điểm (P1=(...)(...)) và cách đọc điểm CHƯA kiểm chứng trên robot thật; lệnh NG mặc định để trống (báo lỗi, không gửi bừa).
    /// </summary>
    public sealed class MitsubishiRobot : IRobotDriver, IProbeable
    {
        /// <summary>Cài đặt robot Mitsubishi: IP, cổng, số robot, tên phiên, giới hạn độ bù, chương trình chứa điểm, quãng đi tối đa.</summary>
        public sealed record Settings(
            string Ip, int Port, int RobotNo, string ClientName,
            string RejectTemplate, double MaxOffsetMm, double MaxOffsetDeg,
            RobotPointSettings Points, string PointProgram = "",
            double MaxMoveMm = 300);

        private readonly Settings _s;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private object? _robot;
        private bool _connected;
        private volatile bool _hasControl;

        /// <summary>Tạo robot Mitsubishi với cài đặt cho trước (chưa nối).</summary>
        public MitsubishiRobot(Settings settings) => _s = settings;

        /// <summary>Tạo robot Mitsubishi từ cấu hình thiết bị.</summary>
        public static MitsubishiRobot FromConfig(DeviceConfig d) => new(new Settings(
            d.GetString(DeviceSchemas.KeyIp),
            d.GetInt(DeviceSchemas.KeyPort, 10009),
            d.GetInt("RobotNo", 1),
            d.GetString("ClientName"),
            d.GetString("RejectCommand"),
            d.GetDouble("MaxOffsetMm", 50),
            d.GetDouble("MaxOffsetDeg", 30),
            MitsubishiPointSettings.Read(d),
            d.GetString("PointProgram").Trim(),
            d.GetDouble("MaxMoveMm", 300)));

        public RobotPointSettings PointSettings => _s.Points;

        private volatile string _program = "";
        /// <summary>Tên chương trình chứa điểm dùng ở lần đọc/ghi gần nhất (ô cấu hình, hoặc chương trình đang nạp ở slot 1 khi ô trống).</summary>
        public string PointProgramName => _s.PointProgram.Length > 0 ? _s.PointProgram : _program;
        public bool HasControl => _connected && _hasControl;

        // ---------- Quyền điều khiển ----------

        /// <summary>Chiếm quyền điều khiển robot (OperationEnabled). stopAndReset = true thì dừng chương trình và reset lỗi trước.</summary>
        public Task<RobotReply> TakeControlAsync(bool stopAndReset, CancellationToken ct = default)
            => ControlAsync("Đã chiếm quyền điều khiển" + (stopAndReset ? " (đã dừng + reset chương trình)" : ""), () =>
            {
                var r = Lib;
                r.OperationEnabled = true;
                if (stopAndReset) StopAndResetCore(r);
                _hasControl = true;
            }, needControl: false, ct);

        /// <summary>Trả quyền điều khiển robot.</summary>
        public Task<RobotReply> ReleaseControlAsync(CancellationToken ct = default)
            => ControlAsync("Đã trả quyền điều khiển", () =>
            {
                Lib.OperationEnabled = false;
                _hasControl = false;
            }, needControl: false, ct);

        /// <summary>Dừng chương trình robot và reset lỗi (cần có quyền điều khiển).</summary>
        public Task<RobotReply> StopAndResetAsync(CancellationToken ct = default)
            => ControlAsync("Đã dừng chương trình và reset", () => StopAndResetCore(Lib), needControl: true, ct);

        /// <summary>Bật / tắt servo (cần có quyền điều khiển).</summary>
        public Task<RobotReply> SetServoAsync(bool on, CancellationToken ct = default)
            => ControlAsync(on ? "Đã bật servo" : "Đã tắt servo", () => Lib.ServoOn = on, needControl: true, ct);

        /// <summary>Di chuyển robot tương đối từ vị trí hiện tại (mm, độ). Bước vượt giới hạn độ bù thì không chạy, trả lỗi.</summary>
        public Task<RobotReply> MoveRelativeAsync(double dxMm, double dyMm, double dzMm, double drzDeg, CancellationToken ct = default)
        {
            string? invalid = Validate(dxMm, dyMm, drzDeg);
            if (invalid == null && (!double.IsFinite(dzMm) || Math.Abs(dzMm) > _s.MaxOffsetMm))
                invalid = $"Bước Z {dzMm:0.###} mm vượt giới hạn ±{_s.MaxOffsetMm} mm, không di chuyển.";
            if (invalid != null) return Task.FromResult(RobotReply.Fail(invalid));

            var d = new RobotPoint(dxMm, dyMm, dzMm, 0, 0, 0, 0, 0).WithAxis(_s.Points.RzAxis, drzDeg);
            string delta = string.Create(CultureInfo.InvariantCulture,
                $"({d.X:0.###},{d.Y:0.###},{d.Z:0.###},{d.A:0.###},{d.B:0.###},{d.C:0.###})");
            // MVS: đường thẳng; P_CURR: vị trí hiện tại. CHƯA kiểm chứng trên robot thật
            string command = "MVS P_CURR+" + delta;
            return ControlAsync($"Đã gửi: {command}", () => Lib.Execute(command), needControl: true, ct);
        }

        /// <summary>Đọc vị trí hiện tại của robot (X Y Z A B C).</summary>
        public async Task<RobotPointReply> GetCurrentPointAsync(CancellationToken ct = default)
        {
            if (!_connected) return RobotPointReply.Fail("Robot chưa kết nối.");
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try { return RobotPointReply.Success(await Task.Run(LibReadCurrent, ct).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return RobotPointReply.Fail(ex.Message + NoteFailure(ex)); }
            finally { _lock.Release(); }
        }

        /// <summary>
        /// Di chuyển tới tọa độ tuyệt đối (X,Y,Z,A,B,C theo hệ gốc robot). Cần quyền điều khiển + servo ON.
        /// An toàn: phải đọc được vị trí hiện tại và khoảng cách XYZ tới đích không quá "Giới hạn di chuyển" (mặc định 300 mm).
        /// Cờ cấu hình lấy theo đích (thường lấy từ vị trí hiện tại) để tay robot không đổi tư thế.
        /// </summary>
        public async Task<RobotReply> MoveToAsync(RobotPoint target, bool linear, bool enforceDistanceLimit = true, CancellationToken ct = default)
        {
            if (!_connected) return RobotReply.Fail("Robot chưa kết nối.");
            if (!_hasControl) return RobotReply.Fail("Chưa có quyền điều khiển. Bấm 'Chiếm quyền' trước.");
            if (!new[] { target.X, target.Y, target.Z, target.A, target.B, target.C }.All(double.IsFinite))
                return RobotReply.Fail("Tọa độ đích không hợp lệ.");

            var now = await GetCurrentPointAsync(ct).ConfigureAwait(false);
            string distanceText = "";
            if (now.Ok)
            {
                double dx = target.X - now.Point.X, dy = target.Y - now.Point.Y, dz = target.Z - now.Point.Z;
                double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                distanceText = $" (cách {distance:0.#} mm)";
                if (enforceDistanceLimit && distance > _s.MaxMoveMm)
                    return RobotReply.Fail($"Đích cách vị trí hiện tại {distance:0.#} mm, vượt giới hạn {_s.MaxMoveMm:0.#} mm, không di chuyển.");
            }
            else if (enforceDistanceLimit)
            {
                return RobotReply.Fail("Không đọc được vị trí hiện tại nên không kiểm tra được khoảng cách, không di chuyển: " + now.Error);
            }

            // Gán điểm vào biến tạm trước (chờ xong), rồi mới di chuyển tới biến đó. Gửi thẳng tọa độ trong MOV/MVS bị lỗi 2810
            // trên robot này, còn cách gán biến rồi "MVS biến" đã chạy được.
            const string TempPoint = "P99";   // dạng P+số như P4 bạn đã thử; tên chữ (PVIS) cần khai báo DEF POS nên có thể bị từ chối
            string assign = $"{TempPoint}={target.ToMelfa()}";
            string move = (linear ? "MVS " : "MOV ") + TempPoint;
            string command = $"{assign}; {move}";
            var reply = await ControlAsync($"Đã gửi: {command}{distanceText}", () =>
            {
                Lib.ExecuteBlocking(assign);
                Lib.Execute(move);
            }, needControl: true, ct)
                .ConfigureAwait(false);
            if (reply.Accepted) return reply;

            // Lỗi: kèm lệnh đã gửi và vị trí (có cờ) robot đọc được lúc gửi, để so cờ điểm đầu / điểm cuối khi gặp lỗi 2810
            string current = now.Ok ? now.Point.ToMelfa() : "không đọc được";
            // Góc các khớp J1..J6 (JPOSF) để biết J5 có gần 0° (ranh giới cờ) không
            string joints;
            try { joints = await Task.Run(() => Lib.CurrentPositionJ.ToString(), ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { joints = "không đọc được: " + ex.Message; }
            return RobotReply.Fail($"{reply.Error} [lệnh gửi: {command}; vị trí robot lúc gửi: {current}; các khớp: {joints}]");
        }

        /// <summary>Đặt tốc độ robot (1–100%).</summary>
        public Task<RobotReply> SetSpeedAsync(int percent, CancellationToken ct = default)
        {
            byte value = (byte)Math.Clamp(percent, 1, 100);
            return ControlAsync($"Đã đặt tốc độ {value}%", () => Lib.Override = value, needControl: true, ct);
        }

        /// <summary>Đọc vị trí hiện tại dạng chữ để hiển thị; lỗi thì trả câu báo lỗi.</summary>
        public async Task<string> GetPositionTextAsync(CancellationToken ct = default)
        {
            if (!_connected) return "Robot chưa kết nối";
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try { return await Task.Run(() => Lib.CurrentPositionP.ToString() ?? "", ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return "Không đọc được vị trí: " + ex.Message + NoteFailure(ex); }
            finally { _lock.Release(); }
        }

        // Chương trình không chạy thì STOP có thể báo lỗi: bỏ qua lỗi của hai lệnh này
        private static void StopAndResetCore(MelfaRobot r)
        {
            try { r.StopProgram(); } catch { }
            try { r.ResetProgram(); } catch { }
        }

        /// <summary>Khung chung cho lệnh điều khiển: kiểm tra đã nối / có quyền, chạy lệnh trên luồng nền (có khóa), đổi lỗi thành RobotReply.Fail.</summary>
        private async Task<RobotReply> ControlAsync(string okText, Action action, bool needControl, CancellationToken ct)
        {
            if (!_connected) return RobotReply.Fail("Robot chưa kết nối.");
            if (needControl && !_hasControl) return RobotReply.Fail("Chưa có quyền điều khiển. Bấm 'Chiếm quyền' trước.");
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Task.Run(action, ct).ConfigureAwait(false);
                return RobotReply.Ok(okText);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                string hint = NoteFailure(ex);
                if (hint.Length == 0 && ex.Message.Contains("5600", StringComparison.Ordinal))
                    hint = " → Bộ điều khiển robot đang ở trạng thái LỖI (alarm) nên không nhận lệnh. Xem mã lỗi trên teach pendant / RT ToolBox, " +
                           "xử lý nguyên nhân (va chạm, vượt giới hạn, dừng khẩn, servo...), reset lỗi, bật servo rồi thử lại.";
                return RobotReply.Fail($"Lệnh điều khiển robot lỗi: {ex.Message}{hint}");
            }
            finally { _lock.Release(); }
        }

        /// <summary>Chưa có quyền điều khiển thì ném lỗi (dùng trước khi đọc/ghi điểm).</summary>
        private void RequireControl()
        {
            if (!_hasControl)
                throw new InvalidOperationException(
                    "Chưa có quyền điều khiển robot. Bấm 'Chiếm quyền' trước khi đọc/ghi điểm.");
        }

        public bool IsConnected => _connected;

        /// <summary>
        /// Kiểm tra robot còn trên mạng không bằng ping, không được thì thử mở ổ cắm tới cổng robot. KHÔNG gọi thư viện Melfa.Robot
        /// (thư viện đang bị rút dây giữa chừng có thể ném lỗi ở luồng riêng của nó và làm sập chương trình).
        /// </summary>
        public async Task<string?> ProbeAsync(CancellationToken ct = default)
        {
            if (!_connected) return null;
            string ip = _s.Ip;
            try
            {
                using var ping = new System.Net.NetworkInformation.Ping();
                var reply = await ping.SendPingAsync(ip, 1500).ConfigureAwait(false);
                if (reply.Status == System.Net.NetworkInformation.IPStatus.Success) return null;
            }
            catch (Exception) { /* thử bằng ổ cắm bên dưới */ }

            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(1500);
                await client.ConnectAsync(ip, _s.Port, cts.Token).ConfigureAwait(false);
                return null;
            }
            catch (Exception) { return $"robot {ip} không trả lời (ping và cổng {_s.Port})"; }
        }

        public string Description => $"Mitsubishi MELFA {_s.Ip}:{_s.Port}";

        // ---------- Logic của mình (không phụ thuộc thư viện) ----------

        /// <summary>Thay {dx} {dy} {drz} {id} bằng số, luôn dùng dấu chấm thập phân.</summary>
        public static string FillTemplate(string template, double dx, double dy, double drz, int id)
        {
            var inv = CultureInfo.InvariantCulture;
            return template
                .Replace("{dx}", dx.ToString("0.###", inv))
                .Replace("{dy}", dy.ToString("0.###", inv))
                .Replace("{drz}", drz.ToString("0.###", inv))
                .Replace("{id}", id.ToString(inv));
        }

        /// <summary>Kiểm tra độ bù trước khi gửi. Trả về lỗi hoặc null.</summary>
        public string? Validate(double dx, double dy, double drz)
        {
            if (double.IsNaN(dx) || double.IsNaN(dy) || double.IsNaN(drz) ||
                double.IsInfinity(dx) || double.IsInfinity(dy) || double.IsInfinity(drz))
                return "Độ bù không phải số hợp lệ.";
            if (Math.Abs(dx) > _s.MaxOffsetMm || Math.Abs(dy) > _s.MaxOffsetMm)
                return $"Độ bù ({dx:0.###}, {dy:0.###}) mm vượt giới hạn ±{_s.MaxOffsetMm} mm, không gửi.";
            if (Math.Abs(drz) > _s.MaxOffsetDeg)
                return $"Góc bù {drz:0.###}° vượt giới hạn ±{_s.MaxOffsetDeg}°, không gửi.";
            return null;
        }

        /// <summary>Kiểm tra độ bù có nằm trong giới hạn không. Trả câu lỗi, hoặc null nếu hợp lệ.</summary>
        public string? ValidateOffset(double dx, double dy, double drz) => Validate(dx, dy, drz);

        /// <summary>Chế độ "độ lệch": ghi (dX, dY, 0, Rz ở trục đã chọn) vào biến điểm trung gian.</summary>

        // ---------- Điểm: liệt kê, đọc, ghi ----------

        // Đọc/ghi điểm dùng chương trình mở ở "slot soạn thảo" của bộ điều khiển (LOAD, LISTP, VAL=, SAVE):
        // thư viện Melfa.Robot hiện chưa có lệnh đọc biến toàn cục (VAL/GVAL còn TODO).
        // Vì vậy điểm nằm TRONG MỘT CHƯƠNG TRÌNH (ô "Chương trình chứa điểm"); chương trình đó không được đang chạy.

        /// <summary>Số điểm tối đa đọc trong một lần (chặn lặp vô hạn nếu robot trả lời lạ).</summary>
        private const int MaxPoints = 1000;

        /// <summary>
        /// Đọc tất cả điểm của chương trình chứa điểm, lần lượt theo thứ tự robot lưu:
        /// LISTP&lt;END&gt; lấy tên điểm cuối làm mốc dừng, LISTP&lt;TOP&gt; lấy điểm đầu, rồi lặp LISTP&lt;+1&gt;.
        /// Dừng khi tới điểm cuối, gặp lại điểm đã đọc, robot trả rỗng/báo hết, hoặc quá MaxPoints.
        /// Không có cách dự phòng: robot từ chối LISTP&lt;TOP&gt; thì báo lỗi.
        /// </summary>
        public async Task<IReadOnlyList<RobotPointEntry>> ListPointsAsync(CancellationToken ct = default)
        {
            if (!_connected) throw new InvalidOperationException("Robot chưa kết nối.");
            RequireControl();

            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    var found = new List<RobotPointEntry>();
                    EditSession(() =>
                    {
                        string? lastName = null;
                        try { lastName = ParseEntry(RawCommand("LISTP" + LocationCode(LocationType.Bottom)))?.Name; }
                        catch (Exception ex) when (!IsLinkFailure(ex)) { /* không biết điểm cuối: dừng theo các điều kiện còn lại */ }

                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        string reply = RawCommand("LISTP" + LocationCode(LocationType.Top));
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            var entry = ParseEntry(reply);
                            if (entry == null || !seen.Add(entry.Name)) break;      // hết điểm (trả rỗng) hoặc quay vòng về điểm đã đọc
                            found.Add(entry);
                            if (lastName != null && string.Equals(entry.Name, lastName, StringComparison.OrdinalIgnoreCase)) break;
                            if (found.Count >= MaxPoints) break;

                            try { reply = RawCommand("LISTP" + LocationCode(LocationType.Next)); }
                            catch (Exception ex) when (!IsLinkFailure(ex)) { break; }   // robot báo không còn điểm kế
                        }
                    }, save: false);
                    return (IReadOnlyList<RobotPointEntry>)found;
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                string hint = NoteFailure(ex);
                if (hint.Length > 0) throw new InvalidOperationException(ex.Message + hint, ex);
                throw;
            }
            finally { _lock.Release(); }
        }

        /// <summary>
        /// Tách câu trả lời LISTP "TÊN=(x,y,z,a,b,c[,l1,l2])(f1,f2)" thành RobotPointEntry. Rỗng / không có tên → null (hết điểm).
        /// Điểm P chỉ có tọa độ khi đọc đủ 6 trục là số và có nhóm cờ; thiếu (trục NaN, mất cờ) thì chỉ hiện chữ, không cho ghi.
        /// </summary>
        private static RobotPointEntry? ParseEntry(string reply)
        {
            string text = reply.Trim();
            int eq = text.IndexOf('=');
            if (eq <= 0) return null;
            string name = text[..eq].Trim();
            string value = text[(eq + 1)..].Trim();
            if (name.Length == 0) return null;

            char kind = char.ToUpperInvariant(name[0]) == 'J' ? 'J' : 'P';
            RobotPoint? point = kind == 'P' && TryStrictPoint(value, out var p) ? p : null;
            return new RobotPointEntry(name, kind, point, value);
        }

        private static readonly Regex PointText = new(@"^\(([^)]*)\)\s*\(([^)]*)\)", RegexOptions.Compiled);

        /// <summary>Đọc chặt "(x,y,z,a,b,c[,...])(f1,f2)": 6 trục đầu phải là số (không NaN), phải có cờ. Không thì false.</summary>
        private static bool TryStrictPoint(string value, out RobotPoint point)
        {
            point = default;
            var m = PointText.Match(value);
            if (!m.Success) return false;

            string[] axes = m.Groups[1].Value.Split(',');
            string[] flags = m.Groups[2].Value.Split(',');
            if (axes.Length < 6 || flags.Length < 1) return false;

            var v = new double[6];
            for (int i = 0; i < 6; i++)
                if (!double.TryParse(axes[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !double.IsFinite(v[i]))
                    return false;
            if (!int.TryParse(flags[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int f1)) return false;
            int f2 = 0;
            if (flags.Length > 1 && !int.TryParse(flags[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out f2)) return false;

            point = new RobotPoint(v[0], v[1], v[2], v[3], v[4], v[5], f1, f2);
            return true;
        }

        private static readonly Dictionary<LocationType, string> LocationCodes = new();

        /// <summary>
        /// Chữ vị trí cho lệnh LISTP (TOP / END / +1 / -1): lấy từ hàm ToCommandString() của chính thư viện Melfa.Robot
        /// (tìm bằng reflection vì hàm đó có thể không công khai); không tìm thấy thì dùng chữ ghi trong chú thích của enum.
        /// </summary>
        private static string LocationCode(LocationType type)
        {
            lock (LocationCodes)
            {
                if (LocationCodes.TryGetValue(type, out string? cached)) return cached;
                string code = type switch
                {
                    LocationType.Top => "TOP",
                    LocationType.Bottom => "END",
                    LocationType.Next => "+1",
                    _ => "-1"
                };
                try
                {
                    Type[] types;
                    try { types = typeof(MelfaRobot).Assembly.GetTypes(); }
                    catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
                    foreach (var t in types)
                    {
                        var method = t.GetMethod("ToCommandString", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                            null, new[] { typeof(LocationType) }, null);
                        if (method?.Invoke(null, new object[] { type }) is string s && s.Length > 0) { code = s; break; }
                    }
                }
                catch (Exception) { /* dùng chữ mặc định ở trên */ }
                LocationCodes[type] = code;
                return code;
            }
        }

        /// <summary>Đọc một điểm đã lưu trong chương trình robot theo tên (vd P1).</summary>
        public async Task<RobotPointReply> ReadPointAsync(string name, CancellationToken ct = default)
        {
            if (!_connected) return RobotPointReply.Fail("Robot chưa kết nối.");
            if (!RobotPoint.IsValidName(name)) return RobotPointReply.Fail($"Tên điểm '{name}' không hợp lệ.");

            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    RobotPoint point = default;
                    EditSession(() => point = LibReadPoint(name), save: false);
                    return RobotPointReply.Success(point);
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return RobotPointReply.Fail($"Đọc điểm {name} lỗi: {ex.Message}{NoteFailure(ex)}");
            }
            finally { _lock.Release(); }
        }

        /// <summary>Ghi tọa độ mới cho một điểm trong chương trình robot: gửi giá trị, lưu chương trình, đọc lại để so, rồi tải lại chương trình.</summary>
        public async Task<RobotReply> WritePointAsync(string name, RobotPoint point, CancellationToken ct = default)
        {
            if (!_connected) return RobotReply.Fail("Robot chưa kết nối, không ghi điểm.");
            if (!RobotPoint.IsValidName(name)) return RobotReply.Fail($"Tên điểm '{name}' không hợp lệ.");

            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string value = point.ToMelfa();
                string note = "", program = "";
                await Task.Run(() =>
                {
                    program = EditSession(() => Lib.ProgramSetVariable(name, value), save: true);

                    // Đọc lại từ bộ điều khiển để chắc giá trị đã đổi (không tin vào việc lệnh không báo lỗi)
                    RobotPoint back = default;
                    EditSession(() => back = LibReadPoint(name), save: false);
                    if (!SamePoint(back, point))
                        throw new InvalidOperationException(
                            $"Đã gửi lệnh ghi nhưng đọc lại {name} vẫn là {back.ToMelfa()} (cần {value}). Bộ điều khiển chưa nhận giá trị mới.");

                    // Chương trình đang nạp ở slot chạy vẫn là bản cũ: nạp lại để robot dùng giá trị mới
                    try { Lib.LoadProgram(program); note = "; đã nạp lại chương trình vào slot 1"; }
                    catch (Exception ex) { note = $"; CHƯA nạp lại được chương trình vào slot chạy ({ex.Message})"; }
                }, ct).ConfigureAwait(false);
                return RobotReply.Ok($"{program}: {name}={value}, đọc lại khớp{note}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return RobotReply.Fail($"Ghi điểm {name} lỗi: {ex.Message}{NoteFailure(ex)}");
            }
            finally { _lock.Release(); }
        }

        /// <summary>Hai điểm có trùng nhau không (sai khác dưới 0,01 mỗi trục, cùng cờ cấu hình).</summary>
        private static bool SamePoint(RobotPoint a, RobotPoint b)
            => Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01 && Math.Abs(a.Z - b.Z) < 0.01
               && Math.Abs(a.A - b.A) < 0.01 && Math.Abs(a.B - b.B) < 0.01 && Math.Abs(a.C - b.C) < 0.01
               && a.Flag1 == b.Flag1;

        private static readonly Regex ProgramName = new(@"^[A-Za-z0-9_\-]{1,32}$", RegexOptions.Compiled);

        /// <summary>
        /// Chương trình chứa điểm: ô cấu hình nếu có nhập; trống thì đọc tên chương trình đang nạp ở slot 1 (PRGRD).
        /// Slot 1 chưa nạp chương trình hoặc tên lạ thì báo lỗi. Gọi khi đang giữ khóa lệnh.
        /// </summary>
        private string ResolveProgram()
        {
            if (_s.PointProgram.Length > 0) return _s.PointProgram;

            string raw = RawCommand("PRGRD").Trim();
            if (raw.Length == 0)
                throw new InvalidOperationException(
                    "Ô 'Chương trình chứa điểm' để trống và slot 1 chưa nạp chương trình nào. Nhập tên chương trình trong cấu hình robot hoặc nạp chương trình vào slot 1.");
            if (!ProgramName.IsMatch(raw))
                throw new InvalidOperationException(
                    $"Ô 'Chương trình chứa điểm' để trống, đọc tên chương trình ở slot 1 được \"{Shorten(raw)}\" nhưng không dùng được. Nhập tên chương trình trong cấu hình robot.");
            _program = raw;
            return raw;
        }

        /// <summary>
        /// Mở chương trình chứa điểm ở slot soạn thảo, chạy việc, rồi lưu (save=true) hoặc đóng bỏ thay đổi. Luôn đóng chương trình.
        /// Trả tên chương trình đã dùng.
        /// </summary>
        private string EditSession(Action work, bool save)
        {
            RequireControl();
            var robot = Lib;
            string program = ResolveProgram();
            robot.ProgramOpen(program);
            bool done = false;
            try
            {
                work();
                if (save) { robot.ProgramSave(); done = true; }
            }
            finally
            {
                if (!done) { try { robot.ProgramNew(); } catch { } }   // đóng, bỏ thay đổi
            }
            return program;
        }

        /// <summary>Cắt chữ dài quá 120 ký tự (để hiển thị gọn trong log).</summary>
        private static string Shorten(string? text)
        {
            text ??= "";
            return text.Length <= 120 ? text : text[..120] + "…";
        }


        /// <summary>Dựng gói tin theo mẫu rồi gửi qua TCP tới chương trình robot (không chờ trả lời).</summary>

        /// <summary>Gửi một lệnh chữ tới robot qua thư viện (có khóa). Lỗi thì trả RobotReply.Fail.</summary>
        private async Task<RobotReply> SendAsync(string command, CancellationToken ct)
        {
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Task.Run(() => LibExecute(command), ct).ConfigureAwait(false);
                return RobotReply.Ok(command);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return RobotReply.Fail($"Gửi lệnh robot lỗi: {ex.Message}");
            }
            finally { _lock.Release(); }
        }

        /// <summary>Kết nối robot (qua thư viện Melfa.Robot). Kết nối cũ (nếu có) bị đóng trước.</summary>
        public async Task ConnectAsync(CancellationToken ct = default)
        {
            Disconnect();
            await Task.Run(LibConnect, ct).ConfigureAwait(false);

            // Chế độ gói tin: nối thêm một đường TCP tới chương trình robot nhận gói tin

            _connected = true;
        }

        /// <summary>Ngắt kết nối robot, mất quyền điều khiển.</summary>
        public void Disconnect()
        {
            _connected = false;
            _hasControl = false;

            try { LibClose(); } catch { }
            _robot = null;
        }

        /// <summary>Hủy: ngắt kết nối và giải phóng khóa.</summary>
        public void Dispose() { Disconnect(); _lock.Dispose(); }

        // ---------- GỌI THƯ VIỆN Melfa.Robot (chưa kiểm chứng; sửa ở đây nếu API khác) ----------

        private MelfaRobot Lib => (MelfaRobot)(_robot ?? throw new InvalidOperationException("Chưa kết nối robot."));

        /// <summary>Tạo đối tượng thư viện MelfaRobot, nối TCP và mở phiên làm việc.</summary>
        private void LibConnect()
        {
            // Hàm dựng: (host, port, số robot). Open(name): name là tên phiên tùy ý (chữ + số), KHÔNG phải tên robot.
            var robot = new MelfaRobot(_s.Ip, _s.Port, _s.RobotNo);
            robot.Connect();
            ApplyIoTimeout(robot);            // thư viện đọc không có timeout: robot không trả lời là treo vô hạn
            robot.Open(string.IsNullOrWhiteSpace(_s.ClientName) ? "VisionApp" : _s.ClientName.Trim());
            // Kết nối KHÔNG BAO GIỜ tự chiếm quyền hay bật servo (kể cả tự nối lại): người dùng bấm Chiếm quyền / Bật servo
            _hasControl = false;
            _robot = robot;
        }

        /// <summary>Gửi một lệnh chữ thô tới robot qua thư viện.</summary>
        private void LibExecute(string command) => Lib.Execute(command);

        /// <summary>
        /// Đọc một điểm của chương trình đang mở (LISTP). Lấy chữ từ IPosition.ToString() nếu có dạng (…)(f1,f2);
        /// không thì lấy các thuộc tính X,Y,Z,A,B,C và Flag1/Flag2 bằng reflection. Không xác định được cờ cấu hình
        /// thì BÁO LỖI (ghi sai cờ có thể làm tay robot đổi tư thế).
        /// </summary>
        private RobotPoint LibReadPoint(string name)
        {
            object? position = null;
            string? libError = null;
            try { position = Lib.ProgramGetPosition(name); }
            catch (Exception ex) { libError = ex.Message; }   // ví dụ không phân tích được điểm có trục thêm L1, L2

            if (position != null)
            {
                if (TryPoint(position, out var point, out string detail)) return point;
                libError = detail;
            }

            // Dự phòng: gọi lệnh LISTP thô (hàm private của thư viện) và tự phân tích chữ trả về
            string raw = LibRawCommand("LISTP" + name);
            if (RobotPoint.TryParse(raw, out var fromRaw)) return fromRaw;
            throw new InvalidOperationException(
                $"Không đọc được điểm {name}. Thư viện: {libError}. Chữ robot trả về cho LISTP: \"{Shorten(raw)}\"");
        }

        /// <summary>Vị trí hiện tại (PPOSF) thành RobotPoint, cùng cách đọc như điểm trong chương trình.</summary>
        private RobotPoint LibReadCurrent()
        {
            string? libError = null;
            try
            {
                object position = Lib.CurrentPositionP;
                if (TryPoint(position, out var point, out string detail)) return point;
                libError = detail;
            }
            catch (Exception ex) { libError = ex.Message; }

            string raw = LibRawCommand("PPOSF");
            if (RobotPoint.TryParse(raw, out var fromRaw)) return fromRaw;
            throw new InvalidOperationException($"Không đọc được vị trí hiện tại. Thư viện: {libError}. Chữ robot trả về cho PPOSF: \"{Shorten(raw)}\"");
        }

        /// <summary>Đổi đối tượng vị trí của thư viện thành RobotPoint: ưu tiên chữ (…)(f1,f2), không thì thuộc tính X..C + cờ.</summary>
        private static bool TryPoint(object position, out RobotPoint point, out string detail)
        {
            point = default;
            string text = position.ToString() ?? "";
            // Thư viện in có dấu cách giữa hai nhóm: "(x, y, ... , NaN, NaN) (7, 0)"; chấp nhận cả ")(" lẫn ") ("
            if (System.Text.RegularExpressions.Regex.IsMatch(text, @"\)\s*\(") && RobotPoint.TryParse(text, out point))
            {
                detail = "";
                return true;
            }

            var type = position.GetType();
            double? Get(string prop)
            {
                var pi = type.GetProperty(prop);
                if (pi?.GetValue(position) is { } v)
                {
                    try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { }
                }
                return null;
            }

            double?[] axes = { Get("X"), Get("Y"), Get("Z"), Get("A"), Get("B"), Get("C") };
            double? f1 = Get("Flag1") ?? Get("Structure"), f2 = Get("Flag2") ?? Get("Multiturn");
            if (axes.All(a => a.HasValue) && f1.HasValue)
            {
                point = new RobotPoint(axes[0]!.Value, axes[1]!.Value, axes[2]!.Value, axes[3]!.Value, axes[4]!.Value, axes[5]!.Value,
                                       (int)f1.Value, (int)(f2 ?? 0));
                detail = "";
                return true;
            }

            detail = $"không đọc đủ X..C và cờ từ {type.Name} (\"{Shorten(text)}\")";
            return false;
        }

        /// <summary>Lệnh thô, trả chữ robot trả về; robot báo lỗi lệnh thì trả "(lỗi) ..." (lỗi đường truyền vẫn ném ra để ngắt kết nối).</summary>
        private string LibRawCommand(string command)
        {
            try { return RawCommand(command); }
            catch (Exception ex) when (!IsLinkFailure(ex)) { return "(lỗi) " + ex.Message; }
        }

        /// <summary>
        /// Gửi một lệnh R-protocol "số robot;slot;lệnh" trên chính đường TCP của thư viện và đọc ĐỦ câu trả lời.
        /// Thư viện chỉ Read một lần vào bộ đệm 512 byte: câu trả lời bị chia gói hoặc dài thì phần còn lại nằm chờ và lệnh sau nhận lệch.
        /// Ở đây: xả dữ liệu cũ còn sót trước khi gửi, rồi đọc tiếp khi câu trả lời chưa trọn (điểm chưa đóng ngoặc) trong tối đa 300 ms.
        /// Khóa trên đối tượng MelfaRobot (cùng khóa thư viện dùng) để không chen lệnh với thư viện. Trả phần sau "QoK"; robot báo lỗi thì ném lỗi.
        /// </summary>
        private string RawCommand(string command, int slot = 1)
        {
            var robot = Lib;
            if (StreamField?.GetValue(robot) is not NetworkStream stream)
                throw new InvalidOperationException("Không lấy được đường truyền của thư viện Melfa.Robot (trường _Stream).");

            lock (robot)
            {
                var buffer = new byte[2048];
                while (stream.DataAvailable) stream.Read(buffer, 0, buffer.Length);     // câu trả lời cũ còn sót

                byte[] cmd = Encoding.ASCII.GetBytes($"{robot.RobotNumber};{slot};{command}");
                stream.Write(cmd, 0, cmd.Length);

                var text = new StringBuilder();
                int n = stream.Read(buffer, 0, buffer.Length);                          // có ReadTimeout (ApplyIoTimeout)
                if (n <= 0) throw new IOException("Robot đã đóng kết nối.");
                text.Append(Encoding.ASCII.GetString(buffer, 0, n));

                long deadline = Environment.TickCount64 + 300;
                while (true)
                {
                    if (stream.DataAvailable)
                    {
                        n = stream.Read(buffer, 0, buffer.Length);
                        if (n <= 0) break;
                        text.Append(Encoding.ASCII.GetString(buffer, 0, n));
                        continue;
                    }
                    if (LooksComplete(text.ToString()) || Environment.TickCount64 > deadline) break;
                    Thread.Sleep(5);
                }

                string ret = text.ToString();
                if (ret.StartsWith("QoK", StringComparison.OrdinalIgnoreCase)) return ret[3..].TrimEnd('\r', '\n');
                throw new InvalidOperationException($"Robot từ chối lệnh {command}: {ret.Trim()}");
            }
        }

        private static readonly FieldInfo? StreamField =
            typeof(MelfaRobot).GetField("_Stream", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>Câu trả lời đã trọn: lỗi (không phải QoK), không có tọa độ, hoặc số ngoặc mở = đóng và có đủ nhóm cờ khi là điểm vị trí.</summary>
        private static bool LooksComplete(string text)
        {
            if (!text.StartsWith("QoK", StringComparison.OrdinalIgnoreCase)) return text.Length > 3;
            int open = text.Count(c => c == '('), close = text.Count(c => c == ')');
            if (open == 0) return true;
            if (open != close) return false;
            // Điểm vị trí P có 2 nhóm (tọa độ)(cờ); điểm khớp J chỉ 1 nhóm: chưa phân biệt được thì đợi thêm cho chắc
            return open >= 2;
        }

        /// <summary>Thời gian chờ tối đa cho mỗi lệnh gửi / nhận robot. Quá hạn = coi như robot không trả lời.</summary>
        private const int IoTimeoutMs = 8000;

        /// <summary>
        /// MelfaRobot.DoCommandInternal đọc bằng NetworkStream.Read không timeout và giữ lock(this): robot không trả lời thì mọi lệnh
        /// (kể cả Disconnect) đứng mãi. Đặt ReadTimeout/WriteTimeout trên luồng riêng tư của thư viện để lệnh quá hạn ném IOException.
        /// </summary>
        private static void ApplyIoTimeout(MelfaRobot robot)
        {
            try
            {
                var field = typeof(MelfaRobot).GetField("_Stream",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (field?.GetValue(robot) is System.Net.Sockets.NetworkStream stream)
                {
                    stream.ReadTimeout = IoTimeoutMs;
                    stream.WriteTimeout = IoTimeoutMs;
                }
            }
            catch (Exception) { /* không đặt được thì chạy như cũ */ }
        }

        /// <summary>Lỗi đường truyền (quá hạn, đứt, đã đóng): kết nối với thư viện không còn dùng được.</summary>
        private static bool IsLinkFailure(Exception ex)
            => ex is System.IO.IOException or ObjectDisposedException or System.Net.Sockets.SocketException
               || ex.InnerException is System.IO.IOException or System.Net.Sockets.SocketException;

        /// <summary>
        /// Nếu lỗi là lỗi đường truyền thì bỏ kết nối (để app báo mất kết nối và tự nối lại / bấm Kết nối lại được) và trả câu giải thích.
        /// Lỗi khác (robot trả lời lỗi lệnh) thì giữ nguyên kết nối.
        /// </summary>
        private string NoteFailure(Exception ex)
        {
            if (!IsLinkFailure(ex)) return "";
            _connected = false;
            _hasControl = false;
            var robot = _robot as MelfaRobot;
            _robot = null;
            if (robot != null) CloseInBackground(robot);
            return $" → Robot không trả lời trong {IoTimeoutMs / 1000} giây hoặc đứt kết nối: đã ngắt kết nối với robot, hãy kiểm tra robot (alarm, chương trình đang chạy, mạng) rồi Kết nối lại.";
        }

        /// <summary>Đóng phiên robot trên luồng nền (đóng có thể treo nếu robot không trả lời, nên không chờ).</summary>
        private static void CloseInBackground(MelfaRobot r)
        {
            var task = Task.Run(() =>
            {
                try { r.Close(); } catch { }
                try { r.Disconnect(); } catch { }
            });
            try { task.Wait(2000); } catch { }          // chờ tối đa 2 giây: không treo giao diện nếu robot im lặng
        }

        /// <summary>Đóng phiên thư viện robot (nếu có).</summary>
        private void LibClose()
        {
            if (_robot is not MelfaRobot r) return;
            CloseInBackground(r);
        }
    }
}
