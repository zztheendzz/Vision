using Communication.Fixtures;
using System;
using System.Collections.Generic;
using System.Text;
using UI.Calibration;
using UI.Converters;
using UI.Devices;
using UI.Devices.Plc;
using UI.Devices.Robot;
using UI.Fov;
using UI.Graph;
using UI.History;
using UI.Properties;
using UI.Run;
using UI.TestJobs;
using UI.Toolbox;

namespace UI.Devices.Fixture
{
    /// <summary>Danh sách kết quả chọn được cho từng slot (Pass, Fail, Repair...), dùng trong XAML qua x:Static.</summary>
    public static class SlotChoicesHolder
    {
        public static IReadOnlyList<SlotState> Items => UI.Devices.Fixture.SlotViewModel.Choices;
    }
}
