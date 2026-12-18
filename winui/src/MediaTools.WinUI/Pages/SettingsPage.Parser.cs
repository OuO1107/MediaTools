#nullable enable
using System;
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
            ParserCredentialsStatus.Text = string.IsNullOrWhiteSpace(auth.Email)
                ? "尚未保存账号"
                : "账号已加密保存在本机，将在解析时自动登录。";
        }
        catch (Exception)
        {
            ParserCredentialsStatus.Text = "无法读取已保存账号，请重新填写并保存。";
        }
    }

    private async void OnManageParserAccount(object sender, RoutedEventArgs args)
    {
        try
        {
            using var client = new MediaParserApiClient(_parserAuthStore);
            bool saved = await ParserAccountDialog.ShowAsync(XamlRoot, ActualTheme, _parserAuthStore, client);
            if (saved)
                ParserCredentialsStatus.Text = "账号已加密保存在本机，将在解析时自动登录。";
        }
        catch (Exception error)
        {
            ParserCredentialsStatus.Text = "账号管理失败：" + error.Message;
        }
    }
}
