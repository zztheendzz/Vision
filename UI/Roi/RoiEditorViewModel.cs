using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Text;
using UI.Common;
using Vision.Tools.Abstractions;
using Vision.Tools.Locate;
using UI.Graph;
using UI.Properties;
using UI.Toolbox;
using UI.Fov;
using UI.Main;

namespace UI.Roi
{
    /// <summary>
    /// Cầu nối giữa khung ảnh và tham số ROI của node đang chọn.
    ///  - Current: ROI của node đang chọn (null nếu node không có ROI) → khung ảnh vẽ hình kéo được.
    ///  - ApplyCommand: khung ảnh báo người dùng vừa kéo/đổi cỡ → ghi vào tham số node, bảng thuộc tính cập nhật theo.
    ///  - Người dùng sửa số trên bảng thuộc tính → Current đổi → hình trên ảnh đổi theo.
    /// Chỉ làm việc với tool có IRoiEditable. Không biết tool cụ thể nào.
    /// </summary>
    public partial class RoiEditorViewModel : ViewModelBase
    {
        private readonly GraphEditorViewModel _editor;
        private readonly PropertyPanelViewModel _properties;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(OriginalRoi), nameof(ProcessedRoi))]
        private RoiGeometry? _current;

        /// <summary>true: ROI vẽ / kéo trên "Ảnh xử lý" (ảnh sau khi qua tool), false: trên "Ảnh gốc".</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(OriginalRoi), nameof(ProcessedRoi))]
        private bool _onProcessed;

        private bool _autoSwitched;
        private bool _savedOnProcessed;

        public RoiGeometry? OriginalRoi => OnProcessed ? null : Current;
        public RoiGeometry? ProcessedRoi => OnProcessed ? Current : null;
        public string? OriginalErase => EraseAreas;                       // vùng xóa nhập tay: luôn ở khung Ảnh gốc

        /// <summary>Vùng xóa vẽ tay (SketchErase): luôn hiện ở khung Ảnh xử lý (và tô mờ ở Ảnh gốc) khi node có tham số này.</summary>
        public string? ProcessedSketch => SketchAreas;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ProcessedSketch))]
        private bool _previewActive;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ProcessedSketch))]
        [NotifyPropertyChangedFor(nameof(OriginalSketchOverlay))]
        private string? _sketchAreas;

        /// <summary>Các nét tẩy vẽ lên Ảnh gốc (chỉ xem, không sửa ở đó).</summary>
        public string? OriginalSketchOverlay => SketchAreas;

        /// <summary>Vùng xóa viền của node đang chọn (chữ). null: node không có tham số EraseAreas.</summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(OriginalErase))]
        private string? _eraseAreas;

        public RoiEditorViewModel(GraphEditorViewModel editor, PropertyPanelViewModel properties)
        {
            _editor = editor;
            _properties = properties;

            _editor.SelectedNodeChanged += (_, _) =>
            {
                _sketchUndo.Clear();                 // lịch sử tẩy thuộc về từng node
                _sketchRedo.Clear();
                _pendingSketch.Clear();
                Reload();
            };
            _properties.ParameterEdited += (_, _) => Reload();
        }

        /// <summary>Đọc lại ROI từ node đang chọn.</summary>
        private void Reload()
        {
            var node = _editor.SelectedNode?.Model;

            // Node Select By ROI: tự chuyển ROI sang ảnh xử lý (hiện toàn ảnh) để kéo vùng chọn dễ hơn; chọn node khác thì trả lại lựa chọn cũ
            bool wantsFullImage = node?.ToolName == "SelectByRoi";
            if (wantsFullImage && !_autoSwitched) { _savedOnProcessed = OnProcessed; _autoSwitched = true; OnProcessed = true; }
            else if (!wantsFullImage && _autoSwitched) { _autoSwitched = false; OnProcessed = _savedOnProcessed; }

            // Đặt null rồi mới đặt giá trị mới: buộc khung ảnh dựng lại hình kể cả khi giá trị trùng bản cũ
            Current = null;
            if (node?.Tool is IRoiEditable)
                Current = RoiGeometry.FromNode(node);

            EraseAreas = node != null && node.Tool.Parameters.Any(p => p.Name == EraseParam)
                ? node.GetParameter<string>(EraseParam)
                : null;
            SketchAreas = node != null && node.Tool.Parameters.Any(p => p.Name == SketchParam)
                ? node.GetParameter<string>(SketchParam)
                : null;
        }

        private const string EraseParam = "EraseAreas";
        private const string SketchParam = "SketchErase";

        // ================= TẨY TRÊN "XEM MẪU" (SketchErase), kiểu Paint =================

        private readonly Stack<string> _sketchUndo = new();        // nội dung SketchErase trước mỗi thay đổi
        private readonly Stack<string> _sketchRedo = new();
        private readonly List<ShapeEraseAreas.Area> _pendingSketch = new();   // nét tẩy lúc đồ thị đang chạy (xem mẫu lại): áp sau

        /// <summary>Nét tẩy vừa đổi (thêm / hoàn tác / làm lại / bỏ hết): MainViewModel cho xem mẫu lại ngay.</summary>
        public event EventHandler? SketchChanged;

        /// <summary>
        /// Thêm một hoặc nhiều nét tẩy (SketchErase) vào node đang chọn. Đồ thị đang chạy (đang xem mẫu lại sau nét trước)
        /// thì giữ nét lại, chạy xong mới áp (FlushPendingSketch), để không mất nét khi tẩy nhanh.
        /// </summary>
        [RelayCommand]
        private void AddSketchArea(string? area)
        {
            var node = _editor.SelectedNode?.Model;
            if (node == null || SketchAreas == null) return;

            var parsed = ShapeEraseAreas.Parse(area, out _);
            if (parsed == null || parsed.Count == 0) return;

            if (_editor.IsLocked) { _pendingSketch.AddRange(parsed); return; }

            string text = SketchAreas;
            foreach (var a in parsed) text = ShapeEraseAreas.Append(text, a);
            ChangeSketch(node, text);
        }

        /// <summary>Đồ thị vừa chạy xong: áp các nét tẩy đã giữ lại (gộp thành một bước hoàn tác).</summary>
        public void FlushPendingSketch()
        {
            if (_pendingSketch.Count == 0 || _editor.IsLocked) return;
            var node = _editor.SelectedNode?.Model;
            if (node == null || SketchAreas == null) { _pendingSketch.Clear(); return; }

            string text = SketchAreas;
            foreach (var a in _pendingSketch) text = ShapeEraseAreas.Append(text, a);
            _pendingSketch.Clear();
            ChangeSketch(node, text);
        }

        /// <summary>Hoàn tác bước tẩy vừa làm (Ctrl+Z). Không còn lịch sử (vd sau khi mở lại app) thì bỏ nét cuối cùng.</summary>
        [RelayCommand]
        private void UndoSketchArea()
        {
            var node = _editor.SelectedNode?.Model;
            if (node == null || _editor.IsLocked || SketchAreas == null) return;

            if (_sketchUndo.Count > 0)
            {
                _sketchRedo.Push(SketchAreas);
                SetSketch(node, _sketchUndo.Pop());
                return;
            }
            var list = ShapeEraseAreas.Parse(SketchAreas, out _);
            if (list == null || list.Count == 0) return;
            _sketchRedo.Push(SketchAreas);
            list.RemoveAt(list.Count - 1);
            SetSketch(node, ShapeEraseAreas.Format(list));
        }

        /// <summary>Làm lại bước vừa hoàn tác (Ctrl+Y).</summary>
        [RelayCommand]
        private void RedoSketchArea()
        {
            var node = _editor.SelectedNode?.Model;
            if (node == null || _editor.IsLocked || SketchAreas == null || _sketchRedo.Count == 0) return;
            _sketchUndo.Push(SketchAreas);
            SetSketch(node, _sketchRedo.Pop());
        }

        /// <summary>Bỏ hết nét tẩy (hoàn tác được).</summary>
        [RelayCommand]
        private void ClearSketchAreas()
        {
            var node = _editor.SelectedNode?.Model;
            if (node == null || _editor.IsLocked || string.IsNullOrEmpty(SketchAreas)) return;
            ChangeSketch(node, "");
        }

        /// <summary>Thay đổi mới (không phải hoàn tác / làm lại): ghi lịch sử, xóa nhánh làm lại.</summary>
        private void ChangeSketch(Vision.Graph.VisionNode node, string text)
        {
            if (SketchAreas != null) _sketchUndo.Push(SketchAreas);
            _sketchRedo.Clear();
            SetSketch(node, text);
        }

        private void SetSketch(Vision.Graph.VisionNode node, string text)
        {
            try
            {
                node.SetParameter(SketchParam, text);
                SketchAreas = text;
                _properties.ReloadValues();
                _properties.NotifyEdited();
                SketchChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (ArgumentException) { }
        }

        /// <summary>Thêm một vùng xóa viền (chữ "R ..." hoặc "C ...") vào node đang chọn.</summary>
        [RelayCommand]
        private void AddEraseArea(string? area)
        {
            var node = _editor.SelectedNode?.Model;
            if (node == null || _editor.IsLocked || EraseAreas == null) return;

            var parsed = ShapeEraseAreas.Parse(area, out _);
            if (parsed == null || parsed.Count != 1) return;

            SetErase(node, ShapeEraseAreas.Append(EraseAreas, parsed[0]));
        }

        /// <summary>Bỏ hết vùng xóa viền của node đang chọn.</summary>
        [RelayCommand]
        private void ClearEraseAreas()
        {
            var node = _editor.SelectedNode?.Model;
            if (node == null || _editor.IsLocked || EraseAreas == null) return;
            SetErase(node, "");
        }

        private void SetErase(Vision.Graph.VisionNode node, string text)
        {
            try
            {
                node.SetParameter(EraseParam, text);
                EraseAreas = text;
                _properties.ReloadValues();
            }
            catch (ArgumentException)
            {
                // Giá trị bị từ chối: node giữ giá trị trước
            }
        }

        /// <summary>
        /// Người dùng kéo ROI trên ảnh. CỐ Ý không đặt lại Current: khung ảnh đang giữ hình người dùng đang kéo,
        /// dựng lại giữa chừng sẽ làm đứt thao tác kéo.
        /// </summary>
        [RelayCommand]
        private void Apply(RoiGeometry? geometry)
        {
            if (geometry == null || _editor.IsLocked) return;

            var node = _editor.SelectedNode?.Model;
            if (node?.Tool is not IRoiEditable) return;

            try
            {
                geometry.ApplyTo(node);
                _properties.ReloadValues();
            }
            catch (ArgumentException)
            {
                // Giá trị ngoài khoảng cho phép: bỏ qua, node giữ giá trị trước
            }
        }
    }
}
