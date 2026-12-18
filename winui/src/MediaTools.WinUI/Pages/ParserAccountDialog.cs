#nullable enable
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.AssetParser;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace MediaTools.WinUI.Pages;

internal static class ParserAccountDialog
{
    public static async Task<bool> ShowAsync(XamlRoot root, ElementTheme theme, DpapiParserAuthStore store,
        MediaParserApiClient client, CancellationToken cancellationToken = default)
    {
        ParserAuthData saved = store.Load();
        var email = new TextBox
        {
            Header = "邮箱",
            PlaceholderText = "输入便捷下载账号邮箱",
            Text = saved.Email
        };
        var password = new PasswordBox
        {
            Header = "密码",
            PlaceholderText = "输入账号密码",
            Password = saved.Password
        };
        var status = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(saved.Email) ? "账号信息仅加密保存在本机。" : "已保存本机加密账号。",
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = new ContentDialog
        {
            Title = "账号管理",
            XamlRoot = root,
            RequestedTheme = theme,
            PrimaryButtonText = "保存并登录",
            SecondaryButtonText = "仅保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "邮箱和密码使用 Windows DPAPI 加密保存。", TextWrapping = TextWrapping.Wrap },
                    email,
                    password,
                    status
                }
            }
        };
        AutomationProperties.SetAutomationId(dialog, "ParserAccountDialog");
        AutomationProperties.SetAutomationId(email, "ParserAccountEmail");
        AutomationProperties.SetAutomationId(password, "ParserAccountPassword");
        AutomationProperties.SetName(email, "解析账号邮箱");
        AutomationProperties.SetName(password, "解析账号密码");

        while (true)
        {
            var operation = dialog.ShowAsync();
            if (IsCaptureRequest("parser-account"))
            {
                await Task.Delay(350, cancellationToken);
                await TestScreenshotCapture.CaptureElementAsync("parser-account", dialog);
                if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    dialog.Hide();
                    await operation;
                    return false;
                }
            }
            ContentDialogResult result = await operation;
            if (result == ContentDialogResult.None) return false;
            try
            {
                store.SaveCredentials(email.Text, password.Password);
                if (result == ContentDialogResult.Secondary)
                {
                    status.Text = "账号已加密保存在本机，下次解析时会自动登录。";
                    return true;
                }

                status.Text = "正在登录…";
                await client.AuthenticateAsync(cancellationToken);
                status.Text = "登录成功，解析时会自动复用本机加密会话。";
                return true;
            }
            catch (Exception error) when (error is ArgumentException or ParserApiException
                or HttpRequestException or OperationCanceledException or UnauthorizedAccessException or IOException)
            {
                if (error is UnauthorizedAccessException or IOException)
                {
                    status.Text = error is IOException && error.InnerException is AggregateException
                        ? error.Message
                        : global::MediaTools.Core.AppPaths.FormatStorageError("保存账号", store.ActivePath, error);
                }
                else
                {
                    status.Text = error.Message;
                }
            }
        }
    }

    private static bool IsCaptureRequest(string pageName)
        => global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            && string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE"), pageName, StringComparison.Ordinal);
}
