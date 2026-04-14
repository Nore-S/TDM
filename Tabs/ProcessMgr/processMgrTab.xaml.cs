using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using TDM.Models;

namespace TDM.Tabs.ProcessMgr
{
    public partial class ProcessMgrTab : UserControl
    {
        public ProcessMgrTab()
        {
            InitializeComponent();
            RefreshProcesses();
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshProcesses();

        private void EndSelected_Click(object sender, RoutedEventArgs e)
        {
            if (ProcessListView.SelectedItem is not ProcessItemRow row)
            {
                StatusText.Text = "No process selected.";
                return;
            }

            var confirm = MessageBox.Show(
                $"Kill process '{row.Name}' (PID {row.PID})?",
                "Confirm",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning
            );

            if (confirm != MessageBoxResult.Yes)
                return;

            try
            {
                var p = Process.GetProcessById(row.PID);
                p.Kill(true);
                StatusText.Text = $"Killed PID {row.PID}";
                RefreshProcesses();
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Kill failed: {ex.Message}";
            }
        }

        private void RefreshProcesses()
        {
            try
            {
                var rows = Process
                    .GetProcesses()
                    .OrderBy(p => p.ProcessName)
                    .Select(p => new ProcessItemRow
                    {
                        Name = p.ProcessName,
                        PID = p.Id,
                        MemoryMB = SafeMemoryMb(p),
                        StartTime = SafeStartTime(p),
                    })
                    .ToList();

                ProcessListView.ItemsSource = rows;
                StatusText.Text = $"Loaded {rows.Count} processes.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Refresh failed: {ex.Message}";
            }
        }

        private static string SafeMemoryMb(Process p)
        {
            try
            {
                return (p.WorkingSet64 / 1024d / 1024d).ToString("0.0");
            }
            catch
            {
                return "?";
            }
        }

        private static string SafeStartTime(Process p)
        {
            try
            {
                return p.StartTime.ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch
            {
                return "?";
            }
        }
    }
}
