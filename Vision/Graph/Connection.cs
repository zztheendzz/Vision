namespace Vision.Graph
{
    /// <summary>Sợi dây nối OutputPort -> InputPort.</summary>
    public class Connection
    {
        public OutputPort From { get; }
        public InputPort To { get; }
        /// <summary>Tạo dây nối từ cổng ra của node này sang cổng vào của node khác.</summary>
        public Connection(OutputPort from, InputPort to) { From = from; To = to; }
    }
}
