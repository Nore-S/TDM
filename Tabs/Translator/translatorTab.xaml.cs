using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TDM.Services;

namespace TDM.Tabs.Translator
{
    public partial class TranslatorTab : UserControl
    {
        private sealed class LanguageOption
        {
            public string Name { get; }
            public string Code { get; }

            public LanguageOption(string name, string code)
            {
                Name = name;
                Code = code;
            }
        }

        private readonly List<LanguageOption> _sourceLanguages =
            new()
            {
                new LanguageOption("Auto Detect", "auto"),
                new LanguageOption("English", "en"),
                new LanguageOption("Norwegian", "no"),
                new LanguageOption("Swedish", "sv"),
                new LanguageOption("Danish", "da"),
                new LanguageOption("German", "de"),
                new LanguageOption("French", "fr"),
                new LanguageOption("Spanish", "es"),
                new LanguageOption("Italian", "it"),
                new LanguageOption("Portuguese", "pt"),
                new LanguageOption("Dutch", "nl"),
                new LanguageOption("Polish", "pl"),
                new LanguageOption("Czech", "cs"),
                new LanguageOption("Ukrainian", "uk"),
                new LanguageOption("Russian", "ru"),
                new LanguageOption("Turkish", "tr"),
                new LanguageOption("Arabic", "ar"),
                new LanguageOption("Hindi", "hi"),
                new LanguageOption("Chinese", "zh"),
                new LanguageOption("Japanese", "ja"),
                new LanguageOption("Korean", "ko"),
            };

        private readonly List<LanguageOption> _targetLanguages;

        public TranslatorTab()
        {
            InitializeComponent();

            _targetLanguages = _sourceLanguages.Where(l => l.Code != "auto").ToList();

            SourceLangCombo.ItemsSource = _sourceLanguages;
            SourceLangCombo.DisplayMemberPath = nameof(LanguageOption.Name);
            SourceLangCombo.SelectedValuePath = nameof(LanguageOption.Code);
            SourceLangCombo.SelectedValue = "auto";

            TargetLangCombo.ItemsSource = _targetLanguages;
            TargetLangCombo.DisplayMemberPath = nameof(LanguageOption.Name);
            TargetLangCombo.SelectedValuePath = nameof(LanguageOption.Code);
            TargetLangCombo.SelectedValue = "en";

            StatusText.Text = "Enter text and click Translate.";
        }

        private async void TranslateBtn_Click(object sender, RoutedEventArgs e)
        {
            await TranslateAsync();
        }

        private async Task TranslateAsync()
        {
            var input = InputTextBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(input))
            {
                StatusText.Text = "Type text to translate.";
                return;
            }

            var source = SourceLangCombo.SelectedValue?.ToString() ?? "auto";
            var target = TargetLangCombo.SelectedValue?.ToString() ?? "en";

            TranslateBtn.IsEnabled = false;
            StatusText.Text = "Translating...";

            try
            {
                var translated = await TranslationService.TranslateAsync(input, source, target);
                OutputTextBox.Text = translated.Text;
                StatusText.Text = $"Translated via {translated.Provider}.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Translation failed: {ex.Message}";
            }
            finally
            {
                TranslateBtn.IsEnabled = true;
            }
        }

        private void SwapBtn_Click(object sender, RoutedEventArgs e)
        {
            var source = SourceLangCombo.SelectedValue?.ToString() ?? "auto";
            var target = TargetLangCombo.SelectedValue?.ToString() ?? "en";

            if (source == "auto")
            {
                StatusText.Text = "Set a source language before swapping.";
                return;
            }

            SourceLangCombo.SelectedValue = target;
            TargetLangCombo.SelectedValue = source;

            var currentInput = InputTextBox.Text;
            InputTextBox.Text = OutputTextBox.Text;
            OutputTextBox.Text = currentInput;
        }

        private void CopyBtn_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(OutputTextBox.Text))
            {
                StatusText.Text = "Nothing to copy yet.";
                return;
            }

            Clipboard.SetText(OutputTextBox.Text);
            StatusText.Text = "Translated text copied.";
        }

        private void ClearBtn_Click(object sender, RoutedEventArgs e)
        {
            InputTextBox.Clear();
            OutputTextBox.Clear();
            StatusText.Text = "Cleared.";
            InputTextBox.Focus();
        }

        private async void InputTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (
                e.Key == Key.Enter
                && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            )
            {
                e.Handled = true;
                await TranslateAsync();
            }
        }
    }
}
