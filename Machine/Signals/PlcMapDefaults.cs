using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Machine.Signals
{
    /// <summary>
    /// Bản đồ tín hiệu MẶC ĐỊNH. Chỉ còn các thanh ghi mà logic thật sự dùng: độ bù gửi robot qua PLC
    /// (Calib đặt, Calib gắp; PlcOffsetWriter ghi). Các tín hiệu khác (điều khiển máy, jog, camera, FOV, scan, lỗi)
    /// đã bỏ vì không có logic nào dùng; bit bắt tay vision / khuôn nằm trong cấu hình thiết bị.
    /// Cột Kiểu / Hệ số là GIẢ ĐỊNH, sửa theo PLC thật.
    /// </summary>
    public static class PlcMapDefaults
    {
        public const string GroupOffset = "Độ bù robot";

        private static readonly string[] Axes = { "X", "Y", "Z", "R" };

        /// <summary>Khóa còn dùng: "Pos.Calib.X..R" (độ bù đặt) và "Pos.CalibPick.X..R" (độ bù gắp).</summary>
        private static bool IsUsedKey(string key)
            => key.StartsWith("Pos.Calib.", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Pos.CalibPick.", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Thêm nhóm thanh ghi "Calib gắp" (độ bù của PickCompensation) nếu bản đồ chưa có. Địa chỉ để TRỐNG:
        /// máy nào dùng thì điền, không điền thì không gửi được độ bù gắp (có báo lỗi rõ). Gọi cả khi mở file cũ.
        /// </summary>
        public static void EnsurePickOffset(PlcMap map)
        {
            const string note = "C# ghi độ bù GẮP (PickCompensation) vào đây khi chọn gửi độ bù gắp. Địa chỉ để trống: điền địa chỉ thanh ghi PLC. " +
                                "Giả định: số 32 bit có dấu, đơn vị PLC = 0.001 mm (R: 0.001 độ). SỬA Kiểu và Hệ số theo PLC.";
            foreach (string axis in Axes)
            {
                string key = $"Pos.CalibPick.{axis}";
                if (map.FindItem(key) != null) continue;
                map.Items.Add(new SignalItem
                {
                    Group = GroupOffset,
                    Key = key,
                    Title = $"Độ bù GẮP gửi robot {axis} (Calib gắp)",
                    Address = "",
                    Kind = SignalKind.DWord,
                    Signed = true,
                    Scale = 0.001,
                    Note = note
                });
            }
        }

        /// <summary>
        /// File bản đồ cũ: bỏ mọi tín hiệu / bảng không có logic dùng, chỉ giữ Calib đặt và Calib gắp (giữ nguyên địa chỉ đã sửa).
        /// Trả về số mục đã bỏ (0 = file đã sạch).
        /// </summary>
        public static int RemoveUnused(PlcMap map)
        {
            int removed = map.Items.RemoveAll(i => !IsUsedKey(i.Key)) + map.Tables.Count;
            map.Tables.Clear();
            foreach (var item in map.Items) item.Group = GroupOffset;
            return removed;
        }

        /// <summary>Tạo bản đồ tín hiệu mẫu: các thanh ghi độ bù X, Y, Z, R và tín hiệu mặc định.</summary>
        public static PlcMap Create()
        {
            var map = new PlcMap { Machine = "Máy mẫu" };

            // Calib X, Y, Z, R: nơi C# GHI độ bù đặt, PLC lấy chuyển cho robot (Z luôn ghi 0)
            const string calibNote = "C# ghi độ bù vào đây, PLC chuyển cho robot. Giả định: số 32 bit có dấu, đơn vị PLC = 0.001 mm (R: 0.001 độ). SỬA Kiểu và Hệ số theo PLC.";
            for (int a = 0; a < Axes.Length; a++)
                map.Items.Add(new SignalItem
                {
                    Group = GroupOffset,
                    Key = $"Pos.Calib.{Axes[a]}",
                    Title = $"Độ bù ĐẶT gửi robot {Axes[a]} (Calib)",
                    Address = $"D{80 + 2 * a}",
                    Kind = SignalKind.DWord,
                    Signed = true,
                    Scale = 0.001,
                    Note = calibNote
                });
            EnsurePickOffset(map);

            map.Normalize();
            return map;
        }
    }
}
