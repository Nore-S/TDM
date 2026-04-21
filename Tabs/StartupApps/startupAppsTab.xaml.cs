using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace TDM.Tabs.StartupApps
{
    public partial class StartupAppsTab : UserControl
    {
        private sealed class StartupRow
        {
            public string Name { get; init; } = "";
            public string Source { get; init; } = "";
            public string Command { get; init; } = "";
            public string Location { get; init; } = "";

            public bool IsRegistry { get; init; }
            public bool IsUserScope { get; init; }
            public string RegistryPath { get; init; } = "";
            public string EntryName { get; init; } = "";
            public string FilePath { get; init; } = "";
        }

        private const string RunKeyPath = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
        private List<StartupRow> _allRows = new();

        public StartupAppsTab()
        {
            InitializeComponent();
            SearchBox.Text = "Search startup entries...";
            SearchBox.GotFocus += (_, _) =>
            {
                if (SearchBox.Text == "Search startup entries...")
                    SearchBox.Text = "";
            };
            SearchBox.LostFocus += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(SearchBox.Text))
                    SearchBox.Text = "Search startup entries...";
            };
            _ = LoadStartupEntriesAsync();
        }

        private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
        {
            await LoadStartupEntriesAsync();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFilter();
        }

        private async Task LoadStartupEntriesAsync()
        {
            RefreshBtn.IsEnabled = false;
            StatusText.Text = "Loading startup entries...";

            try
            {
                var rows = await Task.Run(() =>
                {
                    var list = new List<StartupRow>();

                    ReadRegistryRunKey(list, Registry.CurrentUser, true, "HKCU Run");
                    ReadRegistryRunKey(list, Registry.LocalMachine, false, "HKLM Run");

                    ReadStartupFolder(
                        list,
                        Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                        "User Startup Folder"
                    );
                    ReadStartupFolder(
                        list,
                        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                        "Common Startup Folder"
                    );

                    return list
                        .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                });

                _allRows = rows;
                ApplyFilter();
                StatusText.Text = $"Loaded {_allRows.Count} startup entries.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Failed to load startup entries: {ex.Message}";
            }
            finally
            {
                RefreshBtn.IsEnabled = true;
            }
        }

        private static void ReadRegistryRunKey(
            List<StartupRow> list,
            RegistryKey root,
            bool isUserScope,
            string sourceLabel
        )
        {
            using var key = root.OpenSubKey(RunKeyPath, writable: false);
            if (key == null)
                return;

            foreach (var valueName in key.GetValueNames())
            {
                var command = key.GetValue(valueName)?.ToString() ?? "";
                list.Add(
                    new StartupRow
                    {
                        Name = valueName,
                        Source = sourceLabel,
                        Command = command,
                        Location = RunKeyPath,
                        IsRegistry = true,
                        IsUserScope = isUserScope,
                        RegistryPath = RunKeyPath,
                        EntryName = valueName,
                    }
                );
            }
        }

        private static void ReadStartupFolder(List<StartupRow> list, string folder, string sourceLabel)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return;

            foreach (var file in Directory.EnumerateFiles(folder))
            {
                list.Add(
                    new StartupRow
                    {
                        Name = Path.GetFileNameWithoutExtension(file),
                        Source = sourceLabel,
                        Command = file,
                        Location = folder,
                        IsRegistry = false,
                        FilePath = file,
                    }
                );
            }
        }

        private void ApplyFilter()
        {
            var query = SearchBox.Text?.Trim() ?? "";
            if (query == "Search startup entries...")
                query = "";

            var filtered = string.IsNullOrWhiteSpace(query)
                ? _allRows
                : _allRows
                    .Where(r =>
                        r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || r.Source.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || r.Command.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || r.Location.Contains(query, StringComparison.OrdinalIgnoreCase)
                    )
                    .ToList();

            StartupListView.ItemsSource = filtered;
        }

        private async void DisableBtn_Click(object sender, RoutedEventArgs e)
        {
            if (StartupListView.SelectedItem is not StartupRow row)
            {
                StatusText.Text = "Select an entry first.";
                return;
            }

            try
            {
                if (row.IsRegistry)
                {
                    var root = row.IsUserScope ? Registry.CurrentUser : Registry.LocalMachine;
                    using var key = root.OpenSubKey(row.RegistryPath, writable: true);
                    if (key == null)
                    {
                        StatusText.Text = "Unable to open registry key for writing.";
                        return;
                    }

                    key.DeleteValue(row.EntryName, throwOnMissingValue: false);
                    StatusText.Text = $"Disabled startup entry '{row.Name}'.";
                }
                else
                {
                    if (!File.Exists(row.FilePath))
                    {
                        StatusText.Text = "Startup file no longer exists.";
                        return;
                    }

                    var disabledPath = GetDisabledPath(row.FilePath);
                    File.Move(row.FilePath, disabledPath);
                    StatusText.Text = $"Disabled startup file '{row.Name}'.";
                }

                await LoadStartupEntriesAsync();
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Disable failed: {ex.Message}";
            }
        }

        private static string GetDisabledPath(string originalPath)
        {
            var candidate = originalPath + ".disabled";
            if (!File.Exists(candidate))
                return candidate;

            var index = 2;
            while (true)
            {
                var next = originalPath + $".disabled.{index}";
                if (!File.Exists(next))
                    return next;
                index++;
            }
        }

        private void CopyBtn_Click(object sender, RoutedEventArgs e)
        {
            if (StartupListView.SelectedItem is not StartupRow row)
            {
                StatusText.Text = "Select an entry first.";
                return;
            }

            Clipboard.SetText(row.Command ?? "");
            StatusText.Text = "Command copied.";
        }

        private void OpenLocationBtn_Click(object sender, RoutedEventArgs e)
        {
            if (StartupListView.SelectedItem is not StartupRow row)
            {
                StatusText.Text = "Select an entry first.";
                return;
            }

            try
            {
                if (row.IsRegistry)
                {
                    StatusText.Text = "Registry startup entry selected (no file location to open).";
                    return;
                }

                if (File.Exists(row.FilePath))
                {
                    Process.Start(
                        new ProcessStartInfo
                        {
                            FileName = "explorer.exe",
                            Arguments = $"/select,\"{row.FilePath}\"",
                            UseShellExecute = true,
                        }
                    );
                    StatusText.Text = "Opened file location.";
                }
                else
                {
                    StatusText.Text = "Startup file not found.";
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Open location failed: {ex.Message}";
            }
        }
    }
}
