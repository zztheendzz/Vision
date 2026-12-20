using HalconDotNet;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Vision.Core;
using Vision.Tools.Bases;
using Vision.Tools.Registry;

namespace Vision.Tools.Source
{
    [VisionTool("LoadImageTool", "LoadImageTool", Group = "ảnh")]

    public class LoadImageTool : SourceToolBase
    {
        public override IReadOnlyList<PortDef> Outputs { get; } = new[]
        {
            new PortDef("Image", typeof(HImage))
        };

        public override IReadOnlyList<ParamDef> Parameters { get; } = new[]
        {
            new ParamDef("Path", typeof(string), "", Description: "Đường dẫn file ảnh (bấm ... để chọn)",
                         ChoicesKey: ParamChoices.ImageFiles)
        };

        /// <summary>Đọc ảnh từ file (dùng khi chạy thử không có camera).</summary>
        protected override VisionToolResult Execute(VisionToolInput input, ToolContext context)
        {
            string path = input.Get<string>("Path");
            if (string.IsNullOrWhiteSpace(path))
                return VisionToolResult.ConfigError("Chưa đặt Path");
            if (!File.Exists(path))
                return VisionToolResult.ConfigError($"Không thấy file: {path}");

            var image = new HImage(path);
            var result = VisionToolResult.Ok(path).Add("Image", image);
            if (context.NeedDisplay) result.AddDisplay(image.CopyImage());
            return result;
        }
    }
}
