using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TDM.Services;
using TDM.Tabs.AppMgr;

namespace TDM
{
    public partial class MainWindow : Window
    {
        private bool _historyUiUpdating;

        // Navigation state: main tab + sub-tab (-1 = none)
        private record struct NavState(int MainTab, int SubTab);

        private readonly Stack<NavState> _navBack = new();
        private readonly Stack<NavState> _navForward = new();
        private bool _navSuppressRecord;

        // Cached reference to AppMgrTab for sub-tab navigation
        private AppMgrTab? _appMgrTab;
        private const int AppMgrMainIndex = 3; // "Application Launcher" tab index

        public MainWindow()
        {
            InitializeComponent();

            // Pre-warm Process.GetProcessesByName — first call is slow (~500ms-1s)
            // due to performance counter init; run at app startup so it's ready
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    Process.GetProcessesByName("_warmup");
                }
                catch { }
            });
        }

        private NavState CaptureState()
        {
            int sub = -1;
            if (MainTabs.SelectedIndex == AppMgrMainIndex && _appMgrTab != null)
                sub = _appMgrTab.SubTabIndex;
            return new NavState(MainTabs.SelectedIndex, sub);
        }

        private void RestoreState(NavState state)
        {
            _navSuppressRecord = true;
            MainTabs.SelectedIndex = state.MainTab;
            if (state.MainTab == AppMgrMainIndex && _appMgrTab != null && state.SubTab >= 0)
            {
                _appMgrTab.SubTabIndex = state.SubTab;
                _lastAppSubTab = state.SubTab;
            }
            _navSuppressRecord = false;
            UpdateBorderAccent();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            ActionHistoryService.HistoryChanged += OnActionHistoryChanged;
            NotificationService.NotificationChanged += OnNotificationChanged;

            SystemMonitorService.EnsureStarted();
            SystemMonitorService.Updated += OnSelfUsageUpdated;

            MainTabs.SelectionChanged += MainTabs_SelectionChanged;

            // Find AppMgrTab and subscribe to sub-tab changes
            if (
                MainTabs.Items[AppMgrMainIndex] is TabItem appTab
                && appTab.Content is AppMgrTab amt
            )
            {
                _appMgrTab = amt;
                _lastAppSubTab = amt.SubTabIndex;
                _appMgrTab.SubTabChanged += OnAppMgrSubTabChanged;
            }

            RefreshActionPreview();
            RefreshNotifications();
            EnsureElevationNotification();
            UpdateBorderAccent();
        }

        private void Window_Closed(object? sender, EventArgs e)
        {
            ActionHistoryService.HistoryChanged -= OnActionHistoryChanged;
            NotificationService.NotificationChanged -= OnNotificationChanged;
            SystemMonitorService.Updated -= OnSelfUsageUpdated;
            if (_appMgrTab != null)
                _appMgrTab.SubTabChanged -= OnAppMgrSubTabChanged;
        }

        // ── Navigation history ──────────────────────────────────────────────
        private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // SelectionChanged is a bubbling routed event; ignore child-control changes.
            if (
                _navSuppressRecord
                || sender != MainTabs
                || !ReferenceEquals(e.OriginalSource, MainTabs)
            )
                return;

            UpdateBorderAccent();

            // Entering File Explorer tab should behave like pressing Load.
            if (
                MainTabs.SelectedIndex == 1
                && MainTabs.Items[1] is TabItem feTab
                && feTab.Content is Tabs.FileExplorer.FileExplorerTab fe
            )
            {
                fe.LoadCurrentPathFromBox();
            }

            if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is TabItem oldTab)
            {
                var oldIdx = MainTabs.Items.IndexOf(oldTab);
                if (oldIdx >= 0)
                {
                    int sub = -1;
                    if (oldIdx == AppMgrMainIndex && _appMgrTab != null)
                        sub = _appMgrTab.SubTabIndex;
                    _navBack.Push(new NavState(oldIdx, sub));
                    _navForward.Clear();
                }
            }
        }

        private void OnAppMgrSubTabChanged(object? sender, EventArgs e)
        {
            if (
                _navSuppressRecord
                || MainTabs.SelectedIndex != AppMgrMainIndex
                || _appMgrTab == null
            )
                return;

            var newSub = _appMgrTab.SubTabIndex;
            if (newSub == _lastAppSubTab)
                return;

            _navBack.Push(new NavState(AppMgrMainIndex, _lastAppSubTab));
            _navForward.Clear();
            _lastAppSubTab = newSub;
        }

        private int _lastAppSubTab;

        protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseDown(e);

            if (e.ChangedButton == MouseButton.XButton1)
            {
                // If File Explorer is active, try directory back first
                if (
                    MainTabs.SelectedIndex == 1
                    && MainTabs.Items[1] is TabItem feTab
                    && feTab.Content is Tabs.FileExplorer.FileExplorerTab fe
                )
                {
                    fe.NavigateBack();
                    e.Handled = true;
                    return;
                }
                NavigateBack();
                e.Handled = true;
            }
            else if (e.ChangedButton == MouseButton.XButton2)
            {
                // If File Explorer is active, try directory forward first
                if (
                    MainTabs.SelectedIndex == 1
                    && MainTabs.Items[1] is TabItem feTab2
                    && feTab2.Content is Tabs.FileExplorer.FileExplorerTab fe2
                )
                {
                    fe2.NavigateForward();
                    e.Handled = true;
                    return;
                }
                NavigateForward();
                e.Handled = true;
            }
        }

        private void NavigateBack()
        {
            if (_navBack.Count == 0)
                return;

            var current = CaptureState();
            var target = _navBack.Pop();

            _navForward.Push(current);
            RestoreState(target);
        }

        private void NavigateForward()
        {
            if (_navForward.Count == 0)
                return;

            var current = CaptureState();
            var target = _navForward.Pop();

            _navBack.Push(current);
            RestoreState(target);
        }

        // ── Animated rainbow border ──────────────────────────────
        private System.Windows.Threading.DispatcherTimer? _rainbowTimer;
        private double _rainbowPhase;

        private void UpdateBorderAccent()
        {
            // Start the rainbow animation timer if not already running
            if (_rainbowTimer == null)
            {
                _rainbowTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(30),
                };
                _rainbowTimer.Tick += (_, _) =>
                {
                    _rainbowPhase += 0.005;
                    if (_rainbowPhase > 1.0)
                        _rainbowPhase -= 1.0;
                    UpdateRainbowGradient();
                };
                _rainbowTimer.Start();
            }
        }

        private void UpdateRainbowGradient()
        {
            if (RainbowBorderBrush == null)
                return;
            // Two rainbows: double the angular frequency
            var angle = _rainbowPhase * 720.0; // 2x 360deg
            var rad = angle * Math.PI / 180.0;
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            RainbowBorderBrush.StartPoint = new Point(0.5 - cos * 0.5, 0.5 - sin * 0.5);
            RainbowBorderBrush.EndPoint = new Point(0.5 + cos * 0.5, 0.5 + sin * 0.5);
        }

        // ── Cross-tab navigation API ─────────────────────────────
        public void NavigateToFileExplorer(string path)
        {
            MainTabs.SelectedIndex = 1; // File Explorer
            if (
                MainTabs.Items[1] is TabItem tab
                && tab.Content is Tabs.FileExplorer.FileExplorerTab fe
            )
                fe.NavigateTo(path);
        }

        public void NavigateToProcessMgr(string processName)
        {
            MainTabs.SelectedIndex = 2; // Process Manager
            if (MainTabs.Items[2] is TabItem tab && tab.Content is Tabs.ProcessMgr.ProcessMgrTab pm)
                pm.SelectProcess(processName);
        }

        public bool NavigateToTab(string header)
        {
            if (string.IsNullOrWhiteSpace(header))
                return false;

            foreach (var item in MainTabs.Items)
            {
                if (item is not TabItem tabItem)
                    continue;

                var tabHeader = tabItem.Header?.ToString();
                if (string.Equals(tabHeader, header, StringComparison.OrdinalIgnoreCase))
                {
                    MainTabs.SelectedItem = tabItem;
                    return true;
                }
            }

            return false;
        }

        private void EnsureElevationNotification()
        {
            var isElevated = false;
            try
            {
                isElevated = ElevationService.IsElevated();
            }
            catch
            {
                // If elevation check fails, assume not elevated and show notification anyway
                isElevated = false;
            }

            if (!isElevated)
            {
                NotificationService.AddOrUpdate(
                    new Notification
                    {
                        Key = "session-elevate",
                        Title = "Elevate",
                        Description = "Click this notification to elevate this session.",
                        ActionText = "Elevate now",
                        Action = ElevateSession,
                    }
                );
            }
            else
            {
                NotificationService.Remove("session-elevate");
            }
        }

        private void OnActionHistoryChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(RefreshActionPreview);
                return;
            }
            RefreshActionPreview();
        }

        private void RefreshActionPreview()
        {
            var items = ActionHistoryService.GetSnapshot().ToList();

            _historyUiUpdating = true;
            try
            {
                if (items.Count == 0)
                {
                    ActionListBox.ItemsSource = new[] { "No actions yet" };
                    ActionListBox.SelectedIndex = 0;
                    ActionListBox.IsEnabled = false;
                    return;
                }

                ActionListBox.IsEnabled = true;
                ActionListBox.ItemsSource = items;
                ActionListBox.SelectedIndex = items.Count - 1;
                ActionListBox.ScrollIntoView(items[items.Count - 1]);
            }
            finally
            {
                _historyUiUpdating = false;
            }

            UpdateActionsMenuState();
        }

        private void UpdateActionsMenuState()
        {
            var canUndo = ActionHistoryService.CanUndo;
            var canRedo = ActionHistoryService.CanRedo;
            var enabledBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0xF3, 0xFF));
            var disabledBrush = new SolidColorBrush(Color.FromRgb(0x50, 0x68, 0x80));

            ActionsUndoBtn.IsEnabled = canUndo;
            ActionsUndoBtn.Foreground = canUndo ? enabledBrush : disabledBrush;

            ActionsRedoBtn.IsEnabled = canRedo;
            ActionsRedoBtn.Foreground = canRedo ? enabledBrush : disabledBrush;

            CtxUndoBtn.IsEnabled = canUndo;
            CtxUndoBtn.Foreground = canUndo ? enabledBrush : disabledBrush;

            CtxRedoBtn.IsEnabled = canRedo;
            CtxRedoBtn.Foreground = canRedo ? enabledBrush : disabledBrush;
        }

        private void OnSelfUsageUpdated()
        {
            var self = SystemMonitorService.SelfUsage;
            TitleCpuText.Text = $"{self.CpuPercent:F1}%";
            TitleRamText.Text = $"{self.RamMB:F0} MB";

            var uptime = SystemMonitorService.SystemUsage.Uptime;
            TitleUptimeText.Text = SystemMonitorService.FormatUptime(uptime);
            var uptimeColor =
                uptime.TotalHours >= 72 ? "#FF6B6B"
                : uptime.TotalHours >= 12 ? "#FFB347"
                : "#4CC2FF";
            TitleUptimeText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)
                    System.Windows.Media.ColorConverter.ConvertFromString(uptimeColor)
            );
        }

        private void OnNotificationChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(RefreshNotifications);
                return;
            }
            RefreshNotifications();
        }

        private void RefreshNotifications()
        {
            var notifications = NotificationService.GetNotifications();
            NotificationBadgeText.Text =
                notifications.Count > 99 ? "99+" : notifications.Count.ToString();
            NotificationBadge.Visibility =
                notifications.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static void ElevateSession()
        {
            try
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    MessageBox.Show(
                        "Could not determine application path.",
                        "Elevation Failed",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error
                    );
                    return;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = true,
                    Verb = "runas",
                };

                var proc = Process.Start(psi);
                if (proc != null)
                {
                    Application.Current.Shutdown();
                }
                else
                {
                    MessageBox.Show(
                        "Failed to start elevated process. Try again?",
                        "Elevation Failed",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error
                    );
                }
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // User cancelled the UAC prompt
                MessageBox.Show(
                    "Elevation cancelled by user.",
                    "Cancelled",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information
                );
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Elevation failed: {ex.Message}\n\nTry again?",
                    "Elevation Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error
                );
            }
        }

        private void NotificationBellButton_Click(object sender, RoutedEventArgs e)
        {
            UpdateNotificationListBox();
            NotificationPopup.IsOpen = true;
        }

        private void UpdateNotificationListBox()
        {
            var notifications = NotificationService.GetNotifications();

            if (notifications.Count == 0)
            {
                NotificationListBox.Items.Clear();
                NotificationListBox.Items.Add(
                    new TextBlock
                    {
                        Text = "No notifications",
                        Foreground = new SolidColorBrush(
                            (Color)ColorConverter.ConvertFromString("#5A7080")
                        ),
                        FontSize = 12,
                        TextAlignment = TextAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Padding = new Thickness(8, 12, 8, 12),
                    }
                );
                return;
            }

            NotificationListBox.Items.Clear();

            foreach (var note in notifications)
            {
                var card = new Border
                {
                    Background = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#1E2530")
                    ),
                    BorderBrush = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#2A3A4E")
                    ),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(0, 0, 0, 6),
                };

                var container = new StackPanel { Orientation = Orientation.Vertical };

                var titleBlock = new TextBlock
                {
                    Text = note.Title,
                    Foreground = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#EAF3FF")
                    ),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 13,
                };
                container.Children.Add(titleBlock);

                var descBlock = new TextBlock
                {
                    Text = note.Description,
                    Foreground = new SolidColorBrush(
                        (Color)ColorConverter.ConvertFromString("#8CA0B8")
                    ),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 0),
                };
                container.Children.Add(descBlock);

                var noteKey = note.Key;
                void ExecuteNotificationAction(Action? action)
                {
                    action?.Invoke();
                    // Don't remove session-elevate notification - let it stay until actually elevated
                    if (noteKey != "session-elevate")
                    {
                        NotificationService.Remove(noteKey);
                    }
                    NotificationPopup.IsOpen = false;
                }

                var hasPrimaryAction = !string.IsNullOrWhiteSpace(note.ActionText);
                var hasSecondaryAction =
                    !string.IsNullOrWhiteSpace(note.SecondaryActionText)
                    && note.SecondaryAction != null;

                if (hasPrimaryAction || hasSecondaryAction)
                {
                    var actionsRow = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Margin = new Thickness(0, 8, 0, 0),
                    };

                    if (hasPrimaryAction)
                    {
                        var actionBlock = new TextBlock
                        {
                            Text = note.ActionText,
                            Foreground = new SolidColorBrush(
                                (Color)ColorConverter.ConvertFromString("#4CC2FF")
                            ),
                            FontSize = 11,
                            FontWeight = FontWeights.Medium,
                            Cursor = Cursors.Hand,
                        };

                        actionBlock.MouseLeftButtonUp += (_, __) =>
                            ExecuteNotificationAction(note.Action);
                        actionsRow.Children.Add(actionBlock);
                    }

                    if (hasSecondaryAction)
                    {
                        if (hasPrimaryAction)
                        {
                            actionsRow.Children.Add(
                                new TextBlock
                                {
                                    Text = "  •  ",
                                    Foreground = new SolidColorBrush(
                                        (Color)ColorConverter.ConvertFromString("#6E839B")
                                    ),
                                    FontSize = 11,
                                }
                            );
                        }

                        var secondaryActionBlock = new TextBlock
                        {
                            Text = note.SecondaryActionText,
                            Foreground = new SolidColorBrush(
                                (Color)ColorConverter.ConvertFromString("#7AC09D")
                            ),
                            FontSize = 11,
                            FontWeight = FontWeights.Medium,
                            Cursor = Cursors.Hand,
                        };

                        secondaryActionBlock.MouseLeftButtonUp += (_, __) =>
                            ExecuteNotificationAction(note.SecondaryAction);
                        actionsRow.Children.Add(secondaryActionBlock);
                    }

                    container.Children.Add(actionsRow);
                }

                card.Child = container;
                NotificationListBox.Items.Add(card);
            }
        }

        private void ActionListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_historyUiUpdating)
                return;
        }

        private void ActionsMenuButton_Click(object sender, RoutedEventArgs e)
        {
            UpdateActionsMenuState();
            ActionsPopup.IsOpen = true;
        }

        private void ActionsUndo_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var record = ActionHistoryService.UndoLast();
                if (record == null)
                    ActionHistoryService.Log("Nothing to undo");
                else
                    ActionHistoryService.Log($"Undid: {record.Text}");
            }
            catch (Exception ex)
            {
                ActionHistoryService.Log($"Undo failed: {ex.Message}");
            }
            ActionsPopup.IsOpen = false;
        }

        private void ActionsRedo_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var record = ActionHistoryService.RedoLast();
                if (record == null)
                    ActionHistoryService.Log("Nothing to redo");
                else
                    ActionHistoryService.Log($"Redid: {record.Text}");
            }
            catch (Exception ex)
            {
                ActionHistoryService.Log($"Redo failed: {ex.Message}");
            }
            ActionsPopup.IsOpen = false;
        }

        private void ActionListBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            e.Handled = true;

            if (ActionListBox.Items.Count == 0)
                return;

            var idx = ActionListBox.SelectedIndex;
            if (idx < 0)
                idx = ActionListBox.Items.Count - 1;

            idx += e.Delta < 0 ? 1 : -1;
            idx = Math.Max(0, Math.Min(ActionListBox.Items.Count - 1, idx));

            ActionListBox.SelectedIndex = idx;
            ActionListBox.ScrollIntoView(ActionListBox.Items[idx]);
        }

        private void ViewAllActions_Click(object sender, RoutedEventArgs e)
        {
            var accentBrush = new SolidColorBrush(Color.FromRgb(0x4C, 0xC2, 0xFF));
            var textBrush = new SolidColorBrush(Color.FromRgb(0x7A, 0x9D, 0xC0));
            var dimBrush = new SolidColorBrush(Color.FromRgb(0x50, 0x68, 0x80));
            var bgBrush = new SolidColorBrush(Color.FromRgb(0x13, 0x18, 0x20));
            var surfaceBrush = new SolidColorBrush(Color.FromRgb(0x1A, 0x1F, 0x28));
            var borderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x3D, 0x50));

            var viewer = new Window
            {
                Title = "Action History",
                Owner = this,
                Width = 680,
                Height = 480,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
            };

            // Outer border with rounded corners + drop shadow
            var outerBorder = new Border
            {
                Background = bgBrush,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 32,
                    Opacity = 0.6,
                    ShadowDepth = 8,
                },
            };

            var rootGrid = new Grid();
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) }); // Title bar
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Info
            rootGrid.RowDefinitions.Add(
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }
            ); // List
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Bottom

            // ── Custom title bar ──
            var titleBar = new Border
            {
                Background = surfaceBrush,
                CornerRadius = new CornerRadius(12, 12, 0, 0),
                Padding = new Thickness(16, 0, 8, 0),
            };
            titleBar.MouseLeftButtonDown += (_, args) =>
            {
                if (args.ClickCount == 1)
                    viewer.DragMove();
            };

            var titleGrid = new Grid();
            titleGrid.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
            );
            titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titlePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            // Clock icon
            titlePanel.Children.Add(
                new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(
                        "M12 2C6.48 2 2 6.48 2 12s4.48 10 10 10 10-4.48 10-10S17.52 2 12 2zm0 18c-4.41 0-8-3.59-8-8s3.59-8 8-8 8 3.59 8 8-3.59 8-8 8zm.5-13H11v6l5.25 3.15.75-1.23-4.5-2.67V7z"
                    ),
                    Fill = accentBrush,
                    Stretch = Stretch.Uniform,
                    Width = 16,
                    Height = 16,
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                }
            );

            titlePanel.Children.Add(
                new TextBlock
                {
                    Text = "Action History",
                    Foreground = Brushes.White,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                }
            );

            Grid.SetColumn(titlePanel, 0);
            titleGrid.Children.Add(titlePanel);

            // Close button
            var closeX = new Button
            {
                Width = 32,
                Height = 28,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
            };
            closeX.Template = (ControlTemplate)
                System.Windows.Markup.XamlReader.Parse(
                    @"<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                         xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                         TargetType='Button'>
                    <Border x:Name='Root' Background='Transparent' CornerRadius='6'>
                        <Path Data='M4,4 L12,12 M12,4 L4,12'
                              Stroke='#7A9DC0' StrokeThickness='1.5'
                              StrokeStartLineCap='Round' StrokeEndLineCap='Round'
                              HorizontalAlignment='Center' VerticalAlignment='Center'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='Root' Property='Background' Value='#C42B1C'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>"
                );
            closeX.Click += (_, __) => viewer.Close();
            Grid.SetColumn(closeX, 1);
            titleGrid.Children.Add(closeX);

            titleBar.Child = titleGrid;
            Grid.SetRow(titleBar, 0);
            rootGrid.Children.Add(titleBar);

            // ── Info bar ──
            var infoBar = new Border { Padding = new Thickness(16, 10, 16, 10) };
            var infoPanel = new StackPanel { Orientation = Orientation.Horizontal };
            var infoText = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = dimBrush,
                FontSize = 12,
            };
            var changeBtn = new Button
            {
                Content = "Settings →",
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                Foreground = accentBrush,
                Cursor = Cursors.Hand,
                Padding = new Thickness(4, 0, 0, 0),
                Margin = new Thickness(4, 0, 0, 0),
                FontSize = 12,
            };
            infoPanel.Children.Add(infoText);
            infoPanel.Children.Add(changeBtn);
            infoBar.Child = infoPanel;
            Grid.SetRow(infoBar, 1);
            rootGrid.Children.Add(infoBar);

            // ── Action list ──
            var listBorder = new Border
            {
                Background = surfaceBrush,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Margin = new Thickness(16, 0, 16, 0),
            };

            var list = new ListBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = textBrush,
                FontSize = 12,
                FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
                Padding = new Thickness(4),
                ItemContainerStyle = (Style)FindResource("ActionListItemStyle"),
            };
            listBorder.Child = list;
            Grid.SetRow(listBorder, 2);
            rootGrid.Children.Add(listBorder);

            // ── Bottom bar ──
            var bottomBar = new Border { Padding = new Thickness(16, 12, 16, 14) };
            var bottomGrid = new Grid();
            bottomGrid.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
            );
            bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var settingsPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            settingsPanel.Children.Add(
                new TextBlock
                {
                    Text = "Keep last",
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = dimBrush,
                    FontSize = 12,
                    Margin = new Thickness(0, 0, 8, 0),
                }
            );

            var limitBox = new TextBox
            {
                Width = 56,
                Height = 28,
                Text = ActionHistoryService.MaxItems.ToString(),
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Background = surfaceBrush,
                Foreground = textBrush,
                BorderBrush = borderBrush,
                CaretBrush = Brushes.White,
                FontSize = 12,
            };

            settingsPanel.Children.Add(limitBox);
            settingsPanel.Children.Add(
                new TextBlock
                {
                    Text = "actions",
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = dimBrush,
                    FontSize = 12,
                    Margin = new Thickness(8, 0, 0, 0),
                }
            );

            Grid.SetColumn(settingsPanel, 0);
            bottomGrid.Children.Add(settingsPanel);

            var btnPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
            };

            var applyBtn = MakeDialogButton("Apply", accentBrush);
            var clearBtn = MakeDialogButton("Clear All", dimBrush);
            var closeBtn = MakeDialogButton("Close", textBrush);

            btnPanel.Children.Add(applyBtn);
            btnPanel.Children.Add(clearBtn);
            btnPanel.Children.Add(closeBtn);

            Grid.SetColumn(btnPanel, 1);
            bottomGrid.Children.Add(btnPanel);

            bottomBar.Child = bottomGrid;
            Grid.SetRow(bottomBar, 3);
            rootGrid.Children.Add(bottomBar);

            outerBorder.Child = rootGrid;
            viewer.Content = outerBorder;

            void RefreshViewer()
            {
                var snapshot = ActionHistoryService.GetSnapshot().ToList();
                list.ItemsSource = snapshot;

                if (snapshot.Count > 0)
                    list.ScrollIntoView(snapshot[snapshot.Count - 1]);

                if (ActionHistoryService.DroppedCount > 0)
                {
                    infoText.Text = $"Some older actions were dropped. {snapshot.Count} remaining.";
                    changeBtn.Visibility = Visibility.Visible;
                }
                else
                {
                    infoText.Text =
                        $"Showing up to {ActionHistoryService.MaxItems} actions (session only).";
                    changeBtn.Visibility = Visibility.Collapsed;
                }
            }

            applyBtn.Click += (_, __) =>
            {
                if (!int.TryParse(limitBox.Text, out var n) || n < 1 || n > 500)
                {
                    MessageBox.Show(
                        "Enter a number from 1 to 500.",
                        "Invalid value",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning
                    );
                    return;
                }

                ActionHistoryService.SetMaxItems(n);
                limitBox.Text = ActionHistoryService.MaxItems.ToString();
                RefreshViewer();
            };

            clearBtn.Click += (_, __) =>
            {
                ActionHistoryService.Clear();
                RefreshViewer();
            };

            changeBtn.Click += (_, __) =>
            {
                var settingsTab = MainTabs
                    .Items.OfType<TabItem>()
                    .FirstOrDefault(t =>
                        string.Equals(
                            t.Header?.ToString(),
                            "Settings",
                            StringComparison.OrdinalIgnoreCase
                        )
                    );

                if (settingsTab != null)
                    MainTabs.SelectedItem = settingsTab;

                viewer.Close();
            };

            closeBtn.Click += (_, __) => viewer.Close();

            RefreshViewer();
            viewer.ShowDialog();
        }

        private static Button MakeDialogButton(string text, Brush foreground)
        {
            var btn = new Button
            {
                Content = text,
                Height = 28,
                Padding = new Thickness(14, 4, 14, 4),
                Margin = new Thickness(6, 0, 0, 0),
                FontSize = 12,
                Foreground = foreground,
                Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x25, 0x35)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x3D, 0x50)),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
            };
            return btn;
        }

        private static T? FindAncestor<T>(DependencyObject current)
            where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T hit)
                    return hit;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject dep)
            {
                if (
                    FindAncestor<ButtonBase>(dep) != null
                    || FindAncestor<ListBox>(dep) != null
                    || FindAncestor<ComboBox>(dep) != null
                    || FindAncestor<TextBox>(dep) != null
                )
                    return;
            }

            if (e.ClickCount == 2)
            {
                ToggleMaxRestore();
                return;
            }

            try
            {
                DragMove();
            }
            catch { }
        }

        private void Minimize_Click(object sender, RoutedEventArgs e)
        {
            ActionHistoryService.Log("Window minimized");
            WindowState = WindowState.Minimized;
        }

        private void MaxRestore_Click(object sender, RoutedEventArgs e)
        {
            ToggleMaxRestore();
            ActionHistoryService.Log(
                WindowState == WindowState.Maximized ? "Window maximized" : "Window restored"
            );
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            ActionHistoryService.Log("Window closed");
            Close();
        }

        private void ToggleMaxRestore()
        {
            WindowState =
                WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
    }
}
