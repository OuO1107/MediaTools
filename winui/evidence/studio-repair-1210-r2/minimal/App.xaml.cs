#nullable enable

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Minimal.WinUI;

public partial class App : Application
{
    private Window? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new Window { Title = "Minimal WinUI" };
        _window.Content = new Grid
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Black),
            Children =
            {
                new TextBlock
                {
                    Text = "MINIMAL OK",
                    FontSize = 48,
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
        _window.Activate();
    }
}
