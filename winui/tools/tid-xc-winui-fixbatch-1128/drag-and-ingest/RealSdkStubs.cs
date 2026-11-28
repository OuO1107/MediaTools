#nullable enable

// 仅替代未纳入局部检查的宿主页与老板键控制器，不替代任何 Windows/WinUI API。
namespace MediaTools.WinUI
{
    internal sealed class App : Microsoft.UI.Xaml.Application
    {
        internal Settings.SettingsService Settings { get; } = null!;
    }
}
namespace MediaTools.WinUI.Pages
{
    internal sealed class SorterPage : Microsoft.UI.Xaml.Controls.Page { }
    internal sealed class TimelinePage : Microsoft.UI.Xaml.Controls.Page { }
    internal sealed class BossKeyPage : Microsoft.UI.Xaml.Controls.Page { }
    internal sealed class SettingsPage : Microsoft.UI.Xaml.Controls.Page { }
}
namespace MediaTools.Windows.BossKey
{
    internal sealed class BossKeyController : System.IDisposable
    {
        internal BossKeyController(System.IntPtr handle, string? directory) { }
        public void Dispose() { }
    }
}
