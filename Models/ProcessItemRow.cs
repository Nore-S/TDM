using System.Windows.Media;

namespace TDM.Models
{
    public sealed class ProcessItemRow
    {
        public ImageSource? Icon { get; set; }
        public string Name { get; set; } = "";
        public int PID { get; set; }
        public int? ParentPID { get; set; }
        public bool HasMainWindow { get; set; }
        public string MemoryMB { get; set; } = "";
        public string StartTime { get; set; } = "";
        public string FilePath { get; set; } = "";
        public string User { get; set; } = "";
    }
}
