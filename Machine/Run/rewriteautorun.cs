using System;
using System.Collections.Generic;
using System.Text;
using Communication.Common.Config;
using Communication.Plc;



namespace Machine.Run
{
    /// <summary>Bản viết lại (thử nghiệm) cài đặt tự động: tên PLC, thanh ghi FOV, các bit... (chưa dùng trong vòng chạy chính).</summary>
    public class Rewriteautorun(
            string PlcName,
            string FovRegister,
            string DoneBit,
            string OkBit,
            string NgBit,
            string ErrBit,
            string QrOkBit,
            string QrFailBit)
    {
        /// <summary>Kiểm tra các địa chỉ trong cài đặt: trống, sai loại hay trùng nhau. Trả danh sách lỗi.</summary>
        public IReadOnlyList<string> Validate()
        {
            var error = new List<string>();
            var used = new Dictionary<string, string>();
            void Check(string label, string text, DeviceClass expected)
            {
                if(text.Length == 0)
                {
                   // error.Add($"Chưa đặt {label}.");
                    return;
                }
                if(!PlcAddress.TryParse(text, out var address, out string? error))
                {
                //    error.Add($"{label}: {error}.");
                    return;
                }
                if(address.Class != expected)
                {
              //      error.Add($"{label}: địa chỉ {address} không phải {expected}.");
                    return;
                }
            }


            return null;
        }
    }
}
