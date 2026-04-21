using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceProcess;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TDM.Tabs.ServiceMgr
{
    public partial class ServiceMgrTab : UserControl
    {
        private sealed class ServiceRow
        {
            public string Name { get; init; } = "";
            public string DisplayName { get; init; } = "";
            public string Status { get; init; } = "";
            public string CanStop { get; init; } = "No";
        }

        private List<ServiceRow> _allRows = new();

        public ServiceMgrTab()
        {
            InitializeComponent();
            SearchBox.Text = "Search services...";
            SearchBox.GotFocus += (_, _) =>
            {
                if (SearchBox.Text == "Search services...")
                    SearchBox.Text = "";
            };
            SearchBox.LostFocus += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(SearchBox.Text))
                    SearchBox.Text = "Search services...";
            };
            _ = LoadServicesAsync();
        }

        private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
        {
            await LoadServicesAsync();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFilter();
        }

        private async Task LoadServicesAsync()
        {
            RefreshBtn.IsEnabled = false;
            StatusText.Text = "Loading services...";

            try
            {
                var rows = await Task.Run(() =>
                {
                    var list = new List<ServiceRow>();
                    foreach (var service in ServiceController.GetServices())
                    {
                        try
                        {
                            list.Add(
                                new ServiceRow
                                {
                                    Name = service.ServiceName,
                                    DisplayName = service.DisplayName,
                                    Status = service.Status.ToString(),
                                    CanStop = service.CanStop ? "Yes" : "No",
                                }
                            );
                        }
                        catch
                        {
                            // Skip services that fail to query
                        }
                        finally
                        {
                            service.Dispose();
                        }
                    }

                    return list
                        .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                });

                _allRows = rows;
                ApplyFilter();
                StatusText.Text = $"Loaded {_allRows.Count} services.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Failed to load services: {ex.Message}";
            }
            finally
            {
                RefreshBtn.IsEnabled = true;
            }
        }

        private void ApplyFilter()
        {
            var query = SearchBox.Text?.Trim() ?? "";
            if (query == "Search services...")
                query = "";

            var filtered = string.IsNullOrWhiteSpace(query)
                ? _allRows
                : _allRows
                    .Where(s =>
                        s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || s.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || s.Status.Contains(query, StringComparison.OrdinalIgnoreCase)
                    )
                    .ToList();

            ServiceListView.ItemsSource = filtered;
        }

        private async void StartBtn_Click(object sender, RoutedEventArgs e)
        {
            await RunServiceActionAsync("start");
        }

        private async void StopBtn_Click(object sender, RoutedEventArgs e)
        {
            await RunServiceActionAsync("stop");
        }

        private async void RestartBtn_Click(object sender, RoutedEventArgs e)
        {
            await RunServiceActionAsync("restart");
        }

        private async Task RunServiceActionAsync(string action)
        {
            if (ServiceListView.SelectedItem is not ServiceRow row)
            {
                StatusText.Text = "Select a service first.";
                return;
            }

            SetButtonsEnabled(false);
            StatusText.Text = $"{action} '{row.DisplayName}'...";

            try
            {
                var message = await Task.Run(() => PerformServiceAction(row.Name, action));
                StatusText.Text = message;
                await LoadServicesAsync();
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Service action failed: {ex.Message}";
            }
            finally
            {
                SetButtonsEnabled(true);
            }
        }

        private static string PerformServiceAction(string serviceName, string action)
        {
            using var service = new ServiceController(serviceName);
            var timeout = TimeSpan.FromSeconds(15);

            switch (action)
            {
                case "start":
                    if (service.Status == ServiceControllerStatus.Running)
                        return "Service is already running.";

                    service.Start();
                    service.WaitForStatus(ServiceControllerStatus.Running, timeout);
                    return "Service started.";

                case "stop":
                    if (service.Status == ServiceControllerStatus.Stopped)
                        return "Service is already stopped.";

                    if (!service.CanStop)
                        return "Selected service cannot be stopped.";

                    service.Stop();
                    service.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
                    return "Service stopped.";

                case "restart":
                    if (service.Status != ServiceControllerStatus.Stopped)
                    {
                        if (!service.CanStop)
                            return "Selected service cannot be restarted (stop is blocked).";

                        service.Stop();
                        service.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
                    }

                    service.Start();
                    service.WaitForStatus(ServiceControllerStatus.Running, timeout);
                    return "Service restarted.";

                default:
                    return "Unknown action.";
            }
        }

        private void SetButtonsEnabled(bool isEnabled)
        {
            RefreshBtn.IsEnabled = isEnabled;
            StartBtn.IsEnabled = isEnabled;
            StopBtn.IsEnabled = isEnabled;
            RestartBtn.IsEnabled = isEnabled;
        }
    }
}
