using HalconDotNet;
using Machine.Cycle;
using Machine.Fov;
using Machine.Records;
using System.Diagnostics;
using Vision.Core;
using Vision.Execution;
using Vision.Graph;
using Vision.Runtime;
using Vision.Services;

namespace Machine.Run
{
    /// <summary>
    /// Xử lý MỘT ảnh khi chạy tự động (FrameProcessor của VisionCycle). Trước đây là RunViewModel.ProcessFrameAsync.
    ///   1. Lập kế hoạch theo bảng FOV.
    ///   2. Chạy đồ thị (luồng nền).
    ///   3. Kết luận, lịch sử QR, ghi độ bù, lưu ảnh (GraphRunner.FinishAsync).
    ///   4. Mã QR của lượt OK báo ra qua OkCodes (giao diện đưa vào hàng đợi khuôn test).
    /// Cài đặt (đồ thị, bảng FOV, thư mục lưu) chụp lại MỘT LẦN lúc bật tự động; chạy trên luồng nền, không đọc giao diện.
    /// Sự kiện bắn từ luồng nền: giao diện tự chuyển về UI thread.
    /// </summary>
    public sealed class AutoFrameProcessor
    {
        private readonly GraphRunner _runner;
        private readonly VisionGraph _graph;
        private readonly FovTable? _table;
        private readonly string? _firstCamera;
        private readonly string? _saveFolder;
        private readonly IVisionLogger _logger;
        private readonly Action<string> _log;
        private readonly Action<VisionNode, NodeRun>? _onNodeFinished;
        private volatile bool _closed;

        /// <param name="graph">Đồ thị (đã khóa sửa trong lúc tự động).</param>
        /// <param name="saveFolder">null = không lưu ảnh và kết quả.</param>
        /// <param name="logger">Log của tool / executor.</param>
        /// <param name="log">Log của vòng tự động.</param>
        /// <param name="onNodeFinished">Gọi sau mỗi node (luồng nền), để giao diện tô màu node.</param>
        public AutoFrameProcessor(GraphRunner runner, VisionGraph graph, FovTable? table, string? firstCamera, string? saveFolder,
                                  IVisionLogger logger, Action<string> log, Action<VisionNode, NodeRun>? onNodeFinished)
        {
            _runner = runner;
            _graph = graph;
            _table = table;
            _firstCamera = firstCamera;
            _saveFolder = saveFolder;
            _logger = logger;
            _log = log;
            _onNodeFinished = onNodeFinished;
        }

        /// <summary>Bắt đầu chạy đồ thị cho FOV này (đã qua kế hoạch). Giao diện xóa kết quả lượt trước.</summary>
        public event Action<int>? Starting;

        /// <summary>
        /// Xong một ảnh: (kết quả chạy đồ thị, dòng trạng thái). NGƯỜI NHẬN sở hữu GraphRunResult và phải Dispose;
        /// null = chưa chạy được đồ thị. Không ai nghe thì tự giải phóng.
        /// </summary>
        public event Action<GraphRunResult?, string>? Finished;

        /// <summary>Mã QR của lượt chạy OK (robot sắp gắp bỏ vào khuôn): đưa vào hàng đợi mã test.</summary>
        public event Action<IReadOnlyList<string>>? OkCodes;

        /// <summary>Đang tắt tự động: ảnh đến sau lúc này trả Error, không chạy đồ thị.</summary>
        public void Close() => _closed = true;

        /// <summary>Đúng chữ ký FrameProcessor. NHẬN QUYỀN SỞ HỮU ảnh: luôn Dispose, kể cả khi lỗi.</summary>
        public async Task<FrameResult> ProcessAsync(int fov, string camera, HImage image, CancellationToken ct)
        {
            var sources = new Dictionary<string, HImage> { [camera] = image };
            GraphRunResult? run = null;
            string status = "Lỗi khi chạy";

            try
            {
                if (_closed) return new FrameResult(RunVerdict.Error, QrState.None);   // đang tắt dở

                // 1. Kế hoạch theo bảng FOV (VisionCycle đã kiểm FOV có trong bảng và đúng camera)
                var plan = GraphRunner.Plan(_graph, RunMode.Live, fov, _table, _firstCamera);
                if (plan.Error != null)
                {
                    _log("[FOV - LỖI] " + plan.Error);
                    status = plan.Error;
                    return new FrameResult(RunVerdict.Error, QrState.None);
                }

                _log($"--- Chạy {DateTime.Now:HH:mm:ss} (chạy thật, tự động), FOV {fov}, camera '{camera}' ---");
                foreach (var w in plan.Warnings) _log(w);
                Starting?.Invoke(fov);

                // 2. Chạy đồ thị (luồng nền)
                var startedAt = DateTime.Now;
                var sw = Stopwatch.StartNew();
                run = await GraphRunner.ExecuteAsync(_graph, plan.Options!, sources, _logger, _onNodeFinished, ct)
                                       .ConfigureAwait(false);
                sw.Stop();

                int bad = run.Nodes.Values.Count(n => n.Status != NodeStatus.Ok && !n.OffBranch);
                status = bad == 0
                    ? $"Tự động FOV {fov}: {run.Nodes.Count} node, {sw.ElapsedMilliseconds} ms"
                    : $"Tự động FOV {fov}: {bad}/{run.Nodes.Count} node không thành công ({sw.ElapsedMilliseconds} ms)";
                _log(status);

                // 3. Kết luận, lịch sử QR, ghi độ bù, lưu ảnh
                var fin = await _runner.FinishAsync(
                    _graph, run, RunMode.Live,
                    fullRun: true,
                    images: sources,
                    startedAt: startedAt,
                    durationMs: sw.ElapsedMilliseconds,
                    saveFolder: _saveFolder,
                    ct: ct).ConfigureAwait(false);

                var (lines, suffix) = RunFinishText.Describe(fin);
                foreach (var line in lines) _log(line);
                status += suffix;

                // 4. Mã QR lượt OK → hàng đợi mã test
                if (fin.OkCodes.Count > 0) OkCodes?.Invoke(fin.OkCodes);

                return new FrameResult(fin.Verdict, fin.Qr);
            }
            catch (OperationCanceledException)
            {
                status = "Đã dừng";
                _log("Lượt tự động bị hủy.");
                throw;                                // VisionCycle tự báo Err cho PLC
            }
            catch (Exception ex)
            {
                status = "Lỗi khi chạy";
                _log($"[lỗi] {ex.Message}");
                return new FrameResult(RunVerdict.Error, QrState.None);
            }
            finally
            {
                // Ảnh camera: GraphRunResult đã có bản copy riêng; ResultArchiver đã lưu xong
                image.Dispose();

                // Giao kết quả cho người nghe (giao diện giữ và giải phóng khi có lượt mới)
                var finished = Finished;
                if (finished != null) finished(run, status);
                else run?.Dispose();
            }
        }
    }
}
