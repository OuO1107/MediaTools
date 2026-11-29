#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class SettingsPage : Page
    {
        private bool _updating = true;
        private readonly App _app;
        private readonly SettingsService _settings;

        public SettingsPage()
        {
            _app = (App)Application.Current;
            _settings = _app.Settings;
            InitializeComponent();
            ShowSavedSettings();
            SettingsEditor.IsEnabled = _settings.CanSave;
            SettingsLocation.Text = _settings.FilePath ?? "本地设置目录不可用。";
            if (_settings.LoadError is not null)
            {
                ShowError(_settings.LoadError, "设置只读");
            }
        }

        private void ShowSavedSettings()
        {
            _updating = true;
            try
            {
                var saved = _settings.Snapshot;
                ThemeSelector.SelectedIndex = saved.ThemeMode == "Light" ? 1 : saved.ThemeMode == "Dark" ? 2 : 0;
            }
            finally
            {
                _updating = false;
            }
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            SaveSettings();
        }

        private void SaveSettings()
        {
            // XAML 初始化与恢复快照都会触发事件，不能反过来覆盖已落盘设置。
            if (_updating || !_settings.CanSave)
            {
                return;
            }
            if (ThemeSelector.SelectedIndex < 0)
            {
                return;
            }

            // 从完整设置快照只改主题，保留整理页已保存的全部选项。
            var candidate = _settings.Snapshot;
            candidate.ThemeMode = ThemeSelector.SelectedIndex == 1 ? "Light"
                : ThemeSelector.SelectedIndex == 2 ? "Dark" : "System";
            try
            {
                _settings.Save(candidate);
                _app.ApplyTheme();
                SettingsFeedback.IsOpen = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or JsonException or InvalidOperationException or NotSupportedException)
            {
                Debug.WriteLine("[WinUI.Settings.Save] " + error);
                ShowSavedSettings();
                _app.ApplyTheme();
                ShowError($"更改未保存，已恢复上次设置。请检查本地目录权限或磁盘空间后重试。（0x{error.HResult:X8}）");
            }
        }

        private void ShowError(string message, string title = "设置未保存")
        {
            SettingsFeedback.Title = title;
            SettingsFeedback.Message = message;
            SettingsFeedback.IsOpen = true;
        }
    }
}
