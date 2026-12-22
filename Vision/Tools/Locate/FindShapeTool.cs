using HalconDotNet;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Vision.Core;
using Vision.Geometry;
using Vision.Tools.Abstractions;
using Vision.Tools.Bases;
using Vision.Tools.Registry;

namespace Vision.Tools.Locate
{
    /// <summary>Cách so cực tính (sáng/tối) giữa mẫu và vật khi tìm.</summary>
    public enum ShapeMetric
    {
        /// <summary>Vật phải có cùng chiều sáng/tối như mẫu.</summary>
        UsePolarity,
        /// <summary>Chấp nhận vật bị đảo toàn bộ sáng/tối so với mẫu.</summary>
        IgnoreGlobalPolarity,
        /// <summary>Chấp nhận đảo cực tính cục bộ (nền thay đổi sáng tối từng chỗ). Chậm hơn.</summary>
        IgnoreLocalPolarity
    }

    /// <summary>Độ chính xác dưới pixel khi tìm (tham số subpixel của find_shape_model). Chính xác hơn thì chậm hơn một chút.</summary>
    public enum ShapeSubPixel
    {
        /// <summary>Nội suy: nhanh nhất, kém chính xác nhất.</summary>
        Interpolation,
        /// <summary>Bình phương tối thiểu (mặc định cũ).</summary>
        LeastSquares,
        /// <summary>Bình phương tối thiểu, chính xác cao: vị trí và GÓC ổn định hơn. Nên dùng khi cần bù robot.</summary>
        LeastSquaresHigh,
        /// <summary>Chính xác nhất, chậm nhất.</summary>
        LeastSquaresVeryHigh
    }

    /// <summary>
    /// Tìm vật theo mẫu hình dạng (Halcon shape-based matching) và trả tư thế so với ảnh mẫu.
    ///
    /// HỌC MẪU (RunMode.Teach): đặt vật đúng vị trí mẫu, kéo ROI bao quanh vật trên ảnh gốc rồi bấm "Học mẫu".
    ///   Tool tạo mẫu từ vùng ROI của chính nó, tự tìm lại mẫu trên ảnh đó để lấy tư thế tham chiếu,
    ///   rồi ghi ModelPath (mẫu) và ModelPath + ".ref.json" (tư thế tham chiếu).
    /// TÌM (DryRun/Live): tìm mẫu trong TOÀN BỘ miền ảnh nhận vào (muốn giới hạn vùng tìm thì đặt SelectByRoi phía trước).
    ///   Pose.AngleDeg chính là góc xoay so với ảnh mẫu (0 = đúng hướng mẫu).
    ///
    /// Ghi chú thiết kế: Initialize không đọc được tham số của node, nên mẫu được nạp "lười" ở lần chạy đầu và
    /// nạp lại khi đổi ModelPath hoặc file bị ghi lại. Ghi chú: chu kỳ đầu tiên sau khi mở chương trình sẽ chậm hơn một chút.
    /// Không thấy vật (điểm thấp hơn MinScore) là NoResult, tức NG, không phải lỗi.
    /// </summary>
    [VisionTool("FindShape", "Find Shape", Group = "Định vị",
                Description = "Tìm vật theo mẫu, trả vị trí và góc xoay so với ảnh mẫu")]
    public class FindShapeTool : StatefulToolBase, IRoiEditable
    {
        /// <summary>Nội dung file .ref.json: vị trí chuẩn của vật lúc học mẫu.</summary>
        private sealed record ReferenceFile(double Row, double Column, double AngleDeg);

        // Mỗi FOV một file mẫu: giữ sẵn trong bộ nhớ để đổi FOV giữa các lượt không phải nạp lại từ đĩa
        private sealed class Loaded
        {
            public HShapeModel Model = null!;
            public DateTime Stamp;
            public Pose2D? Reference;
            // Khoảng tỉ lệ của mẫu lúc học (mẫu thường = 1..1, mẫu có tỉ lệ = ScaleMin..ScaleMax)
            public double ScaleMin = 1.0, ScaleMax = 1.0;
        }

        private readonly Dictionary<string, Loaded> _loaded = new(StringComparer.OrdinalIgnoreCase);

        public override IReadOnlyList<PortDef> Inputs { get; } = new[]
        {
            new PortDef("Image",  typeof(HImage)),
            // Tùy chọn: nối Region (ví dụ từ SelectByRoi / Blob) thì CHỈ TÌM trong vùng đó. Học mẫu và Xem mẫu luôn dùng ROI của chính FindShape; không nối Region thì tìm toàn ảnh
            new PortDef("Region", typeof(HRegion), Required: false)
        };

        public override IReadOnlyList<PortDef> Outputs { get; } = new[]
        {
            new PortDef("Pose",      typeof(Pose2D)),
            new PortDef("Reference", typeof(Pose2D)),
            new PortDef("Score",     typeof(double)),
            // Tỉ lệ tìm được so với mẫu (1 = cùng cỡ). Mẫu không học tỉ lệ thì luôn = 1
            new PortDef("Scale",     typeof(double))
        };

        // ROI chuẩn (vùng học mẫu) + tham số riêng của tool
        public override IReadOnlyList<ParamDef> Parameters { get; } = RoiRegionFactory.ParamDefs()
            .Concat(new[]
            {
                new ParamDef("ModelPath",   typeof(string), @"models\fov{FOV}.shm", ChoicesKey: ParamChoices.ModelFiles,
                             Description: "File mẫu (ghi khi Học mẫu, đọc khi tìm). Đường dẫn tương đối tính theo thư mục recipe (cạnh file .vgraph). {FOV} = số FOV: FOV 1 dùng models\\fov1.shm, FOV 2 dùng models\\fov2.shm..."),
                new ParamDef("MinScore",    typeof(double), 0.7, Min: 0.05, Max: 1.0, Description: "Điểm khớp tối thiểu để coi là thấy vật"),
                new ParamDef("AngleStart",  typeof(double), -180.0, Min: -360, Max: 360, Description: "Góc xoay nhỏ nhất cần tìm (độ)"),
                new ParamDef("AngleExtent", typeof(double), 360.0,  Min: 1, Max: 360, Description: "Bề rộng khoảng góc cần tìm (độ)"),
                new ParamDef("Greediness",  typeof(double), 0.9, Min: 0, Max: 1, Description: "0 = kỹ nhưng chậm, 1 = nhanh nhưng có thể sót"),

                // ----- Tinh chỉnh mẫu khi Học mẫu (xem trước bằng nút "Xem mẫu" rồi mới lưu) -----
                new ParamDef("EraseAreas",  typeof(string), "", Description: "Vùng xóa viền: những chỗ không lấy đường viền vào mẫu. Thêm bằng nút 'Thêm vùng xóa' trên ảnh gốc, hoặc gõ: R row col length1 length2 phi; C row col radius"),
                new ParamDef("SketchErase", typeof(string), "", Description: "Vùng xóa vẽ tay trên kết quả 'Xem mẫu' (nút + Xóa ▭ / ○ ở khung Ảnh xử lý). Độc lập với EraseAreas, cùng cú pháp. Chỉ vùng này và EraseAreas cùng bị trừ khỏi vùng học"),
                new ParamDef("ContrastLow",  typeof(double), 0.0, Min: 0, Max: 255, Description: "Ngưỡng tương phản thấp của viền (0 = tự động). Cùng với ContrastHigh: viền yếu hơn ngưỡng thấp bị bỏ"),
                new ParamDef("ContrastHigh", typeof(double), 0.0, Min: 0, Max: 255, Description: "Ngưỡng tương phản cao (0 = tự động). Viền phải có chỗ mạnh hơn ngưỡng này mới được giữ. Tăng lên để bỏ viền nhiễu"),
                new ParamDef("MinContourLength", typeof(double), 0.0, Min: 0, Description: "Chiều dài tối thiểu của một đường viền (pixel). Chỉ dùng khi đặt ContrastHigh. Tăng lên để bỏ các đoạn viền ngắn"),
                new ParamDef("MinContrast", typeof(double), 0.0, Min: 0, Max: 255, Description: "Tương phản tối thiểu để một điểm ảnh được coi là viền khi tìm (0 = tự động). Đặt cao hơn nhiễu của ảnh. Đổi tham số này phải Học mẫu lại"),
                new ParamDef("NumLevels",   typeof(int), 0, Min: 0, Max: 10, Description: "Số tầng kim tự tháp (0 = tự động). Vật nhỏ thì giảm; tìm chậm thì tăng"),
                new ParamDef("Metric",      typeof(ShapeMetric), ShapeMetric.UsePolarity, Description: "Cách so cực tính sáng/tối: UsePolarity = vật phải cùng sáng/tối như mẫu, Ignore... = bỏ qua đảo cực tính"),
                new ParamDef("SubPixel",    typeof(ShapeSubPixel), ShapeSubPixel.LeastSquares,
                             Description: "Độ chính xác dưới pixel khi tìm. LeastSquaresHigh: vị trí và góc ổn định hơn (nên dùng khi bù robot), chậm hơn chút. VeryHigh: chính xác nhất, chậm nhất. Không cần học mẫu lại"),
                new ParamDef("OriginRow",    typeof(double), -1.0, Min: -1, Description: "Hàng (pixel, trên ảnh học) của điểm gốc mẫu = tâm thật của vật. -1 = để mặc định (trọng tâm vùng học = ROI trừ vùng xóa). Đặt cùng OriginColumn"),
                new ParamDef("OriginColumn", typeof(double), -1.0, Min: -1, Description: "Cột (pixel, trên ảnh học) của điểm gốc mẫu. -1 = trọng tâm vùng học. Pose trả về chính là vị trí điểm gốc này"),
                new ParamDef("ScaleMin",    typeof(double), 1.0, Min: 0.5, Max: 1.0, Description: "Tỉ lệ nhỏ nhất cần tìm, nhập từ 0.5 đến 1.0 (vật nhỏ hơn mẫu, vd 0.9 = nhỏ hơn 10%). ScaleMin = ScaleMax = 1 là không tìm tỉ lệ (như cũ). Đổi tham số này phải Học mẫu lại"),
                new ParamDef("ScaleMax",    typeof(double), 1.0, Min: 1.0, Max: 2.0, Description: "Tỉ lệ lớn nhất cần tìm, nhập từ 1.0 đến 2.0 (vật to hơn mẫu, vd 1.1 = to hơn 10%). Vd 0.9 / 1.1 = tìm vật từ nhỏ hơn 10% đến to hơn 10%. Khoảng càng rộng tìm càng chậm. Đổi tham số này phải Học mẫu lại"),
                new ParamDef("PreviewOnly", typeof(bool), false, Description: "Chỉ xem trước mẫu khi Học mẫu: tạo mẫu và vẽ viền nhưng KHÔNG ghi file. Nút 'Xem mẫu' tự bật tham số này")
            })
            .ToArray();

        /// <summary>Kiểm tra ROI và các vùng xóa (EraseAreas, SketchErase) có đúng định dạng không.</summary>
        protected override void ValidateRules(VisionToolInput p, List<string> errors)
        {
            RoiRegionFactory.Validate(p, errors);

            if (ShapeEraseAreas.Parse(p.Get<string>("EraseAreas"), out string? eraseError) == null)
                errors.Add(eraseError!);
            if (ShapeEraseAreas.Parse(p.Get<string>("SketchErase"), out string? sketchError) == null)
                errors.Add("SketchErase: " + sketchError);

            double low = p.Get<double>("ContrastLow"), high = p.Get<double>("ContrastHigh");
            if (high > 0 && (low <= 0 || low > high))
                errors.Add("ContrastLow phải lớn hơn 0 và không lớn hơn ContrastHigh (hoặc để cả hai bằng 0 cho tự động)");
            if (high <= 0 && low > 0)
                errors.Add("Đã đặt ContrastLow thì phải đặt cả ContrastHigh");
            var (sMin, sMax) = ScaleRange(p);
            if (sMin > sMax)
                errors.Add("ScaleMin không được lớn hơn ScaleMax");
        }

        // Mẫu được nạp lười trong Execute (xem ghi chú ở trên), nên Initialize không làm gì
        protected override void OnInitialize(ToolContext context) { }

        /// <summary>Khi bỏ tài nguyên: giải phóng các mẫu đã nạp.</summary>
        protected override void OnRelease() => ReleaseCache();

        /// <summary>Học mẫu (Teach) hoặc tìm vật (chạy) theo chế độ; tự tìm đường dẫn file mẫu theo FOV / thư mục công thức.</summary>
        protected override VisionToolResult Execute(VisionToolInput input, ToolContext context)
        {
            string template = input.Get<string>("ModelPath");
            if (string.IsNullOrWhiteSpace(template))
                return VisionToolResult.ConfigError("Chưa đặt ModelPath");
            // Học mẫu: luôn ghi vào thư mục recipe; tìm: đọc từ thư mục recipe (hoặc chỗ cũ nếu mẫu cũ còn ở đó)
            if (!context.TryResolveModelPath(template, out string path, out string? pathError, forWrite: context.Mode == RunMode.Teach))
                return VisionToolResult.ConfigError(pathError!);

            var image = input.Get<HImage>("Image");                   // chỉ mượn
            HRegion? region = input.TryGet<HRegion>("Region", out var r) && r != null && r.IsInitialized() ? r : null;

            // Mẫu hình dạng chỉ làm việc với ảnh 1 kênh. Ảnh màu phải qua RgbToGray trước
            int channels = image.CountChannels();
            if (channels != 1)
                return VisionToolResult.ConfigError(
                    $"FindShape cần ảnh 1 kênh (xám), ảnh nhận vào có {channels} kênh. Thêm tool RgbToGray phía trước.");

            double startRad = input.Get<double>("AngleStart") * Math.PI / 180.0;
            double extentRad = input.Get<double>("AngleExtent") * Math.PI / 180.0;
            double greediness = input.Get<double>("Greediness");

            return context.Mode == RunMode.Teach
                ? Teach(input, image, region, path, startRad, extentRad, greediness, context)
                : Find(input, image, region, path, startRad, extentRad, greediness, context);
        }

        // ================= HỌC MẪU =================

        /// <summary>Học mẫu: cắt ảnh theo ROI (trừ vùng xóa), tạo mẫu hình dạng, lưu file .shm và vị trí chuẩn .ref.json.</summary>
        private VisionToolResult Teach(
            VisionToolInput input, HImage image, HRegion? region, string path,
            double startRad, double extentRad, double greediness, ToolContext context)
        {
            using var roi = ShapeEraseAreas.BuildTrainRegion(input);           // ROI CỦA FINDSHAPE (kéo trên ảnh) trừ các vùng xóa viền; Region nối vào không dùng để học
            using var reduced = image.ReduceDomain(roi);

            // ROI mặc định (hàng 240, cột 320) có thể không nằm trên vật của bạn: báo rõ thay vì để Halcon báo lỗi khó hiểu
            using (var domain = reduced.GetDomain())
            {
                double area = domain.CountObj() == 0 ? 0 : domain.AreaCenter(out double _, out double _);
                if (area < 100)
                    return VisionToolResult.ConfigError(
                        $"ROI học mẫu nằm ngoài ảnh hoặc quá nhỏ (diện tích {area:F0} pixel). " +
                        "Chọn node FindShape, kéo ROI lên vùng vật trên 'Ảnh gốc' rồi học mẫu lại. (Nếu đã thêm vùng xóa: vùng xóa có thể đã phủ hết ROI.)");
            }

            double cLow = input.Get<double>("ContrastLow"), cHigh = input.Get<double>("ContrastHigh");
            HTuple contrast = cHigh > 0
                ? new HTuple(new[] { cLow, cHigh, Math.Max(1.0, input.Get<double>("MinContourLength")) })
                : new HTuple("auto");
            double minContrast = input.Get<double>("MinContrast");
            int numLevels = input.Get<int>("NumLevels");
            string metric = input.Get<ShapeMetric>("Metric") switch
            {
                ShapeMetric.IgnoreGlobalPolarity => "ignore_global_polarity",
                ShapeMetric.IgnoreLocalPolarity => "ignore_local_polarity",
                _ => "use_polarity"
            };

            // ScaleMin = ScaleMax = 1: mẫu thường (y như trước). Khác 1: mẫu có tỉ lệ (create_scaled_shape_model)
            var (scaleMin, scaleMax) = ScaleRange(input);
            bool scaled = IsScaled(scaleMin, scaleMax);
            HShapeModel model = scaled
                ? reduced.CreateScaledShapeModel(
                    numLevels > 0 ? new HTuple(numLevels) : new HTuple("auto"),
                    startRad, extentRad, "auto", scaleMin, scaleMax, "auto", "auto", metric, contrast,
                    minContrast > 0 ? new HTuple(minContrast) : new HTuple("auto"))
                : reduced.CreateShapeModel(
                    numLevels > 0 ? new HTuple(numLevels) : new HTuple("auto"),
                    startRad, extentRad, "auto", "auto", metric, contrast,
                    minContrast > 0 ? new HTuple(minContrast) : new HTuple("auto"));
            if (!scaled) scaleMin = scaleMax = 1.0;

            // Điểm gốc mẫu mặc định là TRỌNG TÂM vùng học. Người dùng có thể đặt lại về tâm thật của vật
            double originRow = input.Get<double>("OriginRow"), originCol = input.Get<double>("OriginColumn");
            string originNote = "";
            if (originRow >= 0 && originCol >= 0)
            {
                roi.AreaCenter(out double centroidRow, out double centroidCol);
                model.SetShapeModelOrigin(originRow - centroidRow, originCol - centroidCol);
                originNote = $" Gốc mẫu đặt tại ({originRow:F1}, {originCol:F1}), trọng tâm vùng học ({centroidRow:F1}, {centroidCol:F1}).";
            }
            else if (originRow >= 0 || originCol >= 0)
            {
                model.Dispose();
                return VisionToolResult.ConfigError("Phải đặt cả OriginRow và OriginColumn (hoặc cùng để -1).");
            }

            Pose2D reference;
            double score;
            try
            {
                // Tìm lại mẫu trên chính ảnh mẫu: lấy tư thế tham chiếu (tâm mẫu, góc ~0)
                var found = FindOne(model, image, startRad, extentRad, 0.5, greediness, out score, out _, SubPixelMode(input), scaleMin, scaleMax);
                if (found == null)
                {
                    model.Dispose();
                    return VisionToolResult.ConfigError(
                        "Học mẫu xong nhưng không tìm lại được mẫu trên ảnh này. ROI cần chứa nhiều cạnh/đặc trưng rõ hơn.");
                }
                reference = found.Value;

                // Chỉ xem trước: vẽ viền, KHÔNG ghi file và KHÔNG đổi mẫu đang dùng
                if (input.Get<bool>("PreviewOnly"))
                {
                    int contours;
                    using (var xld = model.GetShapeModelContours(1)) contours = xld.CountObj();

                    var preview = VisionToolResult.Ok(
                            $"XEM TRƯỚC (chưa lưu): {contours} đường viền, tìm lại được với điểm {score:F2}. Ưng thì bấm Học mẫu để lưu." +
                            $" Gốc mẫu (điểm Pose trả về) ở hàng {reference.Row:F1}, cột {reference.Column:F1}.{originNote}")
                        .Add("Pose", reference)
                        .Add("Reference", reference)
                        .Add("Score", score)
                        .Add("Scale", 1.0);
                    preview.Values["Contours"] = contours.ToString();
                    if (context.NeedDisplay) AddTeachDisplay(preview, model, reference, input, region);
                    model.Dispose();
                    return preview;
                }

                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                model.WriteShapeModel(path);
                WriteReference(path, reference);
            }
            catch
            {
                model.Dispose();                                      // chưa giao cho cache thì tự giải phóng
                throw;
            }

            // Thay mẫu trong bộ nhớ bằng mẫu vừa học (chỉ mẫu của file này, các FOV khác giữ nguyên)
            Drop(path);
            _loaded[path] = new Loaded { Model = model, Stamp = File.GetLastWriteTimeUtc(path), Reference = reference, ScaleMin = scaleMin, ScaleMax = scaleMax };

            string scaleNote = scaled ? $" (mẫu có tỉ lệ {scaleMin:F2}..{scaleMax:F2})" : "";
            var result = VisionToolResult.Ok((context.Fov >= 0 ? $"Đã học mẫu FOV {context.Fov}, lưu vào {path}" : $"Đã học mẫu, lưu vào {path}") + scaleNote)
                .Add("Pose", reference)
                .Add("Reference", reference)
                .Add("Score", score)
                .Add("Scale", 1.0);
            result.Values["Reference"] = reference.ToString();
            if (context.NeedDisplay) AddTeachDisplay(result, model, reference, input, region);
            return result;
        }

        /// <summary>
        /// Hiển thị khi xem mẫu / học mẫu: viền mẫu (xanh lá, PHẢI đứng đầu: cọ tẩy "cả đường viền" lấy phần tử đầu), khung ROI (vàng),
        /// và Region nối vào nếu có (đỏ, là vùng sẽ tìm sau này; học mẫu không dùng vùng này).
        /// Khung vàng là ROI NGUYÊN, không trừ vùng xóa: chỗ đã xóa không còn hiện gì (không có viền vàng quanh vùng xóa).
        /// </summary>
        private static void AddTeachDisplay(VisionToolResult result, HShapeModel model, Pose2D reference, VisionToolInput input, HRegion? searchRegion)
        {
            result.AddDisplay(ContourAt(model, reference));
            // Vị trí cố định để màu không đổi: [1] = Region nối vào (đỏ; rỗng nếu không nối), [2] = khung ROI (vàng)
            if (searchRegion != null && searchRegion.IsInitialized())
                result.AddDisplay(searchRegion.CopyObj(1, -1));
            else
            {
                var empty = new HRegion();
                empty.GenEmptyRegion();
                result.AddDisplay(empty);
            }
            result.AddDisplay(RoiRegionFactory.Create(input));
        }

        // ================= TÌM =================

        /// <summary>Tìm vật bằng mẫu đã học trong ảnh (hoặc trong Region nếu có). Không thấy → NoResult.</summary>
        private VisionToolResult Find(
            VisionToolInput input, HImage image, HRegion? region, string path,
            double startRad, double extentRad, double greediness, ToolContext context)
        {
            if (!EnsureLoaded(path, out Loaded? loaded, out string? error))
                return VisionToolResult.ConfigError(error!);

            double minScore = input.Get<double>("MinScore");

            // Có Region nối vào: chỉ tìm trong vùng đó
            HImage? limited = null;
            try
            {
                var searchImage = image;
                if (region != null)
                {
                    if (region.CountObj() == 0 || region.AreaCenter(out double _, out double _) < 1)
                        return VisionToolResult.NoResult("Region đầu vào rỗng, không có vùng để tìm");
                    limited = image.ReduceDomain(region);
                    searchImage = limited;
                }

                // Khoảng tỉ lệ khi tìm: mẫu thường luôn 1..1 (tìm y như trước); mẫu có tỉ lệ thì lấy tham số, kẹp trong khoảng lúc học
                double sMin = 1.0, sMax = 1.0;
                if (IsScaled(loaded!.ScaleMin, loaded.ScaleMax))
                {
                    var (pMin, pMax) = ScaleRange(input);
                    sMin = Math.Clamp(pMin, loaded.ScaleMin, loaded.ScaleMax);
                    sMax = Math.Clamp(pMax, sMin, loaded.ScaleMax);
                    if (!IsScaled(pMin, pMax)) { sMin = loaded.ScaleMin; sMax = loaded.ScaleMax; }   // tham số về 1..1 nhưng mẫu có tỉ lệ: dùng khoảng của mẫu
                }

                var pose = FindOne(loaded.Model, searchImage, startRad, extentRad, minScore, greediness, out double score, out double scale,
                                   SubPixelMode(input), sMin, sMax);
                if (pose == null)
                    return VisionToolResult.NoResult(DescribeMiss(loaded.Model, searchImage, startRad, extentRad, greediness, minScore, sMin, sMax));
                var found = BuildFound(loaded, pose.Value, score, scale, context, region);

                // Tham số đòi tìm tỉ lệ nhưng file mẫu là mẫu thường: vẫn tìm như cũ, nhắc học lại
                var (wantMin, wantMax) = ScaleRange(input);
                if (IsScaled(wantMin, wantMax) && !IsScaled(loaded.ScaleMin, loaded.ScaleMax))
                    found.Values["Scale note"] = "Mẫu đang dùng chưa học tỉ lệ: bấm Học mẫu lại để tìm theo ScaleMin..ScaleMax";
                return found;
            }
            finally { limited?.Dispose(); }
        }

        /// <summary>Tạo kết quả "thấy vật": vị trí, vị trí chuẩn, điểm khớp và hình viền để vẽ.</summary>
        private static VisionToolResult BuildFound(Loaded loaded, Pose2D poseValue, double score, double scale, ToolContext context, HRegion? searchRegion = null)
        {
            var pose = (Pose2D?)poseValue;

            var result = VisionToolResult.Ok($"Điểm {score:F2}, góc {pose.Value.AngleDeg:F2}°" + (scale != 1.0 ? $", tỉ lệ {scale:F3}" : ""))
                .Add("Pose", pose.Value)
                .Add("Score", score)
                .Add("Scale", scale);
            if (loaded.Reference is { } reference) result.Add("Reference", reference);

            result.Values["Row"] = pose.Value.Row.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            result.Values["Column"] = pose.Value.Column.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            result.Values["Angle"] = pose.Value.AngleDeg.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            result.Values["Score"] = score.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
            result.Values["Scale"] = scale.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);

            if (context.NeedDisplay)
            {
                result.AddDisplay(ContourAt(loaded.Model, pose.Value, scale));           // viền mẫu (xanh lá)
                if (searchRegion != null && searchRegion.IsInitialized())
                    result.AddDisplay(searchRegion.CopyObj(1, -1));                      // Region nhận vào = vùng tìm (đỏ)
            }
            return result;
        }

        /// <summary>Đổi tham số SubPixel sang chuỗi của Halcon. Recipe cũ chưa có tham số này thì dùng mặc định (least_squares).</summary>
        private static string SubPixelMode(VisionToolInput input)
        {
            if (!input.Has("SubPixel")) return "least_squares";
            return input.Get<ShapeSubPixel>("SubPixel") switch
            {
                ShapeSubPixel.Interpolation => "interpolation",
                ShapeSubPixel.LeastSquaresHigh => "least_squares_high",
                ShapeSubPixel.LeastSquaresVeryHigh => "least_squares_very_high",
                _ => "least_squares"
            };
        }

        /// <summary>
        /// Giải thích vì sao không thấy vật: thử lại với ngưỡng rất thấp để biết điểm cao nhất là bao nhiêu.
        /// Điểm gần ngưỡng thì chỉ cần hạ MinScore; không tìm được gì thì ảnh/ROI khác mẫu hoặc góc nằm ngoài khoảng tìm.
        /// </summary>
        private static string DescribeMiss(
            HShapeModel model, HImage image, double startRad, double extentRad, double greediness, double minScore,
            double scaleMin = 1.0, double scaleMax = 1.0)
        {
            try
            {
                var best = FindOne(model, image, startRad, extentRad, 0.1, greediness, out double bestScore, out _, "least_squares", scaleMin, scaleMax);
                if (best != null)
                    return $"Không thấy vật: điểm cao nhất {bestScore:F2} (tại hàng {best.Value.Row:F0}, cột {best.Value.Column:F0}, " +
                           $"góc {best.Value.AngleDeg:F1}°) thấp hơn MinScore {minScore:F2}";
            }
            catch (HalconException)
            {
                // Bỏ qua: chỉ để chẩn đoán
            }
            return $"Không thấy vật dù hạ ngưỡng xuống 0.10. Ảnh khác mẫu, mẫu nằm ngoài miền ảnh, " +
                   $"hoặc góc nằm ngoài khoảng [{startRad * 180 / Math.PI:F0}°, {(startRad + extentRad) * 180 / Math.PI:F0}°]";
        }

        /// <summary>Tìm một kết quả tốt nhất. null nếu không có kết quả nào đạt điểm tối thiểu.</summary>
        /// <param name="subPixel">Giá trị subpixel của Halcon (xem SubPixelMode); chẩn đoán thì để mặc định.</param>
        /// <param name="scaleMin">Khoảng tỉ lệ: 1..1 = tìm như mẫu thường (find_shape_model, y như trước);
        /// khác 1 = find_scaled_shape_model (mẫu phải học bằng create_scaled_shape_model).</param>
        private static Pose2D? FindOne(
            HShapeModel model, HImage image, double startRad, double extentRad,
            double minScore, double greediness, out double score, out double scale, string subPixel = "least_squares",
            double scaleMin = 1.0, double scaleMax = 1.0)
        {
            HTuple rows, cols, angles, scores, scales;
            if (IsScaled(scaleMin, scaleMax))
            {
                model.FindScaledShapeModel(image, startRad, extentRad, scaleMin, scaleMax, minScore, 1, 0.5, subPixel, 0, greediness,
                    out rows, out cols, out angles, out scales, out scores);
            }
            else
            {
                model.FindShapeModel(image, startRad, extentRad, minScore, 1, 0.5, subPixel, 0, greediness,
                    out rows, out cols, out angles, out scores);
                scales = new HTuple();
            }

            if (rows.Length == 0)
            {
                score = 0;
                scale = 1.0;
                return null;
            }

            score = scores[0].D;
            scale = scales.Length > 0 ? scales[0].D : 1.0;
            return new Pose2D(rows[0].D, cols[0].D, Pose2D.NormalizeAngle(angles[0].D * 180.0 / Math.PI));
        }

        /// <summary>Đường viền mẫu đặt đúng tại tư thế tìm được, để vẽ chồng lên ảnh. Người gọi giao cho result.</summary>
        private static HObject ContourAt(HShapeModel model, Pose2D pose, double scale = 1.0)
        {
            using var contours = model.GetShapeModelContours(1);       // tọa độ quanh gốc (0, 0), góc 0
            var transform = new HHomMat2D();
            transform.VectorAngleToRigid(0.0, 0.0, 0.0, pose.Row, pose.Column, pose.AngleDeg * Math.PI / 180.0);
            // Có tỉ lệ: phóng / thu viền quanh gốc (0, 0) trước khi xoay + dời
            if (scale != 1.0) transform = transform.HomMat2dScaleLocal(scale, scale);
            return transform.AffineTransContourXld(contours);
        }

        // ================= TỈ LỆ (SCALED MODEL) =================

        /// <summary>ScaleMin / ScaleMax của node. Recipe cũ chưa có hai tham số này thì 1..1 (không tìm tỉ lệ).</summary>
        private static (double Min, double Max) ScaleRange(VisionToolInput input)
        {
            double min = input.Has("ScaleMin") ? input.Get<double>("ScaleMin") : 1.0;
            double max = input.Has("ScaleMax") ? input.Get<double>("ScaleMax") : 1.0;
            return (min, max);
        }

        /// <summary>Khoảng tỉ lệ khác 1..1 thì là mẫu / tìm có tỉ lệ.</summary>
        private static bool IsScaled(double min, double max) => Math.Abs(min - 1.0) > 1e-6 || Math.Abs(max - 1.0) > 1e-6;

        /// <summary>Đọc khoảng tỉ lệ đã lưu trong file mẫu (mẫu thường trả 1..1). Đọc lỗi thì coi như mẫu thường.</summary>
        private static (double Min, double Max) ModelScaleRange(HShapeModel model)
        {
            try
            {
                HOperatorSet.GetShapeModelParams(model, out _, out _, out _, out _,
                    out HTuple scaleMin, out HTuple scaleMax, out _, out _, out _);
                return (scaleMin.D, scaleMax.D);
            }
            catch (HalconException) { return (1.0, 1.0); }
        }

        // ================= NẠP / LƯU MẪU =================

        /// <summary>Nạp file mẫu (dùng lại bản đã nạp nếu file không đổi). Không có file thì báo "chưa học mẫu".</summary>
        private bool EnsureLoaded(string path, out Loaded? loaded, out string? error)
        {
            error = null;
            loaded = null;
            if (!File.Exists(path))
            {
                error = $"Chưa học mẫu: không thấy file '{path}'. Hãy bấm 'Học mẫu' trước" +
                        (path.IndexOf("fov", StringComparison.OrdinalIgnoreCase) >= 0 ? " (đúng FOV này)." : ".");
                return false;
            }

            var stamp = File.GetLastWriteTimeUtc(path);
            if (_loaded.TryGetValue(path, out var cached) && cached.Stamp == stamp)
            {
                loaded = cached;
                return true;
            }

            Drop(path);                                               // file mới được ghi: nạp lại
            try
            {
                loaded = new Loaded { Model = new HShapeModel(path), Stamp = stamp, Reference = ReadReference(path) };
                (loaded.ScaleMin, loaded.ScaleMax) = ModelScaleRange(loaded.Model);     // mẫu cũ (học thường) = 1..1
            }
            catch (HalconException ex)
            {
                loaded = null;
                error = $"Không đọc được file mẫu '{path}': {ex.Message}";
                return false;
            }

            _loaded[path] = loaded;
            return true;
        }

        /// <summary>Bỏ mẫu đã nạp của một đường dẫn (vd sau khi học lại).</summary>
        private void Drop(string path)
        {
            if (_loaded.Remove(path, out var old)) old.Model.Dispose();
        }

        /// <summary>Giải phóng mọi mẫu đã nạp.</summary>
        private void ReleaseCache()
        {
            foreach (var l in _loaded.Values) l.Model.Dispose();
            _loaded.Clear();
        }

        /// <summary>Đường dẫn file vị trí chuẩn đi kèm file mẫu (thêm .ref.json).</summary>
        private static string ReferencePath(string modelPath) => modelPath + ".ref.json";

        /// <summary>Lưu vị trí chuẩn của vật lúc học mẫu (ghi file tạm rồi thay).</summary>
        private static void WriteReference(string modelPath, Pose2D pose)
        {
            string target = ReferencePath(modelPath);
            string temp = target + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new ReferenceFile(pose.Row, pose.Column, pose.AngleDeg)));
            if (File.Exists(target)) File.Replace(temp, target, null);
            else File.Move(temp, target);
        }

        /// <summary>Đọc vị trí chuẩn đã lưu; không có hoặc hỏng thì null.</summary>
        private static Pose2D? ReadReference(string modelPath)
        {
            try
            {
                string file = ReferencePath(modelPath);
                if (!File.Exists(file)) return null;
                var r = JsonSerializer.Deserialize<ReferenceFile>(File.ReadAllText(file));
                if (r == null) return null;
                var pose = new Pose2D(r.Row, r.Column, r.AngleDeg);
                return pose.IsFinite ? pose : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                return null;                                          // thiếu tư thế tham chiếu: vẫn tìm được, chỉ không có Reference
            }
        }
    }
}
