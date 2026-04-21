using System.ComponentModel;
using System.Windows.Media;

namespace TDM.Models
{
    public sealed class FileItemRow : INotifyPropertyChanged
    {
        private ImageSource? _icon;
        public ImageSource? Icon
        {
            get => _icon;
            set
            {
                _icon = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
            }
        }
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public string Size { get; set; } = "";
        public string Modified { get; set; } = "";
        public string FullPath { get; set; } = "";
        public bool IsDirectory { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
