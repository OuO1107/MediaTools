#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Core;
using MediaTools.Services.AssetParser;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace MediaTools.WinUI.Pages;

public sealed partial class SettingsPage
{
    private ConfigBackupService CreateBackupService()
    {
        string configDir = _settings.FilePath is not null
            ? Path.GetDirectoryName(_settings.FilePath) ?? AppPaths.AppFolder
            : AppPaths.AppFolder;
        return new ConfigBackupService(configDir);
    }

    private void RefreshBackupSection(IReadOnlyList<InvalidConfigPath>? overrideInvalidPaths = null)
    {
        if (ExportBackupButton is null || BackupInvalidPathsText is null) return;
        bool isolated = AppPaths.IsTestIsolationEnabled;
        ConfigBackupService service = CreateBackupService();
        ExportBackupButton.IsEnabled = !isolated;
        ImportBackupButton.IsEnabled = !isolated && _settings.CanSave;
        RollbackBackupButton.IsEnabled = !isolated && _settings.CanSave && service.CanRollback();
        OpenBackupsFolderButton.IsEnabled = !isolated;

        IReadOnlyList<InvalidConfigPath> invalid = overrideInvalidPaths
            ?? ConfigBackupService.FindInvalidPaths(_settings.Snapshot, ReadCurrentParserOptionsSafe(service.ConfigDirectory));
        if (invalid.Count == 0)
        {
            BackupInvalidPathsText.Visibility = Visibility.Collapsed;
            BackupInvalidPathsText.Text = string.Empty;
        }
        else
        {
            var lines = invalid.Select(item => $"• {item.Label} 路径已失效，请重选：{item.Path}");
            BackupInvalidPathsText.Text = "检测到以下路径已失效，请重选：\n" + string.Join("\n", lines);
            BackupInvalidPathsText.Visibility = Visibility.Visible;
        }
    }

    private static ParserAppOptions? ReadCurrentParserOptionsSafe(string configDir)
    {
        try
        {
            string historyPath = Path.Combine(configDir, "asset-parser", "history.json");
            if (!File.Exists(historyPath)) return null;
            var data = JsonSerializer.Deserialize<ParserLocalData>(
                File.ReadAllText(historyPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return data?.Options;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private async void OnExportConfigBackup(object sender, RoutedEventArgs args)
    {
        if (AppPaths.IsTestIsolationEnabled || XamlRoot is null) return;
        var warningDialog = new ContentDialog
        {
            Title = "导出前安全提醒",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            PrimaryButtonText = "继续导出",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock
            {
                Text = "此单 JSON 备份包含素材解析账号的登录凭证（邮箱、密码/会话），请妥善保管，切勿外发或上传至公开位置。\n\n备份不会包含日志、缓存、整理批次及大工具本体。",
                TextWrapping = TextWrapping.Wrap
            }
        };
        if (await warningDialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = $"MediaTools-config-backup-{DateTime.Now:yyyyMMdd}.json",
                DefaultFileExtension = ".json"
            };
            picker.FileTypeChoices.Add("JSON 配置备份", new List<string> { ".json" });
            var picked = await picker.PickSaveFileAsync();
            if (picked is null) return;

            ConfigBackupService service = CreateBackupService();
            ConfigExportResult result = service.ExportToFile(
                picked.Path, _settings.Snapshot, StudioUpdateCoordinator.CurrentVersion);
            string summary = result.ContainsCredentials
                ? $"已导出单 JSON 配置备份（含登录凭证，请勿外发）：{result.OutputPath}"
                : $"已导出单 JSON 配置备份：{result.OutputPath}";
            if (!string.IsNullOrWhiteSpace(result.Warning)) summary += "\n" + result.Warning;
            BackupStatusText.Text = summary;
            BackupStatusText.Visibility = Visibility.Visible;
            Shell?.ShowToast(result.ContainsCredentials ? "已导出备份（含登录凭证，勿外发）" : "已导出配置备份", ToastSeverity.Success);
        }
        catch (Exception error)
        {
            ShowError("导出失败：" + error.Message, "未能导出配置备份");
        }
    }

    private async void OnImportConfigBackup(object sender, RoutedEventArgs args)
    {
        if (AppPaths.IsTestIsolationEnabled || !_settings.CanSave || XamlRoot is null) return;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            picker.FileTypeFilter.Add(".json");
            var picked = await picker.PickSingleFileAsync();
            if (picked is null) return;

            ConfigBackupService service = CreateBackupService();
            ConfigImportResult result = service.ImportFromFile(picked.Path);
            _settings.ReloadFromStore();
            _app.ApplyTheme();
            ShowSavedSettings(refreshTools: true);
            InitializeParserAccountSettings();
            RefreshBackupSection(result.InvalidPaths);

            var notes = new List<string> { $"已导入（{result.SourceFormat}），导入前已自动备份，可随时回滚。" };
            if (result.RestoredBossKey) notes.Add("老板键配置已恢复，若热键或绑定有变化请重启或到老板键页核对。");
            if (result.RestoredLoginState) notes.Add("登录态已按当前 Windows 账户加密恢复。");
            if (!string.IsNullOrWhiteSpace(result.Warning)) notes.Add(result.Warning);
            if (result.InvalidPaths.Count > 0) notes.Add($"发现 {result.InvalidPaths.Count} 个路径已失效，已用红字标出，请重选。");

            BackupStatusText.Text = string.Join(" ", notes);
            BackupStatusText.Visibility = Visibility.Visible;

            if (result.InvalidPaths.Count > 0)
            {
                var panel = new StackPanel { Spacing = 6 };
                panel.Children.Add(new TextBlock
                {
                    Text = "配置已导入（导入前已自动备份，可回滚），但以下路径在本机不存在或已失效，请重新选择：",
                    TextWrapping = TextWrapping.Wrap
                });
                foreach (InvalidConfigPath item in result.InvalidPaths)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = $"• {item.Label}：{item.Path}",
                        Foreground = StudioMotion.Brush(BackupInvalidPathsText, "StudioErrorBrush"),
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true
                    });
                }
                var invalidDialog = new ContentDialog
                {
                    Title = "导入完成，部分路径需重选",
                    XamlRoot = XamlRoot,
                    RequestedTheme = ActualTheme,
                    CloseButtonText = "知道了",
                    Content = new ScrollViewer
                    {
                        MaxHeight = 320,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        Content = panel
                    }
                };
                await invalidDialog.ShowAsync();
                Shell?.ShowToast($"已导入，{result.InvalidPaths.Count} 个路径已失效需重选", ToastSeverity.Warning);
            }
            else
            {
                Shell?.ShowToast("配置导入完成，已留存导入前备份", ToastSeverity.Success);
            }
        }
        catch (Exception error)
        {
            ShowError("导入未生效，现有配置未被修改：" + error.Message, "导入配置失败");
        }
    }

    private async void OnRollbackConfigBackup(object sender, RoutedEventArgs args)
    {
        if (AppPaths.IsTestIsolationEnabled || !_settings.CanSave || XamlRoot is null) return;
        ConfigBackupService service = CreateBackupService();
        if (!service.CanRollback())
        {
            ShowError("当前没有可回滚的导入前备份。", "无法回滚");
            return;
        }
        var confirm = new ContentDialog
        {
            Title = "回滚上次导入",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            PrimaryButtonText = "立即回滚",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock
            {
                Text = "将恢复最近一次导入前自动备份的配置（设置、老板键、拼版预设、解析选项、登录态）。是否继续？",
                TextWrapping = TextWrapping.Wrap
            }
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            ConfigRollbackResult rollback = service.RollbackLastImport();
            _settings.ReloadFromStore();
            _app.ApplyTheme();
            ShowSavedSettings(refreshTools: true);
            InitializeParserAccountSettings();
            RefreshBackupSection();
            BackupStatusText.Text = $"已回滚至导入前状态（还原 {rollback.RestoredFiles} 项，移除新增 {rollback.DeletedFiles} 项）。";
            BackupStatusText.Visibility = Visibility.Visible;
            Shell?.ShowToast("已回滚上次导入", ToastSeverity.Success);
        }
        catch (Exception error)
        {
            ShowError("回滚失败：" + error.Message, "未能回滚");
        }
    }

    private void OnOpenBackupsFolder(object sender, RoutedEventArgs args)
    {
        if (AppPaths.IsTestIsolationEnabled) return;
        try
        {
            ConfigBackupService service = CreateBackupService();
            Directory.CreateDirectory(service.BackupsDirectory);
            OpenPath(service.BackupsDirectory);
        }
        catch (Exception error) { ShowLaunchError(error); }
    }
}
