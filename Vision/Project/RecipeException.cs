using System;
using System.Collections.Generic;
using System.Text;

namespace Vision.Project
{
    /// <summary>File recipe không mở được. Errors liệt kê MỌI lỗi tìm thấy (không dừng ở lỗi đầu tiên).</summary>
    public sealed class RecipeException : Exception
    {
        public IReadOnlyList<string> Errors { get; }

        /// <summary>Lỗi mở công thức, kèm danh sách từng lỗi.</summary>
        public RecipeException(IReadOnlyList<string> errors)
            : base("Không mở được recipe:\n - " + string.Join("\n - ", errors))
            => Errors = errors;

        /// <summary>Lỗi mở công thức với một lỗi duy nhất.</summary>
        public RecipeException(string error) : this(new[] { error }) { }
    }
}
