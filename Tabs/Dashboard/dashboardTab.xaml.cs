using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace TDM.Tabs.Dashboard
{
    public partial class DashboardTab : UserControl
    {
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly Random _rng = new();

        public DashboardTab()
        {
            InitializeComponent();
            _timer.Tick += Timer_Tick;
            _timer.Start();
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            var cpu = _rng.Next(8, 90);
            var ramPct = _rng.Next(20, 95);
            var diskPct = _rng.Next(25, 90);
            var net = _rng.Next(1, 200) / 10.0;

            CpuUsageText.Text = $"{cpu}%";
            RamUsageText.Text = $"{(ramPct / 100.0 * 32):0.0} GB";
            DiskUsageText.Text = $"{(diskPct / 100.0 * 1000):0} GB";
            NetworkText.Text = $"{net:0.0} Mbps";

            CpuBar.Value = cpu;
            RamBar.Value = ramPct;
            DiskBar.Value = diskPct;
        }

        private void OpenTaskManager_Click(object sender, RoutedEventArgs e) =>
            Launch("taskmgr.exe");

        private void OpenTempFolder_Click(object sender, RoutedEventArgs e) =>
            Launch(Path.GetTempPath());

        private void SystemInfo_Click(object sender, RoutedEventArgs e)
        {
            var info =
                $"Machine: {Environment.MachineName}\n"
                + $"User: {Environment.UserName}\n"
                + $"OS: {Environment.OSVersion}\n"
                + $"64-bit OS: {Environment.Is64BitOperatingSystem}\n"
                + $"CPU cores: {Environment.ProcessorCount}";
            MessageBox.Show(info, "System Info");
        }

        private void Launch(string target)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
                StatusText.Text = $"Launched: {target}";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Launch failed: {ex.Message}";
            }
        }
    }
}
