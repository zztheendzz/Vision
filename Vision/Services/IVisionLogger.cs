using System;
using System.Collections.Generic;
using System.Text;

namespace Vision.Services
{
    public interface IVisionLogger
    {
        /// <summary>Ghi log thông tin.</summary>
        void Info(string message);
        /// <summary>Ghi log cảnh báo.</summary>
        void Warn(string message);
        /// <summary>Ghi log lỗi (kèm ngoại lệ nếu có).</summary>
        void Error(string message, Exception? ex = null);
    }

    public sealed class NullVisionLogger : IVisionLogger
    {
        public static readonly NullVisionLogger Instance = new();
        /// <summary>Log rỗng: không làm gì.</summary>
        public void Info(string message) { }
        /// <summary>Log rỗng: không làm gì.</summary>
        public void Warn(string message) { }
        /// <summary>Log rỗng: không làm gì.</summary>
        public void Error(string message, Exception? ex = null) { }
    }
}
