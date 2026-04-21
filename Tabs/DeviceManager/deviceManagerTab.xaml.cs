using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TDM.Tabs.DeviceManager
{
    public partial class DeviceManagerTab : UserControl
    {
        private sealed class DeviceRow
        {
            public string Name { get; init; } = "";
            public string Class { get; init; } = "-";
            public string Status { get; init; } = "Unknown";
            public string Manufacturer { get; init; } = "-";
            public string DeviceId { get; init; } = "-";
        }

        private List<DeviceRow> _allRows = new();

        public DeviceManagerTab()
        {
            InitializeComponent();
            SearchBox.Text = "Search devices...";
            SearchBox.GotFocus += (_, _) =>
            {
                if (SearchBox.Text == "Search devices...")
                    SearchBox.Text = "";
            };
            SearchBox.LostFocus += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(SearchBox.Text))
                    SearchBox.Text = "Search devices...";
            };
            _ = LoadDevicesAsync();
        }

        private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
        {
            await LoadDevicesAsync();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFilter();
        }

        private async Task LoadDevicesAsync()
        {
            RefreshBtn.IsEnabled = false;
            StatusText.Text = "Loading devices...";

            try
            {
                var rows = await Task.Run(() =>
                {
                    var list = new List<DeviceRow>();
                    using var searcher = new ManagementObjectSearcher(
                        "SELECT Name, PNPClass, Status, Manufacturer, PNPDeviceID FROM Win32_PnPEntity"
                    );

                    foreach (ManagementObject mo in searcher.Get())
                    {
                        var name = mo["Name"]?.ToString();
                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        list.Add(
                            new DeviceRow
                            {
                                Name = name,
                                Class = mo["PNPClass"]?.ToString() ?? "-",
                                Status = mo["Status"]?.ToString() ?? "Unknown",
                                Manufacturer = mo["Manufacturer"]?.ToString() ?? "-",
                                DeviceId = mo["PNPDeviceID"]?.ToString() ?? "-",
                            }
                        );
                    }

                    return list.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
                });

                _allRows = rows;
                ApplyFilter();
                StatusText.Text = $"Loaded {_allRows.Count} devices.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Failed to load devices: {ex.Message}";
            }
            finally
            {
                RefreshBtn.IsEnabled = true;
            }
        }

        private void ApplyFilter()
        {
            var query = SearchBox.Text?.Trim() ?? "";
            if (query == "Search devices...")
                query = "";

            var filtered = string.IsNullOrWhiteSpace(query)
                ? _allRows
                : _allRows
                    .Where(r =>
                        r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || r.Class.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || r.Status.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || r.Manufacturer.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || r.DeviceId.Contains(query, StringComparison.OrdinalIgnoreCase)
                    )
                    .ToList();

            DeviceListView.ItemsSource = filtered;
        }

        private void CopyIdBtn_Click(object sender, RoutedEventArgs e)
        {
            if (DeviceListView.SelectedItem is not DeviceRow row)
            {
                StatusText.Text = "Select a device first.";
                return;
            }

            if (string.IsNullOrWhiteSpace(row.DeviceId) || row.DeviceId == "-")
            {
                StatusText.Text = "Selected device has no hardware ID.";
                return;
            }

            Clipboard.SetText(row.DeviceId);
            StatusText.Text = "Device ID copied.";
        }

        private void OpenDeviceManagerBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = "devmgmt.msc", UseShellExecute = true });
                StatusText.Text = "Opened classic Device Manager.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Failed to open Device Manager: {ex.Message}";
            }
        }
    }
}
