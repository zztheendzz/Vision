using Communication.Common;
using Communication.Common.Config;
using Communication.Plc;
using Machine.Signals;
using Vision.Core;
using Vision.Execution;
using Vision.Geometry;
using Vision.Graph;
using Vision.Tools.Locate;
using Machine.Calibration;
using Machine.Records;

namespace Machine.Cycle
{
    /// <summary>Kết quả của một lần ghi độ bù, để hiện trong Output và thanh trạng thái.</summary>
    public sealed record DispatchResult(bool Attempted, bool Success, string Message);

    /// <summary>
    /// Ghi độ bù xuống PLC sau một lần CHẠY THẬT. Đây là đường DUY NHẤT gửi độ bù: app không gửi gì thẳng cho robot.
    /// C# ghi (dX, dY, 0, dRz) vào thanh ghi Calib X, Y, Z, R của PLC (địa chỉ ở Bảng tín hiệu PLC), PLC chuyển cho robot.
    ///
    /// Luật (an toàn là trên hết):
    ///  - Chạy thử / học mẫu: KHÔNG ghi.
    ///  - Có node lỗi cấu hình hoặc lỗi hệ thống: KHÔNG ghi gì, báo lỗi.
    ///  - Không thấy vật hoặc tool độ bù không ra kết quả: KHÔNG ghi gì. NG do PLC báo bằng bit NG như thường lệ.
    ///  - Ghi đặt và gắp: kiểm tra hết mọi nhóm trước, rồi mới ghi. Nhóm sau lỗi thì báo rõ nhóm trước đã ghi.
    /// </summary>
    public sealed class OffsetDispatcher
    {
        public const string PlaceToolId = "PlaceCompensation";
        public const string PickToolId = "PickCompensation";

        /// <summary>Cài đặt ghi độ bù: lấy độ bù của tool nào và giới hạn an toàn.</summary>
        private sealed record Settings(bool WantPlace, bool WantPick, double MaxMm, double MaxDeg, DeviceConfig? Source);

        private readonly DeviceManager _devices;
        private readonly Func<PlcMap?> _plcMap;

        /// <param name="plcMap">Lấy bảng tín hiệu PLC hiện hành (chứa địa chỉ các thanh ghi Calib).</param>
        public OffsetDispatcher(DeviceManager devices, Func<PlcMap?> plcMap)
        {
            _devices = devices;
            _plcMap = plcMap;
        }
        //gửi tới kết quả ???
        public async Task<DispatchResult> DispatchAsync(
            VisionGraph graph, GraphRunResult run, RunMode mode, CancellationToken ct = default)
        {
            if (mode != RunMode.Live)
                return new DispatchResult(false, true, "Không phải chạy thật: không ghi độ bù.");

            // 1. Có node lỗi: không ghi gì
            foreach (var node in graph.Nodes)
            {
                if (!run.Nodes.TryGetValue(node.Id, out var nr)) continue;
                if (nr.Result?.Status is ResultStatus.ConfigError or ResultStatus.SystemError)
                    return new DispatchResult(false, false, $"{node.ToolName} bị lỗi ({nr.Message}): KHÔNG ghi độ bù.");
            }

            // 2. Cài đặt: ghi độ bù của tool nào
            var s = ReadSettings();
            if (!s.WantPlace && !s.WantPick)
                return new DispatchResult(false, true, $"Đang chọn '{DeviceSchemas.PlcSourceNone}': không ghi độ bù xuống PLC.");

            // 3. Chỉ xét node trên NHÁNH ĐANG CHẠY (bảng FOV chọn nhánh / camera). Mỗi tool đã chọn:
            //    0 node trên nhánh (vd nhánh chỉ đọc QR) → không ghi độ bù của tool đó, không lỗi
            //    (riêng cả đồ thị không có node nào thì vẫn báo lỗi cấu hình); 1 node → ghi; từ 2 node → lỗi.
            VisionNode? placeNode = null, pickNode = null;
            if (s.WantPlace && !TryFindOnBranch(graph, run, PlaceToolId, out placeNode, out string? e1))
                return new DispatchResult(false, false, e1!);
            if (s.WantPick && !TryFindOnBranch(graph, run, PickToolId, out pickNode, out string? e2))
                return new DispatchResult(false, false, e2!);
            bool doPlace = s.WantPlace && placeNode != null;
            bool doPick = s.WantPick && pickNode != null;
            if (!doPlace && !doPick)
                return new DispatchResult(false, true, "Nhánh đang chạy không có node Place / Pick (vd chỉ đọc QR): không ghi độ bù.");

            // 4. Lấy độ bù. Không thấy vật hoặc thiếu kết quả (trên nhánh đang chạy): không ghi, NG do PLC báo
            bool anyNoResult = graph.Nodes.Any(n => run.Nodes.TryGetValue(n.Id, out var r) && !r.OffBranch
                                                    && r.Result?.Status == ResultStatus.NoResult);
            RobotOffset placeOffset = default, pickOffset = default;
            bool havePlace = !doPlace || TryGetOffset(run, placeNode!, "Correction", out placeOffset);
            bool havePick = !doPick || TryGetOffset(run, pickNode!, "Offset", out pickOffset);
            if (anyNoResult || !havePlace || !havePick)
                return new DispatchResult(false, true,
                    "Không có độ bù (không thấy vật hoặc thiếu kết quả của tool đã chọn): KHÔNG ghi thanh ghi Calib nào. NG do PLC báo bằng bit NG.");

            // 5. Bảng tín hiệu và PLC
            var map = _plcMap();
            if (map == null)
                return new DispatchResult(true, false, "Chưa có bảng tín hiệu PLC: KHÔNG ghi được độ bù.");

            var plc = MachinePlc.Driver(_devices);
            if (plc == null)
                return new DispatchResult(true, false, MachinePlc.MissingText(_devices) + " KHÔNG ghi được độ bù.");

            // 6. Danh sách nhóm cần ghi
            var jobs = new List<(string Name, string Prefix, RobotOffset Offset, string Note)>();
            if (doPlace)
                jobs.Add(("đặt", PlcOffsetWriter.PlacePrefix, placeOffset,
                    ConventionNote("PlaceCompensation", ReadEnum(placeNode!, PlaceOffsetConvention.Additive), PlaceOffsetConvention.Additive)));
            if (doPick)
                jobs.Add(("gắp", PlcOffsetWriter.PickPrefix, pickOffset,
                    ConventionNote("PickCompensation", ReadEnum(pickNode!, OffsetConvention.AboutRobotOrigin), OffsetConvention.Additive)));

            // 7. Kiểm tra hết mọi nhóm trước khi ghi nhóm đầu tiên
            if (jobs.Count > 1)
            {
                string? overlap = PlcOffsetWriter.FindOverlapBetween(map, jobs.Select(j => j.Prefix).ToArray());
                if (overlap != null)
                    return new DispatchResult(true, false, $"Nhóm thanh ghi đặt và gắp trùng nhau: {overlap} KHÔNG ghi gì.");
            }
            foreach (var job in jobs)
            {
                var check = await PlcOffsetWriter.WriteAsync(plc, map, job.Offset.Dx, job.Offset.Dy, 0, job.Offset.Drz,
                                                             s.MaxMm, s.MaxDeg, ct, job.Prefix, dryRun: true);
                if (!check.Success)
                    return new DispatchResult(true, false, $"Độ bù {job.Name} {job.Offset} không ghi được: {check.Message}. KHÔNG ghi gì.");
            }

            // 8. Ghi thật
            var done = new List<string>();
            foreach (var job in jobs)
            {
                var result = await PlcOffsetWriter.WriteAsync(plc, map, job.Offset.Dx, job.Offset.Dy, 0, job.Offset.Drz,
                                                              s.MaxMm, s.MaxDeg, ct, job.Prefix);
                if (!result.Success)
                {
                    string already = done.Count == 0 ? "" : $" Đã ghi trước đó: {string.Join(" | ", done)}.";
                    return new DispatchResult(true, false, $"Ghi độ bù {job.Name} {job.Offset} vào PLC thất bại: {result.Message}.{already}");
                }
                done.Add($"{job.Name}: {result.Message}{job.Note}");
            }

            return new DispatchResult(true, true, $"Đã ghi độ bù vào PLC. {string.Join(" | ", done)}");
        }

        // ================= CÀI ĐẶT =================

        /// <summary>
        /// Đọc cài đặt ghi độ bù. Hiện lấy từ cấu hình robot đầu tiên đang bật (ô PlcSource, MaxOffsetMm, MaxOffsetDeg).
        /// Không có robot nào: mặc định chỉ ghi độ bù đặt, giới hạn 50 mm / 30°.
        /// Muốn chuyển cài đặt sang Bảng tín hiệu PLC thì chỉ sửa hàm này.
        /// </summary>
        private Settings ReadSettings()
        {
            var cfg = MachinePlc.Robot(_devices);

            string source = cfg?.GetString("PlcSource").Trim() ?? "";
            if (source.Length == 0) source = DeviceSchemas.PlcSourcePlace;

            bool place = source == DeviceSchemas.PlcSourcePlace || source == DeviceSchemas.PlcSourceBoth;
            bool pick = source == DeviceSchemas.PlcSourcePick || source == DeviceSchemas.PlcSourceBoth;
            double maxMm = cfg?.GetDouble("MaxOffsetMm", 50) ?? 50;
            double maxDeg = cfg?.GetDouble("MaxOffsetDeg", 30) ?? 30;

            return new Settings(place, pick, maxMm, maxDeg, cfg);
        }

        // ================= GHI MỘT NHÓM (chụp cố định) =================

        /// <summary>
        /// Ghi một độ bù đã tính sẵn (chụp tại vị trí cố định) vào nhóm thanh ghi đặt (Pos.Calib) hoặc gắp (Pos.CalibPick)
        /// của PLC chính, giới hạn an toàn lấy từ cấu hình robot. Trước đây nằm trong AutoCalibrationViewModel.
        /// </summary>
        public async Task<(bool Ok, string Message)> WriteOneAsync(RobotOffset offset, bool place, CancellationToken ct)
        {
            var map = _plcMap();
            if (map == null) return (false, "Chưa có bản đồ tín hiệu PLC.");

            var plc = MachinePlc.Driver(_devices);
            if (plc == null) return (false, MachinePlc.MissingText(_devices));

            var s = ReadSettings();
            string prefix = place ? PlcOffsetWriter.PlacePrefix : PlcOffsetWriter.PickPrefix;
            var result = await PlcOffsetWriter.WriteAsync(plc, map, offset.Dx, offset.Dy, 0, offset.Drz, s.MaxMm, s.MaxDeg, ct, prefix);
            return (result.Success, result.Message);
        }

        // ================= HỖ TRỢ =================

        /// <summary>
        /// Node của tool trên nhánh đang chạy (không bị bỏ qua vì khác nhánh / khác camera). true + node = null: nhánh không có
        /// node này (không ghi, không lỗi). false: cả đồ thị không có node nào (lỗi cấu hình) hoặc nhánh có từ 2 node.
        /// </summary>
        private static bool TryFindOnBranch(VisionGraph graph, GraphRunResult run, string toolId, out VisionNode? node, out string? error)
        {
            node = null;
            error = null;
            var all = graph.Nodes.Where(n => n.ToolName == toolId).ToList();
            if (all.Count == 0)
            {
                error = $"Đồ thị không có node {toolId}, nhưng cài đặt đang chọn ghi độ bù của tool này.";
                return false;
            }
            var onBranch = all.Where(n => run.Nodes.TryGetValue(n.Id, out var r) && !r.OffBranch).ToList();
            if (onBranch.Count > 1)
            {
                error = $"Nhánh đang chạy có {onBranch.Count} node {toolId}: chưa biết ghi cái nào. Mỗi nhánh giữ một node.";
                return false;
            }
            node = onBranch.FirstOrDefault();
            return true;
        }

        /// <summary>Lấy độ bù (RobotOffset) từ cổng ra của node, chỉ khi node chạy OK. Không có thì false.</summary>
        private static bool TryGetOffset(GraphRunResult run, VisionNode node, string port, out RobotOffset offset)
        {
            offset = default;
            return run.Nodes.TryGetValue(node.Id, out var nr)
                   && nr.Result is { Status: ResultStatus.Ok } result
                   && result.TryGet<RobotOffset>(port, out offset);
        }

        /// <summary>Đọc tham số "Convention" (quy ước áp độ bù) của node; không có hoặc sai thì dùng fallback.</summary>
        private static T ReadEnum<T>(VisionNode node, T fallback) where T : struct, Enum
        {
            if (!node.Parameters.TryGetValue("Convention", out var value)) return fallback;
            if (value is T t) return t;
            return Enum.TryParse(value?.ToString(), true, out T parsed) ? parsed : fallback;
        }

        /// <summary>Câu lưu ý khi tool đang dùng quy ước độ bù khác quy ước mong đợi; giống nhau thì chuỗi rỗng.</summary>
        private static string ConventionNote<T>(string tool, T convention, T expected) where T : struct, Enum
            => EqualityComparer<T>.Default.Equals(convention, expected)
                ? ""
                : $" (Lưu ý: {tool} đang dùng quy ước {convention}, PLC/robot phải áp độ bù theo quy ước đó, không phải cộng thẳng)";
    }
}
