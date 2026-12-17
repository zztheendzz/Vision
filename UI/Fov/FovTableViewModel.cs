using Communication.Common;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Machine.Fov;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows.Controls.Primitives;
using UI.Common;
using Vision.Execution;
using Vision.Graph;
using UI.Main;

namespace UI.Fov
{
    /// <summary>Cửa sổ "Bảng FOV": mỗi số FOV (thanh ghi PLC) gắn với camera, file mẫu, file hiệu chuẩn.</summary>
    public partial class FovTableViewModel : ViewModelBase
    {
        private static readonly HashSet<string> PathTools = new() { "FindShape", "PickCompensation", "PlaceCompensation", "PixelToRobot" };

        private readonly FovTable _table;
        private readonly List<VisionNode> _graphNodes;
        private readonly string? _firstCamera;

        public ObservableCollection<FovEntry> Rows { get; } = new();
        public IReadOnlyList<string> Cameras { get; }

        /// <summary>Node trong recipe hiện tại có dùng file mẫu / hiệu chuẩn, để gán đường dẫn riêng cho từng FOV.</summary>
        public IReadOnlyList<NodeChoice> NodeChoices { get; }

        /// <summary>Mọi node trong recipe hiện tại (trừ Camera Image), để chọn làm node đầu nhánh của FOV.</summary>
        public IReadOnlyList<NodeChoice> BranchChoices { get; }

        [ObservableProperty] private FovEntry? _selected;
        [ObservableProperty] private FovNodePath? _selectedNode;
        [ObservableProperty] private FovBranch? _selectedBranch;
        [ObservableProperty] private string _statusMessage = "";

        public FovTableViewModel(FovTable table, DeviceManager devices, IEnumerable<VisionNode> graphNodes)
        {
            _table = table;
            _graphNodes = graphNodes.ToList();
            _firstCamera = devices.CameraNames.FirstOrDefault();
            BranchChoices = _graphNodes
                .Where(n => n.ToolName != "CameraImage")
                .OrderBy(n => n.Y).ThenBy(n => n.X)
                .Select(n => new NodeChoice(n.Id, NodeLabel(n)))
                .ToList();
            NodeChoices = _graphNodes
                .Where(n => PathTools.Contains(n.ToolName))
                .OrderBy(n => n.ToolName).ThenBy(n => n.Y).ThenBy(n => n.X)
                .Select(n => new NodeChoice(n.Id, $"{n.ToolName} @ ({n.X:F0}, {n.Y:F0})"))
                .ToList();
            Cameras = devices.CameraNames;
            foreach (var e in table.Entries)
            {
                var row = new FovEntry { Enabled = e.Enabled, Fov = e.Fov, Camera = e.Camera, OkBit = e.OkBit, NgBit = e.NgBit };
                foreach (var n in e.Nodes)
                {
                    // Làm mới nhãn theo recipe hiện tại (nếu node còn)
                    string label = NodeChoices.FirstOrDefault(c => c.Id == n.NodeId)?.Label ?? n.Label + " (không còn trong recipe)";
                    row.Nodes.Add(new FovNodePath { NodeId = n.NodeId, Label = label, ModelPath = n.ModelPath, CalibrationPath = n.CalibrationPath });
                }
                foreach (var b in e.Branches ?? new())
                {
                    string label = BranchChoices.FirstOrDefault(c => c.Id == b.NodeId)?.Label ?? b.Label + " (không còn trong recipe)";
                    row.Branches.Add(new FovBranch { NodeId = b.NodeId, Label = label });
                }
                Rows.Add(row);
            }
            if (table.LoadError != null) StatusMessage = table.LoadError;
            else if (Cameras.Count == 0) StatusMessage = "Chưa có camera nào trong Cấu hình thiết bị (tab Camera): thêm camera rồi mở lại bảng này.";
        }

        [RelayCommand]
        private void Add()
        {
            int next = Rows.Count == 0 ? 1 : Rows.Max(r => r.Fov) + 1;
            var row = new FovEntry
            {
                Fov = next,
                Camera = Cameras.FirstOrDefault() ?? ""
            };
            // Gợi ý bit OK / NG nối tiếp cặp của dòng cuối (vd M311/M312 → M313/M314)
            var last = Rows.LastOrDefault();
            if (last != null && NextBit(last.NgBit) is string ok && NextBit(ok) is string ng)
            {
                row.OkBit = ok;
                row.NgBit = ng;
            }
            Rows.Add(row);
            Selected = row;
        }

        [RelayCommand]
        private void Remove()
        {
            if (Selected != null) Rows.Remove(Selected);
        }

        [RelayCommand]
        private void AddNode()
        {
            if (Selected == null) { StatusMessage = "Chọn một dòng FOV trước."; return; }
            var free = NodeChoices.FirstOrDefault(c => Selected.Nodes.All(n => n.NodeId != c.Id));
            if (free == null) { StatusMessage = "Recipe không còn node FindShape / Pick / Place / PixelToRobot nào chưa gán."; return; }
            var row = new FovNodePath { NodeId = free.Id, Label = free.Label };
            Selected.Nodes.Add(row);
            SelectedNode = row;
        }

        [RelayCommand]
        private void RemoveNode()
        {
            if (Selected != null && SelectedNode != null) Selected.Nodes.Remove(SelectedNode);
        }

        /// <summary>Bit kế tiếp: "M312" → "M313". Không đọc được (trống, không phải dạng chữ + số) thì null.</summary>
        private static string? NextBit(string? bit)
        {
            var m = System.Text.RegularExpressions.Regex.Match((bit ?? "").Trim(), @"^([A-Za-z]+)(\d+)$");
            if (!m.Success || !int.TryParse(m.Groups[2].Value, out int n)) return null;
            return m.Groups[1].Value.ToUpperInvariant() + (n + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Nhãn node: mô tả (nếu có) + tên tool + vị trí trên đồ thị.</summary>
        private static string NodeLabel(VisionNode n)
        {
            string desc = (n.Description ?? "").Trim();
            return desc.Length > 0 ? $"{desc} – {n.ToolName} @ ({n.X:F0}, {n.Y:F0})" : $"{n.ToolName} @ ({n.X:F0}, {n.Y:F0})";
        }

        [RelayCommand]
        private void AddBranch()
        {
            if (Selected == null) { StatusMessage = "Chọn một dòng FOV trước."; return; }
            var free = BranchChoices.FirstOrDefault(c => Selected.Branches.All(b => b.NodeId != c.Id));
            if (free == null) { StatusMessage = "Không còn node nào để chọn làm đầu nhánh."; return; }
            var row = new FovBranch { NodeId = free.Id, Label = free.Label };
            Selected.Branches.Add(row);
            SelectedBranch = row;
        }

        [RelayCommand]
        private void RemoveBranch()
        {
            if (Selected != null && SelectedBranch != null) Selected.Branches.Remove(SelectedBranch);
        }

        /// <summary>Đổi node đầu nhánh của một dòng: cập nhật nhãn.</summary>
        public void RefreshBranchLabel(FovBranch row)
        {
            var c = BranchChoices.FirstOrDefault(x => x.Id == row.NodeId);
            if (c != null) row.Label = c.Label;
        }

        /// <summary>
        /// Cảnh báo (không chặn lưu): node có đường dẫn riêng nhưng không nằm trên nhánh FOV sẽ chạy (đường dẫn không bao giờ dùng),
        /// và nhánh chọn nằm sau Camera Image của camera khác camera của FOV.
        /// </summary>
        private List<string> BranchWarnings()
        {
            var warnings = new List<string>();
            var byId = _graphNodes.ToDictionary(n => n.Id);
            foreach (var r in Rows.Where(r => r.Enabled && r.Branches.Count > 0))
            {
                var run = BranchSelection.NodesToRun(_graphNodes, r.Branches.Select(b => b.NodeId));
                foreach (var n in r.Nodes.Where(n => byId.ContainsKey(n.NodeId) && !run.Contains(n.NodeId)))
                    warnings.Add($"FOV {r.Fov}: node '{n.Label}' có đường dẫn riêng nhưng không nằm trên nhánh đã chọn (đường dẫn sẽ không dùng).");

                foreach (var b in r.Branches.Where(b => byId.ContainsKey(b.NodeId)))
                {
                    var cams = BranchSelection.Upstream(byId[b.NodeId])
                        .Append(b.NodeId)
                        .Select(id => byId[id])
                        .Where(n => n.ToolName == "CameraImage")
                        .Select(n => CameraOf(n))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (cams.Count > 0 && !cams.Contains((r.Camera ?? "").Trim(), StringComparer.OrdinalIgnoreCase))
                        warnings.Add($"FOV {r.Fov}: nhánh '{b.Label}' lấy ảnh camera '{string.Join(", ", cams)}' nhưng FOV chụp camera '{r.Camera}'.");
                }
            }
            return warnings;
        }

        private string CameraOf(VisionNode cameraNode)
        {
            string name = cameraNode.Parameters.TryGetValue("Camera", out var v) ? (v as string ?? "").Trim() : "";
            return name.Length > 0 ? name : _firstCamera ?? "";
        }

        /// <summary>Đổi node của một dòng: cập nhật nhãn theo node mới.</summary>
        public void RefreshLabel(FovNodePath row)
        {
            var c = NodeChoices.FirstOrDefault(x => x.Id == row.NodeId);
            if (c != null) row.Label = c.Label;
        }

        [RelayCommand]
        private void Save()
        {
            foreach (var r in Rows)
            {
                foreach (var n in r.Nodes) RefreshLabel(n);
                foreach (var b in r.Branches) RefreshBranchLabel(b);
            }
            string? error = FovTable.Validate(Rows);
            if (error != null) { StatusMessage = "Chưa lưu: " + error; return; }
            try
            {
                _table.Save(Rows);
                var warnings = BranchWarnings();
                StatusMessage = $"Đã lưu {Rows.Count} FOV ({_table.FilePath}). Có hiệu lực từ lượt chạy kế tiếp." +
                                (warnings.Count > 0 ? "\nCẢNH BÁO:\n" + string.Join("\n", warnings) : "");
            }
            catch (Exception ex) { StatusMessage = "Không lưu được: " + ex.Message; }
        }
    }

    /// <summary>Node để chọn trong bảng FOV.</summary>
    public sealed record NodeChoice(Guid Id, string Label)
    {
        /// <summary>Ô ComboBox đang đóng hiện chữ này (không hiện "NodeChoice { Id = ... }").</summary>
        public override string ToString() => Label;
    }
}
