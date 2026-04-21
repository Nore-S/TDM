using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TDM.Tabs.EnvVars
{
    public partial class EnvVarsTab : UserControl
    {
        private sealed class EnvVarRow
        {
            public string Name { get; init; } = "";
            public string Value { get; init; } = "";
            public string Scope { get; init; } = "";
            public bool IsUserScope { get; init; }
        }

        private List<EnvVarRow> _allRows = new();

        public EnvVarsTab()
        {
            InitializeComponent();
            SearchBox.Text = "Search variables...";
            SearchBox.GotFocus += (_, _) =>
            {
                if (SearchBox.Text == "Search variables...")
                    SearchBox.Text = "";
            };
            SearchBox.LostFocus += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(SearchBox.Text))
                    SearchBox.Text = "Search variables...";
            };
            _ = LoadVariablesAsync();
        }

        private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
        {
            await LoadVariablesAsync();
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyFilter();
        }

        private async Task LoadVariablesAsync()
        {
            RefreshBtn.IsEnabled = false;
            StatusText.Text = "Loading environment variables...";

            try
            {
                var rows = await Task.Run(() =>
                {
                    var list = new List<EnvVarRow>();

                    AddVariables(
                        list,
                        Environment.GetEnvironmentVariables(EnvironmentVariableTarget.User),
                        isUser: true,
                        scope: "User"
                    );
                    AddVariables(
                        list,
                        Environment.GetEnvironmentVariables(EnvironmentVariableTarget.Machine),
                        isUser: false,
                        scope: "Machine"
                    );

                    return list
                        .OrderBy(r => r.Scope, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                });

                _allRows = rows;
                ApplyFilter();
                StatusText.Text = $"Loaded {_allRows.Count} variables.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Failed to load variables: {ex.Message}";
            }
            finally
            {
                RefreshBtn.IsEnabled = true;
            }
        }

        private static void AddVariables(
            List<EnvVarRow> list,
            IDictionary variables,
            bool isUser,
            string scope
        )
        {
            foreach (DictionaryEntry entry in variables)
            {
                list.Add(
                    new EnvVarRow
                    {
                        Name = entry.Key?.ToString() ?? "",
                        Value = entry.Value?.ToString() ?? "",
                        Scope = scope,
                        IsUserScope = isUser,
                    }
                );
            }
        }

        private void ApplyFilter()
        {
            var query = SearchBox.Text?.Trim() ?? "";
            if (query == "Search variables...")
                query = "";

            var filtered = string.IsNullOrWhiteSpace(query)
                ? _allRows
                : _allRows
                    .Where(r =>
                        r.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || r.Value.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || r.Scope.Contains(query, StringComparison.OrdinalIgnoreCase)
                    )
                    .ToList();

            EnvListView.ItemsSource = filtered;
        }

        private async void SetUserVarBtn_Click(object sender, RoutedEventArgs e)
        {
            var name = VarNameBox.Text?.Trim() ?? "";
            var value = VarValueBox.Text ?? "";

            if (string.IsNullOrWhiteSpace(name))
            {
                StatusText.Text = "Variable name is required.";
                return;
            }

            try
            {
                Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User);
                StatusText.Text = $"Set user variable '{name}'.";
                await LoadVariablesAsync();
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Failed to set variable: {ex.Message}";
            }
        }

        private async void DeleteSelectedBtn_Click(object sender, RoutedEventArgs e)
        {
            if (EnvListView.SelectedItem is not EnvVarRow row)
            {
                StatusText.Text = "Select a variable first.";
                return;
            }

            if (!row.IsUserScope)
            {
                StatusText.Text = "Only user variables can be deleted from this tab.";
                return;
            }

            try
            {
                Environment.SetEnvironmentVariable(row.Name, null, EnvironmentVariableTarget.User);
                StatusText.Text = $"Deleted user variable '{row.Name}'.";
                await LoadVariablesAsync();
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Failed to delete variable: {ex.Message}";
            }
        }

        private void CopyValueBtn_Click(object sender, RoutedEventArgs e)
        {
            if (EnvListView.SelectedItem is not EnvVarRow row)
            {
                StatusText.Text = "Select a variable first.";
                return;
            }

            Clipboard.SetText(row.Value ?? "");
            StatusText.Text = "Variable value copied.";
        }

        private void EnvListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (EnvListView.SelectedItem is not EnvVarRow row)
                return;

            VarNameBox.Text = row.Name;
            VarValueBox.Text = row.Value;
        }
    }
}
