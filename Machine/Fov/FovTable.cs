using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Communication.Plc;

namespace Machine.Fov
{
    /// <summary>Đường dẫn riêng cho MỘT node (tìm bằng Id node trong recipe). Một FOV có thể có nhiều node, mỗi node file riêng.</summary>
    public class FovNodePath
    {
        /// <summary>Id node trong recipe (ổn định khi lưu / mở lại recipe).</summary>
        public Guid NodeId { get; set; }

        /// <summary>Nhãn để người dùng nhận ra node (tên tool + vị trí), chỉ để hiển thị.</summary>
        public string Label { get; set; } = "";

        /// <summary>File mẫu, chỉ dùng cho node FindShape. Trống = dùng đường dẫn đặt trong node.</summary>
        public string ModelPath { get; set; } = "";

        /// <summary>File hiệu chuẩn, chỉ dùng cho node Pick / Place / PixelToRobot. Trống = dùng đường dẫn đặt trong node.</summary>
        public string CalibrationPath { get; set; } = "";
    }

    /// <summary>Một node đầu nhánh của FOV: FOV chỉ chạy nhánh bắt đầu từ các node này (và nguồn dữ liệu của chúng).</summary>
    public class FovBranch
    {
        public Guid NodeId { get; set; }

        /// <summary>Nhãn để người dùng nhận ra node, chỉ để hiển thị.</summary>
        public string Label { get; set; } = "";
    }

    /// <summary>Một vùng chụp (FOV): PLC ghi số này vào thanh ghi FOV (vd D600), mỗi số gắn với một camera và đường dẫn riêng cho từng node.</summary>
    public class FovEntry
    {
        public bool Enabled { get; set; } = true;
        public int Fov { get; set; }

        /// <summary>Tên camera (đúng tên thiết bị). Chỉ camera này chụp và chỉ nhánh của nó chạy.</summary>
        public string Camera { get; set; } = "";

        /// <summary>File mẫu / hiệu chuẩn theo TỪNG node. Node không có dòng ở đây dùng đường dẫn đặt trong chính node.</summary>
        public System.Collections.ObjectModel.ObservableCollection<FovNodePath> Nodes { get; set; } = new();

        /// <summary>Bit kết quả OK RIÊNG của FOV này (vd M311). Tự động: lượt OK thì app bật bit này = 1; PLC tự hạ.</summary>
        public string OkBit { get; set; } = "";

        /// <summary>Bit kết quả NG RIÊNG của FOV này (vd M312). Tự động: lượt NG hoặc lỗi thì app bật bit này = 1; PLC tự hạ.</summary>
        public string NgBit { get; set; } = "";

        /// <summary>
        /// Node đầu nhánh (vd Select by ROI, Read Code). Có: chỉ chạy các nhánh này, tách được nhiều nhánh dùng chung camera.
        /// Trống: chạy mọi nhánh của camera như cũ.
        /// </summary>
        public System.Collections.ObjectModel.ObservableCollection<FovBranch> Branches { get; set; } = new();
    }

    /// <summary>Bảng FOV lưu thành file JSON riêng (fov.json cạnh devices.json), không nằm trong recipe.</summary>
    public class FovTable
    {
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        public string FilePath { get; }
        public List<FovEntry> Entries { get; private set; } = new();

        /// <summary>Lỗi của lần Load gần nhất (file hỏng...); null nếu bình thường.</summary>
        public string? LoadError { get; private set; }

        /// <summary>Tạo bảng FOV. Mặc định file %AppData%\VisionGraph\fov.json.</summary>
        public FovTable(string? filePath = null)
        {
            FilePath = filePath ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisionGraph", "fov.json");
        }

        /// <summary>Đọc bảng FOV từ file. Chưa có file thì bảng rỗng; file hỏng thì ghi lỗi vào LoadError.</summary>
        public  void Load()
        {
            LoadError = null;
            Entries = new List<FovEntry>();
            if (!File.Exists(FilePath)) return;
            try
            {
                Entries = JsonSerializer.Deserialize<List<FovEntry>>(File.ReadAllText(FilePath)) ?? new List<FovEntry>();
            }
            catch (Exception ex)
            {
                LoadError = $"Không đọc được bảng FOV '{FilePath}': {ex.Message}";
            }
        }

        /// <summary>Lưu bảng FOV xuống file (bỏ dấu cách thừa trong các ô trước khi lưu).</summary>
        public void Save(IEnumerable<FovEntry> entries)
        {
            Entries = entries.Select(e => new FovEntry
            {
                Enabled = e.Enabled,
                Fov = e.Fov,
                Camera = (e.Camera ?? "").Trim(),
                OkBit = (e.OkBit ?? "").Trim().ToUpperInvariant(),
                NgBit = (e.NgBit ?? "").Trim().ToUpperInvariant(),
                Nodes = new System.Collections.ObjectModel.ObservableCollection<FovNodePath>(e.Nodes.Select(n => new FovNodePath
                {
                    NodeId = n.NodeId,
                    Label = n.Label ?? "",
                    ModelPath = (n.ModelPath ?? "").Trim(),
                    CalibrationPath = (n.CalibrationPath ?? "").Trim()
                })),
                Branches = new System.Collections.ObjectModel.ObservableCollection<FovBranch>(
                    (e.Branches ?? new()).Select(b => new FovBranch { NodeId = b.NodeId, Label = b.Label ?? "" }))
            }).ToList();

            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Entries, Options));
            if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
            else File.Move(temp, FilePath);
        }

        /// <summary>Lỗi (chữ) nếu bảng không dùng được: trùng số FOV, thiếu camera. null nếu ổn.</summary>
        public static string? Validate(IEnumerable<FovEntry> entries)
        {
            var seen = new HashSet<int>();
            var bits = new Dictionary<string, string>();          // địa chỉ bit → "FOV n OK/NG"
            foreach (var e in entries)
            {
                if (e.Fov < 0) return $"FOV {e.Fov}: số FOV không được âm";
                if (!seen.Add(e.Fov)) return $"FOV {e.Fov} bị khai báo hai lần";
                if (e.Enabled && string.IsNullOrWhiteSpace(e.Camera)) return $"FOV {e.Fov}: chưa chọn camera";

                // Bit OK / NG: được để trống (chạy tay không cần), có thì phải là bit, không trùng nhau giữa các FOV
                foreach (var (label, text) in new[] { ("OK", e.OkBit), ("NG", e.NgBit) })
                {
                    string t = (text ?? "").Trim();
                    if (t.Length == 0) continue;
                    if (!PlcAddress.TryParse(t, out var address, out string? error)) return $"FOV {e.Fov}: bit {label} '{t}': {error}";
                    if (address.Class != DeviceClass.Bit) return $"FOV {e.Fov}: bit {label} '{t}' là thanh ghi, cần một bit (vd M311)";
                    string key = address.ToString();
                    string me = $"FOV {e.Fov} bit {label}";
                    if (bits.TryGetValue(key, out string? other)) return $"{me} trùng địa chỉ {key} với {other}";
                    bits[key] = me;
                }
                var nodes = new HashSet<Guid>();
                foreach (var n in e.Nodes)
                {
                    if (n.NodeId == Guid.Empty) return $"FOV {e.Fov}: có dòng chưa chọn node";
                    if (!nodes.Add(n.NodeId)) return $"FOV {e.Fov}: node '{n.Label}' bị khai báo hai lần";
                }
                var branches = new HashSet<Guid>();
                foreach (var b in e.Branches ?? new())
                {
                    if (b.NodeId == Guid.Empty) return $"FOV {e.Fov}: có dòng nhánh chưa chọn node";
                    if (!branches.Add(b.NodeId)) return $"FOV {e.Fov}: nhánh '{b.Label}' bị chọn hai lần";
                }
            }
            return null;
        }

        /// <summary>Tìm dòng của một số FOV trong bảng; không có thì null.</summary>
        public FovEntry? Find(int fov) => Entries.FirstOrDefault(e => e.Fov == fov);
    }
}
