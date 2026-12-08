#nullable enable

using System;
using System.Numerics;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Navigation;
using global::Windows.Foundation;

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
        var easing = visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(.16f, 1), new Vector2(.3f, 1));
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, entering ? 0 : 1); fade.InsertKeyFrame(1, entering ? 1 : 0, easing);
        fade.Duration = TimeSpan.FromMilliseconds(350);
        var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0, entering ? new Vector3(0, 20, 0) : Vector3.Zero);
        slide.InsertKeyFrame(1, entering ? Vector3.Zero : new Vector3(0, 20, 0), easing);
        slide.Duration = fade.Duration;
        visual.StartAnimation("Opacity", fade); visual.StartAnimation("Translation", slide);
    }

    private async void OnToastTimeout(object? sender, object args)
    {
        _toastTimer.Stop();
        AnimateToast(false);
        if (_motionSettings.AnimationsEnabled) await Task.Delay(350);
        if (_isClosed) return;
        ToastHost.Visibility = Visibility.Collapsed;
        ShowNextToast();
    }

    private void OnPageVisualsLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not Page page) return;
        StudioMotion.Wire(page);
        // 每次进入缓存页也重放；不依赖 WinUI 默认导航动画的固定时长。
        if (page is Pages.HomePage home) home.Reveal();
        else if (page is Pages.SettingsPage settings) settings.Reveal();
        else StudioMotion.Reveal(page, 0);
    }

    private void InstallShellVisuals()
    {
        StudioMotion.Wire(ShellRoot);
        foreach (var button in RailButtons)
        {
            var tip = new ToolTip { Content = ToolTipService.GetToolTip(button), Placement = PlacementMode.Right,
                HorizontalOffset = 12, CornerRadius = new(6), Padding = new(9, 5, 9, 5),
                Background = StudioMotion.Brush(button, "StudioTextPrimaryBrush"),
                Foreground = StudioMotion.Brush(button, "StudioWindowBrush"), Shadow = new ThemeShadow(), Translation = new(0, 0, 16) };
            ToolTipService.SetToolTip(button, tip);
            void Paint(bool over) => StudioMotion.TintShapes(button.Content as DependencyObject,
                StudioMotion.Brush(button, over || button.IsChecked == true ? "StudioTextPrimaryBrush" : "StudioTextTertiaryBrush"), 200);
            button.PointerEntered += (_, _) => Paint(true);
            button.PointerExited += (_, _) => Paint(false);
            button.Checked += (_, _) => Paint(false);
            button.Unchecked += (_, _) => Paint(false);
            button.ActualThemeChanged += (_, _) => { Paint(false); tip.Background = StudioMotion.Brush(button, "StudioTextPrimaryBrush"); tip.Foreground = StudioMotion.Brush(button, "StudioWindowBrush"); };
            Paint(false);
        }
    }

    private void AnimateCommandPanel()
    {
        StudioMotion.Reveal(CommandOverlay, 0, 180, 0);
        StudioMotion.Reveal(CommandPanel, 0, 220, -6);
        StudioMotion.Scale(CommandPanel, new(.97f, .97f, 1), Vector3.One, 220);
    }

    private void AnimateTaskPill()
    {
        StudioMotion.Reveal(BackgroundTaskButton, 0, 250, 6);
        var visual = ElementCompositionPreview.GetElementVisual(TaskActivityDot);
        visual.StopAnimation("Opacity");
        if (!StudioMotion.Enabled) { visual.Opacity = 1; return; }
        var pulse = visual.Compositor.CreateScalarKeyFrameAnimation();
        pulse.InsertKeyFrame(0, 1); pulse.InsertKeyFrame(.5f, .35f); pulse.InsertKeyFrame(1, 1);
        pulse.Duration = TimeSpan.FromMilliseconds(1200);
        pulse.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
        visual.StartAnimation("Opacity", pulse);
    }
}

/// <summary>原型动效单一入口；遵守系统关闭动画设置，接线幂等，不累积事件。</summary>
internal static class StudioMotion
{
    private static readonly ConditionalWeakTable<DependencyObject, object> Wired = new();
    internal static bool Enabled => new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
    internal static Brush Brush(FrameworkElement owner, string key)
    {
        string theme = new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast ? "HighContrast" : owner.ActualTheme == ElementTheme.Light ? "Light" : "Default";
        foreach (var dictionary in Application.Current.Resources.MergedDictionaries)
            if (dictionary.ThemeDictionaries.TryGetValue(theme, out var value) && value is ResourceDictionary themed && themed.TryGetValue(key, out var item) && item is Brush brush) return brush;
        return (Brush)Application.Current.Resources[key];
    }
    internal static void Reveal(FrameworkElement element, int delay, int duration = 450, float y = 10)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity"); visual.StopAnimation("Translation");
        if (!Enabled) { visual.Opacity = 1; visual.Properties.InsertVector3("Translation", Vector3.Zero); return; }
        var ease = visual.Compositor.CreateCubicBezierEasingFunction(new(.16f, 1), new(.3f, 1));
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0); fade.InsertKeyFrame(1, 1, ease);
        fade.Duration = TimeSpan.FromMilliseconds(duration); fade.DelayTime = TimeSpan.FromMilliseconds(delay);
        fade.DelayBehavior = Microsoft.UI.Composition.AnimationDelayBehavior.SetInitialValueBeforeDelay;
        var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0, new(0, y, 0)); slide.InsertKeyFrame(1, Vector3.Zero, ease);
        slide.Duration = fade.Duration; slide.DelayTime = fade.DelayTime; slide.DelayBehavior = fade.DelayBehavior;
        visual.StartAnimation("Opacity", fade); visual.StartAnimation("Translation", slide);
    }
    internal static void Scale(FrameworkElement element, Vector3 from, Vector3 to, int duration)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Scale");
        visual.CenterPoint = new((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
        if (!Enabled) { visual.Scale = to; return; }
        var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0, from); animation.InsertKeyFrame(1, to, visual.Compositor.CreateCubicBezierEasingFunction(new(.16f, 1), new(.3f, 1)));
        animation.Duration = TimeSpan.FromMilliseconds(duration); visual.StartAnimation("Scale", animation);
    }
    internal static void Translate(FrameworkElement element, Vector3 target, int duration)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (!Enabled) { visual.Properties.InsertVector3("Translation", target); return; }
        var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(1, target, visual.Compositor.CreateCubicBezierEasingFunction(new(.16f, 1), new(.3f, 1)));
        animation.Duration = TimeSpan.FromMilliseconds(duration); visual.StartAnimation("Translation", animation);
    }
    internal static void TintShapes(DependencyObject? root, Brush target, int duration)
    {
        if (root is null) return;
        if (root is Shape shape && !shape.Name.EndsWith("StatusDot", StringComparison.Ordinal) && target is SolidColorBrush color)
        {
            var current = shape.Stroke as SolidColorBrush;
            // 只克隆图标画刷，不动 AccentResources 共享实例；系统色更新仍从资源重读。
            var brush = new SolidColorBrush(current?.Color ?? color.Color) { Opacity = color.Opacity };
            shape.Stroke = brush;
            if (Enabled)
            {
                var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
                var animation = new Microsoft.UI.Xaml.Media.Animation.ColorAnimation { To = color.Color, Duration = TimeSpan.FromMilliseconds(duration) };
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(animation, brush);
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(animation, "Color");
                storyboard.Children.Add(animation); storyboard.Begin();
            }
            else brush.Color = color.Color;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) TintShapes(VisualTreeHelper.GetChild(root, i), target, duration);
    }
    internal static void Wire(DependencyObject root)
    {
        if (root is ButtonBase button && !Wired.TryGetValue(root, out _))
        {
            Wired.Add(root, new object());
            button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Scale(button, Vector3.One, new(.97f, .97f, 1), 80)), true);
            button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => Scale(button, new(.97f, .97f, 1), Vector3.One, 200)), true);
            button.PointerCanceled += (_, _) => Scale(button, new(.97f, .97f, 1), Vector3.One, 200);
            button.PointerCaptureLost += (_, _) => Scale(button, new(.97f, .97f, 1), Vector3.One, 200);
            button.PointerExited += (_, _) => Scale(button, new(.97f, .97f, 1), Vector3.One, 200);
            button.KeyDown += (_, args) => { if (args.Key is global::Windows.System.VirtualKey.Space or global::Windows.System.VirtualKey.Enter) Scale(button, Vector3.One, new(.97f, .97f, 1), 80); };
            button.KeyUp += (_, _) => Scale(button, new(.97f, .97f, 1), Vector3.One, 200);
            // 模板里的本地 Border 原生 BrushTransition 负责颜色过渡，不改共享主题画刷。
            SetTransitions(button);
            if (button is Button ordinary && (ordinary.Name is "SearchTrigger" || ordinary.Name.EndsWith("Tile", StringComparison.Ordinal) || ordinary.Name.StartsWith("Flow", StringComparison.Ordinal))) WireButtonColors(ordinary);
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) Wire(VisualTreeHelper.GetChild(root, i));
    }
    private static void SetTransitions(DependencyObject root)
    {
        if (root is Border border) border.BackgroundTransition = new BrushTransition { Duration = TimeSpan.FromMilliseconds(200) };
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) SetTransitions(VisualTreeHelper.GetChild(root, i));
    }
    private static void WireButtonColors(Button button)
    {
        bool tile = button.Name.EndsWith("Tile", StringComparison.Ordinal);
        bool pipe = button.Name.StartsWith("Flow", StringComparison.Ordinal);
        int duration = tile ? 300 : 200;
        var outline = new SolidColorBrush((button.BorderBrush as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Transparent);
        var normal = button.BorderBrush;
        button.BorderBrush = outline;
        // 原生模板的悬停与按下状态也消费此控件自己的画刷，避免覆盖过渡。
        button.Resources["ButtonBorderBrushPointerOver"] = outline;
        button.Resources["ButtonBorderBrushPressed"] = outline;
        button.Resources["ButtonBorderBrush"] = outline;
        button.Resources["ButtonBackgroundPointerOver"] = tile || pipe ? button.Background : Brush(button, "StudioHoverBrush");
        button.Resources["ButtonBackgroundPressed"] = tile || pipe ? button.Background : Brush(button, "StudioSurfaceControlBrush");
        void Paint(bool over)
        {
            if (normal is not SolidColorBrush original) return;
            var target = over ? Brush(button, pipe ? "StudioAccentBorderBrush" : "StudioBorderStrongBrush") as SolidColorBrush : original;
            if (target is null) return;
            outline.Opacity = target.Opacity;
            if (!Enabled) { outline.Color = target.Color; return; }
            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            var animation = new Microsoft.UI.Xaml.Media.Animation.ColorAnimation { To = target.Color, Duration = TimeSpan.FromMilliseconds(duration) };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(animation, outline);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(animation, "Color");
            storyboard.Children.Add(animation); storyboard.Begin();
        }
        button.PointerEntered += (_, _) => Paint(true);
        button.PointerExited += (_, _) => Paint(false);
        button.ActualThemeChanged += (_, _) =>
        {
            normal = Brush(button, "StudioBorderBrush"); Paint(false);
            button.Resources["ButtonBackgroundPointerOver"] = tile || pipe ? Brush(button, "StudioSurfaceCardBrush") : Brush(button, "StudioHoverBrush");
            button.Resources["ButtonBackgroundPressed"] = tile || pipe ? Brush(button, "StudioSurfaceCardBrush") : Brush(button, "StudioSurfaceControlBrush");
        };
    }
}

/// <summary>系统没有内置 WrapPanel，按文字自然宽度排版，行间和项间固定 6px。</summary>
public sealed class StudioWrapPanel : Panel
{
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(nameof(Spacing), typeof(double), typeof(StudioWrapPanel), new PropertyMetadata(6d, OnSpacingChanged));
    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }
    private static void OnSpacingChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) => ((StudioWrapPanel)sender).InvalidateMeasure();
    protected override Size MeasureOverride(Size availableSize)
    {
        double x = 0, y = 0, height = 0, width = 0;
        foreach (UIElement child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > availableSize.Width) { width = Math.Max(width, x - Spacing); y += height + Spacing; x = 0; height = 0; }
            x += size.Width + Spacing; height = Math.Max(height, size.Height);
        }
        return new Size(Math.Max(width, Math.Max(0, x - Spacing)), y + height);
    }
    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, height = 0;
        var row = new System.Collections.Generic.List<UIElement>();
        void ArrangeRow()
        {
            double left = 0;
            foreach (var item in row)
            {
                var size = item.DesiredSize;
                double top = item is FrameworkElement element && element.VerticalAlignment == VerticalAlignment.Bottom ? height - size.Height : (height - size.Height) / 2;
                item.Arrange(new Rect(left, y + top, size.Width, size.Height));
                left += size.Width + Spacing;
            }
            row.Clear();
        }
        foreach (UIElement child in Children)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > finalSize.Width) { ArrangeRow(); y += height + Spacing; x = 0; height = 0; }
            row.Add(child); x += size.Width + Spacing; height = Math.Max(height, size.Height);
        }
        ArrangeRow();
        return finalSize;
    }
}
