using System;
using System.Collections.Generic;
using System.Text;
using Vision.Core;
using Vision.Tools.Abstractions;

namespace Vision.Tools.Bases
{
    /// <summary>
    /// Lớp gốc chung. Run là TEMPLATE: kiểm tra hủy, input bắt buộc, tham số, luật tham số,
    /// rồi mới giao cho lớp cơ sở theo loại (RunCore). Exception đổi thành SystemError.
    /// Tool cụ thể KHÔNG kế thừa trực tiếp lớp này mà kế thừa một trong 4 lớp theo loại.
    /// </summary>
    public abstract class VisionToolBase : IVisionTool
    {
        private bool _disposed;

        // Chỉ các lớp trong assembly này (4 lớp theo loại) mới kế thừa trực tiếp được
        private protected VisionToolBase() { }

        public abstract ToolKind Kind { get; }
        public virtual IReadOnlyList<PortDef> Inputs { get; } = Array.Empty<PortDef>();
        public virtual IReadOnlyList<PortDef> Outputs { get; } = Array.Empty<PortDef>();
        public virtual IReadOnlyList<ParamDef> Parameters { get; } = Array.Empty<ParamDef>();

        /// <summary>Chuẩn bị tool trước khi chạy (mặc định không làm gì).</summary>
        public virtual void Initialize(ToolContext context) { }

        /// <summary>Kiểm tra tham số (kiểu, giới hạn, quy tắc riêng của tool) mà không đổi đầu vào. Trả danh sách lỗi.</summary>
        public IReadOnlyList<string> Validate(VisionToolInput parameters)
        {
            var copy = new VisionToolInput();                    // không làm thay đổi input của người gọi
            foreach (var kv in parameters.All) copy.Add<object?>(kv.Key, kv.Value);

            var errors = new List<string>();
            ApplyParameters(copy, errors);
            if (errors.Count == 0) ValidateRules(copy, errors);
            return errors;
        }

        /// <summary>Chạy tool: kiểm đầu vào bắt buộc, áp tham số rồi chạy phần lõi; lỗi bất kỳ (trừ hủy) đổi thành SystemError.</summary>
        public VisionToolResult Run(VisionToolInput input, ToolContext context)
        {
            if (_disposed) throw new ObjectDisposedException(GetType().Name);

            try
            {
                context.CancellationToken.ThrowIfCancellationRequested();

                foreach (var p in Inputs)
                    if (p.Required && !input.Has(p.Name))
                        return VisionToolResult.ConfigError($"[{GetType().Name}] Thiếu input '{p.Name}'");

                // Điền default + ép kiểu (ghi ngược vào input)
                var errors = new List<string>();
                ApplyParameters(input, errors);
                if (errors.Count == 0) ValidateRules(input, errors);
                if (errors.Count > 0)
                    return VisionToolResult.ConfigError($"[{GetType().Name}] {string.Join("; ", errors)}");

                return RunCore(input, context);
            }
            catch (OperationCanceledException)
            {
                throw;                                           // hủy không phải lỗi, để executor xử lý
            }
            catch (Exception ex)
            {
                return VisionToolResult.SystemError($"[{GetType().Name}] {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>Luật liên quan nhiều tham số (ví dụ Min không lớn hơn Max). Đã được ép kiểu sẵn.</summary>
        protected virtual void ValidateRules(VisionToolInput parameters, List<string> errors) { }

        /// <summary>Chỉ 4 lớp theo loại được override (và đều sealed), nên tool cụ thể không thể bỏ qua template.</summary>
        private protected abstract VisionToolResult RunCore(VisionToolInput input, ToolContext context);

        /// <summary>Đưa tham số (giá trị đã đặt hoặc mặc định) vào đầu vào, ép đúng kiểu; sai thì ghi lỗi.</summary>
        private void ApplyParameters(VisionToolInput target, List<string> errors)
        {
            foreach (var p in Parameters)
            {
                try
                {
                    object? raw = target.Has(p.Name) ? target.All[p.Name] : p.Default;
                    target.Add(p.Name, p.Coerce(raw));
                }
                catch (ArgumentException ex)
                {
                    errors.Add(ex.Message);
                }
            }
        }

        /// <summary>Giải phóng tool (chỉ một lần).</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            OnDispose();
        }

        /// <summary>Lớp con giải phóng tài nguyên riêng ở đây (mặc định không làm gì).</summary>
        protected virtual void OnDispose() { }
    }
}
