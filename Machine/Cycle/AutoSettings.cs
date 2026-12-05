
using Communication.Common.Config;
using Communication.Plc;
using System;
using System.Collections.Generic;
using System.Text;

namespace Machine.Cycle
{
        /// <summary>
        /// Cài đặt cho chu kỳ vision tự động. Đọc MỘT LẦN lúc bật tự động, không đổi trong lúc chạy.
        /// Thanh ghi Calib X/Y/Z/R không nằm ở đây: chúng thuộc bảng tín hiệu (PlcMap), PlcOffsetWriter tự đọc.
        /// </summary>
        public sealed record AutoSettings(
            string PlcName,
            string FovRegister,
            string DoneBit,
            string OkBit,
            string NgBit,
            string ErrBit,
            string QrOkBit,
            string QrFailBit)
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
                    DoneBit: Read("DoneBit"),
                    OkBit: Read("OkBit"),
                    NgBit: Read("NgBit"),
                    ErrBit: Read("VisionErrBit"),
                    QrOkBit: Read("QrOkBit"),
                    QrFailBit: Read("QrFailBit"));
            }

            /// <summary>Kiểm tra đủ và đúng. Danh sách rỗng = hợp lệ. Trả về TẤT CẢ lỗi một lần.</summary>
            public IReadOnlyList<string> Validate()
            {
                var errors = new List<string>();
                var used = new Dictionary<string, string>();      // địa chỉ đã dùng → tên ô dùng nó

                void Check(string label, string text, DeviceClass expected)
                {
                    if (text.Length == 0)
                    {
                        errors.Add($"Chưa đặt {label}.");
                        return;
                    }
                    if (!PlcAddress.TryParse(text, out var address, out string? error))
                    {
                        errors.Add($"{label}: {error}.");
                        return;
                    }
                    if (address.Class != expected)
                    {
                        errors.Add(expected == DeviceClass.Bit
                            ? $"{label}: '{text}' là thanh ghi, cần một bit (ví dụ M300)."
                            : $"{label}: '{text}' là bit, cần một thanh ghi (ví dụ D600).");
                        return;
                    }
                    string key = address.ToString();               // "m300" và "M300" coi là một
                    if (used.TryGetValue(key, out string? other))
                        errors.Add($"{label} trùng địa chỉ {key} với {other}.");
                    else
                        used[key] = label;
                }

                Check("Thanh ghi FOV", FovRegister, DeviceClass.Word);
                Check("Bit vision xong (Done)", DoneBit, DeviceClass.Bit);
                Check("Bit OK", OkBit, DeviceClass.Bit);
                Check("Bit NG", NgBit, DeviceClass.Bit);
                Check("Bit lỗi vision (Err)", ErrBit, DeviceClass.Bit);
                Check("Bit đọc QR được", QrOkBit, DeviceClass.Bit);
                Check("Bit đọc QR không được", QrFailBit, DeviceClass.Bit);

                return errors;
            }
        }
    }
