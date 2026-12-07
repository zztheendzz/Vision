using System;
using System.Collections.Generic;
using System.Text;
using UI.Calibration;
using UI.Devices;
using UI.Common;
using UI.Fov;
using UI.Main;

namespace UI.Run
{
    /// <summary>Một dòng nhật ký gửi/nhận của khuôn test. Kind: GỬI, NHẬN, PLC hoặc LỖI.</summary>
    public sealed record LogLine(string Time, string Source, string Kind, string Text);
}
