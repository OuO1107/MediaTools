#nullable enable
using System;
using System.IO;
using Microsoft.UI.Xaml;
using MediaTools.Services.AssetParser;

namespace MediaTools.WinUI.Pages;

public sealed partial class SettingsPage
{
    private readonly DpapiParserAuthStore _parserAuthStore = new();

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
    }

    private async void OnManageParserAccount(object sender, RoutedEventArgs args)
    {
        try
        {
            using var client = new MediaParserApiClient(_parserAuthStore);
            bool saved = await ParserAccountDialog.ShowAsync(XamlRoot, ActualTheme, _parserAuthStore, client);
            if (saved)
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
