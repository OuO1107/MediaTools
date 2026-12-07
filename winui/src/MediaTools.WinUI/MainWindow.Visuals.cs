#nullable enable

using System;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MediaTools.WinUI;

public sealed partial class MainWindow
{
    private readonly BitmapImage _noise = new(new Uri("ms-appx:///Assets/noise.png"));
    private int _noiseColumns, _noiseRows;

    private void UpdateNoise()
    {
        bool contrast = new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        NoiseLayer.Visibility = contrast ? Visibility.Collapsed : Visibility.Visible;
        if (contrast) return;
        int columns = (int)Math.Ceiling(ShellRoot.ActualWidth / 256);
        int rows = (int)Math.Ceiling(ShellRoot.ActualHeight / 256);
        NoiseLayer.Clip = new RectangleGeometry { Rect = new global::Windows.Foundation.Rect(0, 0, ShellRoot.ActualWidth, ShellRoot.ActualHeight) };
        if (columns == _noiseColumns && rows == _noiseRows) return;
        _noiseColumns = columns; _noiseRows = rows;
        NoiseLayer.Children.Clear();
        // WinUI ImageBrush 没有 TileMode；复用一张位图按原像素平铺，不增加图形依赖。
        for (int y = 0; y < rows; y++)
            for (int x = 0; x < columns; x++)
            {
                var tile = new Image { Source = _noise, Width = 256, Height = 256, Stretch = Stretch.None };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(tile, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                Canvas.SetLeft(tile, x * 256); Canvas.SetTop(tile, y * 256);
                NoiseLayer.Children.Add(tile);
            }
    }

    private void AnimateToast(bool entering)
    {
        if (!_motionSettings.AnimationsEnabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(ToastHost, true);
        var visual = ElementCompositionPreview.GetElementVisual(ToastHost);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, entering ? 0 : 1); fade.InsertKeyFrame(1, entering ? 1 : 0);
        fade.Duration = TimeSpan.FromMilliseconds(220);
        var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
        var easing = visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(.16f, 1), new Vector2(.3f, 1));
        slide.InsertKeyFrame(0, entering ? new Vector3(0, 12, 0) : Vector3.Zero);
        slide.InsertKeyFrame(1, entering ? Vector3.Zero : new Vector3(0, 8, 0), easing);
        slide.Duration = fade.Duration;
        visual.StartAnimation("Opacity", fade); visual.StartAnimation("Translation", slide);
    }

    private async void OnToastTimeout(object? sender, object args)
    {
        _toastTimer.Stop();
        AnimateToast(false);
        if (_motionSettings.AnimationsEnabled) await Task.Delay(220);
        if (_isClosed) return;
        ToastHost.Visibility = Visibility.Collapsed;
        ShowNextToast();
    }
}
