namespace Machine.Run
{
    /// <summary>Chữ cho log và thanh trạng thái sau bước "kết luận, ghi độ bù, lưu". Dùng chung chạy tay và tự động.</summary>
    public static class RunFinishText
    {
        /// <summary>Lines: các dòng log. StatusSuffix: phần thêm vào cuối thanh trạng thái (vd " | Robot: OK | Đã lưu (Ok)").</summary>
        public static (List<string> Lines, string StatusSuffix) Describe(RunFinish fin)
        {
            var lines = new List<string>();
            string suffix = "";

            if (fin.DispatchReported)
            {
                lines.Add((fin.Dispatch.Success ? "[robot] " : "[robot - LỖI] ") + fin.Dispatch.Message);
                suffix += fin.Dispatch.Success ? " | Robot: OK" : " | Robot: LỖI";
            }

            if (fin.SavedFolder != null)
            {
                lines.Add($"[lưu] {fin.SavedVerdict}: {fin.SavedFolder}");
                suffix += $" | Đã lưu ({fin.SavedVerdict})";
            }
            else if (fin.SaveError != null)
            {
                lines.Add($"[lưu - LỖI] {fin.SaveError}");
                suffix += " | LỖI lưu";
            }

            return (lines, suffix);
        }
    }
}
