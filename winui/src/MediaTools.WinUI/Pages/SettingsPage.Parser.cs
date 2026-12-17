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
            ParserEmailBox.Text = auth.Email;
            ParserPasswordBox.Password = auth.Password;
            ParserCredentialsStatus.Text = string.IsNullOrWhiteSpace(auth.Email)
                ? "尚未保存账号"
                : "账号已加密保存在本机。";
        }
        catch (Exception)
        {
            ParserCredentialsStatus.Text = "无法读取已保存账号，请重新填写并保存。";
        }
    }

    private void OnSaveParserCredentials(object sender, RoutedEventArgs args)
    {
        try
        {
            _parserAuthStore.SaveCredentials(ParserEmailBox.Text, ParserPasswordBox.Password);
            ParserCredentialsStatus.Text = "账号已加密保存在本机。";
            SettingsFeedback.IsOpen = false;
        }
        catch (ArgumentException error)
        {
            ParserCredentialsStatus.Text = error.Message;
        }
        catch (Exception)
        {
            ParserCredentialsStatus.Text = "保存失败，请检查本机权限后重试。";
        }
    }
}
