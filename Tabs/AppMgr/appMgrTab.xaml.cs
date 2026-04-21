using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using TDM.Services;

namespace TDM.Tabs.AppMgr
{
    public partial class AppMgrTab : UserControl
    {
        // -- Constants --------------------------------------------------------
        private const int IconViewCap = 250;
        private const int IconBatchSize = 30;

        // -- State ------------------------------------------------------------
        private bool _iconMode;
        private bool _alwaysAdmin;
        private bool _hideShortcuts = true;
        private readonly HashSet<string> _hiddenTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "Shortcut",
        };

        private readonly List<AppEntry> _master = new();
        private ObservableCollection<AppEntry> _filtered = new();
        private ObservableCollection<AppEntry> _iconItems = new();
        private readonly List<AppSection> _sections = new();
        private readonly Dictionary<AppSection, SectionUiRefs> _ui = new();

        // Cached style for popup menu buttons (avoids repeated TryFindResource)
        private Style? _dropdownMenuItemStyle;
        private readonly Dictionary<string, string> _definitionOverrides = new(
            StringComparer.OrdinalIgnoreCase
        );

        private static readonly string[] DefinitionChoices =
        {
            "App",
            "Program",
            "Software",
            "Utility",
            "Tool",
            "Game",
            "Driver",
            "Service",
            "Shortcut",
            "Installed",
        };

        private Point _dragStart;
        private CancellationTokenSource? _cts;
        private System.Windows.Threading.DispatcherTimer? _searchDebounce;

        // -- Auto-fill tile width ----------------------------------------------
        public static readonly DependencyProperty TileWidthProperty = DependencyProperty.Register(
            nameof(TileWidth),
            typeof(double),
            typeof(AppMgrTab),
            new PropertyMetadata(142.0)
        );

        public double TileWidth
        {
            get => (double)GetValue(TileWidthProperty);
            set => SetValue(TileWidthProperty, value);
        }

        private void AllProgramsIconList_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            const double tileMargin = 6; // 3 margin each side
            const double minTileWidth = 120;
            double available = e.NewSize.Width - 20; // leave a little for scrollbar
            if (available < minTileWidth + tileMargin)
                return;
            int cols = Math.Max(1, (int)(available / (minTileWidth + tileMargin)));
            TileWidth = Math.Floor(available / cols) - tileMargin;
        }

        // -- Paths -------------------------------------------------------------
        private static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TDM"
        );
        private static readonly string StateFile = Path.Combine(DataDir, "appmgr_state.json");

        // -- Sub-tab navigation for mouse 4/5 --------------------------------
        public int SubTabIndex
        {
            get => AppTabs.SelectedIndex;
            set
            {
                if (value >= 0 && value < AppTabs.Items.Count)
                    AppTabs.SelectedIndex = value;
            }
        }
        public event EventHandler? SubTabChanged;

        // -- Constructor -------------------------------------------------------
        public AppMgrTab()
        {
            InitializeComponent();

            AllProgramsListView.ItemsSource = _filtered;
            AllProgramsIconList.ItemsSource = _iconItems;

            LoadState();
            EnsureDefaultSection();
            RenderSectionTabs();

            // Initialize Icon view as default
            _iconMode = true;
            AllProgramsListView.Visibility = Visibility.Collapsed;
            AllProgramsIconList.Visibility = Visibility.Visible;
            IconStatusBar.Visibility = Visibility.Visible;

            AppTabs.SelectionChanged += (s, _) =>
            {
                if (s == AppTabs)
                    SubTabChanged?.Invoke(this, EventArgs.Empty);
            };

            Loaded += (_, _) =>
            {
                RefreshInstalledApps();
                UpdateHideToggleLabel();

                // Cache the popup style once
                _dropdownMenuItemStyle = TryFindResource("DropdownMenuItemButtonStyle") as Style;

                // Pre-warm WPF popup pipeline: force JIT + template + measure/arrange
                // so first right-click popup appears instantly
                Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    () =>
                    {
                        var stack = new StackPanel
                        {
                            Background = new SolidColorBrush(Color.FromArgb(255, 22, 32, 43)),
                        };
                        for (int i = 0; i < 6; i++)
                        {
                            var btn = new Button
                            {
                                Content = "warmup",
                                Style = _dropdownMenuItemStyle,
                                IsEnabled = i % 2 == 0,
                            };
                            btn.ApplyTemplate();
                            stack.Children.Add(btn);
                        }
                        var sep = new Border
                        {
                            Height = 1,
                            Background = Brushes.Transparent,
                            Margin = new Thickness(4, 2, 4, 2),
                        };
                        stack.Children.Add(sep);
                        var border = new Border
                        {
                            Background = stack.Background,
                            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 139, 103, 255)),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(4),
                            Padding = new Thickness(2),
                            Child = stack,
                        };
                        var popup = new Popup
                        {
                            PlacementTarget = this,
                            Placement = PlacementMode.Absolute,
                            HorizontalOffset = -9999,
                            VerticalOffset = -9999,
                            AllowsTransparency = true,
                            Child = border,
                        };
                        popup.IsOpen = true;
                        border.Measure(new Size(300, 400));
                        border.Arrange(new Rect(0, 0, 300, 400));
                        popup.IsOpen = false;
                    }
                );
            };
        }

        // -- View mode ---------------------------------------------------------
        private void ListViewToggle_Click(object sender, RoutedEventArgs e)
        {
            ListViewToggle.IsChecked = true;
            IconViewToggle.IsChecked = false;
            SetViewMode(false);
        }

        private void IconViewToggle_Click(object sender, RoutedEventArgs e)
        {
            IconViewToggle.IsChecked = true;
            ListViewToggle.IsChecked = false;
            SetViewMode(true);
        }

        private void HideShortcutsToggle_Click(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded)
                return;
            _hideShortcuts = HideShortcutsToggle.IsChecked == true;
            ApplyFilter();
        }

        private void HideDropdownBtn_Click(object sender, RoutedEventArgs e)
        {
            var popup = new Popup
            {
                PlacementTarget = (UIElement)sender,
                Placement = PlacementMode.Bottom,
                AllowsTransparency = true,
                StaysOpen = false,
            };

            var panel = new StackPanel();

            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 22, 32, 43)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x3D, 0x50)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4),
                Child = panel,
                MinWidth = 160,
            };

            panel.Children.Add(
                new TextBlock
                {
                    Text = "Hide types",
                    Foreground = new SolidColorBrush(Color.FromRgb(0x8B, 0x67, 0xFF)),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(10, 6, 10, 4),
                }
            );

            panel.Children.Add(
                new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(Color.FromArgb(60, 0x8B, 0x67, 0xFF)),
                    Margin = new Thickness(4, 2, 4, 2),
                }
            );

            var accentBrush = new SolidColorBrush(Color.FromRgb(0x8B, 0x67, 0xFF));
            var normalBrush = new SolidColorBrush(Color.FromRgb(0x9D, 0x7A, 0xC0));
            var btnStyle = _dropdownMenuItemStyle;

            string[] types =
            {
                "Shortcut",
                "Installed",
                "App",
                "Program",
                "Software",
                "Utility",
                "Tool",
                "Game",
                "Driver",
                "Service",
            };

            foreach (var type in types)
            {
                var isChecked = _hiddenTypes.Contains(type);
                var itemStack = new StackPanel { Orientation = Orientation.Horizontal };

                var checkMark = new TextBlock
                {
                    Text = isChecked ? "\u2713" : "",
                    Foreground = accentBrush,
                    Width = 20,
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                };

                itemStack.Children.Add(checkMark);
                itemStack.Children.Add(
                    new TextBlock
                    {
                        Text = type,
                        Foreground = isChecked ? accentBrush : normalBrush,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                    }
                );

                var btn = new Button
                {
                    Content = itemStack,
                    Style = btnStyle,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Tag = type,
                };

                var capturedType = type;
                var capturedCheck = checkMark;
                var capturedLabel = (TextBlock)itemStack.Children[1];
                btn.Click += (_, _) =>
                {
                    if (_hiddenTypes.Contains(capturedType))
                    {
                        _hiddenTypes.Remove(capturedType);
                        capturedCheck.Text = "";
                        capturedLabel.Foreground = normalBrush;
                    }
                    else
                    {
                        _hiddenTypes.Add(capturedType);
                        capturedCheck.Text = "\u2713";
                        capturedLabel.Foreground = accentBrush;
                    }

                    _hideShortcuts = _hiddenTypes.Count > 0;
                    HideShortcutsToggle.IsChecked = _hideShortcuts;
                    UpdateHideToggleLabel();
                    ApplyFilter();
                };

                panel.Children.Add(btn);
            }

            popup.Child = border;
            popup.IsOpen = true;
        }

        private void UpdateHideToggleLabel()
        {
            if (!IsLoaded)
                return;
            if (
                HideShortcutsToggle.Template.FindName("Label", HideShortcutsToggle)
                is TextBlock label
            )
            {
                if (_hiddenTypes.Count == 0)
                    label.Text = "Showing All";
                else if (_hiddenTypes.Count == 1)
                    label.Text = $"Hiding {_hiddenTypes.First()}";
                else
                    label.Text = $"Hiding {_hiddenTypes.Count} types";
            }
        }

        private void SetViewMode(bool icon)
        {
            _iconMode = icon;
            AllProgramsListView.Visibility = icon ? Visibility.Collapsed : Visibility.Visible;
            AllProgramsIconList.Visibility = icon ? Visibility.Visible : Visibility.Collapsed;
            IconStatusBar.Visibility = icon ? Visibility.Visible : Visibility.Collapsed;

            if (icon)
                _ = RebuildIconViewAsync();
            else
                CancelBg();
        }

        private AppEntry? GetSelectedAll() =>
            _iconMode
                ? AllProgramsIconList.SelectedItem as AppEntry
                : AllProgramsListView.SelectedItem as AppEntry;

        private List<AppEntry> GetAllSelected()
        {
            if (_iconMode)
                return AllProgramsIconList.SelectedItems.Cast<AppEntry>().ToList();
            return AllProgramsListView.SelectedItems.Cast<AppEntry>().ToList();
        }

        // -- Icon view: batched async loading ----------------------------------
        private async Task RebuildIconViewAsync()
        {
            CancelBg();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            var source = _filtered.Take(IconViewCap).ToList();
            var total = _filtered.Count;

            IconStatusText.Text =
                total > IconViewCap
                    ? $"Showing first {IconViewCap} of {total} � use search to narrow"
                    : $"{total} items";

            // Batch replace: detach/re-attach to avoid per-item layout
            ReplaceIconItems(source);

            // Load any missing icons in background
            var needLoad = source.Where(e => e.Icon == null && e.CanLaunch).ToList();

            // Generate placeholders for non-launchable entries immediately
            foreach (var e in source.Where(e => e.Icon == null && !e.CanLaunch))
                e.Icon = GeneratePlaceholderIcon(e.Name);

            await LoadIconsAsync(needLoad, ct);
        }

        private async Task LoadIconsAsync(List<AppEntry> entries, CancellationToken ct)
        {
            for (int i = 0; i < entries.Count; i += IconBatchSize)
            {
                if (ct.IsCancellationRequested)
                    return;

                var batch = entries.GetRange(i, Math.Min(IconBatchSize, entries.Count - i));

                await Task.Run(
                    () =>
                    {
                        foreach (var entry in batch)
                        {
                            if (ct.IsCancellationRequested)
                                return;
                            if (entry.Icon != null)
                                continue;

                            var icon =
                                TryLoadIcon(entry.LaunchPath)
                                ?? GeneratePlaceholderIcon(entry.Name);

                            // BitmapSource is Frozen ? thread-safe to pass across threads
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (!ct.IsCancellationRequested)
                                    entry.Icon = icon;
                            });
                        }
                    },
                    ct
                );

                if (!ct.IsCancellationRequested)
                    await Task.Delay(16).ContinueWith(_ => { }); // yield ~1 frame
            }
        }

        private void CancelBg()
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }

        // -- Toolbar: section management ---------------------------------------
        private void AlwaysAdminToggle_Changed(object sender, RoutedEventArgs e)
        {
            _alwaysAdmin = AlwaysAdminToggle.IsChecked == true;
            SaveState();
            SetStatus($"Always admin: {(_alwaysAdmin ? "ON" : "OFF")}");
            UpdateElevationNotification();
        }

        private void AddSection_Click(object sender, RoutedEventArgs e)
        {
            var name = SectionNameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                SetStatus("Section name is empty.");
                return;
            }
            if (_sections.Any(s => SameName(s.Name, name)))
            {
                SetStatus("Section already exists.");
                return;
            }

            _sections.Add(new AppSection { Name = name });
            RenderSectionTabs(name);
            SaveState();
            SetStatus($"Section '{name}' created.");
        }

        private void RenameCurrentSection_Click(object sender, RoutedEventArgs e)
        {
            var sec = CurrentSection;
            if (sec is null)
            {
                SetStatus("Select a section tab first.");
                return;
            }

            var name = SectionNameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                SetStatus("Name cannot be empty.");
                return;
            }
            if (_sections.Any(s => !ReferenceEquals(s, sec) && SameName(s.Name, name)))
            {
                SetStatus("Name already taken.");
                return;
            }

            sec.Name = name;
            RenderSectionTabs(name);
            SaveState();
            SetStatus($"Renamed to '{name}'.");
        }

        private void DeleteCurrentSection_Click(object sender, RoutedEventArgs e)
        {
            var sec = CurrentSection;
            if (sec is null)
            {
                SetStatus("Select a section tab first.");
                return;
            }

            if (
                MessageBox.Show(
                    $"Delete section '{sec.Name}'?",
                    "Confirm",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning
                ) != MessageBoxResult.Yes
            )
                return;

            _sections.Remove(sec);
            EnsureDefaultSection();
            RenderSectionTabs();
            SaveState();
            SetStatus("Section deleted.");
        }

        // -- All Programs handlers ---------------------------------------------
        private void RefreshInstalledApps_Click(object sender, RoutedEventArgs e) =>
            RefreshInstalledApps();

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (AppSearchClearBtn != null)
                AppSearchClearBtn.Visibility = string.IsNullOrEmpty(SearchBox.Text)
                    ? Visibility.Collapsed
                    : Visibility.Visible;

            // Debounce: wait 150ms after last keystroke before filtering
            if (_searchDebounce == null)
            {
                _searchDebounce = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(150),
                };
                _searchDebounce.Tick += (_, _) =>
                {
                    _searchDebounce.Stop();
                    ApplyFilter();
                };
            }
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }

        private void ClearAppSearch_Click(object sender, RoutedEventArgs e)
        {
            SearchBox.Clear();
            SearchBox.Focus();
        }

        private void AllProgramsListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (AllProgramsListView.SelectedItem is AppEntry app)
                LaunchApp(app);
        }

        private void AllProgramsIconList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (AllProgramsIconList.SelectedItem is AppEntry app)
                LaunchApp(app);
        }

        private void AllProgramsIconList_PreviewMouseRightButtonUp(
            object sender,
            MouseButtonEventArgs e
        )
        {
            if (sender is not ListBox listBox)
                return;

            // Find the ListBoxItem under the mouse
            var element = e.OriginalSource as DependencyObject;
            while (element != null && element is not ListBoxItem)
                element = VisualTreeHelper.GetParent(element);

            if (element is ListBoxItem item && item.DataContext is AppEntry app)
            {
                if (!listBox.SelectedItems.Contains(app))
                {
                    listBox.SelectedItems.Clear();
                    listBox.SelectedItem = app;
                }
                OpenTileActionsPopup(app, item);
                e.Handled = true;
            }
        }

        // ── Shared menu helpers (delegates to MenuHelper) ───────────────────
        private static readonly Brush _menuAccent = new SolidColorBrush(
            Color.FromRgb(0x8B, 0x67, 0xFF)
        );
        private static readonly Brush _menuText = MenuHelper.Text;
        private static readonly Brush _menuGreen = MenuHelper.Green;
        private static readonly Brush _menuRed = MenuHelper.Red;
        private static readonly Brush _menuOrange = MenuHelper.Orange;
        private static readonly Brush _menuBlue = MenuHelper.Blue;
        private static readonly Brush _menuBg = MenuHelper.Bg;

        private static MenuItem MakeItem(
            string header,
            Brush fg,
            Brush bg,
            Action? click = null,
            bool enabled = true
        ) => MenuHelper.MakeItem(header, fg, click, enabled);

        private static MenuItem MakeCategory(string header, Brush bg) =>
            MenuHelper.MakeCategory(header, _menuAccent);

        private static Separator MakeSep() => MenuHelper.MakeSep();

        private static ContextMenu MakeContextMenu() => MenuHelper.MakeMenu();

        private static void StyleMenuRecursive(MenuItem mi) { }

        private static void StyleContextMenu(ContextMenu cm) { }

        private static Button MakeQuickButton(
            string icon,
            string tooltip,
            Brush fg,
            ContextMenu cm,
            Action click
        ) => MenuHelper.MakeQuickBtn(icon, tooltip, fg, cm, click);

        private static MenuItem MakeQuickBar(StackPanel panel) => MenuHelper.MakeQuickBar(panel);

        private void OpenTileActionsPopup(AppEntry app, UIElement placementTarget)
        {
            // Gather all selected; ensure the right-clicked app is included
            var selected = GetAllSelected();
            if (!selected.Contains(app))
                selected = new List<AppEntry> { app };
            var apps = selected;
            var isBulk = apps.Count > 1;

            AppUsageService.RecordInteraction(app.Name, app.LaunchPath);

            var cm = MakeContextMenu();

            if (isBulk)
            {
                // Bulk header
                var header = MakeItem($"{apps.Count} apps selected", _menuAccent, _menuBg);
                header.IsEnabled = false;
                cm.Items.Add(header);
                cm.Items.Add(MakeSep());
            }
            else
            {
                // ── Open ► ──
                var openCat = MakeCategory("Open", _menuBg);
                StyleMenuRecursive(openCat);
                openCat.Items.Add(MakeItem("▶  Launch", _menuGreen, _menuBg, () => LaunchApp(app)));
                openCat.Items.Add(
                    MakeItem(
                        "📂  Open file location",
                        _menuGreen,
                        _menuBg,
                        () => OpenFileLocation(app)
                    )
                );
                cm.Items.Add(openCat);

                // ── Process ► ──
                var procName = System.IO.Path.GetFileNameWithoutExtension(app.LaunchPath);
                var processCat = MakeCategory("Process", _menuBg);
                StyleMenuRecursive(processCat);

                var showPM = MakeItem(
                    "🔍  Show in Process Manager",
                    _menuBlue,
                    _menuBg,
                    () =>
                    {
                        if (Application.Current.MainWindow is MainWindow mw)
                            mw.NavigateToProcessMgr(procName);
                    },
                    enabled: false
                );
                var killProc = MakeItem(
                    "💀  Kill Process",
                    _menuRed,
                    _menuBg,
                    () =>
                    {
                        var procs = Process.GetProcessesByName(procName);
                        int killed = 0;
                        foreach (var p in procs)
                        {
                            try
                            {
                                p.Kill();
                                killed++;
                            }
                            catch { }
                        }
                        SetStatus($"Killed {killed} instance(s) of {procName}.");
                    },
                    enabled: false
                );
                var killTree = MakeItem(
                    "🌳  Kill Process Tree",
                    _menuRed,
                    _menuBg,
                    () =>
                    {
                        var procs = Process.GetProcessesByName(procName);
                        int killed = 0;
                        foreach (var p in procs)
                        {
                            try
                            {
                                p.Kill(entireProcessTree: true);
                                killed++;
                            }
                            catch { }
                        }
                        SetStatus($"Killed {killed} tree(s) of {procName}.");
                    },
                    enabled: false
                );
                var restartProc = MakeItem(
                    "🔄  Restart Process",
                    _menuOrange,
                    _menuBg,
                    () =>
                    {
                        var procs = Process.GetProcessesByName(procName);
                        foreach (var p in procs)
                        {
                            try
                            {
                                p.Kill();
                            }
                            catch { }
                        }
                        try
                        {
                            Process.Start(
                                new ProcessStartInfo
                                {
                                    FileName = app.LaunchPath,
                                    UseShellExecute = true,
                                }
                            );
                            SetStatus($"Restarted {procName}.");
                        }
                        catch (Exception ex)
                        {
                            SetStatus($"Restart failed: {ex.Message}");
                        }
                    },
                    enabled: false
                );

                processCat.Items.Add(showPM);
                processCat.Items.Add(killProc);
                processCat.Items.Add(killTree);
                processCat.Items.Add(MakeSep());
                processCat.Items.Add(restartProc);
                cm.Items.Add(processCat);

                // Async enable process items
                if (!string.IsNullOrEmpty(procName))
                {
                    _ = Task.Run(() => Process.GetProcessesByName(procName).Length > 0)
                        .ContinueWith(
                            t =>
                            {
                                if (t.Result)
                                {
                                    showPM.IsEnabled = true;
                                    killProc.IsEnabled = true;
                                    killTree.IsEnabled = true;
                                    restartProc.IsEnabled = true;
                                }
                            },
                            TaskScheduler.FromCurrentSynchronizationContext()
                        );
                }

                cm.Items.Add(MakeSep());
            }

            // ── Manage ► ──
            var manageCat = MakeCategory("Manage", _menuBg);
            StyleMenuRecursive(manageCat);

            if (_sections.Count > 0)
            {
                var addToCat = MakeCategory("📌  Add to section", _menuBg);
                addToCat.Foreground = _menuText;
                addToCat.FontWeight = FontWeights.Normal;
                StyleMenuRecursive(addToCat);
                foreach (var sec in _sections)
                {
                    var s = sec;
                    addToCat.Items.Add(
                        MakeItem(
                            s.Name,
                            _menuText,
                            _menuBg,
                            () =>
                            {
                                int added = 0;
                                foreach (var a in apps)
                                    if (AddToSection(a, s, save: false))
                                        added++;
                                if (added > 0)
                                {
                                    SaveState();
                                    SetStatus(
                                        isBulk
                                            ? $"Added {added} apps → '{s.Name}'."
                                            : $"Added '{app.Name}' → '{s.Name}'."
                                    );
                                }
                            }
                        )
                    );
                }
                manageCat.Items.Add(addToCat);
            }
            else
            {
                manageCat.Items.Add(
                    MakeItem("📌  Add to section", _menuText, _menuBg, enabled: false)
                );
            }

            manageCat.Items.Add(
                MakeItem(
                    "🏷  Change definition...",
                    _menuText,
                    _menuBg,
                    () =>
                    {
                        OpenDefinitionPopup(apps, placementTarget, () => { });
                    }
                )
            );
            cm.Items.Add(manageCat);

            // ── Delete ► ──
            var deleteCat = MakeCategory("Delete", _menuBg);
            StyleMenuRecursive(deleteCat);
            if (isBulk)
            {
                deleteCat.Items.Add(
                    MakeItem(
                        $"🗑  Delete {apps.Count} source files",
                        _menuRed,
                        _menuBg,
                        () =>
                        {
                            foreach (var a in apps)
                                DeleteSource(a);
                        }
                    )
                );
            }
            else
            {
                deleteCat.Items.Add(
                    MakeItem("📄  Delete source file", _menuRed, _menuBg, () => DeleteSource(app))
                );
                deleteCat.Items.Add(
                    MakeItem(
                        "📦  Delete application",
                        _menuRed,
                        _menuBg,
                        () => DeleteApplication(app)
                    )
                );
                deleteCat.Items.Add(
                    MakeItem(
                        "💣  Delete app + all related files",
                        _menuRed,
                        _menuBg,
                        () => DeleteApplicationFull(app)
                    )
                );
            }
            cm.Items.Add(deleteCat);

            cm.Items.Add(MakeSep());
            cm.Items.Add(MakeItem("Refresh", _menuText, _menuBg, () => RefreshInstalledApps()));

            StyleContextMenu(cm);

            // ── Quick action icon bar ──
            if (!isBulk)
            {
                var pName = System.IO.Path.GetFileNameWithoutExtension(app.LaunchPath);
                var qPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(4, 4, 4, 2),
                };
                qPanel.Children.Add(
                    MakeQuickButton("\u25B6", "Launch", _menuGreen, cm, () => LaunchApp(app))
                );
                qPanel.Children.Add(
                    MakeQuickButton(
                        "\uD83D\uDCC2",
                        "Open location",
                        _menuGreen,
                        cm,
                        () => OpenFileLocation(app)
                    )
                );
                qPanel.Children.Add(
                    MakeQuickButton(
                        "\uD83D\uDC80",
                        "Kill",
                        _menuRed,
                        cm,
                        () =>
                        {
                            var procs = Process.GetProcessesByName(pName);
                            int k = 0;
                            foreach (var p in procs)
                            {
                                try
                                {
                                    p.Kill();
                                    k++;
                                }
                                catch { }
                            }
                            SetStatus($"Killed {k} instance(s) of {pName}.");
                        }
                    )
                );
                qPanel.Children.Add(
                    MakeQuickButton(
                        "\uD83D\uDD04",
                        "Restart",
                        _menuOrange,
                        cm,
                        () =>
                        {
                            var procs = Process.GetProcessesByName(pName);
                            foreach (var p in procs)
                            {
                                try
                                {
                                    p.Kill();
                                }
                                catch { }
                            }
                            try
                            {
                                Process.Start(
                                    new ProcessStartInfo
                                    {
                                        FileName = app.LaunchPath,
                                        UseShellExecute = true,
                                    }
                                );
                                SetStatus($"Restarted {pName}.");
                            }
                            catch (Exception ex)
                            {
                                SetStatus($"Restart failed: {ex.Message}");
                            }
                        }
                    )
                );
                cm.Items.Insert(0, MakeQuickBar(qPanel));
                cm.Items.Insert(1, MakeSep());
            }

            cm.PlacementTarget = placementTarget;
            cm.Placement = PlacementMode.MousePoint;
            cm.IsOpen = true;
        }

        private void AllLaunchSelected_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedAll();
            if (app is null)
            {
                SetStatus("Select an app first.");
                return;
            }
            LaunchApp(app);
        }

        private void AllAddSelectedToSection_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedAll();
            if (app is null)
            {
                SetStatus("Select an app first.");
                return;
            }
            // AllAddSelectedToSection_Click is no longer used since we removed the combo from toolbar
        }

        private void AllDeleteSource_Click(object sender, RoutedEventArgs e)
        {
            var app = GetSelectedAll();
            if (app is null)
            {
                SetStatus("Select an app first.");
                return;
            }
            DeleteSource(app);
        }

        private void AllProgramsListView_RightClick(object sender, MouseButtonEventArgs e)
        {
            if (AllProgramsListView.SelectedItem is AppEntry app)
            {
                e.Handled = true;
                OpenTileActionsPopup(app, AllProgramsListView);
            }
        }

        private void AllCtxDefinition_Click(object sender, RoutedEventArgs e)
        {
            var apps = AllProgramsListView.SelectedItems.Cast<AppEntry>().ToList();
            if (apps.Count == 0)
                return;
            var target = sender as UIElement ?? AllProgramsListView;
            OpenDefinitionPopup(apps, target);
        }

        private void OpenDefinitionPopup(
            List<AppEntry> apps,
            UIElement placementTarget,
            Action? onClosed = null
        )
        {
            if (apps.Count == 0)
                return;
            var isBulk = apps.Count > 1;
            var first = apps[0];

            var popup = new Popup
            {
                PlacementTarget = placementTarget,
                Placement = PlacementMode.Right,
                HorizontalOffset = 4,
                AllowsTransparency = true,
                StaysOpen = false,
            };

            popup.Closed += (_, _) => onClosed?.Invoke();

            var outerStack = new StackPanel
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 22, 32, 43)),
            };

            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 22, 32, 43)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 46, 61, 80)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4),
                Child = outerStack,
                MinWidth = 180,
            };

            popup.Child = border;

            // Header
            outerStack.Children.Add(
                new TextBlock
                {
                    Text = isBulk ? $"Definition ({apps.Count} apps)" : "Definition",
                    Foreground = new SolidColorBrush(Color.FromRgb(0x8B, 0x67, 0xFF)),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(10, 6, 10, 4),
                }
            );

            outerStack.Children.Add(
                new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(Color.FromArgb(60, 0x8B, 0x67, 0xFF)),
                    Margin = new Thickness(4, 2, 4, 2),
                }
            );

            // Search box
            var searchBox = new TextBox
            {
                Foreground = new SolidColorBrush(Color.FromRgb(0x9D, 0x7A, 0xC0)),
                Background = new SolidColorBrush(Color.FromRgb(0x12, 0x1A, 0x25)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x3D, 0x50)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(4, 4, 4, 4),
                CaretBrush = Brushes.White,
                FontSize = 12,
            };

            // Placeholder text via adorner-like approach: overlay TextBlock
            var searchPlaceholder = new TextBlock
            {
                Text = "Search or type custom...",
                Foreground = new SolidColorBrush(Color.FromArgb(100, 0x9D, 0x7A, 0xC0)),
                FontSize = 12,
                IsHitTestVisible = false,
                Margin = new Thickness(11, 8, 4, 4),
                VerticalAlignment = VerticalAlignment.Top,
            };

            var searchGrid = new Grid();
            searchGrid.Children.Add(searchBox);
            searchGrid.Children.Add(searchPlaceholder);
            outerStack.Children.Add(searchGrid);

            outerStack.Children.Add(
                new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(Color.FromArgb(40, 0x9D, 0x7A, 0xC0)),
                    Margin = new Thickness(4, 2, 4, 2),
                }
            );

            // Items panel � will be rebuilt on search
            var itemsPanel = new StackPanel();
            outerStack.Children.Add(itemsPanel);

            // State
            bool allSameType = apps.All(a =>
                a.SourceType.Equals(first.SourceType, StringComparison.OrdinalIgnoreCase)
            );
            bool hasOverride = !isBulk && _definitionOverrides.ContainsKey(OverrideKey(first));
            bool noOverrides = isBulk
                ? apps.All(a => !_definitionOverrides.ContainsKey(OverrideKey(a)))
                : !hasOverride;

            var accentBrush = new SolidColorBrush(Color.FromRgb(0x8B, 0x67, 0xFF));
            var normalBrush = new SolidColorBrush(Color.FromRgb(0x9D, 0x7A, 0xC0));
            var btnStyle = _dropdownMenuItemStyle;

            // Track visible buttons for Tab cycling
            var visibleButtons = new List<Button>();
            int tabIndex = -1;

            Button MakeDefButton(string label, bool isSelected, Action action)
            {
                var itemStack = new StackPanel { Orientation = Orientation.Horizontal };

                itemStack.Children.Add(
                    new TextBlock
                    {
                        Text = isSelected ? "\u2713" : "",
                        Foreground = accentBrush,
                        Width = 20,
                        FontSize = 13,
                        FontWeight = FontWeights.Bold,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextAlignment = TextAlignment.Center,
                    }
                );

                itemStack.Children.Add(
                    new TextBlock
                    {
                        Text = label,
                        Foreground = isSelected ? accentBrush : normalBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                    }
                );

                var btn = new Button
                {
                    Content = itemStack,
                    Style = btnStyle,
                    Padding = new Thickness(6, 5, 16, 5),
                    Tag = label, // for Tab highlight
                };
                btn.Click += (_, _) =>
                {
                    action();
                    popup.IsOpen = false;
                };
                return btn;
            }

            void ApplyDef(string def)
            {
                foreach (var a in apps)
                {
                    a.SourceType = def;
                    _definitionOverrides[OverrideKey(a)] = def;
                }
                SaveState();
                SetStatus(
                    isBulk
                        ? $"{apps.Count} apps changed to '{def}'."
                        : $"'{first.Name}' definition changed to '{def}'."
                );
            }

            void ResetToDefault()
            {
                foreach (var a in apps)
                {
                    _definitionOverrides.Remove(OverrideKey(a));
                    var original = a.LaunchPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                        ? "Shortcut"
                        : "Installed";
                    a.SourceType = original;
                }
                SaveState();
                SetStatus(
                    isBulk
                        ? $"{apps.Count} apps reset to default."
                        : $"'{first.Name}' definition reset to default."
                );
            }

            void RebuildItems(string filter)
            {
                itemsPanel.Children.Clear();
                visibleButtons.Clear();
                tabIndex = -1;

                // Default � always shown unless filtered out
                if ("default".Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    var defaultBtn = MakeDefButton("Default", noOverrides, ResetToDefault);
                    itemsPanel.Children.Add(defaultBtn);
                    visibleButtons.Add(defaultBtn);

                    itemsPanel.Children.Add(
                        new Border
                        {
                            Height = 1,
                            Background = new SolidColorBrush(Color.FromArgb(40, 0x9D, 0x7A, 0xC0)),
                            Margin = new Thickness(4, 2, 4, 2),
                        }
                    );
                }

                foreach (var def in DefinitionChoices)
                {
                    if (
                        !string.IsNullOrEmpty(filter)
                        && !def.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    )
                        continue;

                    bool selected =
                        allSameType
                        && !noOverrides
                        && def.Equals(first.SourceType, StringComparison.OrdinalIgnoreCase);
                    var btn = MakeDefButton(def, selected, () => ApplyDef(def));
                    itemsPanel.Children.Add(btn);
                    visibleButtons.Add(btn);
                }
            }

            void HighlightButton(int index)
            {
                // Remove previous highlight
                foreach (var b in visibleButtons)
                    b.Background = Brushes.Transparent;

                if (index >= 0 && index < visibleButtons.Count)
                    visibleButtons[index].Background = new SolidColorBrush(
                        Color.FromRgb(0x1E, 0x3A, 0x54)
                    );
            }

            // Initial build � show all
            RebuildItems("");

            // Search filtering
            searchBox.TextChanged += (_, _) =>
            {
                searchPlaceholder.Visibility = string.IsNullOrEmpty(searchBox.Text)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                RebuildItems(searchBox.Text.Trim());
            };

            // Tab cycles through, Enter selects highlighted or applies custom text
            searchBox.PreviewKeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Tab && visibleButtons.Count > 0)
                {
                    ke.Handled = true;
                    tabIndex = (tabIndex + 1) % visibleButtons.Count;
                    HighlightButton(tabIndex);
                }
                else if (ke.Key == Key.Enter)
                {
                    ke.Handled = true;
                    if (tabIndex >= 0 && tabIndex < visibleButtons.Count)
                    {
                        // Click the highlighted button
                        visibleButtons[tabIndex]
                            .RaiseEvent(
                                new RoutedEventArgs(
                                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent
                                )
                            );
                    }
                    else
                    {
                        // Apply custom text
                        var custom = searchBox.Text.Trim();
                        if (!string.IsNullOrWhiteSpace(custom))
                        {
                            ApplyDef(custom);
                            popup.IsOpen = false;
                        }
                    }
                }
                else if (ke.Key == Key.Escape)
                {
                    ke.Handled = true;
                    popup.IsOpen = false;
                }
            };

            popup.IsOpen = true;

            // Focus the search box when the popup opens
            searchBox.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Input,
                () => searchBox.Focus()
            );
        }

        // -- Icon tile action dropdown ---------------------------------------------
        private void TileActions_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not AppEntry app)
                return;

            OpenTileActionsPopup(app, btn);
        }

        // -- Section tabs -------------------------------------------------------
        private AppSection? CurrentSection => (AppTabs.SelectedItem as TabItem)?.Tag as AppSection;

        private void RenderSectionTabs(string? selectName = null)
        {
            var target = selectName ?? CurrentSection?.Name;

            while (AppTabs.Items.Count > 1)
                AppTabs.Items.RemoveAt(AppTabs.Items.Count - 1);
            _ui.Clear();

            foreach (var sec in _sections)
                AppTabs.Items.Add(BuildSectionTab(sec));

            RefreshTargets();

            if (!string.IsNullOrEmpty(target))
                foreach (TabItem t in AppTabs.Items)
                    if (t.Tag is AppSection s && SameName(s.Name, target))
                    {
                        AppTabs.SelectedItem = t;
                        break;
                    }
        }

        private T? TryFindResourceAs<T>(string key)
            where T : class
        {
            return TryFindResource(key) as T ?? Application.Current?.TryFindResource(key) as T;
        }

        private TabItem BuildSectionTab(AppSection section)
        {
            var tab = new TabItem { Header = section.Name, Tag = section };
            var root = new Grid { Margin = new Thickness(6) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }
            );
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var refs = new SectionUiRefs { Tab = tab };
            refs.FilteredApps = new ObservableCollection<AppEntry>(section.Apps);

            // -- Toolbar matching All Programs ----------------------------------
            var bar = new Border
            {
                Style = TryFindResourceAs<Style>("GlassPanelStyle"),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 6),
            };
            var wrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

            var refreshBtn = new Button
            {
                Content = "? Refresh",
                MinWidth = 85,
                Height = 30,
                Style = TryFindResourceAs<Style>("GlassActionButtonStyle"),
                Tag = section,
            };
            refreshBtn.Click += (_, _) =>
            {
                RefreshInstalledApps_Click(refreshBtn, new RoutedEventArgs());
            };
            wrap.Children.Add(refreshBtn);

            var searchLabel = new TextBlock
            {
                Text = "Search:",
                Foreground = new SolidColorBrush(Color.FromRgb(0x9D, 0x7A, 0xC0)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 6, 4),
            };
            wrap.Children.Add(searchLabel);

            var searchBox = new TextBox
            {
                Width = 200,
                Height = 30,
                Style = TryFindResourceAs<Style>("GlassTextBoxStyle"),
                Margin = new Thickness(0, 0, 12, 4),
            };
            refs.SearchBox = searchBox;

            System.Windows.Threading.DispatcherTimer? secSearchDebounce = null;
            searchBox.TextChanged += (s, e) =>
            {
                if (secSearchDebounce == null)
                {
                    secSearchDebounce = new System.Windows.Threading.DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(150),
                    };
                    secSearchDebounce.Tick += (_, _) =>
                    {
                        secSearchDebounce.Stop();
                        ApplySectionFilter(section);
                    };
                }
                secSearchDebounce.Stop();
                secSearchDebounce.Start();
            };
            wrap.Children.Add(searchBox);

            // Action buttons
            Button MakeBtn(string label, Action handler)
            {
                var b = new Button
                {
                    Content = label,
                    Height = 30,
                    Style = TryFindResourceAs<Style>("GlassActionButtonStyle"),
                    Tag = section,
                };
                b.Click += (_, _) => handler();
                return b;
            }

            var launchBtn = MakeBtn(
                "? Launch",
                () =>
                {
                    var app = SelectedIn(section);
                    if (app is null)
                    {
                        SetStatus("Select an app.");
                        return;
                    }
                    LaunchApp(app);
                }
            );
            launchBtn.MinWidth = 75;
            wrap.Children.Add(launchBtn);
            wrap.Children.Add(
                MakeBtn(
                    "Delete Source",
                    () =>
                    {
                        var app = SelectedIn(section);
                        if (app is null)
                        {
                            SetStatus("Select an app.");
                            return;
                        }
                        DeleteSource(app);
                    }
                )
            );

            // Separator
            wrap.Children.Add(MakeSeparator());

            // Hide toggle + dropdown (same style as All Programs)
            var hideToggle = new ToggleButton
            {
                IsChecked = true,
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
            };
            hideToggle.Template = BuildHideToggleTemplate(leftRounded: true);
            hideToggle.Checked += (_, _) =>
            {
                refs.HiddenTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Shortcut",
                };
                ApplySectionFilter(section);
            };
            hideToggle.Unchecked += (_, _) =>
            {
                refs.HiddenTypes.Clear();
                ApplySectionFilter(section);
            };
            refs.HideToggle = hideToggle;
            wrap.Children.Add(hideToggle);

            var hideDropdown = new Button
            {
                Margin = new Thickness(0, 0, 4, 4),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
            };
            hideDropdown.Template = BuildHideDropdownTemplate();
            hideDropdown.Click += (_, _) => OpenHideTypesPopup(hideDropdown, refs, section);
            wrap.Children.Add(hideDropdown);

            // Separator
            wrap.Children.Add(MakeSeparator());

            // Sort
            wrap.Children.Add(
                new TextBlock
                {
                    Text = "Sort:",
                    Foreground = new SolidColorBrush(Color.FromRgb(0x9D, 0x7A, 0xC0)),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 4, 4),
                }
            );

            var sortCombo = new ComboBox
            {
                Style = TryFindResourceAs<Style>("PremiumComboStyle"),
                Width = 155,
                Height = 28,
                FontSize = 11,
                Margin = new Thickness(0, 0, 4, 4),
            };
            sortCombo.Items.Add(new ComboBoxItem { Content = "Name", IsSelected = true });
            sortCombo.Items.Add(new ComboBoxItem { Content = "Most Launched" });
            sortCombo.Items.Add(new ComboBoxItem { Content = "Most Interacted" });
            sortCombo.Items.Add(new ComboBoxItem { Content = "Recently Launched" });
            sortCombo.Items.Add(new ComboBoxItem { Content = "Type" });
            sortCombo.SelectionChanged += (_, _) => ApplySectionFilter(section);
            refs.SortCombo = sortCombo;
            wrap.Children.Add(sortCombo);

            // Show
            wrap.Children.Add(
                new TextBlock
                {
                    Text = "Show:",
                    Foreground = new SolidColorBrush(Color.FromRgb(0x9D, 0x7A, 0xC0)),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 4, 4),
                }
            );

            var typeCombo = new ComboBox
            {
                Style = TryFindResourceAs<Style>("PremiumComboStyle"),
                Width = 130,
                Height = 28,
                FontSize = 11,
                Margin = new Thickness(0, 0, 4, 4),
            };
            foreach (
                var t in new[]
                {
                    "All",
                    "Installed",
                    "Shortcuts",
                    "App",
                    "Program",
                    "Software",
                    "Utility",
                    "Tool",
                    "Game",
                    "Driver",
                    "Service",
                }
            )
            {
                var item = new ComboBoxItem { Content = t };
                if (t == "All")
                    item.IsSelected = true;
                typeCombo.Items.Add(item);
            }
            typeCombo.SelectionChanged += (_, _) => ApplySectionFilter(section);
            refs.TypeFilterCombo = typeCombo;
            wrap.Children.Add(typeCombo);

            // Separator before asc/desc
            wrap.Children.Add(MakeSeparator());

            // Asc/desc toggle
            var sortDescToggle = new ToggleButton
            {
                IsChecked = false,
                Margin = new Thickness(0, 0, 4, 4),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Toggle ascending / descending",
            };
            sortDescToggle.Template = BuildSortDescToggleTemplate();
            sortDescToggle.Click += (_, _) => ApplySectionFilter(section);
            refs.SortDescToggle = sortDescToggle;
            wrap.Children.Add(sortDescToggle);

            bar.Child = wrap;
            Grid.SetRow(bar, 0);
            root.Children.Add(bar);

            // -- Content border with list and icon views -------------------------
            var contentBorder = new Border
            {
                Style = TryFindResourceAs<Style>("GlassPanelStyle"),
                Padding = new Thickness(4),
            };
            var contentGrid = new Grid();

            // List view (hidden, kept for compatibility)
            var list = new ListView
            {
                Style = TryFindResourceAs<Style>("GlassListViewStyle"),
                AllowDrop = true,
                Tag = section,
                ItemsSource = refs.FilteredApps,
                Visibility = Visibility.Collapsed,
            };

            var gv = new GridView();
            gv.Columns.Add(
                new GridViewColumn
                {
                    Header = "Program",
                    Width = 300,
                    CellTemplate = TryFindResourceAs<DataTemplate>("AppNameCellTemplate"),
                }
            );
            gv.Columns.Add(
                new GridViewColumn
                {
                    Header = "Source",
                    Width = 160,
                    DisplayMemberBinding = new System.Windows.Data.Binding("SourceType"),
                }
            );
            gv.Columns.Add(
                new GridViewColumn
                {
                    Header = "Launch Path",
                    Width = 420,
                    DisplayMemberBinding = new System.Windows.Data.Binding("LaunchPath"),
                }
            );
            gv.Columns.Add(
                new GridViewColumn
                {
                    Header = "Launchable",
                    Width = 80,
                    DisplayMemberBinding = new System.Windows.Data.Binding("LaunchableText"),
                }
            );
            list.View = gv;

            list.MouseDoubleClick += SecList_DblClick;
            list.PreviewMouseLeftButtonDown += List_PreviewMouseLeftButtonDown;
            list.PreviewMouseMove += SecList_PreviewMouseMove;
            list.DragOver += SecList_DragOver;
            list.Drop += SecList_Drop;

            contentGrid.Children.Add(list);

            // Icon view (ListBox with WrapPanel)
            var iconList = new ListBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                ItemContainerStyle = TryFindResourceAs<Style>("IconListBoxItemStyle"),
                ItemTemplate = TryFindResourceAs<DataTemplate>("AppIconTileTemplate"),
                ItemsSource = refs.FilteredApps,
                AllowDrop = true,
                Visibility = Visibility.Visible,
                SelectionMode = SelectionMode.Extended,
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(iconList, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(iconList, ScrollBarVisibility.Auto);
            iconList.ItemsPanel = new ItemsPanelTemplate(
                new FrameworkElementFactory(typeof(WrapPanel))
            );

            iconList.MouseDoubleClick += (s, e) =>
            {
                if (iconList.SelectedItem is AppEntry app)
                    LaunchApp(app);
            };
            iconList.PreviewMouseRightButtonUp += (s, e) =>
            {
                if (s is not ListBox lb)
                    return;
                var element = e.OriginalSource as DependencyObject;
                while (element != null && element is not ListBoxItem)
                    element = VisualTreeHelper.GetParent(element);
                if (element is ListBoxItem item && item.DataContext is AppEntry app)
                {
                    if (!lb.SelectedItems.Contains(app))
                    {
                        lb.SelectedItems.Clear();
                        lb.SelectedItem = app;
                    }
                    OpenSectionActionsPopup(app, item, section);
                    e.Handled = true;
                }
            };
            iconList.DragOver += SecList_DragOver;
            iconList.Drop += SecList_Drop;
            iconList.Tag = section;

            contentGrid.Children.Add(iconList);

            // Item count status bar (matches All Programs)
            var statusBorder = new Border
            {
                Visibility = Visibility.Visible,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(0xDD, 0x0D, 0x16, 0x20)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x3A, 0x4E)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 4, 12, 4),
                Margin = new Thickness(0, 0, 0, 6),
            };
            var statusText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromRgb(0x7E, 0xAA, 0xCB)),
                FontSize = 11,
                Text = $"{section.Apps.Count} items",
            };
            statusBorder.Child = statusText;
            contentGrid.Children.Add(statusBorder);
            refs.StatusText = statusText;

            contentBorder.Child = contentGrid;
            Grid.SetRow(contentBorder, 1);
            root.Children.Add(contentBorder);

            // -- Hint -----------------------------------------------------------
            var hint = new System.Windows.Controls.TextBlock
            {
                Text = "Drop .exe / .lnk files here, or drag entries from 'All Programs'.",
                Foreground = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString("#3A5270")
                ),
                FontSize = 11,
                Margin = new Thickness(2, 4, 0, 0),
            };
            Grid.SetRow(hint, 2);
            root.Children.Add(hint);

            tab.Content = root;
            refs.List = list;
            refs.IconList = iconList;
            _ui[section] = refs;
            return tab;
        }

        private static System.Windows.Shapes.Rectangle MakeSeparator() =>
            new()
            {
                Width = 1,
                Height = 22,
                Fill = new SolidColorBrush(Color.FromArgb(255, 42, 52, 69)),
                Margin = new Thickness(6, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };

        // Cached parsed templates � XamlReader.Parse is expensive, only do it once
        private static ControlTemplate? _cachedHideToggleTemplate;
        private static ControlTemplate? _cachedHideDropdownTemplate;
        private static ControlTemplate? _cachedSortDescToggleTemplate;

        private static ControlTemplate BuildHideToggleTemplate(bool leftRounded)
        {
            if (_cachedHideToggleTemplate != null)
                return _cachedHideToggleTemplate;
            var xaml =
                @"<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                         xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                         TargetType='ToggleButton'>
                <Border x:Name='Root' CornerRadius='10,0,0,10'
                        Padding='8,4' MinWidth='150'>
                    <Border.Background>
                        <SolidColorBrush Color='#1A2535'/>
                    </Border.Background>
                    <Border.BorderBrush>
                        <SolidColorBrush Color='#2E3D50'/>
                    </Border.BorderBrush>
                    <Border.BorderThickness>
                        <Thickness Left='1' Top='1' Right='0' Bottom='1'/>
                    </Border.BorderThickness>
                    <TextBlock x:Name='Label' Text='Hiding Shortcut'
                               FontSize='11' VerticalAlignment='Center'>
                        <TextBlock.Foreground>
                            <SolidColorBrush Color='#9D7AC0'/>
                        </TextBlock.Foreground>
                    </TextBlock>
                </Border>
                <ControlTemplate.Triggers>
                    <Trigger Property='IsChecked' Value='True'>
                        <Trigger.EnterActions>
                            <BeginStoryboard x:Name='CheckedOn'>
                                <Storyboard>
                                    <ColorAnimation Storyboard.TargetName='Root'
                                                    Storyboard.TargetProperty='(Border.BorderBrush).(SolidColorBrush.Color)'
                                                    To='#8B67FF' Duration='0:0:0.04'/>
                                    <ColorAnimation Storyboard.TargetName='Label'
                                                    Storyboard.TargetProperty='(TextBlock.Foreground).(SolidColorBrush.Color)'
                                                    To='#8B67FF' Duration='0:0:0.14'/>
                                </Storyboard>
                            </BeginStoryboard>
                        </Trigger.EnterActions>
                        <Trigger.ExitActions>
                            <StopStoryboard BeginStoryboardName='CheckedOn'/>
                            <BeginStoryboard>
                                <Storyboard>
                                    <ColorAnimation Storyboard.TargetName='Root'
                                                    Storyboard.TargetProperty='(Border.BorderBrush).(SolidColorBrush.Color)'
                                                    To='#2E3D50' Duration='0:0:0.6'>
                                        <ColorAnimation.EasingFunction>
                                            <CubicEase EasingMode='EaseOut'/>
                                        </ColorAnimation.EasingFunction>
                                    </ColorAnimation>
                                    <ColorAnimation Storyboard.TargetName='Label'
                                                    Storyboard.TargetProperty='(TextBlock.Foreground).(SolidColorBrush.Color)'
                                                    To='#9D7AC0' Duration='0:0:0.4'/>
                                </Storyboard>
                            </BeginStoryboard>
                        </Trigger.ExitActions>
                    </Trigger>
                    <Trigger Property='IsMouseOver' Value='True'>
                        <Setter TargetName='Root' Property='Background' Value='#22334A'/>
                    </Trigger>
                </ControlTemplate.Triggers>
            </ControlTemplate>";
            _cachedHideToggleTemplate = (ControlTemplate)
                System.Windows.Markup.XamlReader.Parse(xaml);
            return _cachedHideToggleTemplate;
        }

        private static ControlTemplate BuildHideDropdownTemplate()
        {
            if (_cachedHideDropdownTemplate != null)
                return _cachedHideDropdownTemplate;
            var xaml =
                @"<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                         xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                         TargetType='Button'>
                <Border x:Name='Root' CornerRadius='0,10,10,0'
                        Background='#1A2535' BorderBrush='#2E3D50'
                        BorderThickness='1' Padding='4,4' Height='28'>
                    <Path Data='M 0 0 L 4 4 L 8 0'
                          Stroke='#506880' StrokeThickness='1.5'
                          Fill='Transparent' Stretch='Uniform'
                          Width='8' Height='5'
                          HorizontalAlignment='Center' VerticalAlignment='Center'/>
                </Border>
                <ControlTemplate.Triggers>
                    <Trigger Property='IsMouseOver' Value='True'>
                        <Setter TargetName='Root' Property='Background' Value='#22334A'/>
                    </Trigger>
                </ControlTemplate.Triggers>
            </ControlTemplate>";
            _cachedHideDropdownTemplate = (ControlTemplate)
                System.Windows.Markup.XamlReader.Parse(xaml);
            return _cachedHideDropdownTemplate;
        }

        private static ControlTemplate BuildSortDescToggleTemplate()
        {
            if (_cachedSortDescToggleTemplate != null)
                return _cachedSortDescToggleTemplate;
            var xaml =
                @"<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                         xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                         TargetType='ToggleButton'>
                <Border x:Name='Root' CornerRadius='10'
                        Background='#1A2535' BorderBrush='#2E3D50'
                        BorderThickness='1' Padding='6,4' MinWidth='28' Height='28'>
                    <Path x:Name='Arrow' Data='M 0 0 L 4 4 L 8 0'
                          StrokeThickness='1.5' Stroke='#506880'
                          Fill='Transparent' Stretch='Uniform'
                          Width='10' Height='6'
                          HorizontalAlignment='Center' VerticalAlignment='Center'
                          RenderTransformOrigin='0.5,0.5'>
                        <Path.RenderTransform>
                            <RotateTransform x:Name='ArrowRotate' Angle='0'/>
                        </Path.RenderTransform>
                    </Path>
                </Border>
                <ControlTemplate.Triggers>
                    <Trigger Property='IsChecked' Value='True'>
                        <Trigger.EnterActions>
                            <BeginStoryboard x:Name='FlipUp'>
                                <Storyboard>
                                    <DoubleAnimation Storyboard.TargetName='ArrowRotate'
                                                     Storyboard.TargetProperty='Angle'
                                                     To='180' Duration='0:0:0.15'>
                                        <DoubleAnimation.EasingFunction>
                                            <CubicEase EasingMode='EaseInOut'/>
                                        </DoubleAnimation.EasingFunction>
                                    </DoubleAnimation>
                                    <ColorAnimation Storyboard.TargetName='Arrow'
                                                    Storyboard.TargetProperty='(Shape.Stroke).(SolidColorBrush.Color)'
                                                    To='#8B67FF' Duration='0:0:0.12'/>
                                </Storyboard>
                            </BeginStoryboard>
                        </Trigger.EnterActions>
                        <Trigger.ExitActions>
                            <StopStoryboard BeginStoryboardName='FlipUp'/>
                            <BeginStoryboard>
                                <Storyboard>
                                    <DoubleAnimation Storyboard.TargetName='ArrowRotate'
                                                     Storyboard.TargetProperty='Angle'
                                                     To='0' Duration='0:0:0.15'>
                                        <DoubleAnimation.EasingFunction>
                                            <CubicEase EasingMode='EaseInOut'/>
                                        </DoubleAnimation.EasingFunction>
                                    </DoubleAnimation>
                                    <ColorAnimation Storyboard.TargetName='Arrow'
                                                    Storyboard.TargetProperty='(Shape.Stroke).(SolidColorBrush.Color)'
                                                    To='#506880' Duration='0:0:0.12'/>
                                </Storyboard>
                            </BeginStoryboard>
                        </Trigger.ExitActions>
                    </Trigger>
                    <Trigger Property='IsMouseOver' Value='True'>
                        <Setter TargetName='Root' Property='Background' Value='#22334A'/>
                    </Trigger>
                </ControlTemplate.Triggers>
            </ControlTemplate>";
            _cachedSortDescToggleTemplate = (ControlTemplate)
                System.Windows.Markup.XamlReader.Parse(xaml);
            return _cachedSortDescToggleTemplate;
        }

        private void OpenHideTypesPopup(UIElement target, SectionUiRefs refs, AppSection section)
        {
            var popup = new Popup
            {
                PlacementTarget = target,
                Placement = PlacementMode.Bottom,
                AllowsTransparency = true,
                StaysOpen = false,
            };

            var panel = new StackPanel();
            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 22, 32, 43)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x3D, 0x50)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4),
                Child = panel,
                MinWidth = 160,
            };

            panel.Children.Add(
                new TextBlock
                {
                    Text = "Hide types",
                    Foreground = new SolidColorBrush(Color.FromRgb(0x8B, 0x67, 0xFF)),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(10, 6, 10, 4),
                }
            );
            panel.Children.Add(
                new Border
                {
                    Height = 1,
                    Background = new SolidColorBrush(Color.FromArgb(60, 0x8B, 0x67, 0xFF)),
                    Margin = new Thickness(4, 2, 4, 2),
                }
            );

            var accentBrush = new SolidColorBrush(Color.FromRgb(0x8B, 0x67, 0xFF));
            var normalBrush = new SolidColorBrush(Color.FromRgb(0x9D, 0x7A, 0xC0));
            var btnStyle = _dropdownMenuItemStyle;

            string[] types =
            {
                "Shortcut",
                "Installed",
                "App",
                "Program",
                "Software",
                "Utility",
                "Tool",
                "Game",
                "Driver",
                "Service",
            };

            foreach (var type in types)
            {
                var isChecked = refs.HiddenTypes.Contains(type);
                var itemStack = new StackPanel { Orientation = Orientation.Horizontal };
                var checkMark = new TextBlock
                {
                    Text = isChecked ? "\u2713" : "",
                    Foreground = accentBrush,
                    Width = 20,
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                };
                itemStack.Children.Add(checkMark);
                itemStack.Children.Add(
                    new TextBlock
                    {
                        Text = type,
                        Foreground = isChecked ? accentBrush : normalBrush,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                    }
                );

                var btn = new Button
                {
                    Content = itemStack,
                    Style = btnStyle,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                };
                var capturedType = type;
                var capturedCheck = checkMark;
                var capturedLabel = (TextBlock)itemStack.Children[1];
                btn.Click += (_, _) =>
                {
                    if (refs.HiddenTypes.Contains(capturedType))
                    {
                        refs.HiddenTypes.Remove(capturedType);
                        capturedCheck.Text = "";
                        capturedLabel.Foreground = normalBrush;
                    }
                    else
                    {
                        refs.HiddenTypes.Add(capturedType);
                        capturedCheck.Text = "\u2713";
                        capturedLabel.Foreground = accentBrush;
                    }
                    refs.HideToggle!.IsChecked = refs.HiddenTypes.Count > 0;
                    ApplySectionFilter(section);
                };
                panel.Children.Add(btn);
            }

            popup.Child = border;
            popup.IsOpen = true;
        }

        private void ApplySectionFilter(AppSection section)
        {
            if (!_ui.TryGetValue(section, out var refs))
                return;

            var q = refs.SearchBox?.Text.Trim() ?? "";
            var typeFilter =
                (refs.TypeFilterCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All";
            var sortBy =
                (refs.SortCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Name";
            var desc = refs.SortDescToggle?.IsChecked == true;
            var hiding = refs.HideToggle?.IsChecked == true;

            var results = new List<AppEntry>();
            foreach (var a in section.Apps)
            {
                if (
                    typeFilter == "Installed"
                    && !a.SourceType.Equals("Installed", StringComparison.OrdinalIgnoreCase)
                )
                    continue;
                if (
                    typeFilter == "Shortcuts"
                    && !a.SourceType.Equals("Shortcut", StringComparison.OrdinalIgnoreCase)
                )
                    continue;
                if (
                    typeFilter is not "All" and not "Installed" and not "Shortcuts"
                    && !a.SourceType.Equals(typeFilter, StringComparison.OrdinalIgnoreCase)
                )
                    continue;

                if (typeFilter == "All" && hiding && refs.HiddenTypes.Contains(a.SourceType))
                    continue;

                if (
                    !string.IsNullOrEmpty(q)
                    && !a.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !a.LaunchPath.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !a.SourceType.Contains(q, StringComparison.OrdinalIgnoreCase)
                )
                    continue;

                results.Add(a);
            }

            // Sort (reuse same logic as All Programs)
            SortEntries(results, sortBy, desc);

            refs.List!.ItemsSource = null;
            refs.FilteredApps = new System.Collections.ObjectModel.ObservableCollection<AppEntry>(
                results
            );
            refs.List!.ItemsSource = refs.FilteredApps;

            if (refs.StatusText is not null)
                refs.StatusText.Text = $"{results.Count} items";
        }

        private static System.Windows.Controls.TextBlock MakeTB(
            string text,
            string hex,
            Thickness margin
        ) =>
            new()
            {
                Text = text,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = margin,
            };

        // -- Section handlers ---------------------------------------------------
        private void SecList_DblClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is ListView lv && lv.SelectedItem is AppEntry app)
                LaunchApp(app);
        }

        private void SecLaunch_Click(object sender, RoutedEventArgs e)
        {
            if (!TrySection(sender, out var sec))
                return;
            var app = SelectedIn(sec);
            if (app is null)
            {
                SetStatus("Select an app.");
                return;
            }
            LaunchApp(app);
        }

        private void SecMove_Click(object sender, RoutedEventArgs e)
        {
            if (!TrySection(sender, out var sec))
                return;
            var app = SelectedIn(sec);
            if (app is null)
            {
                SetStatus("Select an app.");
                return;
            }
            // if (_ui[sec].MoveCombo.SelectedItem is not AppSection target)
            // {
            //     SetStatus("Select a target section.");
            //     return;
            // }
            // if (ReferenceEquals(target, sec))
            // {
            //     SetStatus("Source and target are the same.");
            //     return;
            // }
            SetStatus("Move functionality disabled.");
            return;
            // if (AddToSection(app, target, save: false))
            // {
            //     sec.Apps.Remove(app);
            //     SaveState();
            //     SetStatus($"Moved '{app.Name}' ? '{target.Name}'.");
            // }
        }

        private void SecRemove_Click(object sender, RoutedEventArgs e)
        {
            if (!TrySection(sender, out var sec))
                return;
            var app = SelectedIn(sec);
            if (app is null)
            {
                SetStatus("Select an app.");
                return;
            }
            sec.Apps.Remove(app);
            SaveState();
            SetStatus($"Removed '{app.Name}'.");
        }

        private void SecDelSource_Click(object sender, RoutedEventArgs e)
        {
            if (!TrySection(sender, out var sec))
                return;
            var app = SelectedIn(sec);
            if (app is not null)
                DeleteSource(app);
        }

        private void SecCtxLaunch_Click(object sender, RoutedEventArgs e)
        {
            if (!TrySection(sender, out var sec))
                return;
            var app = SelectedIn(sec);
            if (app is not null)
                LaunchApp(app);
        }

        private void SecCtxRemove_Click(object sender, RoutedEventArgs e)
        {
            if (!TrySection(sender, out var sec))
                return;
            var app = SelectedIn(sec);
            if (app is null)
                return;
            sec.Apps.Remove(app);
            SaveState();
            SetStatus($"Removed '{app.Name}'.");
        }

        private void SecCtxDelSource_Click(object sender, RoutedEventArgs e)
        {
            if (!TrySection(sender, out var sec))
                return;
            var app = SelectedIn(sec);
            if (app is not null)
                DeleteSource(app);
        }

        private void OpenSectionActionsPopup(
            AppEntry app,
            UIElement placementTarget,
            AppSection section
        )
        {
            // Gather all selected; ensure the right-clicked app is included
            var selectedApps = new List<AppEntry>();
            if (_ui.TryGetValue(section, out var refs))
            {
                foreach (var sel in refs.IconList.SelectedItems)
                    if (sel is AppEntry a)
                        selectedApps.Add(a);
            }
            if (selectedApps.Count == 0)
                selectedApps.Add(app);
            if (!selectedApps.Contains(app))
                selectedApps.Add(app);

            var apps = selectedApps;
            var isBulk = apps.Count > 1;

            AppUsageService.RecordInteraction(app.Name, app.LaunchPath);

            var cm = MakeContextMenu();

            if (isBulk)
            {
                var header = MakeItem($"{apps.Count} apps selected", _menuAccent, _menuBg);
                header.IsEnabled = false;
                cm.Items.Add(header);
                cm.Items.Add(MakeSep());
            }
            else
            {
                // ── Open ► ──
                var openCat = MakeCategory("Open", _menuBg);
                StyleMenuRecursive(openCat);
                openCat.Items.Add(MakeItem("▶  Launch", _menuGreen, _menuBg, () => LaunchApp(app)));
                openCat.Items.Add(
                    MakeItem(
                        "📂  Open file location",
                        _menuGreen,
                        _menuBg,
                        () => OpenFileLocation(app)
                    )
                );
                cm.Items.Add(openCat);

                // ── Process ► ──
                var procName = System.IO.Path.GetFileNameWithoutExtension(app.LaunchPath);
                var processCat = MakeCategory("Process", _menuBg);
                StyleMenuRecursive(processCat);

                var showPM = MakeItem(
                    "🔍  Show in Process Manager",
                    _menuBlue,
                    _menuBg,
                    () =>
                    {
                        if (Application.Current.MainWindow is MainWindow mw)
                            mw.NavigateToProcessMgr(procName);
                    },
                    enabled: false
                );
                var killProc = MakeItem(
                    "💀  Kill Process",
                    _menuRed,
                    _menuBg,
                    () =>
                    {
                        var procs = Process.GetProcessesByName(procName);
                        int killed = 0;
                        foreach (var p in procs)
                        {
                            try
                            {
                                p.Kill();
                                killed++;
                            }
                            catch { }
                        }
                        SetStatus($"Killed {killed} instance(s) of {procName}.");
                    },
                    enabled: false
                );
                var killTree = MakeItem(
                    "🌳  Kill Process Tree",
                    _menuRed,
                    _menuBg,
                    () =>
                    {
                        var procs = Process.GetProcessesByName(procName);
                        int killed = 0;
                        foreach (var p in procs)
                        {
                            try
                            {
                                p.Kill(entireProcessTree: true);
                                killed++;
                            }
                            catch { }
                        }
                        SetStatus($"Killed {killed} tree(s) of {procName}.");
                    },
                    enabled: false
                );
                var restartProc = MakeItem(
                    "🔄  Restart Process",
                    _menuOrange,
                    _menuBg,
                    () =>
                    {
                        var procs = Process.GetProcessesByName(procName);
                        foreach (var p in procs)
                        {
                            try
                            {
                                p.Kill();
                            }
                            catch { }
                        }
                        try
                        {
                            Process.Start(
                                new ProcessStartInfo
                                {
                                    FileName = app.LaunchPath,
                                    UseShellExecute = true,
                                }
                            );
                            SetStatus($"Restarted {procName}.");
                        }
                        catch (Exception ex)
                        {
                            SetStatus($"Restart failed: {ex.Message}");
                        }
                    },
                    enabled: false
                );

                processCat.Items.Add(showPM);
                processCat.Items.Add(killProc);
                processCat.Items.Add(killTree);
                processCat.Items.Add(MakeSep());
                processCat.Items.Add(restartProc);
                cm.Items.Add(processCat);

                // Async enable process items
                if (!string.IsNullOrEmpty(procName))
                {
                    _ = Task.Run(() => Process.GetProcessesByName(procName).Length > 0)
                        .ContinueWith(
                            t =>
                            {
                                if (t.Result)
                                {
                                    showPM.IsEnabled = true;
                                    killProc.IsEnabled = true;
                                    killTree.IsEnabled = true;
                                    restartProc.IsEnabled = true;
                                }
                            },
                            TaskScheduler.FromCurrentSynchronizationContext()
                        );
                }

                cm.Items.Add(MakeSep());
            }

            // ── Manage ► ──
            var manageCat = MakeCategory("Manage", _menuBg);
            StyleMenuRecursive(manageCat);

            // Remove from this section
            manageCat.Items.Add(
                MakeItem(
                    isBulk
                        ? $"✕  Remove {apps.Count} from {section.Name}"
                        : $"✕  Remove from {section.Name}",
                    _menuOrange,
                    _menuBg,
                    () =>
                    {
                        foreach (var a in apps)
                            section.Apps.Remove(a);
                        SaveState();
                        ApplySectionFilter(section);
                        SetStatus(
                            isBulk
                                ? $"Removed {apps.Count} apps from '{section.Name}'."
                                : $"Removed '{app.Name}' from '{section.Name}'."
                        );
                    }
                )
            );

            if (_sections.Count > 0)
            {
                var addToCat = MakeCategory("📌  Add to section", _menuBg);
                addToCat.Foreground = _menuText;
                addToCat.FontWeight = FontWeights.Normal;
                StyleMenuRecursive(addToCat);
                foreach (var sec in _sections)
                {
                    var s = sec;
                    addToCat.Items.Add(
                        MakeItem(
                            s.Name,
                            _menuText,
                            _menuBg,
                            () =>
                            {
                                int added = 0;
                                foreach (var a in apps)
                                    if (AddToSection(a, s, save: false))
                                        added++;
                                if (added > 0)
                                {
                                    SaveState();
                                    SetStatus(
                                        isBulk
                                            ? $"Added {added} apps → '{s.Name}'."
                                            : $"Added '{app.Name}' → '{s.Name}'."
                                    );
                                }
                            }
                        )
                    );
                }
                manageCat.Items.Add(addToCat);
            }

            manageCat.Items.Add(
                MakeItem(
                    "🏷  Change definition...",
                    _menuText,
                    _menuBg,
                    () =>
                    {
                        OpenDefinitionPopup(apps, placementTarget, () => { });
                    }
                )
            );
            cm.Items.Add(manageCat);

            // ── Delete ► ──
            var deleteCat = MakeCategory("Delete", _menuBg);
            StyleMenuRecursive(deleteCat);
            if (isBulk)
            {
                deleteCat.Items.Add(
                    MakeItem(
                        $"🗑  Delete {apps.Count} source files",
                        _menuRed,
                        _menuBg,
                        () =>
                        {
                            foreach (var a in apps)
                                DeleteSource(a);
                        }
                    )
                );
            }
            else
            {
                deleteCat.Items.Add(
                    MakeItem("📄  Delete source file", _menuRed, _menuBg, () => DeleteSource(app))
                );
                deleteCat.Items.Add(
                    MakeItem(
                        "📦  Delete application",
                        _menuRed,
                        _menuBg,
                        () => DeleteApplication(app)
                    )
                );
                deleteCat.Items.Add(
                    MakeItem(
                        "💣  Delete app + all related files",
                        _menuRed,
                        _menuBg,
                        () => DeleteApplicationFull(app)
                    )
                );
            }
            cm.Items.Add(deleteCat);

            cm.Items.Add(MakeSep());
            cm.Items.Add(
                MakeItem("Refresh", _menuText, _menuBg, () => ApplySectionFilter(section))
            );

            StyleContextMenu(cm);

            // ── Quick action icon bar ──
            if (!isBulk)
            {
                var pName = System.IO.Path.GetFileNameWithoutExtension(app.LaunchPath);
                var qPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(4, 4, 4, 2),
                };
                qPanel.Children.Add(
                    MakeQuickButton("\u25B6", "Launch", _menuGreen, cm, () => LaunchApp(app))
                );
                qPanel.Children.Add(
                    MakeQuickButton(
                        "\uD83D\uDCC2",
                        "Open location",
                        _menuGreen,
                        cm,
                        () => OpenFileLocation(app)
                    )
                );
                qPanel.Children.Add(
                    MakeQuickButton(
                        "\uD83D\uDC80",
                        "Kill",
                        _menuRed,
                        cm,
                        () =>
                        {
                            var procs = Process.GetProcessesByName(pName);
                            int k = 0;
                            foreach (var p in procs)
                            {
                                try
                                {
                                    p.Kill();
                                    k++;
                                }
                                catch { }
                            }
                            SetStatus($"Killed {k} instance(s) of {pName}.");
                        }
                    )
                );
                qPanel.Children.Add(
                    MakeQuickButton(
                        "\uD83D\uDD04",
                        "Restart",
                        _menuOrange,
                        cm,
                        () =>
                        {
                            var procs = Process.GetProcessesByName(pName);
                            foreach (var p in procs)
                            {
                                try
                                {
                                    p.Kill();
                                }
                                catch { }
                            }
                            try
                            {
                                Process.Start(
                                    new ProcessStartInfo
                                    {
                                        FileName = app.LaunchPath,
                                        UseShellExecute = true,
                                    }
                                );
                                SetStatus($"Restarted {pName}.");
                            }
                            catch (Exception ex)
                            {
                                SetStatus($"Restart failed: {ex.Message}");
                            }
                        }
                    )
                );
                cm.Items.Insert(0, MakeQuickBar(qPanel));
                cm.Items.Insert(1, MakeSep());
            }

            cm.PlacementTarget = placementTarget;
            cm.Placement = PlacementMode.MousePoint;
            cm.IsOpen = true;
        }

        // -- Drag & drop --------------------------------------------------------
        private void List_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
            _dragStart = e.GetPosition(null);

        private void AllProgramsListView_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || !PastDragThreshold(e))
                return;
            if (AllProgramsListView.SelectedItem is AppEntry app)
                DragDrop.DoDragDrop(
                    AllProgramsListView,
                    new DataObject(typeof(AppEntry), app),
                    DragDropEffects.Copy
                );
        }

        private void SecList_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || !PastDragThreshold(e))
                return;
            if (sender is ListView lv && lv.SelectedItem is AppEntry app)
                DragDrop.DoDragDrop(
                    lv,
                    new DataObject(typeof(AppEntry), app),
                    DragDropEffects.Copy
                );
        }

        private bool PastDragThreshold(MouseEventArgs e)
        {
            var p = e.GetPosition(null);
            return Math.Abs(p.X - _dragStart.X) > SystemParameters.MinimumHorizontalDragDistance
                || Math.Abs(p.Y - _dragStart.Y) > SystemParameters.MinimumVerticalDragDistance;
        }

        private void SecList_DragOver(object sender, DragEventArgs e)
        {
            e.Effects =
                e.Data.GetDataPresent(typeof(AppEntry))
                || e.Data.GetDataPresent(DataFormats.FileDrop)
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
            e.Handled = true;
        }

        private void SecList_Drop(object sender, DragEventArgs e)
        {
            if (sender is not ListView lv || lv.Tag is not AppSection sec)
                return;
            bool changed = false;

            if (
                e.Data.GetDataPresent(typeof(AppEntry))
                && e.Data.GetData(typeof(AppEntry)) is AppEntry app
            )
                changed |= AddToSection(app, sec, save: false);

            if (
                e.Data.GetDataPresent(DataFormats.FileDrop)
                && e.Data.GetData(DataFormats.FileDrop) is string[] files
            )
                foreach (var f in files)
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if (File.Exists(f) && (ext == ".exe" || ext == ".lnk"))
                        changed |= AddToSection(MakeEntry(f, "Dropped"), sec, save: false);
                }

            if (changed)
            {
                SaveState();
                SetStatus($"'{sec.Name}' updated.");
            }
        }

        // -- Scanning -----------------------------------------------------------
        private async void RefreshInstalledApps()
        {
            try
            {
                CancelBg();
                SetStatus("Scanning...");

                // Scan shortcuts + registry off the UI thread
                var entries = await Task.Run(() =>
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var list = new List<AppEntry>();

                    foreach (var app in ScanShortcuts().Concat(ScanRegistry()))
                    {
                        var key = string.IsNullOrWhiteSpace(app.LaunchPath)
                            ? $"n::{app.Name.Trim()}"
                            : $"p::{app.LaunchPath.Trim()}";
                        if (seen.Add(key))
                            list.Add(app);
                    }

                    list.Sort(
                        (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
                    );
                    return list;
                });

                _master.Clear();
                _master.AddRange(entries);

                // Apply user-defined type overrides
                foreach (var app in _master)
                {
                    var key = OverrideKey(app);
                    if (_definitionOverrides.TryGetValue(key, out var def))
                        app.SourceType = def;
                }

                ApplyFilter();
                SetStatus($"{_master.Count} entries found.");

                // Preload icons in background
                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                _ = LoadIconsAsync(_master.Where(e => e.CanLaunch && e.Icon == null).ToList(), ct);

                // Load icons for section apps too
                var sectionApps = _sections
                    .SelectMany(s => s.Apps)
                    .Where(e => e.Icon == null)
                    .ToList();
                foreach (var e in sectionApps.Where(e => !e.CanLaunch))
                    e.Icon = GeneratePlaceholderIcon(e.Name);
                _ = LoadIconsAsync(
                    sectionApps.Where(e => e.CanLaunch && e.Icon == null).ToList(),
                    ct
                );
            }
            catch (Exception ex)
            {
                SetStatus($"Refresh failed: {ex.Message}");
            }
        }

        private IEnumerable<AppEntry> ScanShortcuts()
        {
            var roots = new[]
            {
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    "Programs"
                ),
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                    "Programs"
                ),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            };

            foreach (var root in roots.Where(Directory.Exists))
            {
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var f in files)
                    yield return new AppEntry
                    {
                        Name = Path.GetFileNameWithoutExtension(f),
                        LaunchPath = f,
                        SourceType = "Shortcut",
                        CanLaunch = true,
                    };
            }
        }

        private IEnumerable<AppEntry> ScanRegistry()
        {
            var locs = new[]
            {
                (RegistryHive.LocalMachine, RegistryView.Registry64),
                (RegistryHive.LocalMachine, RegistryView.Registry32),
                (RegistryHive.CurrentUser, RegistryView.Registry64),
                (RegistryHive.CurrentUser, RegistryView.Registry32),
            };

            const string regKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

            foreach (var (hive, view) in locs)
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(regKey);
                if (uninstall is null)
                    continue;

                foreach (var subName in uninstall.GetSubKeyNames())
                {
                    AppEntry? entry = null;
                    try
                    {
                        using var ak = uninstall.OpenSubKey(subName);
                        var displayName = ak?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName))
                            continue;

                        var iconRaw = ak!.GetValue("DisplayIcon") as string;
                        var instLoc = ak.GetValue("InstallLocation") as string;
                        var path = ResolvePath(iconRaw, instLoc);

                        entry = new AppEntry
                        {
                            Name = displayName.Trim(),
                            LaunchPath = path,
                            SourceType = "Installed",
                            CanLaunch = !string.IsNullOrWhiteSpace(path),
                        };
                    }
                    catch
                    { /* skip malformed key */
                    }
                    if (entry is not null)
                        yield return entry;
                }
            }
        }

        private static string ResolvePath(string? iconRaw, string? installLoc)
        {
            var c = StripIconIndex(iconRaw);
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                return c;

            if (!string.IsNullOrWhiteSpace(installLoc) && Directory.Exists(installLoc))
                try
                {
                    var exe = Directory
                        .EnumerateFiles(installLoc, "*.exe", SearchOption.TopDirectoryOnly)
                        .FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(exe))
                        return exe;
                }
                catch { }

            return "";
        }

        private static string StripIconIndex(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "";
            var s = raw.Trim().Trim('"');
            var comma = s.IndexOf(',');
            if (comma > 0)
                s = s[..comma];
            return s.Trim().Trim('"');
        }

        private void ApplyFilter()
        {
            var q = SearchBox?.Text.Trim() ?? "";
            var typeFilter =
                (TypeFilterCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All";
            var sortBy = (SortByCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Name";
            var desc = SortDescToggle?.IsChecked == true;

            var results = new List<AppEntry>(_master.Count);
            foreach (var a in _master)
            {
                // Type filter
                if (
                    typeFilter == "Installed"
                    && !a.SourceType.Equals("Installed", StringComparison.OrdinalIgnoreCase)
                )
                    continue;
                if (
                    typeFilter == "Shortcuts"
                    && !a.SourceType.Equals("Shortcut", StringComparison.OrdinalIgnoreCase)
                )
                    continue;

                // Definition-based filters (App, Program, Software, etc.)
                if (
                    typeFilter is not "All" and not "Installed" and not "Shortcuts"
                    && !a.SourceType.Equals(typeFilter, StringComparison.OrdinalIgnoreCase)
                )
                    continue;

                // Hide-types toggle (only when type filter is "All")
                if (typeFilter == "All" && _hideShortcuts && _hiddenTypes.Contains(a.SourceType))
                    continue;

                // Search text
                if (
                    !string.IsNullOrEmpty(q)
                    && !a.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !a.LaunchPath.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !a.SourceType.Contains(q, StringComparison.OrdinalIgnoreCase)
                )
                    continue;

                results.Add(a);
            }

            // Sort
            SortEntries(results, sortBy, desc);

            // Batch replace � detach/re-attach ItemsSource to avoid per-item layout
            ReplaceFilteredAndRebuild(results);
        }

        private static void SortEntries(List<AppEntry> results, string sortBy, bool desc)
        {
            bool usageSort = sortBy is "Most Launched" or "Most Interacted" or "Recently Launched";
            Dictionary<AppEntry, AppUsageRecord>? usageCache = null;
            if (usageSort)
            {
                usageCache = new(results.Count);
                foreach (var a in results)
                    usageCache[a] = AppUsageService.GetRecord(a.Name, a.LaunchPath);
            }

            IEnumerable<AppEntry> sorted = sortBy switch
            {
                "Most Launched" => results.OrderByDescending(a => usageCache![a].LaunchCount),
                "Most Interacted" => results.OrderByDescending(a =>
                    usageCache![a].InteractionCount
                ),
                "Recently Launched" => results.OrderByDescending(a => usageCache![a].LastLaunched),
                "Type" => results
                    .OrderBy(a => a.SourceType, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
                _ => results.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
            };

            if (desc && !usageSort)
                sorted = sorted.Reverse();
            else if (!desc && usageSort)
                sorted = sorted.Reverse();

            var sortedList = sorted.ToList();
            results.Clear();
            results.AddRange(sortedList);
        }

        /// <summary>
        /// Replace ObservableCollection contents in one batch to minimize UI re-layouts.
        /// Detaches the ItemsSource, swaps all items, then re-attaches.
        /// </summary>
        private void ReplaceFilteredAndRebuild(List<AppEntry> source)
        {
            if (AllProgramsListView == null)
                return;
            // Detach from UI to prevent per-item layout
            AllProgramsListView.ItemsSource = null;

            // Swap the backing collection in one shot instead of clear+add loop
            _filtered = new System.Collections.ObjectModel.ObservableCollection<AppEntry>(source);
            AllProgramsListView.ItemsSource = _filtered;

            if (_iconMode)
                _ = RebuildIconViewAsync();
        }

        private void ReplaceIconItems(List<AppEntry> source)
        {
            if (AllProgramsIconList == null)
                return;
            AllProgramsIconList.ItemsSource = null;

            _iconItems = new System.Collections.ObjectModel.ObservableCollection<AppEntry>(source);
            AllProgramsIconList.ItemsSource = _iconItems;
        }

        private void SortByCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded)
                return;
            ApplyFilter();
        }

        private void SortDescToggle_Click(object sender, RoutedEventArgs e)
        {
            ApplyFilter();
        }

        private void TypeFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded)
                return;

            // Sync hide shortcuts toggle with type filter
            var type =
                (TypeFilterCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All";
            if (type == "Shortcuts")
            {
                _hideShortcuts = false;
                HideShortcutsToggle.IsChecked = false;
            }
            else
            {
                _hideShortcuts = _hiddenTypes.Count > 0;
                HideShortcutsToggle.IsChecked = _hideShortcuts;
            }

            ApplyFilter();
        }

        // -- Core actions -------------------------------------------------------
        private bool AddToSection(AppEntry src, AppSection target, bool save = true)
        {
            if (target.Apps.Any(a => SameEntry(a, src)))
            {
                SetStatus($"'{src.Name}' already in '{target.Name}'.");
                return false;
            }
            target.Apps.Add(Clone(src));
            if (save)
                SaveState();
            ApplySectionFilter(target);
            return true;
        }

        private void RemoveFromSection(AppEntry src, AppSection target)
        {
            for (int i = target.Apps.Count - 1; i >= 0; i--)
            {
                if (SameEntry(target.Apps[i], src))
                {
                    target.Apps.RemoveAt(i);
                    break;
                }
            }
        }

        private void LaunchApp(AppEntry app)
        {
            if (!app.CanLaunch || string.IsNullOrWhiteSpace(app.LaunchPath))
            {
                SetStatus($"'{app.Name}' has no launch path.");
                return;
            }

            try
            {
                var path = app.LaunchPath;
                var args = "";

                // Resolve .lnk ? direct exe to bypass any shortcut-level UAC re-prompt
                if (
                    path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    && TryResolveLink(path, out var t, out var a)
                    && File.Exists(t)
                )
                {
                    path = t;
                    args = a;
                }

                if (Path.IsPathRooted(path) && !File.Exists(path))
                {
                    SetStatus($"Not found: {path}");
                    return;
                }

                // Launch (inherits admin privileges from TDM)
                var psi = new ProcessStartInfo { FileName = path, UseShellExecute = true };
                if (!string.IsNullOrWhiteSpace(args))
                    psi.Arguments = args;

                Process.Start(psi);
                AppUsageService.RecordLaunch(app.Name, app.LaunchPath);
                SetStatus($"Launched: {app.Name}");
            }
            catch (Exception ex)
            {
                SetStatus($"Launch failed: {ex.Message}");
            }
        }

        private static bool TryResolveLink(string lnk, out string target, out string args)
        {
            target = "";
            args = "";
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                if (t is null)
                    return false;
                dynamic shell = Activator.CreateInstance(t)!;
                dynamic sc = shell.CreateShortcut(lnk);
                target = ((string)sc.TargetPath ?? "").Trim();
                args = ((string)sc.Arguments ?? "").Trim();
                try
                {
                    Marshal.FinalReleaseComObject(sc);
                }
                catch { }
                try
                {
                    Marshal.FinalReleaseComObject(shell);
                }
                catch { }
                return !string.IsNullOrWhiteSpace(target);
            }
            catch
            {
                return false;
            }
        }

        private void DeleteSource(AppEntry app)
        {
            if (string.IsNullOrWhiteSpace(app.LaunchPath) || !Path.IsPathRooted(app.LaunchPath))
            {
                SetStatus("No deletable file path.");
                return;
            }

            // ---------- resolve the real exe behind a .lnk ----------
            var targetPath = app.LaunchPath;
            if (
                targetPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                && TryResolveLink(targetPath, out var resolved, out _)
                && !string.IsNullOrWhiteSpace(resolved)
            )
                targetPath = resolved; // keep original for deletion below

            if (!File.Exists(app.LaunchPath))
            {
                SetStatus("File not found.");
                return;
            }

            if (
                MessageBox.Show(
                    $"Delete:\n{app.LaunchPath}",
                    "Confirm delete",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning
                ) != MessageBoxResult.Yes
            )
                return;

            try
            {
                File.Delete(app.LaunchPath);
                PurgeByPath(app.LaunchPath);
                SaveState();
                ApplyFilter();
                SetStatus("Deleted.");
            }
            catch (Exception ex)
            {
                SetStatus($"Delete failed: {ex.Message}");
            }
        }

        private void DeleteApplication(AppEntry app)
        {
            // Try to find and run the uninstaller from the registry
            var uninstallCmd = FindUninstallString(app);
            if (string.IsNullOrWhiteSpace(uninstallCmd))
            {
                SetStatus("No uninstaller found for this application.");
                return;
            }

            if (
                MessageBox.Show(
                    $"Uninstall '{app.Name}'?\n\nThis will run the application's uninstaller.",
                    "Confirm uninstall",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning
                ) != MessageBoxResult.Yes
            )
                return;

            try
            {
                RunUninstallCommand(uninstallCmd);
                PurgeByPath(app.LaunchPath);
                SaveState();
                ApplyFilter();
                SetStatus($"Uninstaller launched for '{app.Name}'.");
            }
            catch (Exception ex)
            {
                SetStatus($"Uninstall failed: {ex.Message}");
            }
        }

        private void DeleteApplicationFull(AppEntry app)
        {
            var uninstallCmd = FindUninstallString(app);
            var installDir = FindInstallLocation(app);

            if (
                MessageBox.Show(
                    $"Fully remove '{app.Name}'?\n\n"
                        + "This will:\n"
                        + (string.IsNullOrWhiteSpace(uninstallCmd) ? "" : "� Run the uninstaller\n")
                        + (
                            string.IsNullOrWhiteSpace(installDir)
                                ? ""
                                : $"� Delete install folder: {installDir}\n"
                        )
                        + (
                            !string.IsNullOrWhiteSpace(app.LaunchPath)
                            && File.Exists(app.LaunchPath)
                                ? $"� Delete source file: {app.LaunchPath}\n"
                                : ""
                        )
                        + "� Remove from all sections\n\n"
                        + "This cannot be undone.",
                    "Confirm full removal",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning
                ) != MessageBoxResult.Yes
            )
                return;

            try
            {
                // Run uninstaller first
                if (!string.IsNullOrWhiteSpace(uninstallCmd))
                    RunUninstallCommand(uninstallCmd);

                // Delete the source/launch file
                if (
                    !string.IsNullOrWhiteSpace(app.LaunchPath)
                    && Path.IsPathRooted(app.LaunchPath)
                    && File.Exists(app.LaunchPath)
                )
                    File.Delete(app.LaunchPath);

                // Delete install directory
                if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
                    Directory.Delete(installDir, true);

                // Delete shortcuts (.lnk) pointing to this app
                DeleteRelatedShortcuts(app);

                PurgeByPath(app.LaunchPath);
                SaveState();
                ApplyFilter();
                SetStatus($"Fully removed '{app.Name}'.");
            }
            catch (Exception ex)
            {
                SetStatus($"Full removal failed: {ex.Message}");
            }
        }

        private void OpenFileLocation(AppEntry app)
        {
            if (string.IsNullOrWhiteSpace(app.LaunchPath))
            {
                SetStatus("No file path available.");
                return;
            }

            var dir = Path.GetDirectoryName(app.LaunchPath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                SetStatus("Directory not found.");
                return;
            }

            // Find the MainWindow ? switch to File Explorer tab ? navigate
            var mainWindow = Window.GetWindow(this) as TDM.MainWindow;
            if (mainWindow == null)
                return;

            var mainTabs = mainWindow.FindName("MainTabs") as TabControl;
            if (mainTabs == null)
                return;

            foreach (TabItem tab in mainTabs.Items)
            {
                if (tab.Content is TDM.Tabs.FileExplorer.FileExplorerTab fileExplorer)
                {
                    mainTabs.SelectedItem = tab;
                    fileExplorer.NavigateTo(dir);
                    return;
                }
            }
        }

        private void DeleteRelatedShortcuts(AppEntry app)
        {
            // Resolve the actual exe target
            var exePath = app.LaunchPath?.Trim() ?? "";
            if (
                exePath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                && TryResolveLink(exePath, out var resolved, out _)
                && !string.IsNullOrWhiteSpace(resolved)
            )
                exePath = resolved;

            if (string.IsNullOrWhiteSpace(exePath))
                return;

            // Search common shortcut locations
            var shortcutDirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"
                ),
            };

            foreach (var dir in shortcutDirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    continue;

                try
                {
                    foreach (
                        var lnk in Directory.EnumerateFiles(
                            dir,
                            "*.lnk",
                            SearchOption.AllDirectories
                        )
                    )
                    {
                        try
                        {
                            if (
                                TryResolveLink(lnk, out var target, out _)
                                && string.Equals(
                                    target?.Trim(),
                                    exePath,
                                    StringComparison.OrdinalIgnoreCase
                                )
                            )
                                File.Delete(lnk);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        private static string? FindUninstallString(AppEntry app)
        {
            var searchName = app.Name.Trim();
            var searchPath = app.LaunchPath?.Trim() ?? "";

            var locs = new[]
            {
                (RegistryHive.LocalMachine, RegistryView.Registry64),
                (RegistryHive.LocalMachine, RegistryView.Registry32),
                (RegistryHive.CurrentUser, RegistryView.Registry64),
                (RegistryHive.CurrentUser, RegistryView.Registry32),
            };

            const string regKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

            foreach (var (hive, view) in locs)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = baseKey.OpenSubKey(regKey);
                    if (uninstall is null)
                        continue;

                    foreach (var subName in uninstall.GetSubKeyNames())
                    {
                        using var ak = uninstall.OpenSubKey(subName);
                        if (ak is null)
                            continue;

                        var displayName = ak.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName))
                            continue;

                        // Match by name or by install path
                        var match = displayName
                            .Trim()
                            .Equals(searchName, StringComparison.OrdinalIgnoreCase);
                        if (!match && !string.IsNullOrWhiteSpace(searchPath))
                        {
                            var iconPath = ak.GetValue("DisplayIcon") as string ?? "";
                            var instLoc = ak.GetValue("InstallLocation") as string ?? "";
                            match =
                                searchPath.StartsWith(
                                    instLoc.TrimEnd('\\'),
                                    StringComparison.OrdinalIgnoreCase
                                )
                                || iconPath.Contains(
                                    Path.GetFileNameWithoutExtension(searchPath),
                                    StringComparison.OrdinalIgnoreCase
                                );
                        }

                        if (match)
                        {
                            var cmd = ak.GetValue("UninstallString") as string;
                            if (!string.IsNullOrWhiteSpace(cmd))
                                return cmd;
                        }
                    }
                }
                catch { }
            }

            return null;
        }

        private static string? FindInstallLocation(AppEntry app)
        {
            var searchName = app.Name.Trim();
            var searchPath = app.LaunchPath?.Trim() ?? "";

            var locs = new[]
            {
                (RegistryHive.LocalMachine, RegistryView.Registry64),
                (RegistryHive.LocalMachine, RegistryView.Registry32),
                (RegistryHive.CurrentUser, RegistryView.Registry64),
                (RegistryHive.CurrentUser, RegistryView.Registry32),
            };

            const string regKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

            foreach (var (hive, view) in locs)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = baseKey.OpenSubKey(regKey);
                    if (uninstall is null)
                        continue;

                    foreach (var subName in uninstall.GetSubKeyNames())
                    {
                        using var ak = uninstall.OpenSubKey(subName);
                        if (ak is null)
                            continue;

                        var displayName = ak.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName))
                            continue;

                        if (
                            displayName
                                .Trim()
                                .Equals(searchName, StringComparison.OrdinalIgnoreCase)
                        )
                        {
                            var loc = ak.GetValue("InstallLocation") as string;
                            if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                                return loc;
                        }
                    }
                }
                catch { }
            }

            // Fallback: use the directory of the launch path
            if (
                !string.IsNullOrWhiteSpace(searchPath)
                && Path.IsPathRooted(searchPath)
                && File.Exists(searchPath)
            )
            {
                var dir = Path.GetDirectoryName(searchPath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    return dir;
            }

            return null;
        }

        private static void RunUninstallCommand(string cmd)
        {
            // Uninstall strings can be: "path\uninstall.exe" /args  OR  msiexec /x {guid}
            if (cmd.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = "msiexec",
                        Arguments = cmd.Replace("msiexec", "", StringComparison.OrdinalIgnoreCase)
                            .Replace("MsiExec.exe", "", StringComparison.OrdinalIgnoreCase)
                            .Trim(),
                        UseShellExecute = true,
                    }
                );
            }
            else
            {
                Process.Start(new ProcessStartInfo { FileName = cmd, UseShellExecute = true });
            }
        }

        private void PurgeByPath(string path)
        {
            _master.RemoveAll(a =>
                string.Equals(a.LaunchPath, path, StringComparison.OrdinalIgnoreCase)
            );
            foreach (var sec in _sections)
                for (int i = sec.Apps.Count - 1; i >= 0; i--)
                    if (
                        string.Equals(
                            sec.Apps[i].LaunchPath,
                            path,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        sec.Apps.RemoveAt(i);
        }

        // -- Helpers ------------------------------------------------------------
        private void EnsureDefaultSection()
        {
            if (_sections.Count == 0)
                _sections.Add(new AppSection { Name = "Favorites" });
        }

        private void RefreshTargets()
        {
            // AllAddSectionCombo removed - was in toolbar

            // foreach (var (sec, refs) in _ui)
            // {
            //     var others = _sections.Where(s => !ReferenceEquals(s, sec)).ToList();
            //     refs.MoveCombo.ItemsSource = others;
            //     refs.MoveCombo.SelectedIndex = others.Count > 0 ? 0 : -1;
            // }
        }

        private bool TrySection(object sender, out AppSection sec)
        {
            sec = null!;
            if (sender is FrameworkElement fe && fe.Tag is AppSection s)
            {
                sec = s;
                return true;
            }
            return false;
        }

        private AppEntry? SelectedIn(AppSection sec)
        {
            if (!_ui.TryGetValue(sec, out var refs))
                return null;
            return refs.IconList.SelectedItem as AppEntry ?? refs.List.SelectedItem as AppEntry;
        }

        private static bool SameEntry(AppEntry a, AppEntry b) =>
            !string.IsNullOrWhiteSpace(a.LaunchPath) && !string.IsNullOrWhiteSpace(b.LaunchPath)
                ? string.Equals(
                    a.LaunchPath.Trim(),
                    b.LaunchPath.Trim(),
                    StringComparison.OrdinalIgnoreCase
                )
                : string.Equals(a.Name.Trim(), b.Name.Trim(), StringComparison.OrdinalIgnoreCase);

        private static bool SameName(string a, string b) =>
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static AppEntry MakeEntry(string path, string src) =>
            new()
            {
                Name = Path.GetFileNameWithoutExtension(path),
                LaunchPath = path,
                SourceType = src,
                CanLaunch = true,
            };

        private static AppEntry Clone(AppEntry e) =>
            new()
            {
                Name = e.Name,
                LaunchPath = e.LaunchPath,
                SourceType = e.SourceType,
                CanLaunch = e.CanLaunch,
                Icon = e.Icon,
            };

        private void SetStatus(string msg, Action? undo = null) =>
            ActionHistoryService.Log($"AppMgr: {msg}", undo);

        private void UpdateElevationNotification()
        {
            if (_alwaysAdmin && !ElevationService.IsElevated())
            {
                NotificationService.AddOrUpdate(
                    new Notification
                    {
                        Key = "elevate-tdm",
                        Title = "Elevate TDM",
                        Description =
                            "TDM is configured to launch apps as admin, but is not elevated.",
                        ActionText = "Elevate now",
                        Action = ElevateCurrentProcess,
                    }
                );
            }
            else
            {
                NotificationService.Remove("elevate-tdm");
            }
        }

        private static void ElevateCurrentProcess()
        {
            try
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                    return;

                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = exePath,
                        UseShellExecute = true,
                        Verb = "runas",
                    }
                );
                Application.Current.Shutdown();
            }
            catch { }
        }

        // -- Persistence --------------------------------------------------------
        private void LoadState()
        {
            try
            {
                _sections.Clear();
                if (!File.Exists(StateFile))
                    return;

                var state = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(StateFile));
                if (state is null)
                    return;

                AlwaysAdminToggle.IsChecked = state.AlwaysAdmin;
                _alwaysAdmin = state.AlwaysAdmin;
                UpdateElevationNotification();

                foreach (var ss in state.Sections)
                {
                    if (string.IsNullOrWhiteSpace(ss.Name))
                        continue;
                    var sec = new AppSection { Name = ss.Name };
                    foreach (var a in ss.Apps)
                    {
                        if (string.IsNullOrWhiteSpace(a.Name))
                            continue;
                        sec.Apps.Add(
                            new AppEntry
                            {
                                Name = a.Name,
                                LaunchPath = a.LaunchPath ?? "",
                                SourceType = string.IsNullOrWhiteSpace(a.SourceType)
                                    ? "Section"
                                    : a.SourceType,
                                CanLaunch = !string.IsNullOrWhiteSpace(a.LaunchPath),
                            }
                        );
                    }
                    _sections.Add(sec);
                }

                // Load definition overrides
                _definitionOverrides.Clear();
                if (state.DefinitionOverrides is { Count: > 0 })
                {
                    foreach (var kv in state.DefinitionOverrides)
                        _definitionOverrides[kv.Key] = kv.Value;
                }

                // Load hidden types
                _hiddenTypes.Clear();
                if (state.HiddenTypes is { Count: > 0 })
                {
                    foreach (var t in state.HiddenTypes)
                        _hiddenTypes.Add(t);
                }
                _hideShortcuts = _hiddenTypes.Count > 0;
                HideShortcutsToggle.IsChecked = _hideShortcuts;
            }
            catch
            { /* survive corrupt save */
            }
        }

        private static string OverrideKey(AppEntry app) =>
            !string.IsNullOrWhiteSpace(app.LaunchPath)
                ? app.LaunchPath.Trim()
                : $"n::{app.Name.Trim()}";

        private void SaveState()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                var state = new SavedState
                {
                    AlwaysAdmin = AlwaysAdminToggle.IsChecked == true,
                    Sections = _sections
                        .Select(s => new SavedSection
                        {
                            Name = s.Name,
                            Apps = s
                                .Apps.Select(a => new SavedApp
                                {
                                    Name = a.Name,
                                    LaunchPath = a.LaunchPath,
                                    SourceType = a.SourceType,
                                })
                                .ToList(),
                        })
                        .ToList(),
                    DefinitionOverrides = new Dictionary<string, string>(_definitionOverrides),
                    HiddenTypes = _hiddenTypes.ToList(),
                };
                // Write to disk on a thread pool thread to avoid blocking UI
                var json = JsonSerializer.Serialize(
                    state,
                    new JsonSerializerOptions { WriteIndented = true }
                );
                Task.Run(() =>
                {
                    try
                    {
                        File.WriteAllText(StateFile, json);
                    }
                    catch { }
                });
            }
            catch { }
        }

        // -- Icon extraction ----------------------------------------------------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SHGetFileInfo(
            string p,
            uint fa,
            out SHFILEINFO i,
            uint cb,
            uint f
        );

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr h);

        private const uint SHGFI_ICON = 0x100;
        private const uint SHGFI_LARGEICON = 0x000;

        private static ImageSource? TryLoadIcon(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            try
            {
                var r = SHGetFileInfo(
                    path,
                    0,
                    out var info,
                    (uint)Marshal.SizeOf<SHFILEINFO>(),
                    SHGFI_ICON | SHGFI_LARGEICON
                );
                if (r == IntPtr.Zero || info.hIcon == IntPtr.Zero)
                    return null;
                try
                {
                    var bmp = Imaging.CreateBitmapSourceFromHIcon(
                        info.hIcon,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions()
                    );
                    bmp.Freeze();
                    return bmp;
                }
                finally
                {
                    DestroyIcon(info.hIcon);
                }
            }
            catch
            {
                return null;
            }
        }

        private static readonly Color[] s_placeholderColors =
        {
            Color.FromRgb(0x3A, 0x7C, 0xA5), // steel blue
            Color.FromRgb(0x5B, 0x8C, 0x5A), // sage green
            Color.FromRgb(0x8B, 0x5C, 0x7A), // muted mauve
            Color.FromRgb(0xA0, 0x6B, 0x4A), // warm brown
            Color.FromRgb(0x4A, 0x80, 0x80), // teal
            Color.FromRgb(0x7A, 0x6B, 0x8A), // lavender
            Color.FromRgb(0x6A, 0x8B, 0x6A), // forest
            Color.FromRgb(0x8A, 0x70, 0x5A), // earth
        };

        private static ImageSource GeneratePlaceholderIcon(string name)
        {
            var letter = string.IsNullOrWhiteSpace(name) ? "?" : char.ToUpper(name[0]).ToString();
            int idx = Math.Abs((name ?? "").GetHashCode()) % s_placeholderColors.Length;
            var bgColor = s_placeholderColors[idx];

            const double size = 48;
            const double radius = 10;

            var group = new DrawingGroup();

            // Rounded rectangle background
            var rectGeo = new RectangleGeometry(new Rect(0, 0, size, size), radius, radius);
            group.Children.Add(new GeometryDrawing(new SolidColorBrush(bgColor), null, rectGeo));

            // Centered letter
            var ft = new FormattedText(
                letter,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(
                    new FontFamily("Segoe UI"),
                    FontStyles.Normal,
                    FontWeights.SemiBold,
                    FontStretches.Normal
                ),
                24,
                Brushes.White,
                96
            );
            var textGeo = ft.BuildGeometry(
                new Point((size - ft.Width) / 2, (size - ft.Height) / 2)
            );
            group.Children.Add(new GeometryDrawing(Brushes.White, null, textGeo));

            group.Freeze();
            var img = new DrawingImage(group);
            img.Freeze();
            return img;
        }

        // -- Inner types --------------------------------------------------------
        private sealed class SectionUiRefs
        {
            public TabItem Tab { get; set; } = null!;
            public ListView List { get; set; } = null!;
            public ListBox IconList { get; set; } = null!;
            public TextBox? SearchBox { get; set; }
            public ComboBox? SortCombo { get; set; }
            public ComboBox? TypeFilterCombo { get; set; }
            public ToggleButton? SortDescToggle { get; set; }
            public ToggleButton? HideToggle { get; set; }
            public HashSet<string> HiddenTypes { get; set; } =
                new(StringComparer.OrdinalIgnoreCase) { "Shortcut" };
            public ObservableCollection<AppEntry> FilteredApps { get; set; } = new();
            public TextBlock? StatusText { get; set; }
        }

        private sealed class AppEntry : INotifyPropertyChanged
        {
            // Cached args object � avoids allocation on every icon update
            private static readonly PropertyChangedEventArgs s_iconChanged = new(nameof(Icon));
            private static readonly PropertyChangedEventArgs s_sourceTypeChanged = new(
                nameof(SourceType)
            );

            private ImageSource? _icon;
            private string _sourceType = "";

            public string Name { get; set; } = "";
            public string LaunchPath { get; set; } = "";

            public string SourceType
            {
                get => _sourceType;
                set
                {
                    if (_sourceType == value)
                        return;
                    _sourceType = value;
                    PropertyChanged?.Invoke(this, s_sourceTypeChanged);
                }
            }

            public bool CanLaunch { get; set; }

            [JsonIgnore]
            public string LaunchableText => CanLaunch ? "Yes" : "No";

            [JsonIgnore]
            public ImageSource? Icon
            {
                get => _icon;
                set
                {
                    if (ReferenceEquals(_icon, value))
                        return;
                    _icon = value;
                    PropertyChanged?.Invoke(this, s_iconChanged);
                }
            }

            public event PropertyChangedEventHandler? PropertyChanged;
        }

        private sealed class AppSection
        {
            public string Name { get; set; } = "";
            public ObservableCollection<AppEntry> Apps { get; set; } = new();

            public override string ToString() => Name;
        }

        // Serialization DTOs (flat, no circular refs)
        private sealed class SavedState
        {
            public bool AlwaysAdmin { get; set; }
            public List<SavedSection> Sections { get; set; } = new();
            public Dictionary<string, string> DefinitionOverrides { get; set; } = new();
            public List<string> HiddenTypes { get; set; } = new() { "Shortcut" };
        }

        private sealed class SavedSection
        {
            public string Name { get; set; } = "";
            public List<SavedApp> Apps { get; set; } = new();
        }

        private sealed class SavedApp
        {
            public string Name { get; set; } = "";
            public string LaunchPath { get; set; } = "";
            public string SourceType { get; set; } = "";
        }
    }
}
