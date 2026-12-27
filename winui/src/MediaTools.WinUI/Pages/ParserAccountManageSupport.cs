#nullable enable
using System;
using System.Threading.Tasks;
using MediaTools.Services.AssetParser;
using Microsoft.UI.Xaml;

namespace MediaTools.WinUI.Pages;

/// <summary>设置页与解析页共用的账号管理对话框入口；成功/失败文案与日志仍由各页自行处理。</summary>
internal static class ParserAccountManageSupport
{
    internal readonly record struct Outcome(bool Saved, Exception? Error);

    internal static async Task<Outcome> ShowAsync(XamlRoot root, ElementTheme theme,
        DpapiParserAuthStore store, MediaParserApiClient client)
    {
        try
        {
            bool saved = await ParserAccountDialog.ShowAsync(root, theme, store, client);
            return new Outcome(saved, null);
        }
        catch (Exception error)
        {
            return new Outcome(false, error);
        }
    }
}
