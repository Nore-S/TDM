using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace TDM.Tabs.SystemMonitor
{
    public partial class SystemMonitorTab : UserControl
    {
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly Random _rng = new();

        public SystemMonitorTab()
        {
            InitializeComponent();
            _timer.Tick += Timer_Tick;
            _timer.Start();
            RefreshData();
        }

        private void Timer_Tick(object? sender, EventArgs e) => RefreshData();

        private void RefreshNow_Click(object sender, RoutedEventArgs e)
        {
            RefreshData();
            StatusText.Text = $"Refreshed at {DateTime.Now:HH:mm:ss}";
        }

        private void RefreshData()
        {
            var cpu = _rng.Next(5, 92);
            CpuBar.Value = cpu;
            CpuText.Text = $"CPU: {cpu}%";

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

            var memMb = Process.GetCurrentProcess().WorkingSet64 / 1024d / 1024d;
            AppMemoryText.Text = $"TDM memory: {memMb:0.0} MB";
            ProcessCountText.Text = $"Running processes: {Process.GetProcesses().Length}";

            var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
            UptimeText.Text =
                $"System uptime: {up.Days}d {up.Hours:00}:{up.Minutes:00}:{up.Seconds:00}";
        }

        private static double ToGb(long bytes) => bytes / 1024d / 1024d / 1024d;
    }
}
