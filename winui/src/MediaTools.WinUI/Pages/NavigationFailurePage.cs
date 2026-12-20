#nullable enable
using System;
using Microsoft.UI.Xaml.Controls;

namespace MediaTools.WinUI.Pages;

// 仅在隔离捕获模式下验证导航构造失败恢复，不接入生产页面路由。
public sealed class NavigationFailurePage : Page
{
    public NavigationFailurePage()
    {
        Environment.SetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE", "home");
        Environment.SetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_MODE", "navigation-recovery");
        throw new InvalidOperationException("NAVIGATION_CONSTRUCTOR_FAULT_PROBE");
    }
}
