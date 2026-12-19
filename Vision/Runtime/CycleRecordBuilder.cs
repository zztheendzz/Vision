using System;
using System.Collections.Generic;
using System.Text;
using Vision.Core;
using Vision.Execution;
using Vision.Graph;

namespace Vision.Runtime
{
    /// <summary>
    /// Đổi kết quả chạy đồ thị thành CycleRecord (kết luận Ok / Ng / Error + giá trị + dòng từng node).
    /// Dùng chung cho Runner và nơi chạy trên giao diện, để cùng một luật kết luận.
    /// </summary>
    /// <summary>Kết quả đọc mã của một lượt (tách khỏi kết luận check lệch). None = đồ thị không có ReadCode đang chạy.</summary>
    public enum QrState { None, Read, Failed }

    public static class CycleRecordBuilder
    {
        /// <summary>
        /// Mọi node ReadCode đang chạy (không nằm ngoài nhánh) đều đọc được mã → Read; có node không đọc được → Failed;
        /// không có node ReadCode nào chạy → None.
        /// </summary>
        public static QrState EvaluateQr(VisionGraph graph, GraphRunResult run)
        {
            bool any = false, allRead = true;
            foreach (var node in graph.Nodes.Where(n => n.ToolName == "ReadCode"))
            {
                if (!run.Nodes.TryGetValue(node.Id, out var nr) || nr.OffBranch) continue;
                any = true;
                bool read = nr.Status == NodeStatus.Ok && nr.Result != null &&
                            nr.Result.Status != ResultStatus.NoResult &&
                            nr.Result.Values.TryGetValue("Text", out var text) && !string.IsNullOrWhiteSpace(text);
                if (!read) allRead = false;
            }
            return !any ? QrState.None : allRead ? QrState.Read : QrState.Failed;
        }

        /// <summary>Tạo bản ghi một lượt chạy: kết luận, thông báo, giá trị đo và tóm tắt từng node.</summary>
        public static CycleRecord Build(
            VisionGraph graph, GraphRunResult run, long id, DateTime startedAt, long durationMs,
            RunMode mode, string? productCode = null, string? extraMessage = null)
        {
            var (verdict, message) = Evaluate(graph, run);
            if (!string.IsNullOrEmpty(extraMessage)) message = $"{message} | {extraMessage}";

            return new CycleRecord(id, startedAt, durationMs, verdict, message, productCode, mode,
                                   CollectValues(graph, run), BuildNodeLines(graph, run));
        }

        /// <summary>Kết luận lượt chạy: node lỗi cấu hình/hệ thống → Error; node không có kết quả (trừ ReadCode) → NG; còn lại → OK.</summary>
        public static (RunVerdict Verdict, string Message) Evaluate(VisionGraph graph, GraphRunResult run)
        {
            string? noResultMessage = null;

            foreach (var node in graph.Nodes)
            {
                var nodeRun = run[node];
                var status = nodeRun.Result?.Status;

                // Lỗi cấu hình hoặc lỗi hệ thống ở bất kỳ node nào thì kết luận ngay là Error
                if (status == ResultStatus.ConfigError || status == ResultStatus.SystemError)
                    return (RunVerdict.Error, $"{node.ToolName}: {nodeRun.Message}");

                // Node chạy tốt nhưng không có kết quả (không thấy vật...): nhớ node đầu tiên
                // (ReadCode không đọc được mã không làm NG cả lượt: kết quả đọc mã báo riêng bằng bit QR, xem EvaluateQr)
                if (status == ResultStatus.NoResult && node.ToolName != "ReadCode" && noResultMessage == null)
                    noResultMessage = $"{node.ToolName}: {nodeRun.Message}";
            }

            return noResultMessage != null
                ? (RunVerdict.Ng, noResultMessage)
                : (RunVerdict.Ok, "Hoàn tất");
        }

        /// <summary>Gom các giá trị mà node ghi vào Values, thêm tên tool phía trước để không trùng nhau.</summary>
        public static IReadOnlyDictionary<string, string> CollectValues(VisionGraph graph, GraphRunResult? run)
        {
            var values = new Dictionary<string, string>();
            if (run == null) return values;

            foreach (var node in graph.GetTopologicalOrder())
            {
                var result = run[node].Result;
                if (result == null) continue;

                foreach (var pair in result.Values)
                    values[$"{node.ToolName}.{pair.Key}"] = pair.Value;
            }
            return values;
        }

        /// <summary>Tóm tắt từng node thành một dòng chữ (trạng thái + thông báo) để lưu lịch sử.</summary>
        public static IReadOnlyList<string> BuildNodeLines(VisionGraph graph, GraphRunResult? run)
        {
            if (run == null) return Array.Empty<string>();

            return graph.Nodes
                .Select(node =>
                {
                    var nodeRun = run[node];
                    string text = $"{node.ToolName}: {nodeRun.Status} ({nodeRun.ElapsedMs} ms)";
                    return string.IsNullOrEmpty(nodeRun.Message) ? text : $"{text} - {nodeRun.Message}";
                })
                .ToList();
        }
    }
}
