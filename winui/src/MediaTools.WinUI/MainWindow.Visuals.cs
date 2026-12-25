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
    // 首次入场才播淡入；缓存页回切一律直落终态，绝不把 Opacity 打回 0（全 7 页闪屏的根因）。
    private readonly HashSet<Type> _revealedPages = new();
    private bool _navIndicatorPositioned;

    private void AnimateToast(bool entering)
    {
        if (!StudioMotion.Enabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(ToastHost, true);
        var visual = ElementCompositionPreview.GetElementVisual(ToastHost);
        var easing = visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(.16f, 1), new Vector2(.3f, 1));
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, entering ? 0 : 1); fade.InsertKeyFrame(1, entering ? 1 : 0, easing);
        fade.Duration = TimeSpan.FromMilliseconds(260);
        visual.StartAnimation("Opacity", fade);
        StudioMotion.SpringTranslate(ToastHost, entering ? Vector3.Zero : new Vector3(0, 16, 0), animate: true, dampingRatio: 0.78f, periodMs: 42f);
    }

    private async void OnToastTimeout(object? sender, object args)
    {
        _toastTimer.Stop();
        AnimateToast(false);
        if (StudioMotion.Enabled) await Task.Delay(260);
        if (_isClosed) return;
        ToastHost.Visibility = Visibility.Collapsed;
        ShowNextToast();
    }

    private void OnPageVisualsLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not Page page || !ReferenceEquals(ContentFrame.Content, page)) return;
        page.Loaded -= OnPageVisualsLoaded;
        if (_loaded) AnimatePageTransition(page, _navigationDirection);
        if (!_revealedPages.Add(page.GetType())) return;
        StudioMotion.Wire(page);
        if (page is IStudioRevealable revealable) revealable.Reveal();
        else
        {
            var header = page.FindName("HeaderGrid") ?? page.FindName("PageHeader");
            var workspace = page.FindName("ContentGrid") ?? page.FindName("WorkspaceGrid") ?? page.FindName("SorterWorkspace") ?? page.FindName("BossWorkspace");
            if (header is FrameworkElement title) StudioMotion.Reveal(title, 0, 175, 4, fadeIn: false);
            if (workspace is FrameworkElement area) StudioMotion.Reveal(area, 28, 185, 5, fadeIn: false);
        }
    }

    /// <summary>全站单源 GPU 页面切换过渡：顺滑方向微滑入 + 无黑屏/零透明度归零，彻底消除旧双跳变。</summary>
    private static void AnimatePageTransition(Page page, int direction)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(page, true);
        var visual = ElementCompositionPreview.GetElementVisual(page);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Translation");
        if (!StudioMotion.Enabled)
        {
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }
        var ease = visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
        Vector3 startOffset = direction != 0
            ? new Vector3(direction * 12f, 0f, 0f)
            : new Vector3(0f, 6f, 0f);
        var slide = visual.Compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0f, startOffset);
        slide.InsertKeyFrame(1f, Vector3.Zero, ease);
        slide.Duration = TimeSpan.FromMilliseconds(185);

        // 绝不把 Opacity 打回 0（防缓存页闪屏），只做 0.92 -> 1.0 的轻柔落定。
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0.92f);
        fade.InsertKeyFrame(1f, 1f, ease);
        fade.Duration = TimeSpan.FromMilliseconds(155);

        var batch = visual.Compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        visual.StartAnimation("Translation", slide);
        visual.StartAnimation("Opacity", fade);
        batch.End();
        batch.Completed += (_, _) =>
        {
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        };
    }

    /// <summary>显式重设外壳自有底色：承载 RequestedTheme 的元素不会重解析解析期定值的 ThemeResource。</summary>
    internal void ApplyShellSurfaces()
    {
        var theme = ShellRoot.ActualTheme;
        var window = StudioMotion.Brush(ShellRoot, "StudioWindowBrush", theme);
        ShellRoot.Background = window;
        Navigation.PaneBackground = window;
        var border = StudioMotion.Brush(ShellRoot, "StudioBorderBrush", theme);
        if (TitleBarSurface is not null)
        {
            // 悬浮毛玻璃胶囊顶栏外框保持完全透明，下方页面内容才能从胶囊间隙与毛玻璃后透出。
            TitleBarSurface.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            TitleBarSurface.BorderBrush = null;
        }
        if (NavPaneSurface is not null) NavPaneSurface.BorderBrush = border;
        UpdateSettingsButtonVisual();
        VerifyShellSurfaceTone(theme, window);
    }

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

    private void MoveNavIndicator(string page, bool animate)
    {
        if (NavActiveIndicator is null || NavRailGrid is null || !_sidebarOpen) return;
        ToggleButton? target = null;
        foreach (var button in RailButtons)
        {
            if ((string)button.Tag == page) { target = button; break; }
        }
        if (target is null) return;
        if (!_loaded || target.ActualHeight <= 0 || NavRailGrid.ActualHeight <= 0) return;
        Point pos = target.TransformToVisual(NavRailGrid).TransformPoint(new Point(0, 0));
        // NavActiveIndicator 的布局原点已受 NavRailGrid.Padding.Top 偏移，必须扣掉避免整体下移露出底角。
        float y = (float)(pos.Y - NavRailGrid.Padding.Top + (target.ActualHeight - NavActiveIndicator.Height) / 2.0);
        NavActiveIndicator.Opacity = 1;
        StudioMotion.SpringTranslate(NavActiveIndicator, new Vector3(0, y, 0), animate && _navIndicatorPositioned, dampingRatio: 0.70f, periodMs: 38f);
        _navIndicatorPositioned = true;
    }

    private void UpdateSettingsButtonVisual()
    {
        if (SettingsButton is null || ShellRoot is null) return;
        bool active = string.Equals(_currentPage, "settings", StringComparison.Ordinal);
        string styleKey = active ? "StudioCircleIconButtonActiveStyle" : "StudioCircleIconButtonStyle";
        if (ShellRoot.Resources.TryGetValue(styleKey, out var res) && res is Style style && !ReferenceEquals(SettingsButton.Style, style))
            SettingsButton.Style = style;
        var iconBrush = StudioMotion.Brush(SettingsButton, active ? "StudioAccentBrush" : "StudioTextSecondaryBrush", ShellRoot.ActualTheme);
        StudioMotion.TintShapes(SettingsButton.Content as DependencyObject, iconBrush, 0);
    }

    private void InstallShellVisuals()
    {
        StudioMotion.Wire(ShellRoot);
        AccentResources.ResourcesChanged += OnShellAccentResourcesChanged;
        OnShellAccentResourcesChanged(null, EventArgs.Empty);
        TaskActivityDot.Loaded += (_, _) => StudioMotion.Glow(TaskActivityDot, ((SolidColorBrush)StudioMotion.Brush(TaskActivityDot, "StudioAccentBrush")).Color, 8);
        NavRailGrid.SizeChanged += (_, _) => MoveNavIndicator(_currentPage, animate: false);
        Navigation.SizeChanged += (_, _) => UpdateContentViewportClip();
        ContentFrame.SizeChanged += (_, _) => UpdateContentViewportClip();
        UpdateContentViewportClip();

        foreach (var button in RailButtons)
        {
            void Paint(bool over) => StudioMotion.TintShapes(button.Content as DependencyObject,
                StudioMotion.Brush(button, button.IsChecked == true ? (button.ActualTheme == ElementTheme.Dark ? "StudioTextPrimaryBrush" : "StudioAccentBrush") : over ? "StudioTextPrimaryBrush" : "StudioTextTertiaryBrush"), 180);
            button.PointerEntered += (_, _) => Paint(true);
            button.PointerExited += (_, _) => Paint(false);
            button.Checked += (_, _) => Paint(false);
            button.Unchecked += (_, _) => Paint(false);
            button.ActualThemeChanged += (_, _) => Paint(false);
            Paint(false);
        }

        foreach (var button in TopNavButtons)
        {
            var tip = new ToolTip { Content = ToolTipService.GetToolTip(button), Placement = PlacementMode.Bottom,
                VerticalOffset = 8, CornerRadius = new(6), Padding = new(8, 4, 8, 4),
                Background = StudioMotion.Brush(button, "StudioTextPrimaryBrush"),
                Foreground = StudioMotion.Brush(button, "StudioWindowBrush") };
            ToolTipService.SetToolTip(button, tip);
            void Paint(bool over) => StudioMotion.TintShapes(button.Content as DependencyObject,
                StudioMotion.Brush(button, button.IsChecked == true ? "StudioAccentBrush" : over ? "StudioTextPrimaryBrush" : "StudioTextTertiaryBrush"), 180);
            button.PointerEntered += (_, _) => Paint(true);
            button.PointerExited += (_, _) => Paint(false);
            button.Checked += (_, _) => Paint(false);
            button.Unchecked += (_, _) => Paint(false);
            button.ActualThemeChanged += (_, _) => { Paint(false); tip.Background = StudioMotion.Brush(button, "StudioTextPrimaryBrush"); tip.Foreground = StudioMotion.Brush(button, "StudioWindowBrush"); };
            Paint(false);
        }

        MoveNavIndicator(_currentPage, animate: false);
        UpdateSettingsButtonVisual();
    }

    /// <summary>强制裁切内容区（XAML + Composition 双重裁切），防止页面滚动或卡片悬停微抬溢出遮住顶部悬浮导航栏。</summary>
    private void UpdateContentViewportClip()
    {
        if (_isClosed) return;
        ApplyStrictClip(Navigation);
        ApplyStrictClip(ContentFrame);
    }

    private static void ApplyStrictClip(FrameworkElement? element)
    {
        if (element is null) return;
        double w = element.ActualWidth;
        double h = element.ActualHeight;
        if (w > 0 && h > 0)
            element.Clip = new RectangleGeometry { Rect = new Rect(0, 0, w, h) };
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.Clip ??= visual.Compositor.CreateInsetClip(0f, 0f, 0f, 0f);
    }

    private void OnShellAccentResourcesChanged(object? sender, EventArgs args)
    {
        // 标题栏已移除旧品牌方块图标，仅保留英文名 MediaTools。
    }

    private void AnimateCommandPanel()
    {
        StudioMotion.Reveal(CommandOverlay, 0, 160, 0, cssEase: true);
        ElementCompositionPreview.SetIsTranslationEnabled(CommandPanel, true);
        var visual = ElementCompositionPreview.GetElementVisual(CommandPanel);
        if (StudioMotion.Enabled)
        {
            visual.Properties.InsertVector3("Translation", new Vector3(0, -10f, 0));
            visual.CenterPoint = new Vector3((float)CommandPanel.ActualWidth / 2, 0, 0);
            visual.Scale = new Vector3(0.97f, 0.97f, 1f);
            StudioMotion.SpringTranslate(CommandPanel, Vector3.Zero, animate: true, dampingRatio: 0.78f, periodMs: 40f);
            StudioMotion.SpringScale(CommandPanel, 1f, animate: true, dampingRatio: 0.78f, periodMs: 40f);
        }
        else
        {
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
        }
    }

    private void AnimateTaskPill()
    {
        StudioMotion.Reveal(BackgroundTaskButton, 0, 220, 8);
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

/// <summary>原型动效单一入口；优先 GPU Composition 弹簧，严格遵守系统关闭动画设置，接线幂等。</summary>
internal static class StudioMotion
{
    private static readonly ConditionalWeakTable<DependencyObject, object> Wired = new();
    private static readonly ConditionalWeakTable<Button, object> HomeTileWired = new();
    private static readonly ConditionalWeakTable<Button, object> FlowPillWired = new();
    private static readonly ConditionalWeakTable<FrameworkElement, object> LoadObserved = new();
    private static readonly ConditionalWeakTable<ButtonBase, PressState> PressStates = new();
    private static readonly ConditionalWeakTable<Shape, Microsoft.UI.Composition.SpriteVisual> Glows = new();
    private static readonly ConditionalWeakTable<FrameworkElement, MotionToken> TranslateTokens = new();
    private static readonly ConditionalWeakTable<FrameworkElement, MotionToken> ScaleTokens = new();
    private sealed class PressState { public bool PointerOver; public bool PointerPressed; public bool KeyboardPressed; public bool Dragging; }
    private sealed class MotionToken { public int Generation; }
    internal static bool Enabled => !SafeMode.Has("no-motion") && StudioAccessibility.AnimationsEnabled;
    internal static bool IsHomeTileMotionAttached(Button tile) => HomeTileWired.TryGetValue(tile, out _);

    // 统一全站物理动效节拍：悬停轻盈响应、按下干脆确认、抬手克制微回弹（拒绝生硬跳变与拖泥带水）。
    internal const float HoverDamping = 0.78f;
    internal const float HoverPeriodMs = 36f;
    internal const float PressDamping = 0.86f;
    internal const float PressPeriodMs = 24f;
    internal const float ReleaseDamping = 0.64f;
    internal const float ReleasePeriodMs = 36f;
    internal const float ToggleDamping = 0.66f;
    internal const float TogglePeriodMs = 34f;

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
        DoubleTo(element.RenderTransform, "Angle", expanded ? 90 : 0, 180);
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
        if (SafeMode.Has("no-motion")) return;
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
        shadow.Color = color; shadow.BlurRadius = radius; shadow.Opacity = .55f;
        shadow.Mask = element.GetAlphaMask();
    }

    internal static Brush Brush(FrameworkElement owner, string key) => Brush(owner, key, owner.ActualTheme);
    internal static Brush Brush(FrameworkElement owner, string key, ElementTheme theme)
    {
        string name = StudioAccessibility.HighContrast ? "HighContrast" : theme == ElementTheme.Light ? "Light" : "Default";
        var merged = Application.Current.Resources.MergedDictionaries;
        // XAML MergedDictionaries 采用“后合并优先覆盖先合并”，必须倒序查找以免命中 XamlControlsResources 默认旧值。
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            var dictionary = merged[i];
            if (dictionary.ThemeDictionaries.TryGetValue(name, out var value) && value is ResourceDictionary themed && themed.TryGetValue(key, out var item) && item is Brush brush)
                return brush;
        }
        return (Brush)Application.Current.Resources[key];
    }

    internal static void SpringTranslate(FrameworkElement element, Vector3 target, bool animate = true, float dampingRatio = 0.72f, float periodMs = 42f)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        MotionToken token = TranslateTokens.GetValue(element, _ => new MotionToken());
        int generation = ++token.Generation;
        if (!Enabled || !animate)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", target);
            return;
        }
        var batch = visual.Compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.FinalValue = target;
        spring.DampingRatio = dampingRatio;
        spring.Period = TimeSpan.FromMilliseconds(periodMs);
        visual.StartAnimation("Translation", spring);
        batch.End();
        if (target == Vector3.Zero)
            batch.Completed += (_, _) => { if (token.Generation == generation) visual.Properties.InsertVector3("Translation", Vector3.Zero); };
    }

    internal static void SpringScale(FrameworkElement element, float target, bool animate = true, float dampingRatio = 0.72f, float periodMs = 38f)
        => SpringScale2D(element, target, target, animate, dampingRatio, periodMs);

    internal static void SpringScale2D(FrameworkElement element, float scaleX, float scaleY, bool animate = true, float dampingRatio = 0.72f, float periodMs = 38f)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = new((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
        MotionToken token = ScaleTokens.GetValue(element, _ => new MotionToken());
        int generation = ++token.Generation;
        var finalValue = new Vector3(scaleX, scaleY, 1f);
        if (!Enabled || !animate)
        {
            visual.StopAnimation("Scale");
            visual.Scale = finalValue;
            return;
        }
        var batch = visual.Compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        var spring = visual.Compositor.CreateSpringVector3Animation();
        spring.FinalValue = finalValue;
        spring.DampingRatio = dampingRatio;
        spring.Period = TimeSpan.FromMilliseconds(periodMs);
        visual.StartAnimation("Scale", spring);
        batch.End();
        if (Math.Abs(scaleX - 1f) < 0.001f && Math.Abs(scaleY - 1f) < 0.001f)
            batch.Completed += (_, _) => { if (token.Generation == generation) visual.Scale = Vector3.One; };
    }

    /// <summary>主页 Bento 卡片统一交互动效：顺滑阻尼上浮 + 柔和 GPU 悬浮阴影 + 箭头斜向滑出 + 装饰图微动 + 按压微沉回弹。</summary>
    internal static void AttachHomeTileMotion(Button tile, FrameworkElement? arrow, Action<bool>? onInnerHover = null)
    {
        if (HomeTileWired.TryGetValue(tile, out _)) return;
        HomeTileWired.Add(tile, new object());
        var state = new PressState();
        if (arrow is not null) arrow.Opacity = 0.62;

        Shape? shadowMask = null;
        Microsoft.UI.Composition.SpriteVisual? shadowVisual = null;
        Microsoft.UI.Composition.DropShadow? dropShadow = null;
        bool shadowSizeHooked = false;

        void EnsureShadowVisual()
        {
            if (SafeMode.Has("no-motion") || StudioAccessibility.HighContrast) return;
            shadowMask ??= FindNamedChild<Shape>(tile, "TileShadowMask");
            if (shadowMask is null) return;
            if (shadowVisual is null)
            {
                var hostVisual = ElementCompositionPreview.GetElementVisual(shadowMask);
                var compositor = hostVisual.Compositor;
                dropShadow = compositor.CreateDropShadow();
                dropShadow.Opacity = 0f;
                dropShadow.BlurRadius = 18f;
                dropShadow.Offset = new Vector3(0f, 4f, 0f);
                shadowVisual = compositor.CreateSpriteVisual();
                shadowVisual.Shadow = dropShadow;
                ElementCompositionPreview.SetElementChildVisual(shadowMask, shadowVisual);
            }
            if (!shadowSizeHooked)
            {
                shadowSizeHooked = true;
                shadowMask.SizeChanged += (_, _) =>
                {
                    if (shadowVisual is not null && shadowMask is not null)
                        shadowVisual.Size = new Vector2((float)shadowMask.ActualWidth, (float)shadowMask.ActualHeight);
                };
            }
            if (shadowMask.ActualWidth > 0 && shadowMask.ActualHeight > 0)
                shadowVisual.Size = new Vector2((float)shadowMask.ActualWidth, (float)shadowMask.ActualHeight);
            if (dropShadow is not null)
                dropShadow.Mask = shadowMask.GetAlphaMask();
        }

        void AnimateShadow(bool over, bool pressed)
        {
            if (SafeMode.Has("no-motion") || StudioAccessibility.HighContrast)
            {
                if (dropShadow is not null) dropShadow.Opacity = 0f;
                return;
            }
            EnsureShadowVisual();
            if (dropShadow is null) return;

            bool isLight = tile.ActualTheme == ElementTheme.Light;
            dropShadow.Color = isLight
                ? global::Windows.UI.Color.FromArgb(255, 15, 23, 42)
                : global::Windows.UI.Color.FromArgb(255, 0, 0, 0);

            float targetOpacity = pressed ? (isLight ? 0.05f : 0.22f) : over ? (isLight ? 0.11f : 0.42f) : 0f;
            float targetBlur = pressed ? 10f : over ? (isLight ? 22f : 26f) : 14f;
            var targetOffset = pressed ? new Vector3(0f, 3f, 0f) : over ? new Vector3(0f, isLight ? 8f : 10f, 0f) : new Vector3(0f, 2f, 0f);

            if (!Enabled)
            {
                dropShadow.StopAnimation("Opacity");
                dropShadow.StopAnimation("BlurRadius");
                dropShadow.StopAnimation("Offset");
                dropShadow.Opacity = targetOpacity;
                dropShadow.BlurRadius = targetBlur;
                dropShadow.Offset = targetOffset;
                return;
            }

            var compositor = dropShadow.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
            var duration = TimeSpan.FromMilliseconds(pressed ? 110 : over ? 210 : 190);

            var opAnim = compositor.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(1f, targetOpacity, ease);
            opAnim.Duration = duration;
            dropShadow.StartAnimation("Opacity", opAnim);

            var blurAnim = compositor.CreateScalarKeyFrameAnimation();
            blurAnim.InsertKeyFrame(1f, targetBlur, ease);
            blurAnim.Duration = duration;
            dropShadow.StartAnimation("BlurRadius", blurAnim);

            var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
            offsetAnim.InsertKeyFrame(1f, targetOffset, ease);
            offsetAnim.Duration = duration;
            dropShadow.StartAnimation("Offset", offsetAnim);
        }

        void ApplyState(bool releasing)
        {
            bool pressed = state.PointerPressed || state.KeyboardPressed;
            if (pressed)
            {
                SpringTranslate(tile, new Vector3(0, 1.0f, 0), animate: true, dampingRatio: PressDamping, periodMs: PressPeriodMs);
                SpringScale(tile, 0.988f, animate: true, dampingRatio: PressDamping, periodMs: PressPeriodMs);
                AnimateShadow(over: state.PointerOver, pressed: true);
            }
            else if (state.PointerOver)
            {
                float damping = releasing ? 0.76f : 0.82f;
                float period = releasing ? 38f : 40f;
                SpringTranslate(tile, new Vector3(0, -4.0f, 0), animate: true, dampingRatio: damping, periodMs: period);
                SpringScale(tile, 1f, animate: true, dampingRatio: damping, periodMs: period);
                AnimateShadow(over: true, pressed: false);
            }
            else
            {
                float damping = releasing ? 0.78f : 0.82f;
                float period = releasing ? 38f : 40f;
                SpringTranslate(tile, Vector3.Zero, animate: true, dampingRatio: damping, periodMs: period);
                SpringScale(tile, 1f, animate: true, dampingRatio: damping, periodMs: period);
                AnimateShadow(over: false, pressed: false);
            }
        }

        void ApplyHoverDecor(bool over)
        {
            if (arrow is not null)
            {
                SpringTranslate(arrow, over ? new Vector3(3.5f, -3.5f, 0) : Vector3.Zero, animate: true, dampingRatio: 0.80f, periodMs: 38f);
                DoubleTo(arrow, "Opacity", over ? 1.0 : 0.62, over ? 170 : 150);
            }
            onInnerHover?.Invoke(over);
        }

        tile.Loaded += (_, _) => EnsureShadowVisual();
        if (tile.IsLoaded) EnsureShadowVisual();
        tile.ActualThemeChanged += (_, _) => AnimateShadow(state.PointerOver, state.PointerPressed || state.KeyboardPressed);
        tile.PointerEntered += (_, _) =>
        {
            state.PointerOver = true;
            ApplyState(releasing: false);
            ApplyHoverDecor(true);
        };
        tile.PointerExited += (_, _) =>
        {
            state.PointerOver = false;
            if (state.PointerPressed && !tile.IsPressed) state.PointerPressed = false;
            ApplyState(releasing: false);
            ApplyHoverDecor(false);
        };
        tile.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            state.PointerPressed = true;
            ApplyState(releasing: false);
        }), true);
        tile.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
        {
            if (!state.PointerPressed) return;
            state.PointerPressed = false;
            ApplyState(releasing: true);
        }), true);
        tile.PointerCanceled += (_, _) =>
        {
            if (!state.PointerPressed) return;
            state.PointerPressed = false;
            ApplyState(releasing: true);
        };
        tile.PointerCaptureLost += (_, _) =>
        {
            if (!state.PointerPressed) return;
            state.PointerPressed = false;
            ApplyState(releasing: true);
        };
        tile.KeyDown += (_, args) =>
        {
            if ((args.Key is global::Windows.System.VirtualKey.Space or global::Windows.System.VirtualKey.Enter) && !state.KeyboardPressed)
            {
                state.KeyboardPressed = true;
                ApplyState(releasing: false);
            }
        };
        tile.KeyUp += (_, _) =>
        {
            if (!state.KeyboardPressed) return;
            state.KeyboardPressed = false;
            ApplyState(releasing: true);
        };
    }

    /// <summary>主页顶部流程胶囊入口：统一悬停轻抬与按压回弹手感。</summary>
    internal static void AttachFlowPillMotion(Button pill)
    {
        if (FlowPillWired.TryGetValue(pill, out _)) return;
        FlowPillWired.Add(pill, new object());
        var state = new PressState();

        void ApplyState(bool releasing)
        {
            bool pressed = state.PointerPressed || state.KeyboardPressed;
            if (pressed)
            {
                SpringTranslate(pill, new Vector3(0, 1f, 0), animate: true, dampingRatio: PressDamping, periodMs: PressPeriodMs);
                SpringScale(pill, 0.965f, animate: true, dampingRatio: PressDamping, periodMs: PressPeriodMs);
            }
            else if (state.PointerOver)
            {
                float damping = releasing ? ReleaseDamping : HoverDamping;
                float period = releasing ? ReleasePeriodMs : HoverPeriodMs;
                SpringTranslate(pill, new Vector3(0, -2f, 0), animate: true, dampingRatio: damping, periodMs: period);
                SpringScale(pill, 1.02f, animate: true, dampingRatio: damping, periodMs: period);
            }
            else
            {
                float damping = releasing ? ReleaseDamping : HoverDamping;
                float period = releasing ? ReleasePeriodMs : HoverPeriodMs;
                SpringTranslate(pill, Vector3.Zero, animate: true, dampingRatio: damping, periodMs: period);
                SpringScale(pill, 1f, animate: true, dampingRatio: damping, periodMs: period);
            }
        }

        pill.PointerEntered += (_, _) => { state.PointerOver = true; ApplyState(false); };
        pill.PointerExited += (_, _) => { state.PointerOver = false; if (state.PointerPressed && !pill.IsPressed) state.PointerPressed = false; ApplyState(false); };
        pill.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => { state.PointerPressed = true; ApplyState(false); }), true);
        pill.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; ApplyState(true); }), true);
        pill.PointerCanceled += (_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; ApplyState(true); };
        pill.PointerCaptureLost += (_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; ApplyState(true); };
        pill.KeyDown += (_, args) => { if ((args.Key is global::Windows.System.VirtualKey.Space or global::Windows.System.VirtualKey.Enter) && !state.KeyboardPressed) { state.KeyboardPressed = true; ApplyState(false); } };
        pill.KeyUp += (_, _) => { if (!state.KeyboardPressed) return; state.KeyboardPressed = false; ApplyState(true); };
    }

    internal static void Reveal(FrameworkElement element, int delay, int duration = 220, float y = 6, bool cssEase = false, bool fadeIn = true)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        MotionToken token = TranslateTokens.GetValue(element, _ => new MotionToken());
        int generation = ++token.Generation;
        visual.StopAnimation("Opacity"); visual.StopAnimation("Translation");
        visual.Opacity = 1;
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
        var batch = visual.Compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        if (fadeIn) visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Translation", slide);
        batch.End();
        batch.Completed += (_, _) =>
        {
            visual.Opacity = 1f;
            if (token.Generation == generation) visual.Properties.InsertVector3("Translation", Vector3.Zero);
        };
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
            var brush = new SolidColorBrush(current?.Color ?? color.Color) { Opacity = color.Opacity };
            shape.Stroke = brush;
            if (Enabled) ColorTo(brush, color.Color, duration);
            else brush.Color = color.Color;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) TintShapes(VisualTreeHelper.GetChild(root, i), target, duration);
    }

    internal static void Wire(DependencyObject root)
    {
        if (root is FrameworkElement element)
        {
            if (LoadObserved.TryGetValue(element, out _)) return;
            LoadObserved.Add(element, new object());
            if (!element.IsLoaded) element.Loaded += OnDynamicElementLoaded;
            if (element is ListViewBase list)
                list.ContainerContentChanging += (_, args) => { if (!args.InRecycleQueue) Wire(args.ItemContainer); };
            if (element is ItemsRepeater repeater)
                repeater.ElementPrepared += (_, args) => Wire(args.Element);
            if (element is Button flyoutButton && flyoutButton.Flyout is Flyout flyout)
                flyout.Opened += (_, _) => { if (flyout.Content is DependencyObject content) Wire(content); };
        }
        if (root is ToggleSwitch toggle)
        {
            if (!ReferenceEquals(toggle.Style, Application.Current.Resources["StudioToggleSwitch"]))
                toggle.Style = (Style)Application.Current.Resources["StudioToggleSwitch"];
            WireToggleSwitch(toggle);
        }
        else if (root is Slider slider)
        {
            WireSlider(slider);
        }
        else if (root is ButtonBase button && ShouldAnimatePress(button) && !Wired.TryGetValue(root, out _))
        {
            Wired.Add(root, new object());
            PressState state = PressStates.GetValue(button, _ => new PressState());
            button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
            { state.PointerPressed = true; AnimateButtonPress(button, pressed: true); }), true);
            button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) =>
            { if (!state.PointerPressed) return; state.PointerPressed = false; AnimateButtonPress(button, pressed: false); }), true);
            button.PointerCanceled += (_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; AnimateButtonPress(button, pressed: false); };
            button.PointerCaptureLost += (_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; AnimateButtonPress(button, pressed: false); };
            button.PointerExited += (_, _) => { if (state.PointerPressed && !button.IsPressed) { state.PointerPressed = false; AnimateButtonPress(button, pressed: false); } };
            button.KeyDown += (_, args) =>
            { if ((args.Key is global::Windows.System.VirtualKey.Space or global::Windows.System.VirtualKey.Enter) && !state.KeyboardPressed) { state.KeyboardPressed = true; AnimateButtonPress(button, pressed: true); } };
            button.KeyUp += (_, _) => { if (!state.KeyboardPressed) return; state.KeyboardPressed = false; AnimateButtonPress(button, pressed: false); };
        }
        WireChildren(root);
    }

    private static void WireToggleSwitch(ToggleSwitch toggle)
    {
        if (Wired.TryGetValue(toggle, out _)) return;
        Wired.Add(toggle, new object());
        var state = new PressState();

        FrameworkElement? FindKnob() => FindNamedChild<FrameworkElement>(toggle, "SwitchKnob");

        void UpdateKnob(bool pressed, bool releasing, bool toggled = false)
        {
            FrameworkElement? knob = FindKnob();
            if (knob is null) return;
            if (pressed)
            {
                SpringScale2D(knob, 1.24f, 0.90f, animate: true, dampingRatio: PressDamping, periodMs: PressPeriodMs);
            }
            else if (toggled)
            {
                float rest = state.PointerOver ? 1.08f : 1f;
                // 切换落位时先轻度横向延展再按阻尼微回弹，复现真实机械拨钮阻尼手感。
                var visual = ElementCompositionPreview.GetElementVisual(knob);
                visual.CenterPoint = new((float)knob.ActualWidth / 2, (float)knob.ActualHeight / 2, 0);
                if (Enabled) visual.Scale = new Vector3(1.18f, 0.92f, 1f);
                SpringScale2D(knob, rest, rest, animate: true, dampingRatio: ToggleDamping, periodMs: TogglePeriodMs);
            }
            else if (state.PointerOver)
            {
                float damping = releasing ? ReleaseDamping : HoverDamping;
                float period = releasing ? ReleasePeriodMs : HoverPeriodMs;
                SpringScale2D(knob, 1.08f, 1.08f, animate: true, dampingRatio: damping, periodMs: period);
            }
            else
            {
                float damping = releasing ? ReleaseDamping : HoverDamping;
                float period = releasing ? ReleasePeriodMs : HoverPeriodMs;
                SpringScale2D(knob, 1f, 1f, animate: true, dampingRatio: damping, periodMs: period);
            }
        }

        toggle.PointerEntered += (_, _) => { state.PointerOver = true; UpdateKnob(pressed: false, releasing: false); };
        toggle.PointerExited += (_, _) => { state.PointerOver = false; state.PointerPressed = false; UpdateKnob(pressed: false, releasing: false); };
        toggle.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => { state.PointerPressed = true; UpdateKnob(pressed: true, releasing: false); }), true);
        toggle.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; UpdateKnob(pressed: false, releasing: true); }), true);
        toggle.PointerCanceled += (_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; UpdateKnob(pressed: false, releasing: true); };
        toggle.PointerCaptureLost += (_, _) => { if (!state.PointerPressed) return; state.PointerPressed = false; UpdateKnob(pressed: false, releasing: true); };
        toggle.Toggled += (_, _) => { state.PointerPressed = false; UpdateKnob(pressed: false, releasing: true, toggled: true); };
    }

    private static void WireSlider(Slider slider)
    {
        if (Wired.TryGetValue(slider, out _)) return;
        Wired.Add(slider, new object());
        var state = new PressState();
        bool thumbEventsBound = false;

        Thumb? FindThumb() => FindNamedChild<Thumb>(slider, "HorizontalThumb")
            ?? FindNamedChild<Thumb>(slider, "VerticalThumb")
            ?? FindFirstChild<Thumb>(slider);

        void UpdateThumb(bool releasing)
        {
            Thumb? thumb = FindThumb();
            if (thumb is null) return;
            if (state.PointerPressed || state.Dragging)
            {
                SpringScale(thumb, 1.04f, animate: true, dampingRatio: PressDamping, periodMs: PressPeriodMs);
            }
            else if (state.PointerOver)
            {
                float damping = releasing ? ReleaseDamping : HoverDamping;
                float period = releasing ? ReleasePeriodMs : HoverPeriodMs;
                SpringScale(thumb, 1.16f, animate: true, dampingRatio: damping, periodMs: period);
            }
            else
            {
                float damping = releasing ? ReleaseDamping : HoverDamping;
                float period = releasing ? ReleasePeriodMs : HoverPeriodMs;
                SpringScale(thumb, 1f, animate: true, dampingRatio: damping, periodMs: period);
            }
        }

        void BindThumbIfReady()
        {
            if (thumbEventsBound) return;
            Thumb? thumb = FindThumb();
            if (thumb is null) return;
            thumbEventsBound = true;
            thumb.DragStarted += (_, _) => { state.Dragging = true; UpdateThumb(releasing: false); };
            thumb.DragCompleted += (_, _) => { state.Dragging = false; state.PointerPressed = false; UpdateThumb(releasing: true); };
        }

        if (slider.IsLoaded) BindThumbIfReady();
        else slider.Loaded += (_, _) => BindThumbIfReady();

        slider.PointerEntered += (_, _) => { BindThumbIfReady(); state.PointerOver = true; UpdateThumb(releasing: false); };
        slider.PointerExited += (_, _) => { state.PointerOver = false; if (!state.Dragging) state.PointerPressed = false; UpdateThumb(releasing: false); };
        slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => { BindThumbIfReady(); state.PointerPressed = true; UpdateThumb(releasing: false); }), true);
        slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => { state.PointerPressed = false; if (!state.Dragging) UpdateThumb(releasing: true); }), true);
        slider.PointerCanceled += (_, _) => { state.PointerPressed = false; state.Dragging = false; UpdateThumb(releasing: true); };
        slider.PointerCaptureLost += (_, _) => { state.PointerPressed = false; if (!state.Dragging) UpdateThumb(releasing: true); };
    }

    private static T? FindNamedChild<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && string.Equals(match.Name, name, StringComparison.Ordinal))
                return match;
            T? nested = FindNamedChild<T>(child, name);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static T? FindFirstChild<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            T? nested = FindFirstChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static void WireChildren(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++) Wire(VisualTreeHelper.GetChild(root, index));
    }

    private static bool ShouldAnimatePress(ButtonBase button) =>
        button is not CheckBox
        && !button.Name.EndsWith("Tile", StringComparison.Ordinal)
        && !button.Name.StartsWith("Flow", StringComparison.Ordinal)
        && !button.Name.EndsWith("Nav", StringComparison.Ordinal)
        && button.Name is not ("SearchTrigger" or "MinimizeButton" or "MaximizeButton" or "CloseButton")
        && !button.Name.StartsWith("Accent", StringComparison.Ordinal)
        && !button.Name.StartsWith("Theme", StringComparison.Ordinal)
        && !AutomationProperties.GetName(button).StartsWith("录制热键", StringComparison.Ordinal);

    private static void OnDynamicElementLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement element) return;
        element.Loaded -= OnDynamicElementLoaded;
        WireChildren(element);
    }

    private static void AnimateButtonPress(ButtonBase button, bool pressed)
    {
        if (pressed)
        {
            SpringScale(button, 0.965f, animate: true, dampingRatio: PressDamping, periodMs: PressPeriodMs);
            SpringTranslate(button, new Vector3(0, 0.8f, 0), animate: true, dampingRatio: PressDamping, periodMs: PressPeriodMs);
        }
        else
        {
            SpringScale(button, 1f, animate: true, dampingRatio: ReleaseDamping, periodMs: ReleasePeriodMs);
            SpringTranslate(button, Vector3.Zero, animate: true, dampingRatio: ReleaseDamping, periodMs: ReleasePeriodMs);
        }
    }

    internal static void ScaleTo(FrameworkElement element, float target, int duration, bool cssEase = false)
        => SpringScale(element, target, animate: true, dampingRatio: HoverDamping, periodMs: HoverPeriodMs);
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
