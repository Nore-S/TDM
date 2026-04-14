using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TDM.Tabs.Scripts
{
    public partial class ScriptsTab : UserControl
    {
        public ScriptsTab()
        {
            InitializeComponent();
        }

        private async void RunButton_Click(object sender, RoutedEventArgs e)
        {
            var script = ScriptInputBox.Text;
            if (string.IsNullOrWhiteSpace(script))
            {
                StatusText.Text = "Script is empty.";
                return;
            }

            RunButton.IsEnabled = false;
            ScriptOutputBox.Text = "";
            StatusText.Text = "Running...";

            string? tempFile = null;

            try
            {
                var selected =
                    (ScriptTypeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString()
                    ?? "PowerShell";
                var isCmd = selected.Equals("CMD", StringComparison.OrdinalIgnoreCase);

                tempFile = Path.Combine(
                    Path.GetTempPath(),
                    $"tdm_{Guid.NewGuid():N}{(isCmd ? ".cmd" : ".ps1")}"
                );

                await File.WriteAllTextAsync(tempFile, script);

                var psi = new ProcessStartInfo
                {
                    FileName = isCmd ? "cmd.exe" : "powershell.exe",
                    Arguments = isCmd
                        ? $"/c \"{tempFile}\""
                        : $"-NoProfile -ExecutionPolicy Bypass -File \"{tempFile}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };

                using var proc = new Process { StartInfo = psi };
                proc.Start();

                Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
                Task<string> errTask = proc.StandardError.ReadToEndAsync();

                await proc.WaitForExitAsync();

                var output = await outTask;
                var error = await errTask;

                ScriptOutputBox.Text =
                    (string.IsNullOrWhiteSpace(output) ? "" : output)
                    + (string.IsNullOrWhiteSpace(error) ? "" : $"\n[stderr]\n{error}")
                    + $"\n\nExitCode: {proc.ExitCode}";

                StatusText.Text = $"Done (exit {proc.ExitCode})";
            }
            catch (Exception ex)
            {
                ScriptOutputBox.Text = ex.ToString();
                StatusText.Text = "Execution failed.";
            }
            finally
            {
                RunButton.IsEnabled = true;
                if (!string.IsNullOrWhiteSpace(tempFile))
                {
                    try
                    {
                        File.Delete(tempFile);
                    }
                    catch { }
                }
            }
        }

        private void ClearOutput_Click(object sender, RoutedEventArgs e)
        {
            ScriptOutputBox.Text = "";
            StatusText.Text = "Output cleared.";
        }
    }
}
