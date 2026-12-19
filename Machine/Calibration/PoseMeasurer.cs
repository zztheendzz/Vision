using HalconDotNet;
using Machine.Fov;
using Machine.Run;
using Vision.Core;
using Vision.Execution;
using Vision.Geometry;
using Vision.Graph;
using Vision.Services;

namespace Machine.Calibration
{
    /// <summary>
    /// Đo tư thế vật cho hiệu chuẩn / chụp cố định. Trước đây là RunViewModel.MeasurePoseAsync.
    /// Chụp ảnh mới (chỉ camera của FOV), chạy thử đồ thị (DryRun, không ghi PLC) với file mẫu riêng của FOV,
    /// rồi lấy Pose của node Find Shape NẰM TRÊN NHÁNH camera đó. Bảng FOV trống thì như cũ: mọi camera, mọi nhánh.
    /// </summary>
    public static class PoseMeasurer
    {
        /// <summary>
        /// Trả null nếu không thấy vật. Ném InvalidOperationException nếu FOV chưa khai báo / đang tắt,
        /// đồ thị hoặc nhánh không có Find Shape, hoặc Find Shape lỗi cấu hình / hệ thống.
        /// </summary>
        /// <param name="grab">Chụp ảnh mới: (camera chỉ định theo FOV, null = mọi camera) → tên camera → ảnh. Hàm này Dispose các ảnh.</param>
        /// <param name="log">Log cảnh báo của bước đo.</param>
        public static async Task<Pose2D?> MeasureAsync(
            VisionGraph graph,
            int fov,
            FovTable? table,
            string? firstCamera,
            Func<string?, CancellationToken, Task<Dictionary<string, HImage>>> grab,
            IVisionLogger logger,
            Action<string> log,
            CancellationToken ct)
        {
            if (!graph.Nodes.Any(n => n.ToolName == "FindShape"))
                throw new InvalidOperationException("Đồ thị không có node Find Shape để đo vị trí vật.");

            var plan = GraphRunner.Plan(graph, RunMode.DryRun, fov, table, firstCamera, needDisplay: false);
            if (plan.Error != null)
                throw new InvalidOperationException(plan.Error + ". Mở Công cụ > Bảng FOV để khai báo.");
            var options = plan.Options!;

            Dictionary<string, HImage>? sources = null;
            GraphRunResult? run = null;
            try
            {
                // Chỉ chụp camera của FOV này (null = bảng FOV trống: mọi camera)
                sources = await grab(plan.OnlyCamera, ct).ConfigureAwait(false);

                run = await GraphRunner.ExecuteAsync(graph, options, sources, logger, null, ct).ConfigureAwait(false);

                var node = PickMeasureNode(graph, run, options, fov, log);

                if (!run.Nodes.TryGetValue(node.Id, out var nodeRun) || nodeRun.Result == null)
                    throw new InvalidOperationException($"Node Find Shape '{NodeLabel(node)}' không chạy (FOV {fov}).");

                var status = nodeRun.Result.Status;
                if (status is ResultStatus.ConfigError or ResultStatus.SystemError)
                    throw new InvalidOperationException($"Find Shape '{NodeLabel(node)}' bị lỗi: {nodeRun.Message}");
                if (status != ResultStatus.Ok)
                    return null;

                return nodeRun.Result.TryGet<Pose2D>("Pose", out var pose) ? pose : null;
            }
            finally
            {
                run?.Dispose();
                if (sources != null)
                    foreach (var image in sources.Values) image.Dispose();
            }
        }

        /// <summary>
        /// Chọn node Find Shape để đo: chỉ xét node trên nhánh camera của FOV (không OffBranch).
        /// Nhiều node thì ưu tiên node có dòng trong bảng FOV của FOV này (đường dẫn mẫu riêng);
        /// vẫn còn nhiều thì lấy node đầu tiên và ghi cảnh báo vào log.
        /// </summary>
        private static VisionNode PickMeasureNode(VisionGraph graph, GraphRunResult run, RunOptions options, int fov, Action<string> log)
        {
            var onBranch = graph.Nodes
                .Where(n => n.ToolName == "FindShape")
                .Where(n => !(run.Nodes.TryGetValue(n.Id, out var nr) && nr.OffBranch))
                .ToList();

            if (onBranch.Count == 0)
                throw new InvalidOperationException(
                    $"Không có node Find Shape nào trên nhánh camera '{options.ActiveCamera}' của FOV {fov}.");

            if (onBranch.Count == 1) return onBranch[0];

            var inTable = onBranch.Where(n => options.NodePaths.ContainsKey(n.Id)).ToList();
            var pool = inTable.Count > 0 ? inTable : onBranch;
            if (pool.Count > 1)
                log($"[đo - CẢNH BÁO] FOV {fov} có {pool.Count} node Find Shape, dùng '{NodeLabel(pool[0])}'. " +
                    "Nên để mỗi FOV chỉ một Find Shape đo mốc, hoặc chỉ khai báo node đó trong bảng FOV.");
            return pool[0];
        }

        /// <summary>Tên hiển thị của node: mô tả nếu có, không thì tên tool.</summary>
        private static string NodeLabel(VisionNode node)
            => string.IsNullOrWhiteSpace(node.Description) ? node.ToolName : node.Description.Trim();
    }
}
