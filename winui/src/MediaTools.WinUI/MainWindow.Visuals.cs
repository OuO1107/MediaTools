#nullable enable

using System;
using System.Numerics;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
using Microsoft.UI.Xaml.Media.Animation;
using global::Windows.Foundation;

namespace MediaTools.WinUI;

public sealed partial class MainWindow
{
    private readonly BitmapImage _noise = new(new Uri("ms-appx:///Assets/noise.png"));
    private int _noiseColumns, _noiseRows;
    // 首次入场才播淡入；缓存页回切一律直落终态，绝不把 Opacity 打回 0（全 7 页闪屏的根因）。
    private readonly HashSet<Type> _revealedPages = new();

    private void UpdateNoise()
    {
        bool contrast = StudioAccessibility.HighContrast;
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
        // 只在每个页面第一次入场时播淡入；缓存页再次切入必须保持已渲染状态直接可见，
        // 否则 StopAnimation 后强制 InsertKeyFrame(0, 0) 会擦掉已画好的页面，露出底色闪一帧。
        if (!_revealedPages.Add(page.GetType())) return;
        if (page is Pages.HomePage home) home.Reveal();
        else if (page is Pages.SettingsPage settings) settings.Reveal();
        else
        {
            var header = page.FindName("HeaderGrid") ?? page.FindName("PageHeader");
            var workspace = page.FindName("ContentGrid") ?? page.FindName("WorkspaceGrid") ?? page.FindName("SorterWorkspace") ?? page.FindName("BossWorkspace");
            if (header is FrameworkElement title) StudioMotion.Reveal(title, 0, 200, 4);
            if (workspace is FrameworkElement area) StudioMotion.Reveal(area, 40, 200, 4);
        }
    }

    /// <summary>显式重设外壳自有底色：承载 RequestedTheme 的元素不会重解析解析期定值的 ThemeResource。</summary>
    internal void ApplyShellSurfaces()
    {
        var theme = ShellRoot.ActualTheme;
        var window = StudioMotion.Brush(ShellRoot, "StudioWindowBrush", theme);
        ShellRoot.Background = window;
        Navigation.PaneBackground = window;
        var border = StudioMotion.Brush(ShellRoot, "StudioBorderBrush", theme);
        if (TitleBarSurface is not null) TitleBarSurface.BorderBrush = border;
        if (NavPaneSurface is not null) NavPaneSurface.BorderBrush = border;
        VerifyShellSurfaceTone(theme, window);
    }

    internal void SyncBackdropTheme() => _backdrop?.ApplyTheme(ShellRoot.ActualTheme);

    // 运行期验收：浅色底亮度必须 >220、深色底 <40，取错字典（拼花）当场暴露而不是靠肉眼。
    private bool _surfaceToneReported;
    private void VerifyShellSurfaceTone(ElementTheme theme, Brush brush)
    {
        if (StudioAccessibility.HighContrast || brush is not SolidColorBrush solid) return;
        bool ok = theme == ElementTheme.Light ? StudioSurfaceTone.IsLightSurface(solid.Color) : StudioSurfaceTone.IsDarkSurface(solid.Color);
        if (ok) { _surfaceToneReported = false; return; }
        if (_surfaceToneReported) return;
        _surfaceToneReported = true;
        Host.ReportRuntimeFailure($"外壳底色未随主题刷新（亮度 {StudioSurfaceTone.Brightness(solid.Color):0}，主题 {theme}）。",
            new InvalidOperationException("ShellRoot.Background 与当前主题不一致。"));
    }

    private void InstallShellVisuals()
    {
        StudioMotion.Wire(ShellRoot);
        AccentResources.ResourcesChanged += OnShellAccentResourcesChanged;
        OnShellAccentResourcesChanged(null, EventArgs.Empty);
        TaskActivityDot.Loaded += (_, _) => StudioMotion.Glow(TaskActivityDot, ((SolidColorBrush)StudioMotion.Brush(TaskActivityDot, "StudioAccentBrush")).Color, 8);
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

    private void OnShellAccentResourcesChanged(object? sender, EventArgs args)
    {
        if (AppAccentMark is null) return;
        var target = StudioMotion.Brush(AppAccentMark, "StudioAccentBrush") as SolidColorBrush;
        if (target is null) return;
        var brush = new SolidColorBrush((AppAccentMark.Background as SolidColorBrush)?.Color ?? target.Color);
        AppAccentMark.Background = brush;
        StudioMotion.ColorTo(brush, target.Color, 250);
    }

    private void AnimateCommandPanel()
    {
        StudioMotion.Reveal(CommandOverlay, 0, 180, 0, cssEase: true);
        StudioMotion.Reveal(CommandPanel, 0, 220, -5.82f);
        StudioMotion.Scale(CommandPanel, new(.97f, .97f, 1), Vector3.One, 220);
    }

    private void AnimateTaskPill()
    {
        StudioMotion.Reveal(BackgroundTaskButton, 0, 250, 10);
        var visual = ElementCompositionPreview.GetElementVisual(TaskActivityDot);
        visual.StopAnimation("Opacity");
        if (!StudioMotion.Enabled) { visual.Opacity = 1; return; }
        var pulse = visual.Compositor.CreateScalarKeyFrameAnimation();
        var cssEase = visual.Compositor.CreateCubicBezierEasingFunction(new(.25f, .1f), new(.25f, 1));
        pulse.InsertKeyFrame(0, 1); pulse.InsertKeyFrame(.5f, .3f, cssEase); pulse.InsertKeyFrame(1, 1, cssEase);
        pulse.Duration = TimeSpan.FromMilliseconds(1200);
        pulse.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
        visual.StartAnimation("Opacity", pulse);
    }
}

/// <summary>原型动效单一入口；遵守系统关闭动画设置，接线幂等，不累积事件。</summary>
internal static class StudioMotion
{
    private static readonly ConditionalWeakTable<DependencyObject, object> Wired = new();
    private static readonly ConditionalWeakTable<FrameworkElement, object> LoadObserved = new();
    private static readonly ConditionalWeakTable<Button, PressState> PressStates = new();
    private static readonly ConditionalWeakTable<Shape, Microsoft.UI.Composition.SpriteVisual> Glows = new();
    private sealed class PressState { public bool PointerPressed; public bool KeyboardPressed; }
    internal static bool Enabled => StudioAccessibility.AnimationsEnabled;
    internal static KeySpline Spline(bool cssEase = true) => new()
    {
        ControlPoint1 = cssEase ? new Point(.25, .1) : new Point(.16, 1),
        ControlPoint2 = cssEase ? new Point(.25, 1) : new Point(.3, 1)
    };
    internal static float Progress(double fraction, bool cssEase = true)
    {
        double value = Math.Clamp(fraction, 0, 1);
        double first = cssEase ? .25 : .16, second = cssEase ? .25 : .3;
        double low = 0, high = 1;
        for (int iteration = 0; iteration < 16; iteration++)
        {
            double position = (low + high) / 2, inverse = 1 - position;
            double horizontal = 3 * inverse * inverse * position * first + 3 * inverse * position * position * second + position * position * position;
            if (horizontal < value) low = position; else high = position;
        }
        double parameter = (low + high) / 2, remaining = 1 - parameter;
        return (float)(3 * remaining * remaining * parameter * (cssEase ? .1 : 1) + 3 * remaining * parameter * parameter + parameter * parameter * parameter);
    }
    internal static DoubleAnimationUsingKeyFrames DoubleTrack(double value, int duration, bool cssEase = true)
    {
        var track = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
        track.KeyFrames.Add(new SplineDoubleKeyFrame { Value = value, KeyTime = TimeSpan.FromMilliseconds(Enabled ? duration : 0), KeySpline = Spline(cssEase) });
        return track;
    }
    internal static void DoubleTo(DependencyObject target, string property, double value, int duration, bool cssEase = true)
    {
        var story = new Storyboard();
        var track = DoubleTrack(value, duration, cssEase);
        Storyboard.SetTarget(track, target); Storyboard.SetTargetProperty(track, property);
        story.Children.Add(track); story.Begin();
    }
    internal static void ColorTo(SolidColorBrush brush, global::Windows.UI.Color color, int duration)
    {
        if (!Enabled) { brush.Color = color; return; }
        var story = new Storyboard();
        var track = new ColorAnimationUsingKeyFrames();
        track.KeyFrames.Add(new SplineColorKeyFrame { Value = color, KeyTime = TimeSpan.FromMilliseconds(duration), KeySpline = Spline() });
        Storyboard.SetTarget(track, brush); Storyboard.SetTargetProperty(track, "Color");
        story.Children.Add(track); story.Begin();
    }
    internal static void Rotate(FrameworkElement element, bool expanded)
    {
        if (element.RenderTransform is not RotateTransform) element.RenderTransform = new RotateTransform();
        element.RenderTransformOrigin = new Point(.5, .5);
        DoubleTo(element.RenderTransform, "Angle", expanded ? 90 : 0, 200);
    }
    internal static void Pulse(FrameworkElement element, bool active, int milliseconds)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity"); visual.Opacity = 1;
        if (!active || !Enabled) return;
        var ease = visual.Compositor.CreateCubicBezierEasingFunction(new(.25f, .1f), new(.25f, 1));
        var pulse = visual.Compositor.CreateScalarKeyFrameAnimation();
        pulse.InsertKeyFrame(0, 1); pulse.InsertKeyFrame(.5f, .3f, ease); pulse.InsertKeyFrame(1, 1, ease);
        pulse.Duration = TimeSpan.FromMilliseconds(milliseconds);
        pulse.IterationBehavior = Microsoft.UI.Composition.AnimationIterationBehavior.Forever;
        visual.StartAnimation("Opacity", pulse);
    }
    internal static void Glow(Shape element, global::Windows.UI.Color color, float radius, bool active = true)
    {
        var parent = ElementCompositionPreview.GetElementVisual(element);
        if (!Glows.TryGetValue(element, out var glow))
        {
            glow = parent.Compositor.CreateSpriteVisual();
            glow.Shadow = parent.Compositor.CreateDropShadow();
            Glows.Add(element, glow);
            ElementCompositionPreview.SetElementChildVisual(element, glow);
        }
        glow.Size = new((float)element.ActualWidth, (float)element.ActualHeight);
        glow.Opacity = active ? 1 : 0;
        var shadow = (Microsoft.UI.Composition.DropShadow)glow.Shadow;
        shadow.Color = color; shadow.BlurRadius = radius; shadow.Opacity = .65f;
        shadow.Mask = element.GetAlphaMask();
    }
    internal static Brush Brush(FrameworkElement owner, string key) => Brush(owner, key, owner.ActualTheme);
    internal static Brush Brush(FrameworkElement owner, string key, ElementTheme theme)
    {
        // 高对比度一律取系统色字典；正常主题按调用方给的显式主题取，避免主题切换瞬间 owner.ActualTheme 滞后。
        string name = StudioAccessibility.HighContrast ? "HighContrast" : theme == ElementTheme.Light ? "Light" : "Default";
        foreach (var dictionary in Application.Current.Resources.MergedDictionaries)
            if (dictionary.ThemeDictionaries.TryGetValue(name, out var value) && value is ResourceDictionary themed && themed.TryGetValue(key, out var item) && item is Brush brush) return brush;
        return (Brush)Application.Current.Resources[key];
    }
    internal static void Reveal(FrameworkElement element, int delay, int duration = 220, float y = 6, bool cssEase = false)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity"); visual.StopAnimation("Translation");
        if (!Enabled) { visual.Opacity = 1; visual.Properties.InsertVector3("Translation", Vector3.Zero); return; }
        var ease = cssEase
            ? visual.Compositor.CreateCubicBezierEasingFunction(new(.25f, .1f), new(.25f, 1))
            : visual.Compositor.CreateCubicBezierEasingFunction(new(.16f, 1), new(.3f, 1));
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
                ColorTo(brush, color.Color, duration);
            }
            else brush.Color = color.Color;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) TintShapes(VisualTreeHelper.GetChild(root, i), target, duration);
    }
    internal static void Wire(DependencyObject root)
    {
        if (root is FrameworkElement element && !LoadObserved.TryGetValue(element, out _))
        {
            LoadObserved.Add(element, new object());
            element.Loaded += OnDynamicElementLoaded;
            if (element is ListViewBase list)
                list.ContainerContentChanging += (_, args) => { if (!args.InRecycleQueue) Wire(args.ItemContainer); };
            if (element is ItemsRepeater repeater)
                repeater.ElementPrepared += (_, args) => Wire(args.Element);
            if (element is Button flyoutButton && flyoutButton.Flyout is Flyout flyout)
                flyout.Opened += (_, _) => { if (flyout.Content is DependencyObject content) Wire(content); };
        }
        if (root is ToggleSwitch toggle && !ReferenceEquals(toggle.Style, Application.Current.Resources["StudioToggleSwitch"]))
            toggle.Style = (Style)Application.Current.Resources["StudioToggleSwitch"];
        if (root is Button button && !Wired.TryGetValue(root, out _))
        {
            Wired.Add(root, new object());
            SetTransitions(button);
            if (button.Name is "SearchTrigger" || button.Name.EndsWith("Tile", StringComparison.Ordinal) || button.Name.StartsWith("Flow", StringComparison.Ordinal)) WireButtonColors(button);
            if (ShouldAnimatePress(button))
            {
            PressState state = PressStates.GetValue(button, _ => new PressState());
            button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
            { state.PointerPressed = true; AnimateButtonScale(button, .97f, 200); }), true);
            button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
            { if (!state.PointerPressed) return; state.PointerPressed = false; AnimateButtonScale(button, 1f, 200); }), true);
            button.PointerCanceled += (_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; AnimateButtonScale(button, 1f, 200); };
            button.PointerCaptureLost += (_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; AnimateButtonScale(button, 1f, 200); };
            button.PointerExited += (_, _) => { if (state.PointerPressed && !button.IsPressed) { state.PointerPressed = false; AnimateButtonScale(button, 1f, 200); } };
            button.KeyDown += (_, args) =>
            { if ((args.Key is global::Windows.System.VirtualKey.Space or global::Windows.System.VirtualKey.Enter) && !state.KeyboardPressed) { state.KeyboardPressed = true; AnimateButtonScale(button, .97f, 200); } };
            button.KeyUp += (_, _) => { if (!state.KeyboardPressed) return; state.KeyboardPressed = false; AnimateButtonScale(button, 1f, 200); };
            // 模板里的本地 Border 原生 BrushTransition 负责颜色过渡，不改共享主题画刷。
            }
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) Wire(VisualTreeHelper.GetChild(root, i));
    }
    private static bool ShouldAnimatePress(Button button) =>
        !button.Name.EndsWith("Tile", StringComparison.Ordinal)
        && !button.Name.StartsWith("Flow", StringComparison.Ordinal)
        && button.Name is not "SearchTrigger"
        && !button.Name.StartsWith("Accent", StringComparison.Ordinal)
        && !button.Name.StartsWith("Theme", StringComparison.Ordinal)
        && !AutomationProperties.GetName(button).StartsWith("录制热键", StringComparison.Ordinal);
    private static void OnDynamicElementLoaded(object sender, RoutedEventArgs args)
    { if (sender is FrameworkElement element) Wire(element); }
    private static void AnimateButtonScale(Button button, float target, int duration)
        => ScaleTo(button, target, duration);
    internal static void ScaleTo(FrameworkElement element, float target, int duration, bool cssEase = false)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Scale");
        visual.CenterPoint = new((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
        if (!Enabled) { visual.Scale = new Vector3(target, target, 1); return; }
        var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0, visual.Scale);
        animation.InsertKeyFrame(1, new Vector3(target, target, 1), cssEase
            ? visual.Compositor.CreateCubicBezierEasingFunction(new(.25f, .1f), new(.25f, 1))
            : visual.Compositor.CreateCubicBezierEasingFunction(new(.16f, 1), new(.3f, 1)));
        animation.Duration = TimeSpan.FromMilliseconds(duration);
        visual.StartAnimation("Scale", animation);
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
            ColorTo(outline, target.Color, duration);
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

/// <summary>系统外观单一入口：只读 Win32 SPI，不创建 WinRT 事件源（0x80070490 ELEMENT_NOT_FOUND 的根因）。</summary>
internal static class StudioAccessibility
{
    private const uint SpiGetHighContrast = 0x0042;
    private const uint SpiGetClientAreaAnimation = 0x1042;
    private const uint HcfHighContrastOn = 0x00000001;
    private static bool _contrast, _animations = true;

    internal static bool HighContrast => _contrast;
    internal static bool AnimationsEnabled => _animations;

    static StudioAccessibility() => Refresh();

    /// <summary>重新读取一次系统设置；返回高对比度开关是否发生变化（供 UI 线程轮询）。</summary>
    internal static bool Refresh()
    {
        bool contrast = ReadHighContrast();
        bool animations = ReadAnimations();
        bool changed = contrast != _contrast;
        _contrast = contrast; _animations = animations;
        return changed;
    }

    // 非打包环境里 AccessibilitySettings 没有宿主窗口可挂，add_HighContrastChanged 会返回 ELEMENT_NOT_FOUND；
    // SPI 读取不依赖任何 WinRT 宿主，随系统设置即时变化。
    private static bool ReadHighContrast()
    {
        try
        {
            var info = new HighContrastInfo { Size = (uint)Marshal.SizeOf<HighContrastInfo>() };
            return SystemParametersInfo(SpiGetHighContrast, info.Size, ref info, 0) && (info.Flags & HcfHighContrastOn) != 0;
        }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or MarshalDirectiveException) { return false; }
    }
    private static bool ReadAnimations()
    {
        try { return !SystemParametersInfo(SpiGetClientAreaAnimation, 0, out bool enabled, 0) || enabled; }
        catch (Exception error) when (error is EntryPointNotFoundException or DllNotFoundException or MarshalDirectiveException) { return true; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastInfo { public uint Size; public uint Flags; public nint DefaultScheme; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, ref HighContrastInfo info, uint winIni);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint parameter, [MarshalAs(UnmanagedType.Bool)] out bool enabled, uint winIni);
}

/// <summary>外壳底色亮度验收口径：浅色必须够亮、深色必须够暗，取错字典会立刻暴露。</summary>
internal static class StudioSurfaceTone
{
    internal const double LightFloor = 220, DarkCeiling = 40;
    /// <summary>Rec.709 亮度（0–255）。</summary>
    internal static double Brightness(global::Windows.UI.Color color) => 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
    internal static bool IsLightSurface(global::Windows.UI.Color color) => Brightness(color) > LightFloor;
    internal static bool IsDarkSurface(global::Windows.UI.Color color) => Brightness(color) < DarkCeiling;
}

/// <summary>Mica 随主题实时同步；原来只在构造时 new 一次 MicaBackdrop，主题永远停在启动值。</summary>
internal sealed class ShellBackdrop : SystemBackdrop
{
    private readonly Microsoft.UI.Composition.SystemBackdrops.MicaKind _kind;
    private Microsoft.UI.Composition.SystemBackdrops.MicaController? _controller;
    private Microsoft.UI.Composition.SystemBackdrops.SystemBackdropConfiguration? _configuration;
    private ElementTheme _theme = ElementTheme.Default;

    internal ShellBackdrop(Microsoft.UI.Composition.SystemBackdrops.MicaKind kind) => _kind = kind;

    protected override void OnTargetConnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        _configuration = new() { IsInputActive = true };
        _controller = new Microsoft.UI.Composition.SystemBackdrops.MicaController { Kind = _kind };
        _controller.AddSystemBackdropTarget(target);
        _controller.SetSystemBackdropConfiguration(_configuration);
        ApplyTheme(_theme);
    }

    protected override void OnTargetDisconnected(Microsoft.UI.Composition.ICompositionSupportsSystemBackdrop target)
    {
        base.OnTargetDisconnected(target);
        _controller?.Dispose(); _controller = null; _configuration = null;
    }

    /// <summary>主题切换时实时改写 SystemBackdropConfiguration.Theme，不重建整个窗口。</summary>
    internal void ApplyTheme(ElementTheme theme)
    {
        _theme = theme;
        if (_configuration is null) return;
        _configuration.IsHighContrast = StudioAccessibility.HighContrast;
        _configuration.Theme = theme switch
        {
            ElementTheme.Light => Microsoft.UI.Composition.SystemBackdrops.SystemBackdropTheme.Light,
            ElementTheme.Dark => Microsoft.UI.Composition.SystemBackdrops.SystemBackdropTheme.Dark,
            _ => Microsoft.UI.Composition.SystemBackdrops.SystemBackdropTheme.Default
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
