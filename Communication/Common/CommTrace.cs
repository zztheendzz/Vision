using System;
using System.Collections.Generic;
using System.Text;

namespace Communication.Diagnostics
{
    /// <summary>
    /// Nhật ký giao tiếp chung: mọi lần app ghi / đọc PLC, gửi lệnh robot. Màn hình chính đăng ký <see cref="Entry"/> để hiển thị.
    /// (Byte thô gửi / nhận qua TCP của khuôn, scanner... vẫn đi qua RawTrace.) Sự kiện có thể bắn từ thread nền.
    /// Không có ai đăng ký thì gần như không tốn gì.
    /// </summary>
    public static class CommTrace
    {
        /// <summary>(thiết bị, hướng "GHI"/"ĐỌC"/"LỆNH"/"LỖI", nội dung).</summary>
        public static event Action<string, string, string>? Entry;

        public static void Write(string device, string direction, string text) => Entry?.Invoke(device, direction, text);
    }
}
