using HalconDotNet;
using Machine.Cycle;
using Machine.Fov;
using Machine.Records;
using Vision.Core;
using Vision.Execution;
using Vision.Graph;
using Vision.Runtime;
using Vision.Services;
using Vision.Tools.Bases;

namespace Machine.Run
{
    /// <summary>
    /// Kế hoạch một lượt chạy: RunOptions đã điền theo bảng FOV.
    /// Error khác null = không chạy được (FOV chưa khai báo / đang tắt), Options = null.
    /// </summary>
    public sealed record RunPlan(
        RunOptions? Options,
        string? Error,
        string? OnlyCamera,                  // khác null: bảng FOV gán camera này (rỗng = mọi camera)
        string? FovNote,                     // dòng log "[FOV x] camera ..., n node có đường dẫn riêng"
        IReadOnlyList<string> Warnings);

    /// <summary>Kết quả phần "sau khi chạy đồ thị": kết luận, QR, ghi độ bù, lưu ảnh.</summary>
    public sealed record RunFinish(
        RunVerdict Verdict,                  // kết luận cuối (ghi độ bù lỗi thì thành Error)
        QrState Qr,
        IReadOnlyList<string> OkCodes,       // mã QR của lượt chạy thật OK: đưa vào hàng đợi mã test
        DispatchResult Dispatch,
        bool DispatchReported,               // chạy thật hoặc có thử ghi: cần báo kết quả ghi độ bù
        string? SavedFolder,                 // đã lưu vào đâu (null = không lưu / lưu lỗi)
        RunVerdict? SavedVerdict,
        string? SaveError);





















    /// <summary>
    /// Chạy đồ thị cho MỘT lượt, không dính giao diện: dùng chung cho chạy tay, học mẫu, đo vị trí (calib) và chạy tự động.
    ///
    ///   Plan          → RunOptions theo bảng FOV
    ///   ExecuteAsync  → khởi tạo tool + chạy đồ thị (luồng nền). Trả GraphRunResult, NGƯỜI GỌI sở hữu và Dispose.
    ///   FinishAsync   → kết luận OK/NG + QR, ghi lịch sử QR, ghi độ bù xuống PLC, lưu ảnh và kết quả.
    ///
    /// Tách Execute / Finish để giao diện kịp hiện ảnh trước khi ghi PLC và lưu đĩa (như trước).
    /// GraphRunner KHÔNG sở hữu ảnh đầu vào: người gọi Dispose sau khi xong cả hai bước.
    /// </summary>
    public sealed class GraphRunner
    {
        private readonly OffsetDispatcher _dispatcher;
        private long _cycleId;

        /// <summary>Tạo bộ chạy đồ thị, dùng bộ ghi độ bù xuống PLC.</summary>
        public GraphRunner(OffsetDispatcher dispatcher) => _dispatcher = dispatcher;

        // ================= 1. KẾ HOẠCH =================

        /// <summary>Lập kế hoạch chạy đồ thị theo FOV: tra bảng FOV để chọn nhánh / camera / đường dẫn file. Có lỗi cấu hình thì trả lỗi, không chạy.</summary>
        public static RunPlan Plan(
            VisionGraph graph,
            RunMode mode,
            int fov,
            FovTable? table,
            string? firstCamera,
            Guid? targetNode = null,
            bool previewOnly = false,
            bool needDisplay = true)
        {
            var options = new RunOptions
            {
                Mode = mode,
                NeedDisplay = needDisplay,
                Fov = fov,
                TargetNodeId = targetNode
            };

            string? onlyCamera = null;
            string? fovNote = null;
            var warnings = new List<string>();

            // Bảng FOV: số FOV quyết định camera chụp, nhánh chạy, file mẫu và file hiệu chuẩn
            if (table is { Entries.Count: > 0 } && options.Fov >= 0)
            {
                var entry = table.Find(options.Fov);
                if (entry == null || !entry.Enabled)
                {
                    string why = entry == null
                        ? $"FOV {options.Fov} chưa có trong bảng FOV"
                        : $"FOV {options.Fov} đang bị tắt trong bảng FOV";
                    return new RunPlan(null, why, null, null, warnings);
                }

                options.ActiveCamera = entry.Camera;
                options.FirstCamera = firstCamera;
                foreach (var n in entry.Nodes)
                    options.NodePaths[n.NodeId] = (n.ModelPath, n.CalibrationPath);

                var present = graph.Nodes.Select(x => x.Id).ToHashSet();
                foreach (var n in entry.Nodes.Where(n => !present.Contains(n.NodeId)))
                    warnings.Add($"[FOV {entry.Fov} - CẢNH BÁO] Node '{n.Label}' trong bảng FOV không còn trong recipe này, bỏ qua dòng đó.");

                // Node đầu nhánh: chỉ chạy các nhánh này (bỏ dòng có node không còn trong recipe)
                foreach (var b in entry.Branches ?? new())
                {
                    if (present.Contains(b.NodeId)) options.BranchStarts.Add(b.NodeId);
                    else warnings.Add($"[FOV {entry.Fov} - CẢNH BÁO] Nhánh '{b.Label}' trong bảng FOV không còn trong recipe này, bỏ qua dòng đó.");
                }
                if ((entry.Branches?.Count ?? 0) > 0 && options.BranchStarts.Count == 0)
                    return new RunPlan(null, $"FOV {entry.Fov}: mọi nhánh chọn trong bảng FOV đều không còn trong recipe này", null, null, warnings);

                onlyCamera = entry.Camera;
                fovNote = $"[FOV {entry.Fov}] camera '{entry.Camera}', {entry.Nodes.Count} node có đường dẫn riêng" +
                          (options.BranchStarts.Count > 0 ? $", chạy {options.BranchStarts.Count} nhánh đã chọn" : ", chạy mọi nhánh của camera");
            }

            if (previewOnly)
            {
                // Chỉ xem trước: các node FindShape tạo mẫu và vẽ viền nhưng không ghi file (chỉ cho lượt này)
                foreach (var shapeNode in graph.Nodes.Where(n => n.ToolName == "FindShape"))
                    options.SetParameter(shapeNode, "PreviewOnly", true);
            }

            return new RunPlan(options, null, onlyCamera, fovNote, warnings);
        }

        // ================= 2. CHẠY ĐỒ THỊ =================

        /// <summary>
        /// Đưa ảnh vào options, khởi tạo tool rồi chạy đồ thị trên luồng nền.
        /// onNodeFinished: gọi sau mỗi node, CÓ THỂ từ luồng nền (giao diện tự chuyển về UI thread).
        /// Hủy thì ném OperationCanceledException. Người gọi sở hữu GraphRunResult trả về.
        /// </summary>
        public static async Task<GraphRunResult> ExecuteAsync(
            VisionGraph graph,
            RunOptions options,
            IReadOnlyDictionary<string, HImage>? images,
            IVisionLogger logger,
            Action<VisionNode, NodeRun>? onNodeFinished,
            CancellationToken ct)
        {
            if (images != null) SeedImages(options, images);

            var executor = new GraphExecutor(logger);
            if (onNodeFinished != null) executor.NodeFinished += onNodeFinished;
            try
            {
                return await Task.Run(() =>
                {
                    InitializeTools(graph, options, logger, ct);
                    return executor.Run(graph, options, ct);
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                if (onNodeFinished != null) executor.NodeFinished -= onNodeFinished;
            }
        }

        /// <summary>Đưa ảnh camera vào RunOptions: node Camera Image chọn theo tên camera; camera đầu tiên cũng là "Image".</summary>
        private static void SeedImages(RunOptions options, IReadOnlyDictionary<string, HImage> sources)
        {
            bool first = true;
            foreach (var (name, image) in sources)
            {
                options.SetSeed("Image@" + name, image);
                if (first) options.SetSeed("Image", image);
                first = false;
            }
        }

        /// <summary>Nạp tài nguyên cho các tool cần (shape model...). Chạy trên thread nền.</summary>
        private static void InitializeTools(VisionGraph graph, RunOptions options, IVisionLogger logger, CancellationToken ct)
        {
            var context = new ToolContext(options.Mode, ct, logger, options.NeedDisplay);

            foreach (var node in graph.Nodes)
            {
                ct.ThrowIfCancellationRequested();

                // Tool đã nạp rồi thì giữ nguyên (mẫu shape, hiệu chuẩn):
                // Initialize sẽ Release trước nên gọi lại mỗi chu kỳ là bỏ cache và đọc lại file
                if (node.Tool is StatefulToolBase { IsInitialized: true }) continue;

                try
                {
                    node.Tool.Initialize(context);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Node '{node.ToolName}' không khởi tạo được: {ex.Message}", ex);
                }
            }
        }

        // ================= 3. SAU KHI CHẠY =================

        /// <summary>
        /// Kết luận, ghi lịch sử QR, ghi độ bù (chỉ chạy thật), lưu ảnh và kết quả.
        /// fullRun = chạy cả đồ thị (không phải "chạy tới node", không phải xem mẫu).
        /// saveFolder = null: không lưu. images = null (không chụp camera): không lưu.
        /// Lỗi lưu không ném ra (trả trong SaveError); lỗi ghi độ bù / hủy thì ném như trước.
        /// </summary>
        public async Task<RunFinish> FinishAsync(
            VisionGraph graph,
            GraphRunResult run,
            RunMode mode,
            bool fullRun,
            IReadOnlyDictionary<string, HImage>? images,
            DateTime startedAt,
            long durationMs,
            string? saveFolder,
            CancellationToken ct)
        {
            var verdict = CycleRecordBuilder.Evaluate(graph, run).Verdict;
            var qr = CycleRecordBuilder.EvaluateQr(graph, run);

            // Chạy thật: mọi mã QR đọc được ghi vào lịch sử;
            // riêng lần chạy OK thì mã vào hàng đợi mã test (robot sắp gắp bỏ vào khuôn)
            var okCodes = new List<string>();
            if (mode == RunMode.Live && fullRun)
            {
                var codes = ReadCodes(graph, run);
                foreach (var code in codes) HistoryService.Scan(code, verdict);
                if (verdict == RunVerdict.Ok) okCodes.AddRange(codes);
            }

            // Ghi độ bù xuống PLC. Chạy thử / học mẫu thì bộ ghi tự bỏ qua.
            var sent = await _dispatcher.DispatchAsync(graph, run, mode, ct).ConfigureAwait(false);
            bool reported = mode == RunMode.Live || sent.Attempted;
            if (reported && !sent.Success)
                verdict = RunVerdict.Error;           // PLC không nhận độ bù: phải báo là có sự cố

            // Lưu ảnh và kết quả (chỉ khi có ảnh camera, không lưu lúc học mẫu / chạy tới node)
            string? folder = null, saveError = null;
            RunVerdict? savedVerdict = null;
            if (images != null && mode != RunMode.Teach && saveFolder != null && fullRun)
            {
                try
                {
                    var record = CycleRecordBuilder.Build(
                        graph, run, Interlocked.Increment(ref _cycleId), startedAt, durationMs, mode,
                        extraMessage: sent.Attempted ? sent.Message : null);

                    var archiver = new ResultArchiver(saveFolder);
                    folder = await Task.Run(() => archiver.Save(record, graph, run, images)).ConfigureAwait(false);
                    savedVerdict = record.Verdict;
                }
                catch (Exception ex)
                {
                    // Lỗi lưu (ví dụ không có ổ D:) không làm hỏng kết quả chạy
                    saveError = ex.Message;
                }
            }

            return new RunFinish(verdict, qr, okCodes, sent, reported, folder, savedVerdict, saveError);
        }

        /// <summary>Mã đọc được của các node ReadCode chạy thành công (không tính nhánh không chạy).</summary>
        private static List<string> ReadCodes(VisionGraph graph, GraphRunResult run)
        {
            var codes = new List<string>();
            foreach (var node in graph.Nodes.Where(n => n.ToolName == "ReadCode"))
            {
                if (!run.Nodes.TryGetValue(node.Id, out var nr)
                    || nr.Status != NodeStatus.Ok
                    || nr.OffBranch
                    || nr.Result == null)
                    continue;

                if (nr.Result.Values.TryGetValue("Text", out var text) && !string.IsNullOrWhiteSpace(text))
                    codes.Add(text);
            }
            return codes;
        }
    }
}
