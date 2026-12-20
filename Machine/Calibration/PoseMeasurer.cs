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
        /// <param name="onMeasured">
        /// Nhận ảnh + hình model tìm được để hiển thị (cả khi không thấy vật hoặc Find Shape lỗi). Bên nhận SỞ HỮU snapshot
        /// và phải Dispose. Null = không cần hiển thị (không tạo hình, giải phóng hết như cũ).
        /// </param>
        public static async Task<Pose2D?> MeasureAsync(
            VisionGraph graph,
            int fov,
            FovTable? table,
            string? firstCamera,
            Func<string?, CancellationToken, Task<Dictionary<string, HImage>>> grab,
            IVisionLogger logger,
            Action<string> log,
            CancellationToken ct,
            Action<MeasureSnapshot>? onMeasured = null)
        {
            if (!graph.Nodes.Any(n => n.ToolName == "FindShape"))
                throw new InvalidOperationException("Đồ thị không có node Find Shape để đo vị trí vật.");

            var plan = GraphRunner.Plan(graph, RunMode.DryRun, fov, table, firstCamera, needDisplay: onMeasured != null);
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

                VisionNode node;
                try { node = PickMeasureNode(graph, run, options, fov, log); }
                catch (InvalidOperationException ex) { Publish(null, null, ex.Message); throw; }

                if (!run.Nodes.TryGetValue(node.Id, out var nodeRun) || nodeRun.Result == null)
                {
                    string error = $"Node Find Shape '{NodeLabel(node)}' không chạy (FOV {fov}).";
                    Publish(node, null, error);
                    throw new InvalidOperationException(error);
                }

                var status = nodeRun.Result.Status;
                if (status is ResultStatus.ConfigError or ResultStatus.SystemError)
                {
                    string error = $"Find Shape '{NodeLabel(node)}' bị lỗi: {nodeRun.Message}";
                    Publish(node, nodeRun, error);
                    throw new InvalidOperationException(error);
                }

                Pose2D? found = status == ResultStatus.Ok && nodeRun.Result.TryGet<Pose2D>("Pose", out var pose) ? pose : null;
                Publish(node, nodeRun, found != null ? "OK" : "không thấy vật", found);
                return found;
            }
            finally
            {
                run?.Dispose();      // đã giao cho snapshot thì run = null, không Dispose ở đây
                if (sources != null)
                    foreach (var image in sources.Values) image.Dispose();
            }

            // Giao ảnh (bản sao) + hình của node Find Shape cho bên hiển thị, kèm quyền sở hữu lượt chạy.
            // Lỗi khi dựng snapshot không được làm hỏng phép đo: bỏ qua phần hiển thị.
            void Publish(VisionNode? node, NodeRun? nodeRun, string message, Pose2D? found = null)
            {
                if (onMeasured == null || sources == null || run == null) return;

                MeasureSnapshot? snapshot = null;
                try
                {
                    string? camera = options.ActiveCamera != null && sources.ContainsKey(options.ActiveCamera)
                        ? options.ActiveCamera
                        : sources.Keys.FirstOrDefault();
                    HImage? image = camera != null ? sources[camera].CopyImage() : null;

                    var overlays = nodeRun?.Result?.DisplayObjects
                                       .Where(o => o != null && o is not HImage && o.IsInitialized())
                                       .ToList()
                                   ?? new List<HObject>();

                    snapshot = new MeasureSnapshot(fov, camera, image, run, overlays, found,
                                                   node != null ? NodeLabel(node) : "", message);
                    run = null;      // snapshot sở hữu lượt chạy từ đây
                }
                catch (HalconException)
                {
                    snapshot?.Dispose();
                    return;
                }

                onMeasured(snapshot);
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
