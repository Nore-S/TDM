using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TDM.Services;

namespace TDM.Tabs.Dashboard
{
    public partial class DashboardTab : UserControl
    {
        private static readonly string AppMgrStateFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TDM",
            "appmgr_state.json"
        );

        private DateTime _lastAppOverviewRefreshUtc = DateTime.MinValue;

        public DashboardTab()
        {
            InitializeComponent();
            SystemMonitorService.EnsureStarted();
            SystemMonitorService.Updated += OnMonitorUpdated;
            Unloaded += (_, _) => SystemMonitorService.Updated -= OnMonitorUpdated;
            BuildDiskOverview();
            BuildAppManagerOverview();
        }

        private void OnMonitorUpdated()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(OnMonitorUpdated);
                return;
            }

            var sys = SystemMonitorService.SystemUsage;

            // Metric cards
            CpuUsageText.Text = $"{sys.CpuPercent}%";
            RamUsageText.Text = $"{sys.RamUsedGB:0.0} GB";

            // System uptime
            var uptime = sys.Uptime;
            UptimeCardText.Text = SystemMonitorService.FormatUptime(uptime);
            UptimeCardText.Foreground = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString("#FFB84C")
            );

            if ((DateTime.UtcNow - _lastAppOverviewRefreshUtc).TotalSeconds >= 10)
            {
                BuildAppManagerOverview();
                _lastAppOverviewRefreshUtc = DateTime.UtcNow;
            }
        }

        // ── Disk overview ────────────────────────────────────────
        private void BuildDiskOverview()
        {
            DiskPanel.Children.Clear();
            var drives = DriveInfo
                .GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
                .ToList();

            if (drives.Count == 0)
            {
                DiskPanel.Children.Add(
                    new TextBlock
                    {
                        Text = "No fixed drives detected.",
                        Foreground = new SolidColorBrush(
                            (Color)ColorConverter.ConvertFromString("#8DE8C4")
                        ),
                        FontSize = 11,
                    }
                );
                return;
            }

            foreach (var d in drives)
            {
                var usedGB = (d.TotalSize - d.TotalFreeSpace) / (1024.0 * 1024 * 1024);
                var totalGB = d.TotalSize / (1024.0 * 1024 * 1024);
                var pct = totalGB > 0 ? usedGB / totalGB * 100 : 0;

                var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
                row.ColumnDefinitions.Add(
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                );
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = d.Name.TrimEnd('\\'),
                    Foreground = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#D9FFE8")
                    ),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(label, 0);

                var barFill = new Border
                {
                    Height = 10,
                    CornerRadius = new CornerRadius(5),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = new SolidColorBrush(
                        (Color)
                            ColorConverter.ConvertFromString(
                                pct >= 90 ? "#FF6B6B"
                                : pct >= 75 ? "#FFB347"
                                : "#57D9A3"
                            )
                    ),
                };
                // Use a Grid to overlay fill on background
                var barGrid = new Grid
                {
                    Margin = new Thickness(8, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var barBg = new Border
                {
                    Height = 10,
                    CornerRadius = new CornerRadius(5),
                    Background = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#1A1F28")
                    ),
                };
                barFill.Width = 0; // will set via binding workaround
                barGrid.Children.Add(barBg);
                barGrid.Children.Add(barFill);
                barGrid.Loaded += (_, _) =>
                {
                    barFill.Width = barGrid.ActualWidth * Math.Min(pct, 100) / 100.0;
                };
                barGrid.SizeChanged += (_, _) =>
                {
                    barFill.Width = barGrid.ActualWidth * Math.Min(pct, 100) / 100.0;
                };
                Grid.SetColumn(barGrid, 1);

                var info = new TextBlock
                {
                    Text = $"{usedGB:0.0} / {totalGB:0.0} GB ({pct:0}%)",
                    Foreground = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#8DE8C4")
                    ),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(info, 2);

                row.Children.Add(label);
                row.Children.Add(barGrid);
                row.Children.Add(info);
                DiskPanel.Children.Add(row);
            }
        }

        private void BuildAppManagerOverview()
        {
            var mostUsed = GetMostUsedApps();
            MostUsedAppsList.ItemsSource = mostUsed;
            MostUsedEmptyText.Visibility = mostUsed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var favorites = GetFavoriteApps();
            FavoriteAppsList.ItemsSource = favorites;
            FavoritesEmptyText.Visibility =
                favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static List<DashboardAppItem> GetMostUsedApps()
        {
            var snapshot = AppUsageService.GetSnapshot();
            var items = new List<DashboardAppItem>(snapshot.Count);

            foreach (var kv in snapshot)
            {
                var (name, launchPath) = ParseUsageKey(kv.Key);
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var usage = kv.Value;
                var launches = usage.LaunchCount;
                var interactions = usage.InteractionCount;
                var meta = launches > 0
                    ? launches == 1 ? "1 launch" : $"{launches} launches"
                    : interactions == 1 ? "1 interaction" : $"{interactions} interactions";

                items.Add(
                    new DashboardAppItem
                    {
                        Name = name,
                        LaunchPath = launchPath,
                        MetaText = meta,
                        LaunchCount = launches,
                        InteractionCount = interactions,
                        LastInteracted = usage.LastInteracted,
                    }
                );
            }

            return items
                .OrderByDescending(i => i.LaunchCount)
                .ThenByDescending(i => i.InteractionCount)
                .ThenByDescending(i => i.LastInteracted)
                .ThenBy(i => i.Name)
                .Take(6)
                .ToList();
        }

        private static (string Name, string LaunchPath) ParseUsageKey(string key)
        {
            var split = key.IndexOf("||", StringComparison.Ordinal);
            if (split < 0)
                return (key, "");

            var name = key[..split];
            var path = split + 2 < key.Length ? key[(split + 2)..] : "";
            return (name, path);
        }

        private static List<DashboardAppItem> GetFavoriteApps()
        {
            try
            {
                if (!File.Exists(AppMgrStateFile))
                    return new List<DashboardAppItem>();

                var state = JsonSerializer.Deserialize<AppMgrState>(File.ReadAllText(AppMgrStateFile));
                var favoriteSection = state?.Sections?.FirstOrDefault(s =>
                    string.Equals(s.Name, "Favorites", StringComparison.OrdinalIgnoreCase)
                );

                if (favoriteSection?.Apps == null)
                    return new List<DashboardAppItem>();

                var items = new List<DashboardAppItem>();
                foreach (var app in favoriteSection.Apps)
                {
                    if (string.IsNullOrWhiteSpace(app.Name))
                        continue;

                    var usage = AppUsageService.GetRecord(app.Name, app.LaunchPath ?? "");
                    var launches = usage.LaunchCount;
                    var meta = launches > 0
                        ? launches == 1 ? "1 launch" : $"{launches} launches"
                        : "Pinned";

                    items.Add(
                        new DashboardAppItem
                        {
                            Name = app.Name,
                            LaunchPath = app.LaunchPath ?? "",
                            MetaText = meta,
                            LaunchCount = launches,
                            InteractionCount = usage.InteractionCount,
                            LastInteracted = usage.LastInteracted,
                        }
                    );
                }

                return items
                    .OrderByDescending(i => i.LaunchCount)
                    .ThenByDescending(i => i.InteractionCount)
                    .ThenBy(i => i.Name)
                    .Take(6)
                    .ToList();
            }
            catch
            {
                return new List<DashboardAppItem>();
            }
        }

        // ── Navigation links ─────────────────────────────────────
        private void NavProcessMgr_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow mw)
                mw.NavigateToProcessMgr("");
        }

        private void NavFileExplorer_Click(
            object sender,
            System.Windows.Input.MouseButtonEventArgs e
        )
        {
            if (Window.GetWindow(this) is MainWindow mw)
                mw.NavigateToFileExplorer("");
        }

        private void NavAppMgr_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow mw)
            {
                if (mw.NavigateToTab("APP Manager"))
                    StatusText.Text = "Opened: APP Manager";
                else
                    StatusText.Text = "Tab not found: APP Manager";
            }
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

        private sealed class DashboardAppItem
        {
            public string Name { get; set; } = "";
            public string LaunchPath { get; set; } = "";
            public string MetaText { get; set; } = "";
            public int LaunchCount { get; set; }
            public int InteractionCount { get; set; }
            public DateTime LastInteracted { get; set; }
        }

        private sealed class AppMgrState
        {
            public List<AppMgrStateSection> Sections { get; set; } = new();
        }

        private sealed class AppMgrStateSection
        {
            public string Name { get; set; } = "";
            public List<AppMgrStateApp> Apps { get; set; } = new();
        }

        private sealed class AppMgrStateApp
        {
            public string Name { get; set; } = "";
            public string LaunchPath { get; set; } = "";
        }
    }
}
