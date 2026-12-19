using System.Text;

namespace Communication.Common.Transport
{
    /// <summary>Thông số kết nối TCP: máy chủ, cổng, thời gian chờ nối, ký tự kết thúc gửi/nhận, bảng mã chữ.</summary>
    public sealed record TcpOptions(
        string Host,
        int Port,
        int ConnectTimeoutMs,
        byte[] TxTerminator,
        byte[] RxTerminator,
        Encoding Encoding)
    {
        public static readonly byte[] Crlf = { 13, 10 };
    }
}
