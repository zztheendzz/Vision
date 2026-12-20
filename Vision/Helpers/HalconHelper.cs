using System;
using HalconDotNet;

namespace Vision.Helpers
{
    /// <summary>Các hàm Halcon dùng chung mà HalconDotNet không có sẵn (procedure của HDevelop).</summary>
    public static class HalconHelper
    {
        /// <summary>
        /// Thay cho procedure gen_arrow_contour_xld của HDevelop (không phải operator nên HalconDotNet không có).
        /// Mũi tên từ (row1, col1) đến (row2, col2), đầu mũi tên ở điểm 2.
        /// </summary>
        public static HXLDCont GenArrowContourXld(double row1, double col1,
                                                  double row2, double col2,
                                                  double headLength, double headWidth)
        {
            double dr = row2 - row1;
            double dc = col2 - col1;
            double length = Math.Sqrt(dr * dr + dc * dc);

            // Độ dài = 0: chỉ trả về 1 điểm, giống bản gốc
            if (length < 1e-9)
                return new HXLDCont(new HTuple(row1), new HTuple(col1));

            double half = headWidth / 2.0;
            double k = (length - headLength) / length;

            double rP1 = row1 + k * dr + half * dc / length;
            double cP1 = col1 + k * dc - half * dr / length;
            double rP2 = row1 + k * dr - half * dc / length;
            double cP2 = col1 + k * dc + half * dr / length;

            // Thứ tự điểm giống bản gốc: thân -> mũi -> cánh 1 -> mũi -> cánh 2 -> mũi
            var rows = new HTuple(row1, row2, rP1, row2, rP2, row2);
            var cols = new HTuple(col1, col2, cP1, col2, cP2, col2);

            return new HXLDCont(rows, cols);   // = gen_contour_polygon_xld
        }

        /// <summary>
        /// Dấu tư thế vật: dấu + ở tâm (xoay theo góc) và mũi tên chỉ hướng góc.
        /// Hướng trong ảnh: vector (cos a, -sin a) theo (cột, hàng) vì trục hàng của ảnh đi xuống.
        /// Bên gọi sở hữu và phải Dispose hai hình trả về.
        /// </summary>
        /// <param name="length">Độ dài mũi tên (pixel); dấu + bằng một nửa.</param>
        public static (HXLDCont Cross, HXLDCont Arrow) GenPoseMarks(double row, double column, double angleDeg, double length)
        {
            double a = angleDeg * Math.PI / 180.0;

            var cross = new HXLDCont();
            cross.GenCrossContourXld(row, column, length * 0.5, a);

            HXLDCont arrow;
            try
            {
                arrow = GenArrowContourXld(row, column,
                                           row - Math.Sin(a) * length, column + Math.Cos(a) * length,
                                           length * 0.25, length * 0.25);
            }
            catch
            {
                cross.Dispose();
                throw;
            }
            return (cross, arrow);
        }
    }
}
