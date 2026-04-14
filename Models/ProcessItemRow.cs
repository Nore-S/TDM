namespace TDM.Models
{
    public sealed class ProcessItemRow
    {
        public string Name { get; set; } = "";
        public int PID { get; set; }
        public string MemoryMB { get; set; } = "";
        public string StartTime { get; set; } = "";
    }
}
