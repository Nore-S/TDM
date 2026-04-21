using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TDM.Services;

namespace TDM.Tabs.SystemMonitor
{
    public partial class SystemMonitorTab : UserControl
    {
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
        private int _processCount;

        public SystemMonitorTab()
        {
            InitializeComponent();
            SystemMonitorService.EnsureStarted();
            _timer.Tick += Timer_Tick;
            _timer.Start();

            // Get initial process count off-thread
            _ = RefreshProcessCountAsync();
            RefreshData();
        }

        private void Timer_Tick(object? sender, EventArgs e) => RefreshData();

        private void RefreshNow_Click(object sender, RoutedEventArgs e)
        {
            _ = RefreshProcessCountAsync();
            RefreshData();
            StatusText.Text = $"Refreshed at {DateTime.Now:HH:mm:ss}";
        }

        private async System.Threading.Tasks.Task RefreshProcessCountAsync()
        {
            var count = await System.Threading.Tasks.Task.Run(() => Process.GetProcesses().Length);
            _processCount = count;
        }

        private void RefreshData()
        {
            // Use real CPU from SystemMonitorService
            var sys = SystemMonitorService.SystemUsage;
            CpuBar.Value = sys.CpuPercent;
            CpuText.Text = $"CPU: {sys.CpuPercent:0.0}%";

            try
            {
                var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    var used = drive.TotalSize - drive.TotalFreeSpace;
                    var pct = used * 100.0 / drive.TotalSize;
                    DiskBar.Value = pct;
                    DiskText.Text =
                        $"Disk ({root}): {pct:0.0}% used ({ToGb(used):0.0} / {ToGb(drive.TotalSize):0.0} GB)";
                }
            }
            catch
            {
                DiskText.Text = "Disk: unavailable";
            }

            var self = SystemMonitorService.SelfUsage;
            AppMemoryText.Text = $"TDM memory: {self.RamMB:0.0} MB";
            ProcessCountText.Text = $"Running processes: {_processCount}";

            var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
            UptimeText.Text =
                $"System uptime: {up.Days}d {up.Hours:00}:{up.Minutes:00}:{up.Seconds:00}";

            // Refresh process count in background every tick (non-blocking)
            _ = RefreshProcessCountAsync();
        }

        private static double ToGb(long bytes) => bytes / 1024d / 1024d / 1024d;
    }
}
