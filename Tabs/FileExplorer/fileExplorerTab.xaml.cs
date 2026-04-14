using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TDM.Models;

namespace TDM.Tabs.FileExplorer
{
    public partial class FileExplorerTab : UserControl
    {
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

        private void LoadPath_Click(object sender, RoutedEventArgs e) =>
            LoadDirectory(PathBox.Text.Trim());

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

        private void LoadDirectory(string path)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    StatusText.Text = $"Path not found: {path}";
                    return;
                }

                var rows = new List<FileItemRow>();
                var dirInfo = new DirectoryInfo(path);

                foreach (var d in dirInfo.EnumerateDirectories().OrderBy(d => d.Name))
                {
                    rows.Add(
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
                    rows.Add(
                        new FileItemRow
                        {
                            Name = f.Name,
                            Type = string.IsNullOrWhiteSpace(f.Extension) ? "File" : f.Extension,
                            Size = FormatBytes(f.Length),
                            Modified = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                            FullPath = f.FullName,
                            IsDirectory = false,
                        }
                    );
                }

                FileListView.ItemsSource = rows;
                PathBox.Text = Path.GetFullPath(path);
                StatusText.Text = $"Loaded {rows.Count} items.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Load failed: {ex.Message}";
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
    }
}
