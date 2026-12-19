using HalconDotNet;
using System;
using System.Collections.Generic;
using System.Text;
using Vision.Core;
using Vision.Geometry;
using Vision.Tools.Bases;
using Vision.Tools.Registry;

namespace Vision.Tools.Locate
{
    /// <summary>Loại mã 2D cần đọc.</summary>
    public enum CodeType
    {
        QrCode,
        DataMatrix,
        Pdf417,
        Aztec,
        MicroQr,

        // ----- Mã vạch 1D (đọc bằng bộ đọc mã vạch của Halcon) -----
        Code128,
        Code39,
        Code93,
        Ean13,
        Ean8,
        UpcA,
        UpcE,
        Interleaved2of5,
        Industrial2of5,
        Codabar,
        Gs1_128,
        Gs1DataBar,
        /// <summary>Tự nhận loại mã vạch 1D (thử mọi loại 1D Halcon hỗ trợ). Chậm hơn chọn đúng loại.</summary>
        BarcodeAuto
    }

    /// <summary>Độ kỹ khi tìm mã: Normal nhanh, Enhanced chậm hơn nhưng đọc được mã mờ, méo, tương phản kém.</summary>
    public enum CodeEffort
    {
        Normal,
        Enhanced
    }

    /// <summary>
    /// Đọc mã 2D (QR, Data Matrix, PDF417, Aztec, Micro QR) và mã vạch 1D (Code 128, Code 39, EAN, UPC, 2/5, Codabar...) bằng Halcon.
    ///  - Input Image (xám). Nối thêm Region (ví dụ từ SelectByRoi) để chỉ tìm trong vùng đó.
    ///  - Output Text = nội dung mã đầu tiên đọc được; Texts = mọi mã đọc được ngăn bằng dấu '|'; Pose = tâm mã đầu tiên; Count = số mã.
    ///  - Không đọc được mã nào là NoResult (NG). Đặt Expected thì nội dung phải CHỨA chuỗi này (không phân biệt hoa thường),
    ///    sai nội dung cũng là NoResult.
    /// </summary>
    [VisionTool("ReadCode", "Read Code (QR / mã vạch)", Group = "Đọc mã",
                Description = "Đọc mã QR, Data Matrix, PDF417, Aztec và mã vạch 1D (Code 128, EAN, UPC...) và trả nội dung")]
    public class ReadCodeTool : PureToolBase
    {
        public override IReadOnlyList<PortDef> Inputs { get; } = new[]
        {
            new PortDef("Image",  typeof(HImage)),
            new PortDef("Region", typeof(HRegion), Required: false)
        };

        public override IReadOnlyList<PortDef> Outputs { get; } = new[]
        {
            new PortDef("Text",  typeof(string)),
            new PortDef("Texts", typeof(string)),
            new PortDef("Pose",  typeof(Pose2D)),
            new PortDef("Count", typeof(int))
        };

        public override IReadOnlyList<ParamDef> Parameters { get; } = new[]
        {
            new ParamDef("CodeType",   typeof(CodeType),   CodeType.QrCode, Description: "Loại mã cần đọc"),
            new ParamDef("Effort",     typeof(CodeEffort), CodeEffort.Normal, Description: "Normal = nhanh; Enhanced = chậm hơn, đọc được mã mờ / méo / tương phản thấp (mã vạch 1D: bật bỏ phiếu nhiều đường quét)"),
            new ParamDef("MaxCodes",   typeof(int),        1, Min: 1, Max: 100, Description: "Số mã tối đa cần tìm trong ảnh"),
            new ParamDef("TimeoutMs",  typeof(int),        500, Min: 10, Max: 60000, Description: "Thời gian tìm tối đa (ms)"),
            new ParamDef("Polarity",   typeof(string),     "any", Description: "any = tự nhận; dark_on_light = mã tối trên nền sáng; light_on_dark = mã sáng trên nền tối. Chỉ dùng cho mã 2D; mã vạch 1D tự nhận cực tính"),
            new ParamDef("Expected",   typeof(string),     "", Description: "Để trống = không kiểm. Có giá trị: nội dung mã phải chứa chuỗi này, không thì NG")
        };

        /// <summary>Kiểm tra tham số Polarity hợp lệ (any, dark_on_light, light_on_dark).</summary>
        protected override void ValidateRules(VisionToolInput p, List<string> errors)
        {
            string pol = (p.Get<string>("Polarity") ?? "").Trim();
            if (pol is not ("any" or "dark_on_light" or "light_on_dark"))
                errors.Add("Polarity phải là any, dark_on_light hoặc light_on_dark");
        }

        /// <summary>Đọc mã QR / mã vạch trong ảnh xám (hoặc trong Region). Không đọc được, hoặc nội dung không chứa Expected → NoResult.</summary>
        protected override VisionToolResult Execute(VisionToolInput input, ToolContext context)
        {
            var image = input.Get<HImage>("Image");                       // chỉ mượn
            int channels = image.CountChannels();
            if (channels != 1)
                return VisionToolResult.ConfigError($"ReadCode cần ảnh 1 kênh (xám), ảnh nhận vào có {channels} kênh. Thêm tool RgbToGray phía trước.");

            var codeType = input.Get<CodeType>("CodeType");
            if (codeType >= CodeType.Code128)
                return ExecuteBarcode(input, image, codeType);

            string symbol = codeType switch
            {
                CodeType.QrCode => "QR Code",
                CodeType.DataMatrix => "Data Matrix ECC 200",
                CodeType.Pdf417 => "PDF417",
                CodeType.Aztec => "Aztec Code",
                _ => "Micro QR Code"
            };
            int max = input.Get<int>("MaxCodes");
            int timeout = input.Get<int>("TimeoutMs");
            string polarity = input.Get<string>("Polarity").Trim();
            bool enhanced = input.Get<CodeEffort>("Effort") == CodeEffort.Enhanced;
            string expected = (input.Get<string>("Expected") ?? "").Trim();

            HImage? limited = null;
            HDataCode2D? model = null;
            HXLDCont? contours = null;
            try
            {
                var search = image;
                if (input.TryGet<HRegion>("Region", out var region) && region != null && region.IsInitialized())
                {
                    if (region.CountObj() == 0 || region.AreaCenter(out double _, out double _) < 1)
                        return VisionToolResult.NoResult("Region đầu vào rỗng, không có vùng để đọc mã");
                    limited = image.ReduceDomain(region);
                    search = limited;
                }

                model = new HDataCode2D(symbol, new HTuple(), new HTuple());
                model.SetDataCode2dParam("default_parameters", enhanced ? "enhanced_recognition" : "standard_recognition");
                model.SetDataCode2dParam("timeout", timeout);
                if (polarity != "any") model.SetDataCode2dParam("polarity", polarity);

                contours = model.FindDataCode2d(search, new HTuple("stop_after_result_num"), new HTuple(max),
                                                out HTuple handles, out HTuple strings);

                var texts = new List<string>();
                for (int i = 0; i < strings.Length; i++) texts.Add(strings[i].S);

                if (texts.Count == 0)
                {
                    contours.Dispose();
                    contours = null;
                    return VisionToolResult.NoResult($"Không đọc được mã {symbol} nào (thử Effort = Enhanced, đổi Polarity, hoặc kiểm tra ánh sáng / lấy nét)");
                }

                if (expected.Length > 0 && !texts.Any(t => t.Contains(expected, StringComparison.OrdinalIgnoreCase)))
                {
                    contours.Dispose();
                    contours = null;
                    return VisionToolResult.NoResult($"Đọc được '{string.Join(" | ", texts)}' nhưng không chứa '{expected}'");
                }

                Pose2D? pose = null;
                using (var first = contours.SelectObj(1))
                {
                    first.AreaCenterXld(out HTuple rows, out HTuple cols, out _);
                    if (rows.Length > 0) pose = new Pose2D(rows[0].D, cols[0].D, 0.0);
                }

                var result = VisionToolResult.Ok($"{symbol}: {texts.Count} mã, '{texts[0]}'")
                    .Add("Text", texts[0])
                    .Add("Texts", string.Join("|", texts))
                    .Add("Count", texts.Count);
                if (pose != null) result.Add("Pose", pose.Value);
                result.Values["Text"] = texts[0];
                result.Values["Count"] = texts.Count.ToString();

                if (context.NeedDisplay) { result.AddDisplay(contours); contours = null; }   // giao cho result
                return result;
            }
            finally
            {
                contours?.Dispose();
                model?.Dispose();
                limited?.Dispose();
            }
        }

        /// <summary>Tên loại mã vạch 1D theo cách gọi của Halcon (tham số find_bar_code).</summary>
        private static string BarcodeSymbol(CodeType type) => type switch
        {
            CodeType.Code128 => "Code 128",
            CodeType.Code39 => "Code 39",
            CodeType.Code93 => "Code 93",
            CodeType.Ean13 => "EAN-13",
            CodeType.Ean8 => "EAN-8",
            CodeType.UpcA => "UPC-A",
            CodeType.UpcE => "UPC-E",
            CodeType.Interleaved2of5 => "2/5 Interleaved",
            CodeType.Industrial2of5 => "2/5 Industrial",
            CodeType.Codabar => "Codabar",
            CodeType.Gs1_128 => "GS1-128",
            CodeType.Gs1DataBar => "GS1 DataBar Omnidir",
            _ => "auto"
        };

        /// <summary>Đọc mã vạch 1D. Cùng đầu ra và cách kiểm Expected với mã 2D.</summary>
        private static VisionToolResult ExecuteBarcode(VisionToolInput input, HImage image, CodeType type)
        {
            string symbol = BarcodeSymbol(type);
            string label = type == CodeType.BarcodeAuto ? "mã vạch 1D" : symbol;
            int max = input.Get<int>("MaxCodes");
            bool enhanced = input.Get<CodeEffort>("Effort") == CodeEffort.Enhanced;
            string expected = (input.Get<string>("Expected") ?? "").Trim();
            bool needDisplay = true;

            HImage? limited = null;
            HBarCode? model = null;
            HRegion? found = null;
            try
            {
                var search = image;
                if (input.TryGet<HRegion>("Region", out var region) && region != null && region.IsInitialized())
                {
                    if (region.CountObj() == 0 || region.AreaCenter(out double _, out double _) < 1)
                        return VisionToolResult.NoResult("Region đầu vào rỗng, không có vùng để đọc mã");
                    limited = image.ReduceDomain(region);
                    search = limited;
                }

                model = new HBarCode(new HTuple(), new HTuple());
                if (enhanced)
                {
                    // Bỏ phiếu giữa các đường quét: đọc được mã mờ / hỏng một phần, chậm hơn
                    try { model.SetBarCodeParam("majority_voting", "true"); } catch (HalconException) { }
                }

                found = model.FindBarCode(search, new HTuple(symbol), out HTuple decoded);

                var texts = new List<string>();
                var indexes = new List<int>();
                for (int i = 0; i < decoded.Length && texts.Count < max; i++)
                {
                    string t = decoded[i].S;
                    if (string.IsNullOrEmpty(t)) continue;      // vùng tìm thấy nhưng không giải mã được
                    texts.Add(t);
                    indexes.Add(i + 1);
                }

                if (texts.Count == 0)
                    return VisionToolResult.NoResult($"Không đọc được {label} nào (thử Effort = Enhanced, chọn đúng loại mã, hoặc kiểm tra ánh sáng / lấy nét / mã có đủ vùng trống hai bên)");

                if (expected.Length > 0 && !texts.Any(t => t.Contains(expected, StringComparison.OrdinalIgnoreCase)))
                    return VisionToolResult.NoResult($"Đọc được '{string.Join(" | ", texts)}' nhưng không chứa '{expected}'");

                Pose2D? pose = null;
                using (var first = found.SelectObj(indexes[0]))
                {
                    first.AreaCenter(out double row, out double col);
                    pose = new Pose2D(row, col, 0.0);
                }

                var result = VisionToolResult.Ok($"{label}: {texts.Count} mã, '{texts[0]}'")
                    .Add("Text", texts[0])
                    .Add("Texts", string.Join("|", texts))
                    .Add("Count", texts.Count);
                if (pose != null) result.Add("Pose", pose.Value);
                result.Values["Text"] = texts[0];
                result.Values["Count"] = texts.Count.ToString();

                if (needDisplay) { result.AddDisplay(found); found = null; }   // giao cho result
                return result;
            }
            finally
            {
                found?.Dispose();
                model?.Dispose();
                limited?.Dispose();
            }
        }
    }
}
