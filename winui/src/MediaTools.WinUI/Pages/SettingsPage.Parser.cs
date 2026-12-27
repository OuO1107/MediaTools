#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MediaTools.Services.AssetParser;

namespace MediaTools.WinUI.Pages;

public sealed partial class SettingsPage
{
    private readonly DpapiParserAuthStore _parserAuthStore = new();
    private readonly ParserThumbnailCache _parserThumbCache = new();
    private bool _clearingParserThumbCache;

    private void InitializeParserAccountSettings()
    {
        try
        {
            ParserAuthData auth = _parserAuthStore.Load();
            if (string.IsNullOrWhiteSpace(auth.Email))
            {
                ParserCredentialsStatus.Text = _parserAuthStore.LastWarning ?? "尚未保存 flyparse 账号 · parse-video 无需账号";
            }
            else
            {
                ParserCredentialsStatus.Text = _parserAuthStore.FallbackUsed
                    ? $"flyparse 账号已加密保存在备用位置（{_parserAuthStore.ActivePath}），选择 flyparse 时自动登录。"
                    : $"flyparse 账号已加密保存在本机（{_parserAuthStore.ActivePath}），选择 flyparse 时自动登录。";
            }
        }
        catch (Exception error)
        {
            ParserCredentialsStatus.Text = global::MediaTools.Core.AppPaths.FormatStorageError("读取已保存账号", _parserAuthStore.ActivePath, error);
        }
        RefreshParserThumbCacheStatus();
    }

    private async void RefreshParserThumbCacheStatus()
    {
        if (ParserThumbCacheStatus is null || ClearParserThumbCacheButton is null) return;
        try
        {
            ParserThumbnailCacheUsage usage = await Task.Run(() => _parserThumbCache.GetUsage());
            string formatted = ParserThumbnailCache.FormatBytes(usage.TotalBytes);
            ParserThumbCacheStatus.Text = usage.FileCount == 0 && usage.TotalBytes == 0
                ? "当前占用 0 B"
                : $"当前占用 {formatted}（{usage.FileCount} 张）";
            ToolTipService.SetToolTip(ParserThumbCacheStatus, usage.CacheDirectory);
            ClearParserThumbCacheButton.IsEnabled = !_clearingParserThumbCache && (usage.FileCount > 0 || usage.TotalBytes > 0);
        }
        catch (Exception error)
        {
            ParserThumbCacheStatus.Text = "缩略图缓存统计失败：" + error.Message;
            ClearParserThumbCacheButton.IsEnabled = false;
        }
    }

    private async void OnClearParserThumbCache(object sender, RoutedEventArgs args)
    {
        if (_clearingParserThumbCache) return;
        _clearingParserThumbCache = true;
        ClearParserThumbCacheButton.IsEnabled = false;
        try
        {
            ParserThumbnailCacheClearResult result = await Task.Run(() => _parserThumbCache.Clear());
            string freed = ParserThumbnailCache.FormatBytes(result.FreedBytes);
            if (result.FailedFiles > 0)
            {
                string msg = $"已清理 {result.DeletedFiles} 张（释放 {freed}），另有 {result.FailedFiles} 个文件暂被占用未删除";
                Shell?.ShowToast(msg, ToastSeverity.Warning);
            }
            else if (result.DeletedFiles > 0)
            {
                Shell?.ShowToast($"已清理 {result.DeletedFiles} 张解析缩略图，释放 {freed}", ToastSeverity.Success);
            }
            else
            {
                Shell?.ShowToast("当前没有需要清理的缩略图缓存");
            }
        }
        catch (Exception error)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("Settings", "清理解析历史缩略图缓存失败：" + error.Message, error);
            ShowError("清理缩略图缓存失败：" + error.Message, "清理失败");
        }
        finally
        {
            _clearingParserThumbCache = false;
            RefreshParserThumbCacheStatus();
        }
    }

    private async void OnManageParserAccount(object sender, RoutedEventArgs args)
    {
        try
        {
            using var client = new MediaParserApiClient(_parserAuthStore);
            ParserAccountManageSupport.Outcome outcome = await ParserAccountManageSupport.ShowAsync(
                XamlRoot, ActualTheme, _parserAuthStore, client);
            if (outcome.Error is Exception error)
            {
                ParserCredentialsStatus.Text = error is IOException && error.InnerException is AggregateException
                    ? error.Message
                    : global::MediaTools.Core.AppPaths.FormatStorageError("管理账号", _parserAuthStore.ActivePath, error);
                return;
            }
            if (outcome.Saved)
            {
                ParserCredentialsStatus.Text = _parserAuthStore.FallbackNotice is not null
                    ? $"账号已加密保存至备用目录（{_parserAuthStore.ActivePath}），将在解析时自动登录。"
                    : $"账号已加密保存在本机（{_parserAuthStore.ActivePath}），将在解析时自动登录。";
                Shell?.ShowToast(ParserCredentialsStatus.Text, ToastSeverity.Success);
            }
        }
        catch (Exception error)
        {
            ParserCredentialsStatus.Text = error is IOException && error.InnerException is AggregateException
                ? error.Message
                : global::MediaTools.Core.AppPaths.FormatStorageError("管理账号", _parserAuthStore.ActivePath, error);
        }
    }
}
