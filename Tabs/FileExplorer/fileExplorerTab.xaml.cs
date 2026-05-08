using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TDM.Models;
using TDM.Services;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace TDM.Tabs.FileExplorer
{
    public partial class FileExplorerTab : UserControl
    {
        // Icon cache: keyed by extension (files) or full path (folders)
        private static readonly ConcurrentDictionary<string, BitmapSource?> _iconCache = new(
            StringComparer.OrdinalIgnoreCase
        );
        private CancellationTokenSource? _loadCts;

        // Directory history for back/forward
        private readonly Stack<string> _dirBack = new();
        private readonly Stack<string> _dirForward = new();
        private string _currentDir = "";
        private bool _suppressHistory;
        private List<FileItemRow> _allItems = new();
        private DispatcherTimer? _searchDebounce;
        private readonly Dictionary<string, string> _lastSelectionByDirectory =
            new(StringComparer.OrdinalIgnoreCase);
        private string? _pendingRestoreSelectionName;

        private ContextMenu? _activeContextMenu;

        private string _typeBuffer = "";
        private DateTime _typeBufferLast = DateTime.MinValue;

        private bool _ctrlActivatedByCurrentHold;
        private bool _shiftActivatedByCurrentHold;

        public FileExplorerTab()
        {
            InitializeComponent();
            PathBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            LoadDirectory(PathBox.Text);
        }

        /// <summary>
        /// Navigate the file explorer to the given directory path.
        /// </summary>
        public void NavigateTo(string directoryPath)
        {
            if (!string.IsNullOrWhiteSpace(directoryPath) && Directory.Exists(directoryPath))
                LoadDirectory(directoryPath);
        }

        /// <summary>
        /// Reload using the path currently shown in the path box (same behavior as clicking Load).
        /// </summary>
        public void LoadCurrentPathFromBox()
        {
            LoadDirectory(PathBox.Text.Trim());
        }

        /// <summary>Navigate back in directory history. Returns true if navigated.</summary>
        public bool NavigateBack()
        {
            if (_dirBack.Count == 0)
                return false;
            _dirForward.Push(_currentDir);
            _suppressHistory = true;
            LoadDirectory(_dirBack.Pop());
            _suppressHistory = false;
            return true;
        }

        /// <summary>Navigate forward in directory history. Returns true if navigated.</summary>
        public bool NavigateForward()
        {
            if (_dirForward.Count == 0)
                return false;
            _dirBack.Push(_currentDir);
            _suppressHistory = true;
            LoadDirectory(_dirForward.Pop());
            _suppressHistory = false;
            return true;
        }

        private void LoadPath_Click(object sender, RoutedEventArgs e) =>
            LoadDirectory(PathBox.Text.Trim());

        private void ClearPath_Click(object sender, RoutedEventArgs e)
        {
            PathBox.Clear();
            PathBox.Focus();
        }

        private void PathBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (PathClearBtn != null)
                PathClearBtn.Visibility = string.IsNullOrEmpty(PathBox.Text)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
        }

        private void UpPath_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var parent = Directory.GetParent(PathBox.Text.Trim());
                if (parent == null)
                {
                    StatusText.Text = "Already at root.";
                    return;
                }

                LoadDirectory(parent.FullName);
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Path error: {ex.Message}";
            }
        }

        private void NewFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var current = PathBox.Text.Trim();
                if (!Directory.Exists(current))
                {
                    StatusText.Text = "Current path does not exist.";
                    return;
                }

                var baseName = "New Folder";
                var newDir = Path.Combine(current, baseName);
                var i = 1;
                while (Directory.Exists(newDir))
                {
                    newDir = Path.Combine(current, $"{baseName} ({i++})");
                }

                Directory.CreateDirectory(newDir);
                LoadDirectory(current);
                StatusText.Text = $"Created: {Path.GetFileName(newDir)}";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Create folder failed: {ex.Message}";
            }
        }

        private void DeleteSelected_Click(object sender, RoutedEventArgs e)
        {
            if (FileListView.SelectedItem is not FileItemRow item)
            {
                StatusText.Text = "No item selected.";
                return;
            }

            var confirm = MessageBox.Show(
                $"Delete '{item.Name}'?",
                "Confirm Delete",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning
            );
            if (confirm != MessageBoxResult.Yes)
                return;

            try
            {
                if (item.IsDirectory)
                    Directory.Delete(item.FullPath, true);
                else
                    File.Delete(item.FullPath);

                LoadDirectory(PathBox.Text.Trim());
                StatusText.Text = $"Deleted: {item.Name}";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Delete failed: {ex.Message}";
            }
        }

        private void FileListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (FileListView.SelectedItem is not FileItemRow item)
                return;

            try
            {
                if (item.IsDirectory)
                {
                    LoadDirectory(item.FullPath);
                }
                else
                {
                    Process.Start(
                        new ProcessStartInfo { FileName = item.FullPath, UseShellExecute = true }
                    );
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Open failed: {ex.Message}";
            }
        }

        // ── Sticky modifier keys ─────────────────────────────────────────
        private bool _stickyCtrl;
        private bool _stickyShift;
        private bool _ctrlPhysicallyDown;
        private bool _shiftPhysicallyDown;
        private bool _otherKeyDuringCtrl;
        private bool _otherKeyDuringShift;

        // Hold timers for 350ms activation
        private DispatcherTimer? _ctrlHoldTimer;
        private DispatcherTimer? _shiftHoldTimer;

        private void StartCtrlHold()
        {
            _ctrlHoldTimer?.Stop();
            _ctrlHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _ctrlHoldTimer.Tick += (_, _) =>
            {
                _ctrlHoldTimer.Stop();
                if (_ctrlPhysicallyDown && !_stickyCtrl)
                {
                    _stickyCtrl = true;
                    _ctrlActivatedByCurrentHold = true;
                    StickyCtrlBadge.Visibility = Visibility.Visible;
                    StatusText.Text = "Sticky CTRL: ON — tap Ctrl to release";
                    HideStickyCircle();
                }
            };
            _ctrlHoldTimer.Start();
            ShowStickyCircle("#6BA3FF");
        }

        private void StartShiftHold()
        {
            _shiftHoldTimer?.Stop();
            _shiftHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _shiftHoldTimer.Tick += (_, _) =>
            {
                _shiftHoldTimer.Stop();
                if (_shiftPhysicallyDown && !_stickyShift)
                {
                    _stickyShift = true;
                    _shiftActivatedByCurrentHold = true;
                    StickyShiftBadge.Visibility = Visibility.Visible;
                    StatusText.Text = "Sticky SHIFT: ON — tap Shift to release";
                    HideStickyCircle();
                }
            };
            _shiftHoldTimer.Start();
            ShowStickyCircle("#FFB347");
        }

        private void ShowStickyCircle(string colorHex)
        {
            var color = (Color)ColorConverter.ConvertFromString(colorHex);
            var item = GetFocusedOrSelectedContainer();
            if (item == null)
                return;

            var host = FindChild<Grid>(item, "StickyCircleHost");
            var arc = FindChild<Ellipse>(item, "StickyCircleArc");
            if (host == null || arc == null)
                return;

            host.Opacity = 1;
            arc.Stroke = new SolidColorBrush(color);

            // Animate StrokeDashOffset to sweep the circle over 350ms
            // Circumference ≈ π * 14 ≈ 44.  DashArray = "11,33" → quarter filled.
            // Animate from "0,100" → "11,33" via DashOffset
            arc.StrokeDashArray = new DoubleCollection { 0, 100 };
            var dashAnim = new System.Windows.Media.Animation.DoubleAnimation(
                100,
                0,
                TimeSpan.FromMilliseconds(350)
            );
            // We animate by changing the first dash from 0 to full
            // Simpler: just animate Opacity on the arc from 0→1 and use a full stroke
            arc.StrokeDashArray = new DoubleCollection { 11, 33 };
            arc.StrokeDashOffset = 11;
            var offsetAnim = new System.Windows.Media.Animation.DoubleAnimation(
                11,
                0,
                TimeSpan.FromMilliseconds(350)
            );
            arc.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty, offsetAnim);
        }

        private void HideStickyCircle()
        {
            for (int i = 0; i < FileListView.Items.Count; i++)
            {
                if (FileListView.ItemContainerGenerator.ContainerFromIndex(i) is ListViewItem lvi)
                {
                    var host = FindChild<Grid>(lvi, "StickyCircleHost");
                    if (host != null && host.Opacity > 0)
                    {
                        host.Opacity = 0;
                        var arc = FindChild<Ellipse>(lvi, "StickyCircleArc");
                        arc?.BeginAnimation(
                            System.Windows.Shapes.Shape.StrokeDashOffsetProperty,
                            null
                        );
                    }
                }
            }
        }

        private ListViewItem? GetFocusedOrSelectedContainer()
        {
            if (Keyboard.FocusedElement is ListViewItem focused)
                return focused;
            if (FileListView.SelectedItem != null)
                return FileListView.ItemContainerGenerator.ContainerFromItem(
                        FileListView.SelectedItem
                    ) as ListViewItem;
            return null;
        }

        private static T? FindChild<T>(DependencyObject parent, string name)
            where T : FrameworkElement
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T fe && fe.Name == name)
                    return fe;
                var result = FindChild<T>(child, name);
                if (result != null)
                    return result;
            }
            return null;
        }

        private void DeactivateStickyCtrl()
        {
            _stickyCtrl = false;
            StickyCtrlBadge.Visibility = Visibility.Collapsed;
            StatusText.Text = "Sticky CTRL: OFF";
        }

        private void DeactivateStickyShift()
        {
            _stickyShift = false;
            StickyShiftBadge.Visibility = Visibility.Collapsed;
            StatusText.Text = "Sticky SHIFT: OFF";
        }

        private bool IsCtrlActive =>
            _stickyCtrl || Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl);
        private bool IsShiftActive =>
            _stickyShift || Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift);

        // ── Keyboard navigation ──────────────────────────────────────────
        private void FileListView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            try
            {
            // Handle file explorer navigation/menu keys here; let ListView handle others.
            if (
                e.Key != Key.Enter
                && e.Key != Key.Back
                && e.Key != Key.Left
                && e.Key != Key.Right
                && e.Key != Key.Up
                && e.Key != Key.Down
                && e.Key != Key.Space
                && e.Key != Key.LeftCtrl
                && e.Key != Key.RightCtrl
                && e.Key != Key.LeftShift
                && e.Key != Key.RightShift
            )
                return;

            // Track physical modifier state for sticky detection
            if (e.Key == Key.LeftCtrl || e.Key == Key.RightCtrl)
            {
                if (!_ctrlPhysicallyDown)
                {
                    _ctrlPhysicallyDown = true;
                    _otherKeyDuringCtrl = false;
                    _ctrlActivatedByCurrentHold = false;
                    if (!_stickyCtrl)
                        StartCtrlHold();
                }
                return;
            }
            if (e.Key == Key.LeftShift || e.Key == Key.RightShift)
            {
                if (!_shiftPhysicallyDown)
                {
                    _shiftPhysicallyDown = true;
                    _otherKeyDuringShift = false;
                    _shiftActivatedByCurrentHold = false;
                    if (!_stickyShift)
                        StartShiftHold();
                }
                return;
            }

            // Any non-modifier key pressed while Ctrl/Shift is physically held
            if (_ctrlPhysicallyDown)
                _otherKeyDuringCtrl = true;
            if (_shiftPhysicallyDown)
                _otherKeyDuringShift = true;

            // Cancel hold timers if another key is used
            _ctrlHoldTimer?.Stop();
            _shiftHoldTimer?.Stop();
            HideStickyCircle();

            // Sticky Ctrl/Shift: Up/Down navigate but preserve/extend selection, with wrap-around
            if ((e.Key == Key.Up || e.Key == Key.Down) && (_stickyCtrl || _stickyShift))
            {
                e.Handled = true;
                if (FileListView.Items.Count == 0)
                    return;

                var curIdx = GetCurrentListIndex();
                if (curIdx < 0)
                    curIdx = e.Key == Key.Down ? 0 : FileListView.Items.Count - 1;
                else if (e.Key == Key.Up)
                    curIdx = (curIdx - 1 + FileListView.Items.Count) % FileListView.Items.Count;
                else
                    curIdx = (curIdx + 1) % FileListView.Items.Count;

                var nextItem = FileListView.Items[curIdx];
                if (_stickyShift)
                {
                    if (!FileListView.SelectedItems.Contains(nextItem))
                        FileListView.SelectedItems.Add(nextItem);
                }

                SelectAndFocusItem(curIdx, keepSelection: _stickyCtrl || _stickyShift);
                return;
            }

            // If nothing is selected, Up/Down should seed selection at list bounds.
            if ((e.Key == Key.Up || e.Key == Key.Down) && FileListView.Items.Count > 0)
            {
                var curIdx = GetCurrentListIndex();
                if (curIdx < 0)
                {
                    e.Handled = true;
                    var seedIdx = e.Key == Key.Down ? 0 : FileListView.Items.Count - 1;
                    SelectAndFocusItem(seedIdx, keepSelection: false);
                    return;
                }
            }

            switch (e.Key)
            {
                case Key.Space:
                    e.Handled = true;
                    if (_stickyCtrl)
                    {
                        // Toggle selection of focused item
                        if (GetFocusedOrSelectedItem() is FileItemRow focusedItem)
                        {
                            if (FileListView.SelectedItems.Contains(focusedItem))
                                FileListView.SelectedItems.Remove(focusedItem);
                            else
                                FileListView.SelectedItems.Add(focusedItem);
                        }
                        StatusText.Text = $"{FileListView.SelectedItems.Count} item(s) selected";
                    }
                    else
                    {
                        bool hasItem = GetFocusedOrSelectedItem() is FileItemRow;
                        OpenFileContextMenu(hasItem, positionAtItem: true);
                    }
                    break;

                case Key.Enter:
                    e.Handled = true;
                    if (GetFocusedOrSelectedItem() is FileItemRow openTarget)
                    {
                        OpenItem(openTarget);
                    }
                    break;

                case Key.Back:
                    e.Handled = true;
                    UpPath_Click(this, new RoutedEventArgs());
                    break;

                case Key.Left:
                    e.Handled = true;
                    NavigateBack();
                    break;

                case Key.Right:
                    e.Handled = true;
                    if (GetFocusedOrSelectedItem() is FileItemRow rightItem && rightItem.IsDirectory)
                        LoadDirectory(rightItem.FullPath);
                    else
                        NavigateForward();
                    break;
            }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Keyboard handler error: {ex.Message}";
            }
        }

        private void FileListView_PreviewKeyUp(object sender, KeyEventArgs e)
        {
            try
            {
            if (e.Key == Key.LeftCtrl || e.Key == Key.RightCtrl)
            {
                _ctrlPhysicallyDown = false;
                _ctrlHoldTimer?.Stop();
                HideStickyCircle();

                // Deactivate only on a tap of Ctrl while sticky was already active.
                // If sticky was activated by this same hold, keep it active on release.
                if (_stickyCtrl && !_otherKeyDuringCtrl && !_ctrlActivatedByCurrentHold)
                {
                    DeactivateStickyCtrl();
                }

                _otherKeyDuringCtrl = false;
                _ctrlActivatedByCurrentHold = false;
            }

            if (e.Key == Key.LeftShift || e.Key == Key.RightShift)
            {
                _shiftPhysicallyDown = false;
                _shiftHoldTimer?.Stop();
                HideStickyCircle();

                if (_stickyShift && !_otherKeyDuringShift && !_shiftActivatedByCurrentHold)
                {
                    DeactivateStickyShift();
                }

                _otherKeyDuringShift = false;
                _shiftActivatedByCurrentHold = false;
            }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Key-up handler error: {ex.Message}";
            }
        }

        private void FileListView_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            try
            {
            if (string.IsNullOrEmpty(e.Text) || e.Text.All(char.IsControl))
                return;

            if (_activeContextMenu?.IsOpen == true)
                return;

            HandleTypeToSelect(e.Text);
            e.Handled = true;
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Text input handler error: {ex.Message}";
            }
        }

        private void FileListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RememberCurrentSelection();
        }

        private void RememberCurrentSelection()
        {
            if (string.IsNullOrEmpty(_currentDir))
                return;

            if (FileListView.SelectedItem is FileItemRow selected)
                _lastSelectionByDirectory[_currentDir] = selected.Name;
        }

        private ListViewItem? GetFocusedListViewItem()
        {
            if (Keyboard.FocusedElement is ListViewItem focused)
                return focused;
            return null;
        }

        private int GetCurrentListIndex()
        {
            if (GetFocusedListViewItem() is ListViewItem focused)
            {
                var idx = FileListView.ItemContainerGenerator.IndexFromContainer(focused);
                if (idx >= 0)
                    return idx;
            }

            if (FileListView.SelectedItem != null)
                return FileListView.Items.IndexOf(FileListView.SelectedItem);

            return -1;
        }

        private FileItemRow? GetFocusedOrSelectedItem()
        {
            if (GetFocusedListViewItem() is ListViewItem focused)
            {
                if (FileListView.ItemContainerGenerator.ItemFromContainer(focused) is FileItemRow row)
                    return row;
            }

            return FileListView.SelectedItem as FileItemRow;
        }

        private void SelectAndFocusItem(int index, bool keepSelection)
        {
            if (index < 0 || index >= FileListView.Items.Count)
                return;

            var item = FileListView.Items[index];
            if (!keepSelection)
                FileListView.SelectedItem = item;

            FileListView.ScrollIntoView(item);
            Dispatcher.BeginInvoke(
                () =>
                {
                    if (FileListView.ItemContainerGenerator.ContainerFromIndex(index) is ListViewItem lvi)
                        lvi.Focus();
                },
                DispatcherPriority.Input
            );
        }

        private void HandleTypeToSelect(string typedText)
        {
            var now = DateTime.Now;
            if ((now - _typeBufferLast).TotalMilliseconds > 1000)
                _typeBuffer = "";

            _typeBufferLast = now;
            _typeBuffer += typedText;

            if (string.IsNullOrEmpty(_typeBuffer))
                return;

            var items = FileListView.ItemsSource as IEnumerable<FileItemRow>;
            if (items == null)
                return;

            var match = items.FirstOrDefault(f =>
                f.Name.StartsWith(_typeBuffer, StringComparison.CurrentCultureIgnoreCase)
            );

            if (match == null)
                return;

            var idx = FileListView.Items.IndexOf(match);
            if (idx >= 0)
                SelectAndFocusItem(idx, keepSelection: false);
        }

        private static List<MenuItem> GetNavigableMenuItems(ItemsControl owner)
        {
            var items = new List<MenuItem>();
            foreach (var obj in owner.Items)
            {
                if (
                    obj is MenuItem mi
                    && mi.Visibility == Visibility.Visible
                    && mi.IsEnabled
                    && mi.Focusable
                )
                    items.Add(mi);
            }
            return items;
        }

        private static void FocusFirstMenuItem(ContextMenu cm)
        {
            foreach (var obj in cm.Items)
            {
                if (
                    obj is MenuItem mi
                    && mi.Visibility == Visibility.Visible
                    && mi.IsEnabled
                    && mi.Focusable
                )
                {
                    mi.Focus();
                    return;
                }
            }
        }

        private static MenuItem? FindFocusedMenuItem(ItemsControl owner)
        {
            foreach (var obj in owner.Items)
            {
                if (obj is not MenuItem mi)
                    continue;

                if (mi.IsKeyboardFocusWithin || mi.IsHighlighted)
                    return mi;

                if (mi.HasItems)
                {
                    var nested = FindFocusedMenuItem(mi);
                    if (nested != null)
                        return nested;
                }
            }

            return null;
        }

        private void FocusMenuItem(int idx)
        {
            if (_activeContextMenu == null || !_activeContextMenu.IsOpen)
                return;

            FocusMenuItem(_activeContextMenu, idx, openSubmenu: false);
        }

        private void FocusMenuItem(ItemsControl owner, int idx, bool openSubmenu)
        {
            var items = GetNavigableMenuItems(owner);
            if (items.Count == 0)
                return;

            idx = ((idx % items.Count) + items.Count) % items.Count;
            var target = items[idx];

            if (openSubmenu && target.HasItems)
                target.IsSubmenuOpen = true;

            if (owner is MenuItem ownerMenu)
                ownerMenu.IsSubmenuOpen = true;

            if (!target.Focus())
            {
                Dispatcher.BeginInvoke(() => target.Focus(), DispatcherPriority.Input);
            }
        }

        private void ContextMenu_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not ContextMenu cm)
                return;

            if (!ReferenceEquals(_activeContextMenu, cm))
                return;

            var focused = FindFocusedMenuItem(cm);
            var owner = focused != null
                ? ItemsControl.ItemsControlFromItemContainer(focused) as ItemsControl
                : cm;
            owner ??= cm;

            if (e.Key == Key.Right)
            {
                if (focused != null && focused.HasItems)
                {
                    focused.IsSubmenuOpen = true;
                    FocusMenuItem(focused, 0, openSubmenu: false);
                    e.Handled = true;
                }
                return;
            }

            if (e.Key == Key.Left)
            {
                // If inside a submenu, close only that submenu and focus parent category.
                if (owner is MenuItem submenuOwner)
                {
                    submenuOwner.IsSubmenuOpen = false;
                    submenuOwner.Focus();
                    e.Handled = true;
                }
                return;
            }

            if (e.Key != Key.Up && e.Key != Key.Down)
                return;

            var items = GetNavigableMenuItems(owner);
            if (items.Count == 0)
                return;

            e.Handled = true;

            var current = focused != null ? items.IndexOf(focused) : -1;
            int next;
            if (current < 0)
                next = e.Key == Key.Down ? 0 : items.Count - 1;
            else if (e.Key == Key.Down)
                next = (current + 1) % items.Count;
            else
                next = (current - 1 + items.Count) % items.Count;

            FocusMenuItem(owner, next, openSubmenu: false);
        }

        private void LoadDirectory(string path)
        {
            RememberCurrentSelection();

            string targetPath;
            try
            {
                targetPath = Path.GetFullPath(path);
            }
            catch
            {
                targetPath = path;
            }

            if (_lastSelectionByDirectory.TryGetValue(targetPath, out var rememberedName))
                _pendingRestoreSelectionName = rememberedName;
            else
                _pendingRestoreSelectionName = null;

            _ = LoadDirectoryAsync(path);
        }

        private async Task LoadDirectoryAsync(string path)
        {
            // Cancel any in-flight load
            _loadCts?.Cancel();
            var cts = new CancellationTokenSource();
            _loadCts = cts;

            try
            {
                if (!Directory.Exists(path))
                {
                    StatusText.Text = $"Path not found: {path}";
                    return;
                }

                var fullPath = Path.GetFullPath(path);

                // Push history (unless navigating via back/forward)
                if (
                    !_suppressHistory
                    && !string.IsNullOrEmpty(_currentDir)
                    && _currentDir != fullPath
                )
                {
                    _dirBack.Push(_currentDir);
                    _dirForward.Clear();
                }
                _currentDir = fullPath;
                UpdateDiskInfo();

                StatusText.Text = "Loading...";
                PathBox.Text = fullPath;

                // Enumerate files off the UI thread
                var rows = await Task.Run(
                    () =>
                    {
                        var list = new List<FileItemRow>();
                        var dirInfo = new DirectoryInfo(path);

                        foreach (var d in dirInfo.EnumerateDirectories().OrderBy(d => d.Name))
                        {
                            if (cts.Token.IsCancellationRequested)
                                return list;
                            list.Add(
                                new FileItemRow
                                {
                                    Name = d.Name,
                                    Type = "Folder",
                                    Size = "",
                                    Modified = d.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                                    FullPath = d.FullName,
                                    IsDirectory = true,
                                }
                            );
                        }

                        foreach (var f in dirInfo.EnumerateFiles().OrderBy(f => f.Name))
                        {
                            if (cts.Token.IsCancellationRequested)
                                return list;
                            list.Add(
                                new FileItemRow
                                {
                                    Name = f.Name,
                                    Type = string.IsNullOrWhiteSpace(f.Extension)
                                        ? "File"
                                        : f.Extension,
                                    Size = FormatBytes(f.Length),
                                    Modified = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                                    FullPath = f.FullName,
                                    IsDirectory = false,
                                }
                            );
                        }

                        return list;
                    },
                    cts.Token
                );

                if (cts.Token.IsCancellationRequested)
                    return;

                // Auto-sort by newest modified for Downloads folders
                var dirName = Path.GetFileName(fullPath);
                if (dirName.Equals("Downloads", StringComparison.OrdinalIgnoreCase))
                    rows = rows.OrderByDescending(r => r.Modified).ToList();

                // Store for filtering and show
                _allItems = rows;
                SearchBox.Text = "";
                FileListView.ItemsSource = rows;
                RestoreSelectionAfterLoad(fullPath, rows);
                StatusText.Text =
                    $"Loaded {rows.Count} items.{(dirName.Equals("Downloads", StringComparison.OrdinalIgnoreCase) ? " (sorted newest first)" : "")}";

                // Load icons in batches; throttle very large folders to keep UI responsive.
                if (rows.Count <= 500)
                {
                    await LoadIconsBatchedAsync(rows, cts.Token);
                }
                else
                {
                    await LoadIconsBatchedAsync(rows.Take(500).ToList(), cts.Token);
                    StatusText.Text += " (icon loading limited for performance)";
                }
            }
            catch (OperationCanceledException)
            { /* navigated away */
            }
            catch (Exception ex)
            {
                if (!cts.Token.IsCancellationRequested)
                    StatusText.Text = $"Load failed: {ex.Message}";
            }
        }

        private void RestoreSelectionAfterLoad(string fullPath, List<FileItemRow> rows)
        {
            string? nameToRestore = _pendingRestoreSelectionName;

            if (
                string.IsNullOrWhiteSpace(nameToRestore)
                && _lastSelectionByDirectory.TryGetValue(fullPath, out var remembered)
            )
            {
                nameToRestore = remembered;
            }

            _pendingRestoreSelectionName = null;

            if (string.IsNullOrWhiteSpace(nameToRestore))
                return;

            var match = rows.FirstOrDefault(r =>
                string.Equals(r.Name, nameToRestore, StringComparison.OrdinalIgnoreCase)
            );

            if (match == null)
                return;

            FileListView.SelectedItem = match;
            FileListView.ScrollIntoView(match);
            Dispatcher.BeginInvoke(
                () =>
                {
                    var index = FileListView.Items.IndexOf(match);
                    if (index >= 0)
                    {
                        if (
                            FileListView.ItemContainerGenerator.ContainerFromIndex(index)
                            is ListViewItem lvi
                        )
                        {
                            lvi.Focus();
                        }
                    }
                },
                DispatcherPriority.Input
            );
        }

        private async Task LoadIconsBatchedAsync(List<FileItemRow> rows, CancellationToken ct)
        {
            const int batchSize = 60;

            for (int i = 0; i < rows.Count; i += batchSize)
            {
                if (ct.IsCancellationRequested)
                    return;

                var batchStart = i;
                var batchCount = Math.Min(batchSize, rows.Count - i);

                // Extract icons on background thread
                var icons = await Task.Run(
                    () =>
                    {
                        var results = new (int Index, BitmapSource? Icon)[batchCount];
                        for (int j = 0; j < batchCount; j++)
                        {
                            if (ct.IsCancellationRequested)
                                return results;

                            var item = rows[batchStart + j];
                            // Cache by extension for files (same icon), by full path for folders
                            var cacheKey = item.IsDirectory
                                ? item.FullPath
                                : (item.Type ?? ".file");

                            if (!_iconCache.TryGetValue(cacheKey, out var icon))
                            {
                                icon = GetShellIcon(item.FullPath);
                                _iconCache[cacheKey] = icon;
                            }

                            results[j] = (batchStart + j, icon);
                        }
                        return results;
                    },
                    ct
                );

                if (ct.IsCancellationRequested)
                    return;

                // Push icons to items — INotifyPropertyChanged handles UI update
                foreach (var (index, icon) in icons)
                {
                    if (index >= 0 && index < rows.Count)
                        rows[index].Icon = icon;
                }

                // Yield to let UI breathe
                await Task.Delay(4, ct);
            }
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            var idx = 0;

            while (size >= 1024 && idx < units.Length - 1)
            {
                size /= 1024;
                idx++;
            }

            return $"{size:0.##} {units[idx]}";
        }

        private void UpdateDiskInfo()
        {
            try
            {
                var root = Path.GetPathRoot(_currentDir);
                if (string.IsNullOrEmpty(root))
                    return;
                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                    return;
                var usedGB = (drive.TotalSize - drive.TotalFreeSpace) / (1024.0 * 1024 * 1024);
                var totalGB = drive.TotalSize / (1024.0 * 1024 * 1024);
                var pct = totalGB > 0 ? usedGB / totalGB * 100 : 0;
                FeDiskLabel.Text = $"{drive.Name.TrimEnd('\\')}";
                FeDiskText.Text = $"{usedGB:0.0} / {totalGB:0.0} GB ({pct:0}%)";
                var c =
                    pct >= 90 ? "#FF6B6B"
                    : pct >= 75 ? "#FFB347"
                    : "#3DAA82";
                FeDiskText.Foreground = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString(c)
                );
            }
            catch
            { /* drive not available */
            }
        }

        // ── Search / filter ────────────────────────────────────────────────────
        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            var hasText = !string.IsNullOrEmpty(SearchBox.Text);
            SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            SearchClearBtn.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

            if (_searchDebounce == null)
            {
                _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                _searchDebounce.Tick += SearchDebounce_Tick;
            }
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }

        private void SearchDebounce_Tick(object? sender, EventArgs e)
        {
            _searchDebounce?.Stop();
            ApplySearchFilter();
        }

        private void ApplySearchFilter()
        {
            var query = SearchBox.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(query))
            {
                FileListView.ItemsSource = _allItems;
                StatusText.Text = $"{_allItems.Count} items";
            }
            else
            {
                var filtered = _allItems
                    .Where(r => r.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                FileListView.ItemsSource = filtered;
                StatusText.Text = $"{filtered.Count} of {_allItems.Count} items match \"{query}\"";
            }
        }

        private void ClearSearch_Click(object sender, RoutedEventArgs e)
        {
            SearchBox.Text = "";
            SearchBox.Focus();
        }

        // ── Quick Actions ──────────────────────────────────────────────────────
        private void QuickActions_Click(object sender, RoutedEventArgs e)
        {
            var bg = new SolidColorBrush(Color.FromRgb(0x1A, 0x1F, 0x28));
            var border = new SolidColorBrush(Color.FromRgb(0x2A, 0x3A, 0x35));
            var accent = new SolidColorBrush(Color.FromRgb(0x7A, 0xC0, 0x9D));
            var text = new SolidColorBrush(Color.FromRgb(0xCC, 0xDD, 0xD4));
            var dim = new SolidColorBrush(Color.FromRgb(0x60, 0x80, 0x70));

            var popup = new Popup
            {
                PlacementTarget = sender as Button,
                Placement = PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = true,
            };

            var outer = new Border
            {
                Background = bg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(4),
                MinWidth = 220,
            };

            var stack = new StackPanel();

            // ── Create New File ───────────────────────
            stack.Children.Add(MakeHeader("📝 New File", accent));

            var nameBox = new TextBox
            {
                Text = "newfile",
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x25, 0x30)),
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 3, 6, 3),
                FontSize = 12,
                Margin = new Thickness(6, 2, 6, 4),
            };
            nameBox.Loaded += (_, _) =>
            {
                nameBox.Focus();
                nameBox.SelectAll();
            };
            nameBox.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter)
                {
                    popup.IsOpen = false;
                    var n = nameBox.Text.Trim();
                    if (Path.HasExtension(n))
                        CreateNewFile(Path.GetFileNameWithoutExtension(n), Path.GetExtension(n));
                    else
                        CreateNewFile(n, ".txt");
                }
            };
            stack.Children.Add(nameBox);

            // Primary types: .txt .json
            var primaryRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(6, 0, 6, 2),
            };
            foreach (var ext in new[] { ".txt", ".json" })
            {
                var btn = MakeExtBtn(ext, text, bg, border);
                var capturedExt = ext;
                btn.Click += (_, _) =>
                {
                    popup.IsOpen = false;
                    CreateNewFile(nameBox.Text.Trim(), capturedExt);
                };
                primaryRow.Children.Add(btn);
            }

            // More types dropdown
            var moreBtn = new Button
            {
                Content = "More ▾",
                Background = bg,
                Foreground = dim,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(2, 0, 0, 0),
                FontSize = 11,
                Cursor = Cursors.Hand,
            };
            var moreTypes = new[]
            {
                ".cs",
                ".py",
                ".js",
                ".xml",
                ".md",
                ".html",
                ".css",
                ".yml",
                ".ini",
                ".bat",
            };
            moreBtn.Click += (_, _) =>
            {
                var morePop = new Popup
                {
                    PlacementTarget = moreBtn,
                    Placement = PlacementMode.Right,
                    StaysOpen = false,
                    AllowsTransparency = true,
                };
                var moreBorder = new Border
                {
                    Background = bg,
                    BorderBrush = border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(4),
                };
                var moreStack = new StackPanel();
                foreach (var ext in moreTypes)
                {
                    var item = MakeActionBtn(ext, text, _feBg);
                    var ce = ext;
                    item.Click += (_, _) =>
                    {
                        morePop.IsOpen = false;
                        popup.IsOpen = false;
                        CreateNewFile(nameBox.Text.Trim(), ce);
                    };
                    moreStack.Children.Add(item);
                }
                moreBorder.Child = moreStack;
                morePop.Child = moreBorder;
                morePop.IsOpen = true;
            };
            primaryRow.Children.Add(moreBtn);
            stack.Children.Add(primaryRow);

            stack.Children.Add(MakeSep(border));

            // ── Actions ───────────────────────────────
            stack.Children.Add(MakeHeader("⚡ Actions", accent));

            var clearTempBtn = MakeActionBtn("🧹", "Clear Temp folder", text, _feBg);
            clearTempBtn.Click += (_, _) =>
            {
                popup.IsOpen = false;
                ClearTempFolder();
            };
            stack.Children.Add(clearTempBtn);

            var openExplBtn = MakeActionBtn("📂", "Open in Windows Explorer", text, _feBg);
            openExplBtn.Click += (_, _) =>
            {
                popup.IsOpen = false;
                var dir = PathBox.Text.Trim();
                if (Directory.Exists(dir))
                {
                    Process.Start("explorer.exe", $"\"{dir}\"");
                    StatusText.Text = $"Opened in Explorer.";
                    ActionHistoryService.Log("FileExplorer: Opened in Windows Explorer");
                }
                else
                    StatusText.Text = "Path does not exist.";
            };
            stack.Children.Add(openExplBtn);

            var openCodeBtn = MakeActionBtn("⌨", "Open in VS Code", text, _feBg);
            openCodeBtn.Click += (_, _) =>
            {
                popup.IsOpen = false;
                var dir = PathBox.Text.Trim();
                if (Directory.Exists(dir))
                {
                    Process.Start(
                        new ProcessStartInfo
                        {
                            FileName = "code",
                            Arguments = $"\"{dir}\"",
                            UseShellExecute = true,
                        }
                    );
                    StatusText.Text = "Opened in VS Code.";
                    ActionHistoryService.Log("FileExplorer: Opened in VS Code");
                }
                else
                    StatusText.Text = "Path does not exist.";
            };
            stack.Children.Add(openCodeBtn);

            var termBtn = MakeActionBtn("💻", "Open terminal here", text, _feBg);
            termBtn.Click += (_, _) =>
            {
                popup.IsOpen = false;
                var dir = PathBox.Text.Trim();
                if (Directory.Exists(dir))
                {
                    Process.Start(
                        new ProcessStartInfo
                        {
                            FileName = "cmd.exe",
                            WorkingDirectory = dir,
                            UseShellExecute = true,
                        }
                    );
                    StatusText.Text = "Opened terminal.";
                    ActionHistoryService.Log("FileExplorer: Opened terminal");
                }
                else
                    StatusText.Text = "Path does not exist.";
            };
            stack.Children.Add(termBtn);

            var copyPathBtn = MakeActionBtn("📋", "Copy current path", text, _feBg);
            copyPathBtn.Click += (_, _) =>
            {
                popup.IsOpen = false;
                Clipboard.SetText(PathBox.Text.Trim());
                StatusText.Text = "Path copied.";
            };
            stack.Children.Add(copyPathBtn);

            var folderSizeBtn = MakeActionBtn("📊", "Show folder size", text, _feBg);
            folderSizeBtn.Click += async (_, _) =>
            {
                popup.IsOpen = false;
                var dir = PathBox.Text.Trim();
                if (!Directory.Exists(dir))
                {
                    StatusText.Text = "Path does not exist.";
                    return;
                }
                StatusText.Text = "Calculating...";
                try
                {
                    var (totalSize, fileCount, folderCount) = await System.Threading.Tasks.Task.Run(
                        () =>
                        {
                            long s = 0;
                            int fc = 0;
                            int dc = 0;
                            foreach (
                                var f in new DirectoryInfo(dir).EnumerateFiles(
                                    "*",
                                    SearchOption.AllDirectories
                                )
                            )
                            {
                                try
                                {
                                    s += f.Length;
                                    fc++;
                                }
                                catch { }
                            }
                            foreach (
                                var d in new DirectoryInfo(dir).EnumerateDirectories(
                                    "*",
                                    SearchOption.AllDirectories
                                )
                            )
                            {
                                try
                                {
                                    dc++;
                                }
                                catch { }
                            }
                            return (s, fc, dc);
                        }
                    );
                    StatusText.Text =
                        $"Folder size: {FormatBytes(totalSize)} — {fileCount:N0} files, {folderCount:N0} folders";
                    ActionHistoryService.Log($"FileExplorer: Folder size {FormatBytes(totalSize)}");
                }
                catch (Exception ex)
                {
                    StatusText.Text = $"Size calc failed: {ex.Message}";
                }
            };
            stack.Children.Add(folderSizeBtn);

            outer.Child = stack;
            popup.Child = outer;
            popup.IsOpen = true;
        }

        private static TextBlock MakeHeader(string text, Brush fg) =>
            new()
            {
                Text = text,
                Foreground = fg,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(6, 4, 6, 2),
            };

        private static Border MakeSep(Brush b) =>
            new()
            {
                Height = 1,
                Background = b,
                Margin = new Thickness(4, 3, 4, 3),
            };

        private static Button MakeActionBtn(string text, Brush fg, Brush bg) =>
            new()
            {
                Content = text,
                Foreground = fg,
                Background = bg,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(2, 1, 2, 1),
                Cursor = Cursors.Hand,
                FontSize = 12,
            };

        private static Button MakeActionBtn(string icon, string label, Brush fg, Brush bg)
        {
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            content.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
            );

            var iconBlock = new TextBlock
            {
                Text = icon,
                Foreground = fg,
                Width = 20,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var labelBlock = new TextBlock
            {
                Text = label,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };

            Grid.SetColumn(iconBlock, 0);
            Grid.SetColumn(labelBlock, 1);
            content.Children.Add(iconBlock);
            content.Children.Add(labelBlock);

            return new Button
            {
                Content = content,
                Foreground = fg,
                Background = bg,
                BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(2, 1, 2, 1),
                Cursor = Cursors.Hand,
                FontSize = 12,
            };
        }

        private static Button MakeExtBtn(string ext, Brush fg, Brush bg, Brush border) =>
            new()
            {
                Content = ext,
                Background = bg,
                Foreground = fg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(0, 0, 4, 0),
                FontSize = 11,
                Cursor = Cursors.Hand,
            };

        private void ClearTempFolder()
        {
            var tempPath = Path.GetTempPath();
            int deleted = 0,
                failed = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(tempPath))
                {
                    try
                    {
                        File.Delete(f);
                        deleted++;
                    }
                    catch
                    {
                        failed++;
                    }
                }
                foreach (var d in Directory.EnumerateDirectories(tempPath))
                {
                    try
                    {
                        Directory.Delete(d, true);
                        deleted++;
                    }
                    catch
                    {
                        failed++;
                    }
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Temp error: {ex.Message}";
                return;
            }

            StatusText.Text = $"Temp cleared: {deleted} deleted, {failed} skipped.";
            ActionHistoryService.Log($"FileExplorer: Cleared temp ({deleted} deleted)");
            if (
                PathBox
                    .Text.Trim()
                    .TrimEnd('\\')
                    .Equals(tempPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            )
                LoadDirectory(tempPath);
        }

        private void CreateNewFile(string name, string extension)
        {
            var dir = PathBox.Text.Trim();
            if (!Directory.Exists(dir))
            {
                StatusText.Text = "Path does not exist.";
                return;
            }
            if (string.IsNullOrWhiteSpace(name))
                name = "newfile";
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');

            var fileName = name + extension;
            var fullPath = Path.Combine(dir, fileName);
            var counter = 1;
            while (File.Exists(fullPath))
                fullPath = Path.Combine(dir, $"{name} ({counter++}){extension}");

            try
            {
                File.WriteAllText(fullPath, "");
                var actual = Path.GetFileName(fullPath);
                StatusText.Text = $"Created: {actual}";
                ActionHistoryService.Log($"FileExplorer: Created '{actual}'");
                LoadDirectory(dir);
                SelectFileByName(actual);
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Create failed: {ex.Message}";
            }
        }

        private void SelectFileByName(string fileName)
        {
            if (FileListView.ItemsSource is not List<FileItemRow> items)
                return;
            var match = items.FirstOrDefault(f =>
                string.Equals(f.Name, fileName, StringComparison.OrdinalIgnoreCase)
            );
            if (match != null)
            {
                FileListView.SelectedItem = match;
                FileListView.ScrollIntoView(match);
            }
        }

        // ── Right-click context menu ────────────────────────────────────────

        private void FileListView_RightClick(object sender, MouseButtonEventArgs e)
        {
            try
            {
            // Use WPF container lookup instead of parent walking to avoid visual-tree loops.
            var source = e.OriginalSource as DependencyObject;
            var lvItem = source != null
                ? ItemsControl.ContainerFromElement(FileListView, source) as ListViewItem
                : null;

            if (lvItem?.DataContext is FileItemRow row)
            {
                FileListView.SelectedItem = row;
                lvItem.Focus();
            }

            bool hasItem = lvItem?.DataContext is FileItemRow;
            OpenFileContextMenu(hasItem);
            e.Handled = true;
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Context menu error: {ex.Message}";
            }
        }

        private void OpenFileContextMenu(bool hasItem, bool positionAtItem = false)
        {
            var item = FileListView.SelectedItem as FileItemRow;
            bool isFile = item != null && !item.IsDirectory;
            bool isDir = item != null && item.IsDirectory;

            // Colors
            var text = _feText;
            var accent = _feAccent;
            var danger = _feDanger;

            var cm = MakeFeContextMenu();

            // ── Open ► ─────────────────────────────────────────
            if (hasItem)
            {
                var openSub = MakeFeCategory("Open");

                var openDefault = MakeMenuItem("Open", text, _feBg);
                openDefault.Click += (_, _) => OpenItem(item!);
                openSub.Items.Add(openDefault);

                if (isFile)
                {
                    var openAdmin = MakeMenuItem("Run as administrator", text, _feBg);
                    openAdmin.Click += (_, _) => OpenAsAdmin(item!);
                    openSub.Items.Add(openAdmin);

                    var openWith = MakeMenuItem("Open with...", text, _feBg);
                    openWith.Click += (_, _) => OpenWith(item!);
                    openSub.Items.Add(openWith);

                    var openNotepad = MakeMenuItem("Open in Notepad", text, _feBg);
                    openNotepad.Click += (_, _) => OpenInApp(item!, "notepad.exe");
                    openSub.Items.Add(openNotepad);

                    var openVscode = MakeMenuItem("Open in VS Code", text, _feBg);
                    openVscode.Click += (_, _) => OpenInApp(item!, "code", item!.FullPath);
                    openSub.Items.Add(openVscode);
                }

                if (isDir)
                {
                    var openHere = MakeMenuItem("Navigate into", text, _feBg);
                    openHere.Click += (_, _) => LoadDirectory(item!.FullPath);
                    openSub.Items.Add(openHere);

                    var openExplorer = MakeMenuItem("Open in Windows Explorer", text, _feBg);
                    openExplorer.Click += (_, _) =>
                    {
                        Process.Start("explorer.exe", $"\"{item!.FullPath}\"");
                        ActionHistoryService.Log("FileExplorer: Opened folder in Explorer");
                    };
                    openSub.Items.Add(openExplorer);

                    var openTerminal = MakeMenuItem("Open terminal here", text, _feBg);
                    openTerminal.Click += (_, _) =>
                    {
                        Process.Start(
                            new ProcessStartInfo
                            {
                                FileName = "cmd.exe",
                                WorkingDirectory = item!.FullPath,
                                UseShellExecute = true,
                            }
                        );
                        ActionHistoryService.Log("FileExplorer: Opened terminal in folder");
                    };
                    openSub.Items.Add(openTerminal);

                    var openVscodeDir = MakeMenuItem("Open in VS Code", text, _feBg);
                    openVscodeDir.Click += (_, _) => OpenInApp(item!, "code", item!.FullPath);
                    openSub.Items.Add(openVscodeDir);
                }

                cm.Items.Add(openSub);
            }

            // ── Edit ► ─────────────────────────────────────────
            if (hasItem)
            {
                var editSub = MakeFeCategory("Edit");

                var rename = MakeMenuItem("Rename", text, _feBg);
                rename.Click += (_, _) => RenameItem(item!);
                editSub.Items.Add(rename);

                var duplicate = MakeMenuItem("Duplicate", text, _feBg);
                duplicate.Click += (_, _) => DuplicateItem(item!);
                editSub.Items.Add(duplicate);

                var moveTo = MakeMenuItem("Move to...", text, _feBg);
                moveTo.Click += (_, _) => MoveItem(item!);
                editSub.Items.Add(moveTo);

                editSub.Items.Add(MakeFeSep());

                var delete = MakeMenuItem("Delete", danger, _feBg);
                delete.Click += (_, _) => DeleteItem(item!);
                editSub.Items.Add(delete);

                cm.Items.Add(editSub);
            }

            // ── Clipboard ► ────────────────────────────────────
            if (hasItem)
            {
                var clipSub = MakeFeCategory("Clipboard");

                var copyPath = MakeMenuItem("Copy full path", text, _feBg);
                copyPath.Click += (_, _) =>
                {
                    Clipboard.SetText(item!.FullPath);
                    StatusText.Text = "Path copied.";
                };
                clipSub.Items.Add(copyPath);

                var copyName = MakeMenuItem("Copy name", text, _feBg);
                copyName.Click += (_, _) =>
                {
                    Clipboard.SetText(item!.Name);
                    StatusText.Text = "Name copied.";
                };
                clipSub.Items.Add(copyName);

                if (isDir)
                {
                    var copyDirPath = MakeMenuItem("Copy directory path", text, _feBg);
                    copyDirPath.Click += (_, _) =>
                    {
                        Clipboard.SetText(item!.FullPath + "\\");
                        StatusText.Text = "Directory path copied.";
                    };
                    clipSub.Items.Add(copyDirPath);
                }

                if (isFile)
                {
                    var copyFile = MakeMenuItem("Copy file to clipboard", text, _feBg);
                    copyFile.Click += (_, _) =>
                    {
                        var col = new System.Collections.Specialized.StringCollection();
                        col.Add(item!.FullPath);
                        Clipboard.SetFileDropList(col);
                        StatusText.Text = "File copied to clipboard.";
                    };
                    clipSub.Items.Add(copyFile);
                }

                cm.Items.Add(clipSub);
            }

            // ── Info ► ─────────────────────────────────────────
            if (hasItem)
            {
                var infoSub = MakeFeCategory("Info");

                var props = MakeMenuItem("Properties", text, _feBg);
                props.Click += (_, _) => ShowProperties(item!);
                infoSub.Items.Add(props);

                if (isDir)
                {
                    var folderSize = MakeMenuItem("Calculate folder size", text, _feBg);
                    folderSize.Click += async (_, _) =>
                    {
                        StatusText.Text = "Calculating...";
                        try
                        {
                            var (totalSize, fileCount, folderCount) =
                                await System.Threading.Tasks.Task.Run(() =>
                                {
                                    long s = 0;
                                    int fc = 0,
                                        dc = 0;
                                    foreach (
                                        var f in new DirectoryInfo(item!.FullPath).EnumerateFiles(
                                            "*",
                                            SearchOption.AllDirectories
                                        )
                                    )
                                        try
                                        {
                                            s += f.Length;
                                            fc++;
                                        }
                                        catch { }
                                    foreach (
                                        var d in new DirectoryInfo(
                                            item!.FullPath
                                        ).EnumerateDirectories("*", SearchOption.AllDirectories)
                                    )
                                        try
                                        {
                                            dc++;
                                        }
                                        catch { }
                                    return (s, fc, dc);
                                });
                            StatusText.Text =
                                $"Folder size: {FormatBytes(totalSize)} — {fileCount:N0} files, {folderCount:N0} folders";
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Size calc failed: {ex.Message}";
                        }
                    };
                    infoSub.Items.Add(folderSize);
                }

                if (isFile)
                {
                    var hash = MakeMenuItem("Copy MD5 hash", text, _feBg);
                    hash.Click += async (_, _) =>
                    {
                        StatusText.Text = "Hashing...";
                        try
                        {
                            var md5 = await System.Threading.Tasks.Task.Run(() =>
                            {
                                using var stream = File.OpenRead(item!.FullPath);
                                using var hasher = System.Security.Cryptography.MD5.Create();
                                var bytes = hasher.ComputeHash(stream);
                                return BitConverter
                                    .ToString(bytes)
                                    .Replace("-", "")
                                    .ToLowerInvariant();
                            });
                            Clipboard.SetText(md5);
                            StatusText.Text = $"MD5: {md5} (copied)";
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Hash failed: {ex.Message}";
                        }
                    };
                    infoSub.Items.Add(hash);

                    var sha256 = MakeMenuItem("Copy SHA-256 hash", text, _feBg);
                    sha256.Click += async (_, _) =>
                    {
                        StatusText.Text = "Hashing...";
                        try
                        {
                            var h = await System.Threading.Tasks.Task.Run(() =>
                            {
                                using var stream = File.OpenRead(item!.FullPath);
                                using var hasher = System.Security.Cryptography.SHA256.Create();
                                var bytes = hasher.ComputeHash(stream);
                                return BitConverter
                                    .ToString(bytes)
                                    .Replace("-", "")
                                    .ToLowerInvariant();
                            });
                            Clipboard.SetText(h);
                            StatusText.Text = $"SHA-256: {h} (copied)";
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Hash failed: {ex.Message}";
                        }
                    };
                    infoSub.Items.Add(sha256);
                }

                cm.Items.Add(infoSub);
            }

            // ── Separator + Directory-level actions ────────────
            if (hasItem)
                cm.Items.Add(MakeFeSep());

            // ── New ► (always available) ───────────────────────
            var newSub = MakeFeCategory("New");

            var newFolder = MakeMenuItem("Folder", text, _feBg);
            newFolder.Click += (_, _) => NewFolder_Click(null!, null!);
            newSub.Items.Add(newFolder);

            newSub.Items.Add(MakeFeSep());

            foreach (
                var ext in new[]
                {
                    ".txt",
                    ".json",
                    ".cs",
                    ".py",
                    ".js",
                    ".xml",
                    ".md",
                    ".html",
                    ".css",
                    ".yml",
                    ".ini",
                    ".bat",
                }
            )
            {
                var mi = MakeMenuItem($"{ext} file", text, _feBg);
                var capturedExt = ext;
                mi.Click += (_, _) => CreateNewFile("newfile", capturedExt);
                newSub.Items.Add(mi);
            }
            cm.Items.Add(newSub);

            // ── Refresh ────────────────────────────────────────
            var refresh = MakeMenuItem("Refresh", text, _feBg);
            refresh.Click += (_, _) => LoadDirectory(PathBox.Text.Trim());
            cm.Items.Add(refresh);

            // ── Quick action icon bar ──────────────────────────
            if (hasItem)
            {
                var qPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(4, 4, 4, 2),
                };

                qPanel.Children.Add(
                    MakeQuickBtn(
                        isDir ? "\uD83D\uDCC1" : "\uD83D\uDCC2",
                        "Open",
                        accent,
                        _feBg,
                        _feBorder,
                        _feHover,
                        cm,
                        () => OpenItem(item!)
                    )
                );
                qPanel.Children.Add(
                    MakeQuickBtn(
                        "\u270F\uFE0F",
                        "Rename",
                        text,
                        _feBg,
                        _feBorder,
                        _feHover,
                        cm,
                        () => RenameItem(item!)
                    )
                );
                qPanel.Children.Add(
                    MakeQuickBtn(
                        "\uD83D\uDCCB",
                        "Copy path",
                        text,
                        _feBg,
                        _feBorder,
                        _feHover,
                        cm,
                        () =>
                        {
                            Clipboard.SetText(item!.FullPath);
                            StatusText.Text = "Path copied.";
                        }
                    )
                );
                qPanel.Children.Add(
                    MakeQuickBtn(
                        "\uD83D\uDDD1",
                        "Delete",
                        danger,
                        _feBg,
                        _feBorder,
                        _feHover,
                        cm,
                        () => DeleteItem(item!)
                    )
                );

                cm.Items.Insert(0, MakeQuickBar(qPanel, _feBg));
                cm.Items.Insert(1, MakeFeSep());
            }

            _activeContextMenu = cm;
            cm.PreviewKeyDown += ContextMenu_PreviewKeyDown;
            cm.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeContextMenu, cm))
                    _activeContextMenu = null;
            };

            FileListView.ContextMenu = cm;

            if (positionAtItem)
            {
                // Keyboard triggered: position at the focused item
                cm.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                var focusedRow = GetFocusedOrSelectedItem();
                var focusedItem =
                    FileListView.ItemContainerGenerator.ContainerFromItem(focusedRow)
                    as ListViewItem;
                cm.PlacementTarget = (UIElement?)focusedItem ?? FileListView;
                cm.IsOpen = true;
                Dispatcher.BeginInvoke(() => FocusFirstMenuItem(cm), DispatcherPriority.Input);
            }
            else
            {
                // Mouse triggered: open explicitly at cursor to avoid default context-menu service reentry.
                cm.Placement = PlacementMode.MousePoint;
                cm.PlacementTarget = FileListView;
                Dispatcher.BeginInvoke(
                    () => cm.IsOpen = true,
                    DispatcherPriority.Input
                );
            }
        }

        // ── Shared menu helpers (delegates to MenuHelper) ───────────────────
        private static readonly Brush _feAccent = new SolidColorBrush(
            Color.FromRgb(0x3D, 0xAA, 0x82)
        );
        private static readonly Brush _feText = MenuHelper.Text;
        private static readonly Brush _feDanger = MenuHelper.Red;
        private static readonly Brush _feBg = MenuHelper.Bg;
        private static readonly Brush _feBorder = MenuHelper.Border;
        private static readonly Brush _feHover = MenuHelper.Hover;

        private static MenuItem MakeMenuItem(string header, Brush fg, Brush bg)
        {
            return MenuHelper.MakeItem(header, fg);
        }

        private static MenuItem MakeFeCategory(string header)
        {
            return MenuHelper.MakeCategory(header, _feAccent);
        }

        private static Separator MakeFeSep() => MenuHelper.MakeSep();

        private static ContextMenu MakeFeContextMenu() => MenuHelper.MakeMenu();

        private static void ApplyMenuItemStyle(MenuItem mi, Brush bg) { }

        private static void ApplyContextMenuStyle(ContextMenu cm, Brush bg, Brush border) { }

        private static Button MakeQuickBtn(
            string icon,
            string tooltip,
            Brush fg,
            Brush bg,
            Brush border,
            Brush hoverBg,
            ContextMenu cm,
            Action click
        ) => MenuHelper.MakeQuickBtn(icon, tooltip, fg, cm, click);

        private static MenuItem MakeQuickBar(StackPanel panel, Brush bg) =>
            MenuHelper.MakeQuickBar(panel);

        // ── Context menu actions ─────────────────────────────────────────

        private void OpenItem(FileItemRow item)
        {
            try
            {
                if (item.IsDirectory)
                    LoadDirectory(item.FullPath);
                else
                    Process.Start(
                        new ProcessStartInfo { FileName = item.FullPath, UseShellExecute = true }
                    );
                ActionHistoryService.Log($"FileExplorer: Opened '{item.Name}'");
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Open failed: {ex.Message}";
            }
        }

        private void OpenAsAdmin(FileItemRow item)
        {
            try
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = item.FullPath,
                        UseShellExecute = true,
                        Verb = "runas",
                    }
                );
                StatusText.Text = $"Launched as admin: {item.Name}";
                ActionHistoryService.Log($"FileExplorer: Ran '{item.Name}' as admin");
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Admin launch failed: {ex.Message}";
            }
        }

        private void OpenWith(FileItemRow item)
        {
            try
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = "rundll32.exe",
                        Arguments = $"shell32.dll,OpenAs_RunDLL \"{item.FullPath}\"",
                        UseShellExecute = false,
                    }
                );
                ActionHistoryService.Log($"FileExplorer: Open-with '{item.Name}'");
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Open-with failed: {ex.Message}";
            }
        }

        private void OpenInApp(FileItemRow item, string appName, string? argument = null)
        {
            try
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = appName,
                        Arguments = $"\"{argument ?? item.FullPath}\"",
                        UseShellExecute = true,
                    }
                );
                ActionHistoryService.Log($"FileExplorer: Opened '{item.Name}' in {appName}");
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Open in {appName} failed: {ex.Message}";
            }
        }

        private void RenameItem(FileItemRow item)
        {
            var dialog = new Window
            {
                Title = "Rename",
                Width = 380,
                Height = 140,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(this),
                Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1F, 0x28)),
                WindowStyle = WindowStyle.ToolWindow,
                ResizeMode = ResizeMode.NoResize,
            };

            var stack = new StackPanel { Margin = new Thickness(12) };
            var nameBox = new TextBox
            {
                Text = item.Name,
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x25, 0x30)),
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3C, 0x46, 0x56)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                FontSize = 13,
            };
            nameBox.Loaded += (_, _) =>
            {
                nameBox.Focus();
                // Select name part without extension for files
                if (!item.IsDirectory)
                {
                    var dotIdx = nameBox.Text.LastIndexOf('.');
                    if (dotIdx > 0)
                        nameBox.Select(0, dotIdx);
                    else
                        nameBox.SelectAll();
                }
                else
                    nameBox.SelectAll();
            };

            var okBtn = new Button
            {
                Content = "Rename",
                Margin = new Thickness(0, 8, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                Padding = new Thickness(16, 6, 16, 6),
                Background = new SolidColorBrush(Color.FromRgb(0x3D, 0xAA, 0x82)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                FontSize = 12,
            };

            void DoRename()
            {
                var newName = nameBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(newName) || newName == item.Name)
                {
                    dialog.Close();
                    return;
                }
                try
                {
                    var dir = Path.GetDirectoryName(item.FullPath)!;
                    var newPath = Path.Combine(dir, newName);
                    if (item.IsDirectory)
                        Directory.Move(item.FullPath, newPath);
                    else
                        File.Move(item.FullPath, newPath);
                    dialog.Close();
                    LoadDirectory(dir);
                    StatusText.Text = $"Renamed to: {newName}";
                    ActionHistoryService.Log($"FileExplorer: Renamed '{item.Name}' → '{newName}'");
                }
                catch (Exception ex)
                {
                    StatusText.Text = $"Rename failed: {ex.Message}";
                    dialog.Close();
                }
            }

            okBtn.Click += (_, _) => DoRename();
            nameBox.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter)
                    DoRename();
            };

            stack.Children.Add(nameBox);
            stack.Children.Add(okBtn);
            dialog.Content = stack;
            dialog.ShowDialog();
        }

        private void DuplicateItem(FileItemRow item)
        {
            try
            {
                var dir = Path.GetDirectoryName(item.FullPath)!;
                if (item.IsDirectory)
                {
                    var newName = item.Name + " - Copy";
                    var newPath = Path.Combine(dir, newName);
                    var i = 2;
                    while (Directory.Exists(newPath))
                        newPath = Path.Combine(dir, $"{item.Name} - Copy ({i++})");
                    CopyDirectory(item.FullPath, newPath);
                    StatusText.Text = $"Duplicated folder: {Path.GetFileName(newPath)}";
                }
                else
                {
                    var nameNoExt = Path.GetFileNameWithoutExtension(item.Name);
                    var ext = Path.GetExtension(item.Name);
                    var newName = $"{nameNoExt} - Copy{ext}";
                    var newPath = Path.Combine(dir, newName);
                    var i = 2;
                    while (File.Exists(newPath))
                        newPath = Path.Combine(dir, $"{nameNoExt} - Copy ({i++}){ext}");
                    File.Copy(item.FullPath, newPath);
                    StatusText.Text = $"Duplicated: {Path.GetFileName(newPath)}";
                }
                LoadDirectory(dir);
                ActionHistoryService.Log($"FileExplorer: Duplicated '{item.Name}'");
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Duplicate failed: {ex.Message}";
            }
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.GetFiles(sourceDir))
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)));
            foreach (var dir in Directory.GetDirectories(sourceDir))
                CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
        }

        private void MoveItem(FileItemRow item)
        {
            var dialog = new Window
            {
                Title = $"Move '{item.Name}' to:",
                Width = 460,
                Height = 140,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = Window.GetWindow(this),
                Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1F, 0x28)),
                WindowStyle = WindowStyle.ToolWindow,
                ResizeMode = ResizeMode.NoResize,
            };

            var stack = new StackPanel { Margin = new Thickness(12) };
            var pathInput = new TextBox
            {
                Text = Path.GetDirectoryName(item.FullPath) ?? "",
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x25, 0x30)),
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3C, 0x46, 0x56)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 6, 8, 6),
                FontSize = 13,
            };
            pathInput.Loaded += (_, _) =>
            {
                pathInput.Focus();
                pathInput.SelectAll();
            };

            var moveBtn = new Button
            {
                Content = "Move",
                Margin = new Thickness(0, 8, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                Padding = new Thickness(16, 6, 16, 6),
                Background = new SolidColorBrush(Color.FromRgb(0x3D, 0xAA, 0x82)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                FontSize = 12,
            };

            void DoMove()
            {
                var destDir = pathInput.Text.Trim();
                if (!Directory.Exists(destDir))
                {
                    StatusText.Text = "Destination does not exist.";
                    dialog.Close();
                    return;
                }
                try
                {
                    var dest = Path.Combine(destDir, item.Name);
                    if (item.IsDirectory)
                        Directory.Move(item.FullPath, dest);
                    else
                        File.Move(item.FullPath, dest);
                    dialog.Close();
                    LoadDirectory(PathBox.Text.Trim());
                    StatusText.Text = $"Moved '{item.Name}' to {destDir}";
                    ActionHistoryService.Log($"FileExplorer: Moved '{item.Name}' → '{destDir}'");
                }
                catch (Exception ex)
                {
                    StatusText.Text = $"Move failed: {ex.Message}";
                    dialog.Close();
                }
            }

            moveBtn.Click += (_, _) => DoMove();
            pathInput.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter)
                    DoMove();
            };

            stack.Children.Add(pathInput);
            stack.Children.Add(moveBtn);
            dialog.Content = stack;
            dialog.ShowDialog();
        }

        private void DeleteItem(FileItemRow item)
        {
            var confirm = MessageBox.Show(
                $"Delete '{item.Name}'?",
                "Confirm Delete",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning
            );
            if (confirm != MessageBoxResult.Yes)
                return;
            try
            {
                if (item.IsDirectory)
                    Directory.Delete(item.FullPath, true);
                else
                    File.Delete(item.FullPath);
                LoadDirectory(PathBox.Text.Trim());
                StatusText.Text = $"Deleted: {item.Name}";
                ActionHistoryService.Log($"FileExplorer: Deleted '{item.Name}'");
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Delete failed: {ex.Message}";
            }
        }

        private void ShowProperties(FileItemRow item)
        {
            try
            {
                var info = item.IsDirectory
                    ? (FileSystemInfo)new DirectoryInfo(item.FullPath)
                    : new FileInfo(item.FullPath);
                var props = new System.Text.StringBuilder();
                props.AppendLine($"Name:      {info.Name}");
                props.AppendLine($"Full Path: {info.FullName}");
                props.AppendLine($"Type:      {(item.IsDirectory ? "Folder" : item.Type)}");
                if (!item.IsDirectory && info is FileInfo fi)
                    props.AppendLine($"Size:      {FormatBytes(fi.Length)}");
                props.AppendLine($"Created:   {info.CreationTime:yyyy-MM-dd HH:mm:ss}");
                props.AppendLine($"Modified:  {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
                props.AppendLine($"Accessed:  {info.LastAccessTime:yyyy-MM-dd HH:mm:ss}");
                props.AppendLine($"Attributes:{info.Attributes}");
                props.AppendLine($"Read-only: {info.Attributes.HasFlag(FileAttributes.ReadOnly)}");
                props.AppendLine($"Hidden:    {info.Attributes.HasFlag(FileAttributes.Hidden)}");

                var dlg = new Window
                {
                    Title = $"Properties — {item.Name}",
                    Width = 460,
                    Height = 300,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = Window.GetWindow(this),
                    Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1F, 0x28)),
                    WindowStyle = WindowStyle.ToolWindow,
                    ResizeMode = ResizeMode.NoResize,
                };
                var tb = new TextBox
                {
                    Text = props.ToString(),
                    IsReadOnly = true,
                    Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x25, 0x30)),
                    Foreground = new SolidColorBrush(Color.FromRgb(0xCC, 0xDD, 0xD4)),
                    CaretBrush = Brushes.White,
                    BorderThickness = new Thickness(0),
                    FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
                    FontSize = 12,
                    Padding = new Thickness(12),
                    TextWrapping = TextWrapping.Wrap,
                    AcceptsReturn = true,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                };
                dlg.Content = tb;
                dlg.ShowDialog();
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Properties failed: {ex.Message}";
            }
        }

        // ── Shell icon extraction ────────────────────────────────

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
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

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(
            string pszPath,
            uint dwFileAttributes,
            ref SHFILEINFO psfi,
            uint cbSizeFileInfo,
            uint uFlags
        );

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        private const uint SHGFI_ICON = 0x000000100;
        private const uint SHGFI_SMALLICON = 0x000000001;

        private static BitmapSource? GetShellIcon(string path)
        {
            try
            {
                var info = new SHFILEINFO();
                var result = SHGetFileInfo(
                    path,
                    0,
                    ref info,
                    (uint)Marshal.SizeOf(info),
                    SHGFI_ICON | SHGFI_SMALLICON
                );
                if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero)
                    return null;

                var src = Imaging.CreateBitmapSourceFromHIcon(
                    info.hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions()
                );
                src.Freeze();
                DestroyIcon(info.hIcon);
                return src;
            }
            catch
            {
                return null;
            }
        }
    }
}
