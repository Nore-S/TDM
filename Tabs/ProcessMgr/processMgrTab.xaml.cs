using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TDM.Models;
using TDM.Services;

namespace TDM.Tabs.ProcessMgr
{
    public partial class ProcessMgrTab : UserControl
    {
        private List<ProcessItemRow> _allProcesses = new();
        private string _sortColumn = "Name";
        private ListSortDirection _sortDir = ListSortDirection.Ascending;
        private readonly DispatcherTimer _searchDebounce;
        private bool _showMainOnly;

        public ProcessMgrTab()
        {
            InitializeComponent();
            _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _searchDebounce.Tick += (_, _) =>
            {
                _searchDebounce.Stop();
                ApplyFilter();
            };
            Loaded += async (_, _) => await RefreshProcesses();

            SystemMonitorService.EnsureStarted();
            SystemMonitorService.Updated += OnSystemUpdated;
            Unloaded += (_, _) => SystemMonitorService.Updated -= OnSystemUpdated;
        }

        private void OnSystemUpdated()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(OnSystemUpdated);
                return;
            }
            var sys = SystemMonitorService.SystemUsage;
            PmCpuText.Text = $"{sys.CpuPercent}%";
            PmRamText.Text = $"{sys.RamUsedGB:0.0} GB";
            var uptime = sys.Uptime;
            PmUptimeText.Text = SystemMonitorService.FormatUptime(uptime);
            var c =
                uptime.TotalHours >= 72 ? "#FF6B6B"
                : uptime.TotalHours >= 12 ? "#FFB347"
                : "#FFB84C";
            PmUptimeText.Foreground = new SolidColorBrush(
                (Color)System.Windows.Media.ColorConverter.ConvertFromString(c)
            );
        }

        // ── Public API (called from AppMgr) ──────────────────────

        public void SearchFor(string text)
        {
            SearchBox.Text = text;
            SearchBox.Focus();
        }

        public void SelectProcess(string name)
        {
            SearchBox.Text = name;
            Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                () =>
                {
                    var match = ProcessListView
                        .Items.Cast<ProcessItemRow>()
                        .FirstOrDefault(r =>
                            r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                        );
                    if (match != null)
                    {
                        ProcessListView.SelectedItem = match;
                        ProcessListView.ScrollIntoView(match);
                    }
                }
            );
        }

        // ── Toolbar ──────────────────────────────────────────────

        private async void Refresh_Click(object sender, RoutedEventArgs e) =>
            await RefreshProcesses();

        private void KillSelected_Click(object sender, RoutedEventArgs e)
        {
            var items = ProcessListView.SelectedItems.Cast<ProcessItemRow>().ToList();
            if (items.Count == 0)
            {
                StatusText.Text = "No process selected.";
                return;
            }

            var msg =
                items.Count == 1
                    ? $"Kill '{items[0].Name}' (PID {items[0].PID})?"
                    : $"Kill {items.Count} selected processes?";

            if (
                MessageBox.Show(
                    msg,
                    "Confirm Kill",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning
                ) != MessageBoxResult.Yes
            )
                return;

            int killed = 0;
            foreach (var row in items)
            {
                try
                {
                    Process.GetProcessById(row.PID).Kill();
                    killed++;
                }
                catch
                { /* already exited */
                }
            }
            StatusText.Text = $"Killed {killed} process(es).";
            _ = RefreshProcesses();
        }

        private void MainOnlyToggle_Click(object sender, RoutedEventArgs e)
        {
            _showMainOnly = MainOnlyToggle.IsChecked == true;
            ApplyFilter();
        }

        // ── Search ───────────────────────────────────────────────

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            SearchClearBtn.Visibility = string.IsNullOrEmpty(SearchBox.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }

        private void ClearSearch_Click(object sender, RoutedEventArgs e)
        {
            SearchBox.Clear();
            SearchBox.Focus();
        }

        // ── Column sorting ───────────────────────────────────────

        private void ColumnHeader_Click(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not GridViewColumnHeader header || header.Column == null)
                return;
            var col =
                (header.Column.DisplayMemberBinding as System.Windows.Data.Binding)?.Path.Path
                ?? "";
            if (string.IsNullOrEmpty(col))
                return;

            if (_sortColumn == col)
                _sortDir =
                    _sortDir == ListSortDirection.Ascending
                        ? ListSortDirection.Descending
                        : ListSortDirection.Ascending;
            else
            {
                _sortColumn = col;
                _sortDir = ListSortDirection.Ascending;
            }
            ApplyFilter();
        }

        // ── Core load / filter ───────────────────────────────────

        private async Task RefreshProcesses()
        {
            StatusText.Text = "Loading...";
            try
            {
                var rows = await Task.Run(() =>
                {
                    return Process
                        .GetProcesses()
                        .Select(p =>
                        {
                            bool hasWindow;
                            try
                            {
                                hasWindow = p.MainWindowHandle != IntPtr.Zero;
                            }
                            catch
                            {
                                hasWindow = false;
                            }
                            var row = new ProcessItemRow
                            {
                                Name = p.ProcessName,
                                PID = p.Id,
                                HasMainWindow = hasWindow,
                                MemoryMB = SafeMemoryMb(p),
                                StartTime = SafeStartTime(p),
                                FilePath = SafeFilePath(p),
                            };
                            row.ParentPID = GetParentPID(p.Id);
                            row.User = GetProcessUserFast(p);
                            return row;
                        })
                        .ToList();
                });

                _allProcesses = rows;

                // Extract icons in batches to avoid freezing the UI
                await LoadProcessIconsAsync(rows);

                ApplyFilter();
                StatusText.Text = $"Loaded {rows.Count} processes.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Refresh failed: {ex.Message}";
            }
        }

        private async Task LoadProcessIconsAsync(List<ProcessItemRow> rows)
        {
            const int batchSize = 50;
            for (int i = 0; i < rows.Count; i += batchSize)
            {
                var batch = rows.Skip(i).Take(batchSize).ToList();
                foreach (var row in batch)
                    row.Icon = GetFileIcon(row.FilePath);

                // Yield to UI thread between batches
                await Task.Delay(4);
            }
        }

        private void ApplyFilter()
        {
            var query = SearchBox.Text?.Trim() ?? "";
            IEnumerable<ProcessItemRow> filtered = _allProcesses;

            if (!string.IsNullOrEmpty(query))
            {
                filtered = filtered.Where(r =>
                    r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || r.PID.ToString().Contains(query)
                    || (r.FilePath ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (r.User ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)
                );
            }

            if (_showMainOnly)
            {
                // Build a set of process names that have at least one instance with a main window
                var namesWithWindow = new HashSet<string>(
                    _allProcesses.Where(r => r.HasMainWindow).Select(r => r.Name),
                    StringComparer.OrdinalIgnoreCase
                );

                filtered = filtered.Where(r =>
                {
                    // If this process name has any instance with a main window,
                    // only keep the instances that actually have one
                    if (namesWithWindow.Contains(r.Name))
                        return r.HasMainWindow;

                    // For processes with no windowed instances (services, background),
                    // keep only one per unique name (lowest PID = the original)
                    return r.PID
                        == _allProcesses
                            .Where(x =>
                                string.Equals(x.Name, r.Name, StringComparison.OrdinalIgnoreCase)
                            )
                            .Min(x => x.PID);
                });
            }

            var sorted = _sortColumn switch
            {
                "PID" => _sortDir == ListSortDirection.Ascending
                    ? filtered.OrderBy(r => r.PID)
                    : filtered.OrderByDescending(r => r.PID),
                "ParentPID" => _sortDir == ListSortDirection.Ascending
                    ? filtered.OrderBy(r => r.ParentPID)
                    : filtered.OrderByDescending(r => r.ParentPID),
                "MemoryMB" => _sortDir == ListSortDirection.Ascending
                    ? filtered.OrderBy(r => double.TryParse(r.MemoryMB, out var v) ? v : 0)
                    : filtered.OrderByDescending(r =>
                        double.TryParse(r.MemoryMB, out var v) ? v : 0
                    ),
                "User" => _sortDir == ListSortDirection.Ascending
                    ? filtered.OrderBy(r => r.User)
                    : filtered.OrderByDescending(r => r.User),
                "FilePath" => _sortDir == ListSortDirection.Ascending
                    ? filtered.OrderBy(r => r.FilePath)
                    : filtered.OrderByDescending(r => r.FilePath),
                "StartTime" => _sortDir == ListSortDirection.Ascending
                    ? filtered.OrderBy(r => r.StartTime)
                    : filtered.OrderByDescending(r => r.StartTime),
                _ => _sortDir == ListSortDirection.Ascending
                    ? filtered.OrderBy(r => r.Name)
                    : filtered.OrderByDescending(r => r.Name),
            };

            var list = sorted.ToList();
            ProcessListView.ItemsSource = list;
            CountText.Text = $"{list.Count} / {_allProcesses.Count}";
        }

        // ── Context menu (code-behind, uses shared MenuHelper) ─────────

        private static readonly Brush _pmAccent = new SolidColorBrush(
            Color.FromRgb(0xFF, 0xB8, 0x4C)
        );

        private void ProcessListView_RightClick(
            object sender,
            System.Windows.Input.MouseButtonEventArgs e
        )
        {
            // Only show menu when clicking on an actual row
            var dep = e.OriginalSource as DependencyObject;
            while (dep != null && dep is not ListViewItem)
                dep = VisualTreeHelper.GetParent(dep);
            if (dep is not ListViewItem)
                return;

            var row = ProcessListView.SelectedItem as ProcessItemRow;
            if (row == null)
                return;
            e.Handled = true;

            var text = MenuHelper.Text;
            var accent = _pmAccent;
            var danger = MenuHelper.Red;
            var orange = MenuHelper.Orange;
            var blue = MenuHelper.Blue;
            var green = MenuHelper.Green;

            var cm = MenuHelper.MakeMenu();

            // ── Quick action bar ──
            var qPanel = new StackPanel { Orientation = Orientation.Horizontal };
            qPanel.Children.Add(
                MenuHelper.MakeQuickBtn(
                    "💀",
                    "Kill Process",
                    danger,
                    cm,
                    () =>
                    {
                        try
                        {
                            Process.GetProcessById(row.PID).Kill();
                            StatusText.Text = $"Killed PID {row.PID}";
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Kill failed: {ex.Message}";
                        }
                        _ = RefreshProcesses();
                    }
                )
            );
            qPanel.Children.Add(
                MenuHelper.MakeQuickBtn(
                    "🌳",
                    "Kill Process Tree",
                    danger,
                    cm,
                    () =>
                    {
                        try
                        {
                            Process.GetProcessById(row.PID).Kill(true);
                            StatusText.Text = $"Killed tree for PID {row.PID}";
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Kill tree failed: {ex.Message}";
                        }
                        _ = RefreshProcesses();
                    }
                )
            );
            qPanel.Children.Add(
                MenuHelper.MakeQuickBtn(
                    "🔄",
                    "Restart Process",
                    orange,
                    cm,
                    async () =>
                    {
                        if (string.IsNullOrEmpty(row.FilePath) || row.FilePath == "?")
                            return;
                        var path = row.FilePath;
                        try
                        {
                            Process.GetProcessById(row.PID).Kill(true);
                            await Task.Delay(500);
                            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                            StatusText.Text = $"Restarted: {Path.GetFileName(path)}";
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Restart failed: {ex.Message}";
                        }
                        _ = RefreshProcesses();
                    }
                )
            );
            qPanel.Children.Add(
                MenuHelper.MakeQuickBtn(
                    "📋",
                    "Copy PID",
                    text,
                    cm,
                    () =>
                    {
                        Clipboard.SetText(row.PID.ToString());
                        StatusText.Text = $"Copied PID {row.PID}";
                    }
                )
            );
            cm.Items.Add(MenuHelper.MakeQuickBar(qPanel));
            cm.Items.Add(MenuHelper.MakeSep());

            // ── Actions ► ──
            var actionsCat = MenuHelper.MakeCategory("Actions", accent);
            actionsCat.Items.Add(
                MenuHelper.MakeItem(
                    "💀  Kill Process",
                    danger,
                    () =>
                    {
                        try
                        {
                            Process.GetProcessById(row.PID).Kill();
                            StatusText.Text = $"Killed PID {row.PID}";
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Kill failed: {ex.Message}";
                        }
                        _ = RefreshProcesses();
                    }
                )
            );
            actionsCat.Items.Add(
                MenuHelper.MakeItem(
                    "🌳  Kill Process Tree",
                    danger,
                    () =>
                    {
                        try
                        {
                            Process.GetProcessById(row.PID).Kill(true);
                            StatusText.Text = $"Killed tree for PID {row.PID}";
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Kill tree failed: {ex.Message}";
                        }
                        _ = RefreshProcesses();
                    }
                )
            );
            actionsCat.Items.Add(MenuHelper.MakeSep());
            actionsCat.Items.Add(
                MenuHelper.MakeItem(
                    "🔄  Restart Process",
                    orange,
                    async () =>
                    {
                        if (string.IsNullOrEmpty(row.FilePath) || row.FilePath == "?")
                            return;
                        var path = row.FilePath;
                        try
                        {
                            Process.GetProcessById(row.PID).Kill(true);
                            await Task.Delay(500);
                            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                            StatusText.Text = $"Restarted: {Path.GetFileName(path)}";
                        }
                        catch (Exception ex)
                        {
                            StatusText.Text = $"Restart failed: {ex.Message}";
                        }
                        _ = RefreshProcesses();
                    },
                    enabled: !string.IsNullOrEmpty(row.FilePath) && row.FilePath != "?"
                )
            );
            cm.Items.Add(actionsCat);

            // ── Navigate ► ──
            var navCat = MenuHelper.MakeCategory("Navigate", accent);
            navCat.Items.Add(
                MenuHelper.MakeItem(
                    "🔍  Find Main Process",
                    blue,
                    () =>
                    {
                        if (row.ParentPID == null)
                            return;
                        var parent = ProcessListView
                            .Items.Cast<ProcessItemRow>()
                            .FirstOrDefault(x => x.PID == row.ParentPID.Value);
                        if (parent != null)
                        {
                            ProcessListView.SelectedItem = parent;
                            ProcessListView.ScrollIntoView(parent);
                        }
                    },
                    enabled: row.ParentPID != null
                )
            );
            navCat.Items.Add(
                MenuHelper.MakeItem(
                    "☑️  Select All Instances",
                    blue,
                    () =>
                    {
                        ProcessListView.SelectedItems.Clear();
                        foreach (ProcessItemRow item in ProcessListView.Items)
                            if (item.Name.Equals(row.Name, StringComparison.OrdinalIgnoreCase))
                                ProcessListView.SelectedItems.Add(item);
                        StatusText.Text =
                            $"Selected {ProcessListView.SelectedItems.Count} instances of '{row.Name}'";
                    }
                )
            );
            navCat.Items.Add(MenuHelper.MakeSep());
            bool hasPath = !string.IsNullOrEmpty(row.FilePath) && row.FilePath != "?";
            navCat.Items.Add(
                MenuHelper.MakeItem(
                    "📂  Open File Location",
                    green,
                    () =>
                    {
                        try
                        {
                            Process.Start("explorer.exe", $"/select,\"{row.FilePath}\"");
                        }
                        catch { }
                    },
                    enabled: hasPath
                )
            );
            navCat.Items.Add(
                MenuHelper.MakeItem(
                    "📁  Open in TDM File Explorer",
                    green,
                    () =>
                    {
                        var dir = Path.GetDirectoryName(row.FilePath);
                        if (
                            !string.IsNullOrEmpty(dir)
                            && Application.Current.MainWindow is MainWindow mw
                        )
                            mw.NavigateToFileExplorer(dir);
                    },
                    enabled: hasPath
                )
            );
            cm.Items.Add(navCat);

            cm.Items.Add(MenuHelper.MakeSep());

            // ── Clipboard ► ──
            var clipCat = MenuHelper.MakeCategory("Clipboard", accent);
            clipCat.Items.Add(
                MenuHelper.MakeItem(
                    "📋  Copy PID",
                    text,
                    () =>
                    {
                        Clipboard.SetText(row.PID.ToString());
                        StatusText.Text = $"Copied PID {row.PID}";
                    }
                )
            );
            clipCat.Items.Add(
                MenuHelper.MakeItem(
                    "📎  Copy Path",
                    text,
                    () =>
                    {
                        if (!string.IsNullOrEmpty(row.FilePath) && row.FilePath != "?")
                        {
                            Clipboard.SetText(row.FilePath);
                            StatusText.Text = "Copied path";
                        }
                    },
                    enabled: hasPath
                )
            );
            cm.Items.Add(clipCat);

            ProcessListView.ContextMenu = cm;
            cm.PlacementTarget = ProcessListView;
            cm.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            cm.IsOpen = true;
        }

        // ── Helpers ──────────────────────────────────────────────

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

        private static string SafeFilePath(Process p)
        {
            try
            {
                return p.MainModule?.FileName ?? "?";
            }
            catch
            {
                return "?";
            }
        }

        // ── Win32: fast user lookup ──────────────────────────────

        private static string GetProcessUserFast(Process p)
        {
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(p.Handle, TOKEN_QUERY, out token))
                    return "?";

                GetTokenInformation(
                    token,
                    TOKEN_INFORMATION_CLASS.TokenUser,
                    IntPtr.Zero,
                    0,
                    out int len
                );
                IntPtr buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (
                        !GetTokenInformation(
                            token,
                            TOKEN_INFORMATION_CLASS.TokenUser,
                            buf,
                            len,
                            out _
                        )
                    )
                        return "?";

                    var sid = Marshal.PtrToStructure<TOKEN_USER>(buf).User.Sid;
                    var account = new SecurityIdentifier(sid).Translate(typeof(NTAccount));
                    return account.Value;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            catch
            {
                return "?";
            }
            finally
            {
                if (token != IntPtr.Zero)
                    CloseHandle(token);
            }
        }

        // ── Win32: parent PID ────────────────────────────────────

        private static int? GetParentPID(int pid)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (handle == IntPtr.Zero)
                    return null;

                var pbi = new PROCESS_BASIC_INFORMATION();
                int status = NtQueryInformationProcess(
                    handle,
                    0,
                    ref pbi,
                    Marshal.SizeOf(pbi),
                    out _
                );
                return status == 0 ? (int)pbi.InheritedFromUniqueProcessId : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (handle != IntPtr.Zero)
                    CloseHandle(handle);
            }
        }

        // ── P/Invoke declarations ────────────────────────────────

        private const int TOKEN_QUERY = 0x0008;
        private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        private enum TOKEN_INFORMATION_CLASS
        {
            TokenUser = 1,
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_USER
        {
            public SID_AND_ATTRIBUTES User;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SID_AND_ATTRIBUTES
        {
            public IntPtr Sid;
            public int Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr ExitStatus;
            public IntPtr PebBaseAddress;
            public IntPtr AffinityMask;
            public IntPtr BasePriority;
            public IntPtr UniqueProcessId;
            public IntPtr InheritedFromUniqueProcessId;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(
            IntPtr ProcessHandle,
            int DesiredAccess,
            out IntPtr TokenHandle
        );

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr TokenHandle,
            TOKEN_INFORMATION_CLASS TokenInformationClass,
            IntPtr TokenInformation,
            int TokenInformationLength,
            out int ReturnLength
        );

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(
            int dwDesiredAccess,
            bool bInheritHandle,
            int dwProcessId
        );

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            IntPtr processHandle,
            int processInformationClass,
            ref PROCESS_BASIC_INFORMATION processInformation,
            int processInformationLength,
            out int returnLength
        );

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr ExtractAssociatedIcon(
            IntPtr hInst,
            string lpIconPath,
            ref ushort lpiIcon
        );

        private static readonly Dictionary<string, BitmapSource?> _iconCache = new(
            StringComparer.OrdinalIgnoreCase
        );

        private static BitmapSource? GetFileIcon(string? filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return null;

            if (_iconCache.TryGetValue(filePath, out var cached))
                return cached;

            try
            {
                ushort idx = 0;
                var hIcon = ExtractAssociatedIcon(IntPtr.Zero, filePath, ref idx);
                if (hIcon == IntPtr.Zero)
                    return null;

                var src = Imaging.CreateBitmapSourceFromHIcon(
                    hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions()
                );
                src.Freeze();
                DestroyIcon(hIcon);
                _iconCache[filePath] = src;
                return src;
            }
            catch
            {
                _iconCache[filePath] = null;
                return null;
            }
        }
    }
}
