#nullable enable
using System;
using System.Threading;
using MediaTools.WinUI.Mcp;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace MediaTools.WinUI;

/// <summary>
/// 自定义入口点：带 --mcp 参数时直接启动无界面 MCP stdio 服务器（不初始化 WinUI 窗口、托盘或单实例重定向）；
/// 否则沿用标准 WinUI 3 启动链路进入桌面图形界面。
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (McpServerHost.IsMcpArgumentPresent(args))
            return McpServerHost.RunStdio(args);

        global::WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
        return 0;
    }
}
