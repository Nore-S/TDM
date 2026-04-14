using System;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace TDM.Tabs.Settings
{
    public partial class SettingsTab : UserControl
    {
        private static readonly string SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TDM"
        );

        private static readonly string SettingsFile = Path.Combine(SettingsDir, "settings.json");

        public SettingsTab()
        {
            InitializeComponent();
            LoadSettings();
        }

        private void Save_Click(object sender, RoutedEventArgs e) => SaveSettings();

        private void Reload_Click(object sender, RoutedEventArgs e) => LoadSettings();

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            ConfirmCriticalCheck.IsChecked = true;
            LoggingCheck.IsChecked = true;
            StartWithWindowsCheck.IsChecked = false;
            ThemeCombo.SelectedIndex = 0;
            RefreshIntervalCombo.SelectedIndex = 0;
            StatusText.Text = "Defaults loaded in UI (not saved yet).";
        }

        private void SaveSettings()
        {
            try
            {
                Directory.CreateDirectory(SettingsDir);

                var data = new SettingsData
                {
                    ConfirmCritical = ConfirmCriticalCheck.IsChecked == true,
                    LoggingEnabled = LoggingCheck.IsChecked == true,
                    StartWithWindows = StartWithWindowsCheck.IsChecked == true,
                    Theme =
                        (ThemeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Dark",
                    RefreshIntervalSeconds = ParseComboInt(RefreshIntervalCombo, 1),
                };

                var json = JsonSerializer.Serialize(
                    data,
                    new JsonSerializerOptions { WriteIndented = true }
                );
                File.WriteAllText(SettingsFile, json);

                StatusText.Text = $"Saved: {SettingsFile}";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Save failed: {ex.Message}";
            }
        }

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile))
                {
                    StatusText.Text = "No saved settings yet.";
                    return;
                }

                var json = File.ReadAllText(SettingsFile);
                var data = JsonSerializer.Deserialize<SettingsData>(json);
                if (data == null)
                {
                    StatusText.Text = "Settings file invalid.";
                    return;
                }

                ConfirmCriticalCheck.IsChecked = data.ConfirmCritical;
                LoggingCheck.IsChecked = data.LoggingEnabled;
                StartWithWindowsCheck.IsChecked = data.StartWithWindows;
                ThemeCombo.SelectedIndex = data.Theme.Equals(
                    "Light",
                    StringComparison.OrdinalIgnoreCase
                )
                    ? 1
                    : 0;

                var intervalIndex = data.RefreshIntervalSeconds switch
                {
                    1 => 0,
                    2 => 1,
                    5 => 2,
                    10 => 3,
                    _ => 0,
                };
                RefreshIntervalCombo.SelectedIndex = intervalIndex;

                StatusText.Text = $"Loaded: {SettingsFile}";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Load failed: {ex.Message}";
            }
        }

        private static int ParseComboInt(ComboBox combo, int fallback)
        {
            var value = (combo.SelectedItem as ComboBoxItem)?.Content?.ToString();
            return int.TryParse(value, out var result) ? result : fallback;
        }

        private sealed class SettingsData
        {
            public bool ConfirmCritical { get; set; } = true;
            public bool LoggingEnabled { get; set; } = true;
            public bool StartWithWindows { get; set; }
            public string Theme { get; set; } = "Dark";
            public int RefreshIntervalSeconds { get; set; } = 1;
        }
    }
}
