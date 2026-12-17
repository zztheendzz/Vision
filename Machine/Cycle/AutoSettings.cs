
using Communication.Common.Config;
using Communication.Plc;
using System;
using System.Collections.Generic;
using System.Text;

namespace Machine.Cycle
{
        /// <summary>
        /// Cài đặt cho chu kỳ vision tự động. Đọc MỘT LẦN lúc bật tự động, không đổi trong lúc chạy.
        /// Bit OK / NG nằm theo từng FOV trong bảng FOV. Thanh ghi Calib X/Y/Z/R thuộc bảng tín hiệu (PlcMap), PlcOffsetWriter tự đọc.
        /// </summary>
        public sealed record AutoSettings(
            string PlcName,
            string FovRegister,
            string CaptureBit,
            int ImageWaitMs,
            int PollMs)
        {
            /// <summary>Đọc từ cấu hình của PLC. Đây là chỗ DUY NHẤT trong luồng mới được gọi GetString("...").</summary>
            public static AutoSettings FromConfig(DeviceConfig plc)
            {
                ArgumentNullException.ThrowIfNull(plc);
                if (plc.Type != DeviceType.PLC)
                    throw new ArgumentException($"'{plc.Name}' không phải PLC.", nameof(plc));

                string Read(string key) => plc.GetString(key).Trim();

                return new AutoSettings(
                    PlcName: plc.Name,
                    FovRegister: Read("FovReg"),
                    CaptureBit: Read("CaptureBit"),
                    ImageWaitMs: Math.Clamp(plc.GetInt("ImageWaitMs", 2000), 100, 60000),
                    PollMs: Math.Clamp(plc.GetInt("PollMs", 20), 1, 1000));
            }

            /// <summary>Kiểm tra đủ và đúng. Danh sách rỗng = hợp lệ. Trả về TẤT CẢ lỗi một lần.</summary>
            public IReadOnlyList<string> Validate()
            {
                var errors = new List<string>();
                Check(errors, "Thanh ghi FOV", FovRegister, DeviceClass.Word);
                Check(errors, "Bit báo chụp ảnh", CaptureBit, DeviceClass.Bit);
                return errors;
            }

            /// <summary>Kiểm tra một địa chỉ: có, đúng cú pháp, đúng loại (bit / thanh ghi). Lỗi thêm vào errors.</summary>
            public static bool Check(List<string> errors, string label, string text, DeviceClass expected)
            {
                if (text.Length == 0)
                {
                    errors.Add($"Chưa đặt {label}.");
                    return false;
                }
                if (!PlcAddress.TryParse(text, out var address, out string? error))
                {
                    errors.Add($"{label}: {error}.");
                    return false;
                }
                if (address.Class != expected)
                {
                    errors.Add(expected == DeviceClass.Bit
                        ? $"{label}: '{text}' là thanh ghi, cần một bit (ví dụ M310)."
                        : $"{label}: '{text}' là bit, cần một thanh ghi (ví dụ D600).");
                    return false;
                }
                return true;
            }
        }
    }
