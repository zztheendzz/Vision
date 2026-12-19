using Communication.Common.Config;
using Communication.Fixtures;
using Communication.Plc;

namespace Machine.Signals
{
    /// <summary>
    /// Dựng sổ "địa chỉ → tên" cho nhật ký PLC từ cấu hình thiết bị (bit vision, quyền robot, bắt tay khuôn, kết quả từng slot,
    /// bit mất kết nối...) và Bảng tín hiệu (thanh ghi độ bù, số 32 bit ghi cả word thấp và word cao).
    /// Một địa chỉ được nhiều nơi dùng thì nối các tên bằng " / " (dễ thấy trùng địa chỉ).
    /// </summary>
    public static class PlcAddressBook
    {
        /// <summary>Lập bảng tra "địa chỉ PLC → tên tín hiệu" từ cấu hình thiết bị, bản đồ tín hiệu và bảng FOV (để log hiện tên dễ hiểu).</summary>
        public static IReadOnlyDictionary<string, string> Build(DeviceCatalog catalog, PlcMap? map, Machine.Fov.FovTable? fovTable = null)
        {
            var names = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            void Add(string? text, string name, int offset = 0)
            {
                if (string.IsNullOrWhiteSpace(text) || !PlcAddress.TryParse(text, out var a, out _)) return;
                if (offset != 0 && !a.TryOffset(offset, out a)) return;
                string key = a.ToString();
                if (!names.TryGetValue(key, out var list)) names[key] = list = new List<string>();
                if (!list.Contains(name)) list.Add(name);
            }

            // Cài đặt chung theo loại thiết bị (ví dụ bắt tay robot – khuôn M740 / D642)
            foreach (var schema in DeviceSchemas.All)
                foreach (var f in schema.GroupFields.Where(f => f.Kind == FieldKind.Address))
                    Add(catalog.GetGroupValueOrDefault(schema.Type, f.Key), Short(f.Label));

            // Từng thiết bị đang bật
            foreach (var d in catalog.Devices.Where(x => x.Enabled))
            {
                var schema = DeviceSchemas.For(d.Type);
                bool many = catalog.Devices.Count(x => x.Enabled && x.Type == d.Type) > 1;
                string owner = d.Type == DeviceType.PLC && !many ? "" : d.Name + ": ";

                foreach (var f in schema.DeviceFields.Where(f => f.Kind == FieldKind.Address))
                {
                    if (f.Key is "ResultReg" or "HasSampleBit")
                    {
                        int slots = Math.Max(1, d.GetInt("Slots", 1));
                        var addresses = SlotAddressing.Resolve(d.GetString(f.Key), slots, out _);
                        string what = f.Key == "ResultReg" ? "mã kết quả" : "bit có bản";
                        for (int i = 0; i < addresses.Length; i++)
                            Add(addresses[i], slots > 1 ? $"{d.Name} slot {i + 1}: {what}" : $"{d.Name}: {what}");
                        continue;
                    }
                    Add(d.GetString(f.Key), owner + Short(f.Label));
                }
            }

            // Bảng tín hiệu (độ bù gửi robot)
            if (map != null)
                foreach (var item in map.Items.Where(i => !string.IsNullOrWhiteSpace(i.Address)))
                {
                    string title = string.IsNullOrWhiteSpace(item.Title) ? item.Key : item.Title;
                    if (item.Kind == SignalKind.DWord)
                    {
                        Add(item.Address, title + ", word thấp");
                        Add(item.Address, title + ", word cao", offset: 1);
                    }
                    else Add(item.Address, title);
                }

            // Bit OK / NG riêng của từng FOV (bảng FOV)
            if (fovTable != null)
                foreach (var e in fovTable.Entries)
                {
                    Add(e.OkBit, $"FOV {e.Fov} OK");
                    Add(e.NgBit, $"FOV {e.Fov} NG");
                }

            return names.ToDictionary(p => p.Key, p => string.Join(" / ", p.Value), StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Bỏ phần giải thích trong ngoặc ở cuối nhãn, ví dụ "Bit robot gắp hàng ra khỏi khuôn (→ kiểm tra...)".</summary>
        private static string Short(string label)
        {
            int i = label.IndexOf(" (→", StringComparison.Ordinal);
            return (i > 0 ? label[..i] : label).Trim();
        }
    }
}
