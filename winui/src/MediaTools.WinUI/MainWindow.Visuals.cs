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
    private TopNavDockLayout? _topNavDock;
    private TopNavDockTargetState? _topNavLastState;
    private TopNavSlotVisual[] _topNavSlots = Array.Empty<TopNavSlotVisual>();
    private int _topNavActiveIndex = -1;
    private int _topNavHoveredIndex = -1;
    private int _topNavPressedIndex = -1;
    private TopNavDockTargetState? _topNavPose;
    private TopNavDockTargetState? _topNavHitFrom;
    private long _topNavHitFromUntil;
    private bool _topNavXamlRootHooked;

    private Microsoft.UI.Composition.Compositor? _topNavCompositor;
    private Microsoft.UI.Composition.Visual? _capsuleBgVisual;
    private Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? _capsuleOutlineGeometry;
    private Microsoft.UI.Composition.ShapeVisual? _capsuleOutlineVisual;
    private Microsoft.UI.Composition.CompositionColorBrush? _capsuleBorderBrush;
    private Microsoft.UI.Composition.ContainerVisual? _pillRootVisual;
    private Microsoft.UI.Composition.ShapeVisual? _activePillVisual;
    private Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? _activePillGeometry;
    private Microsoft.UI.Composition.CompositionColorBrush? _activePillFillBrush;
    private Microsoft.UI.Composition.CompositionColorBrush? _activePillBorderBrush;
    private Microsoft.UI.Composition.ShapeVisual? _hoverPillVisual;
    private Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? _hoverPillGeometry;
    private Microsoft.UI.Composition.CompositionColorBrush? _hoverPillFillBrush;

    private sealed class TopNavSlotVisual
    {
        public required ToggleButton Button { get; init; }
        public required string PageTag { get; init; }
        public required Border PressHost { get; init; }
        public required Border LabelSlot { get; init; }
        public required TextBlock LabelText { get; init; }
        public required FrameworkElement? IconElement { get; init; }
        public required Microsoft.UI.Composition.Visual ButtonVisual { get; init; }
        public required Microsoft.UI.Composition.Visual LabelSlotVisual { get; init; }
        public required Microsoft.UI.Composition.InsetClip LabelClip { get; init; }
        public required Microsoft.UI.Composition.Visual LabelTextVisual { get; init; }
        public required Action<bool> Paint { get; init; }
        public required Action<bool> ApplyPressVisual { get; init; }
        public Border? HitArea { get; set; }
        public double HitAreaWidth { get; set; }
        public bool PointerPressed { get; set; }
        public bool KeyboardPressed { get; set; }
    }

    internal double GetTopNavMaxCapsuleWidth()
        => _topNavDock is not null
            ? _topNavDock.HostWidth
            : TitleBarLayoutCalculator.DefaultCenterNavWidth + 100d;

    internal void ResetTopNavHoverState()
    {
        if (_topNavPressedIndex >= 0 && _topNavPressedIndex < _topNavSlots.Length)
        {
            _topNavSlots[_topNavPressedIndex].PointerPressed = false;
            _topNavSlots[_topNavPressedIndex].ApplyPressVisual(false);
            _topNavPressedIndex = -1;
        }
        if (_topNavHoveredIndex == -1) return;
        int prev = _topNavHoveredIndex;
        _topNavHoveredIndex = -1;
        if (prev >= 0 && prev < _topNavSlots.Length) _topNavSlots[prev].Paint(false);
        ApplyTopNavDockTarget(animate: false);
    }

    internal void DisposeTopNavDockVisuals()
    {
        if (_topNavXamlRootHooked && ShellRoot?.XamlRoot is not null)
        {
            ShellRoot.XamlRoot.Changed -= OnTopNavXamlRootChanged;
            _topNavXamlRootHooked = false;
        }
    }

    private void OnTopNavXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        => DispatcherQueue.TryEnqueue(RefreshTopNavLabelMeasurements);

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
        long wireStarted = UiPerfCounters.Start();
        StudioMotion.Wire(page);
        UiPerfCounters.Stop("wire", wireStarted);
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
        slide.Duration = StudioInteractionMotion.PageSlide;

        // 绝不把 Opacity 打回 0（防缓存页闪屏），只做 0.92 -> 1.0 的轻柔落定。
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0.92f);
        fade.InsertKeyFrame(1f, 1f, ease);
        fade.Duration = StudioInteractionMotion.PageFade;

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
        ApplyTopNavThemeColors();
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
        bool move = animate && _navIndicatorPositioned;
        StudioInteractionMotion.SetTranslation(NavActiveIndicator, new Vector3(0, y, 0), move);
        StudioInteractionMotion.SetTranslation(NavActiveSurface, new Vector3(0, (float)(pos.Y - NavRailGrid.Padding.Top), 0), move);
        NavActiveSurface.Opacity = 1;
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
            void PaintLabel(bool over, bool animate)
            {
                var label = FindFirstNavLabel(button.Content as DependencyObject);
                if (label is null) return;
                string key = button.IsChecked == true || over ? "StudioTextPrimaryBrush" : "StudioTextSecondaryBrush";
                StudioInteractionMotion.FadeForeground(label, StudioMotion.Brush(button, key), animate);
            }
            void Paint(bool over) => StudioMotion.TintShapes(button.Content as DependencyObject,
                StudioMotion.Brush(button, button.IsChecked == true ? (button.ActualTheme == ElementTheme.Dark ? "StudioTextPrimaryBrush" : "StudioAccentBrush") : over ? "StudioTextPrimaryBrush" : "StudioTextTertiaryBrush"), 180);
            button.PointerEntered += (_, _) => { Paint(true); PaintLabel(true, true); };
            button.PointerExited += (_, _) => { Paint(false); PaintLabel(false, true); };
            button.Checked += (_, _) => { Paint(false); PaintLabel(false, true); };
            button.Unchecked += (_, _) => { Paint(false); PaintLabel(false, true); };
            button.ActualThemeChanged += (_, _) => { Paint(false); PaintLabel(false, false); };
            button.Loaded += (_, _) => PaintLabel(false, false);
            Paint(false);
        }

        InstallTopNavDockVisuals();

        MoveNavIndicator(_currentPage, animate: false);
        UpdateSettingsButtonVisual();
    }

    private static TextBlock? FindFirstNavLabel(DependencyObject? root)
    {
        if (root is TextBlock text) return text;
        if (root is not Panel panel) return null;
        foreach (var child in panel.Children)
            if (FindFirstNavLabel(child) is { } label) return label;
        return null;
    }

    private void InstallTopNavDockVisuals()
    {
        ToggleButton[] buttons = TopNavButtons;
        var specs = new TopNavDockItemSpec[buttons.Length];
        var slots = new TopNavSlotVisual[buttons.Length];

        var capsuleVisual = ElementCompositionPreview.GetElementVisual(CenterNavCapsule);
        var compositor = capsuleVisual.Compositor;
        _topNavCompositor = compositor;
        _capsuleBgVisual = capsuleVisual;

        // 1) 背景毛玻璃胶囊（无子元素）改用纯 GPU Scale.X 伸缩，彻底移除父级 CompositionGeometricClip，
        //    前景 TopNavGrid 位于同级 ZIndex=21 且全程零 Clip，杜绝任何显卡/DPI 下展开两端被裁切。
        CenterNavCapsule.BorderThickness = new Thickness(0);
        capsuleVisual.Clip = null;

        _capsuleBorderBrush = compositor.CreateColorBrush();
        _capsuleOutlineGeometry = compositor.CreateRoundedRectangleGeometry();
        _capsuleOutlineGeometry.CornerRadius = new Vector2(19.5f, 19.5f);
        var outlineShape = compositor.CreateSpriteShape(_capsuleOutlineGeometry);
        outlineShape.StrokeBrush = _capsuleBorderBrush;
        outlineShape.StrokeThickness = 1f;
        _capsuleOutlineVisual = compositor.CreateShapeVisual();
        _capsuleOutlineVisual.Shapes.Add(outlineShape);
        ElementCompositionPreview.SetElementChildVisual(TopNavCapsuleOutline, _capsuleOutlineVisual);

        // 2) 悬停预览胶囊与选中常驻胶囊双层 GPU ShapeVisual（含左右 8px 与上下 2px 安全边距，描边零削边）
        _pillRootVisual = compositor.CreateContainerVisual();

        _hoverPillFillBrush = compositor.CreateColorBrush();
        _hoverPillGeometry = compositor.CreateRoundedRectangleGeometry();
        _hoverPillGeometry.CornerRadius = new Vector2(16f, 16f);
        var hoverShape = compositor.CreateSpriteShape(_hoverPillGeometry);
        hoverShape.FillBrush = _hoverPillFillBrush;
        _hoverPillVisual = compositor.CreateShapeVisual();
        _hoverPillVisual.Shapes.Add(hoverShape);
        _hoverPillVisual.Opacity = 0f;
        _pillRootVisual.Children.InsertAtTop(_hoverPillVisual);

        _activePillFillBrush = compositor.CreateColorBrush();
        _activePillBorderBrush = compositor.CreateColorBrush();
        _activePillGeometry = compositor.CreateRoundedRectangleGeometry();
        _activePillGeometry.CornerRadius = new Vector2(15.5f, 15.5f);
        var activeShape = compositor.CreateSpriteShape(_activePillGeometry);
        activeShape.FillBrush = _activePillFillBrush;
        activeShape.StrokeBrush = _activePillBorderBrush;
        activeShape.StrokeThickness = 1f;
        _activePillVisual = compositor.CreateShapeVisual();
        _activePillVisual.Shapes.Add(activeShape);
        _activePillVisual.Opacity = 0f;
        _pillRootVisual.Children.InsertAtTop(_activePillVisual);

        ElementCompositionPreview.SetElementChildVisual(TopNavActivePill, _pillRootVisual);
        ApplyTopNavThemeColors();

        // 3) 绑定 10 个导航项的纯 GPU 变换、文字槽水平 InsetClip（上下 -4px 绝不削切汉字笔画）与正交按压层
        for (int i = 0; i < buttons.Length; i++)
        {
            ToggleButton button = buttons[i];
            // 顶栏按钮布局都在 Canvas.Left=0，真实位置靠 Translation。指针命中只走坞坐标，避免点解析先落到重叠的其它项。
            button.IsHitTestVisible = false;
            bool isBoss = ReferenceEquals(button, TopBossKeyNav);
            double collapsedWidth = isBoss ? 50d : 40d;

            Border pressHost = FindChildByTag<Border>(button, "nav-press-host")
                ?? throw new InvalidOperationException("顶部导航项缺少 nav-press-host。");
            Border labelSlot = FindChildByTag<Border>(button, "nav-label-slot")
                ?? throw new InvalidOperationException("顶部导航项缺少 nav-label-slot。");
            TextBlock labelText = labelSlot.Child as TextBlock
                ?? throw new InvalidOperationException("顶部导航项缺少名称文本。");

            ElementCompositionPreview.SetIsTranslationEnabled(button, true);
            var buttonVisual = ElementCompositionPreview.GetElementVisual(button);

            var labelSlotVisual = ElementCompositionPreview.GetElementVisual(labelSlot);
            // 上下给 -4px 负内缩，仅做水平展开裁切，彻底避免中文字体上下笔画被削切。
            var labelClip = compositor.CreateInsetClip(0f, -4f, 0f, -4f);
            labelSlotVisual.Clip = labelClip;

            ElementCompositionPreview.SetIsTranslationEnabled(labelText, true);
            var labelTextVisual = ElementCompositionPreview.GetElementVisual(labelText);

            FrameworkElement? iconEl = FindFirstVisualChild<Viewbox>(button);
            double measuredLabelWidth = MeasureTopNavLabelWidth(labelText);
            specs[i] = new TopNavDockItemSpec(collapsedWidth, measuredLabelWidth, LabelGap: 6d, ExpandedExtraPadding: 0d);

            TopNavSlotVisual? createdSlot = null;
            void Paint(bool over)
            {
                bool isActive = button.IsChecked == true;
                string brushKey = isActive ? "StudioAccentBrush"
                    : over ? "StudioTextPrimaryBrush"
                    : "StudioTextTertiaryBrush";
                Brush stroke = StudioMotion.Brush(button, brushKey);
                StudioMotion.TintShapes(button.Content as DependencyObject, stroke, 180);
                StudioInteractionMotion.FadeForeground(labelText,
                    StudioMotion.Brush(button, isActive ? "StudioAccentBrush" : "StudioTextPrimaryBrush"), button.IsLoaded);
            }

            void ApplyPressVisual(bool releasing)
            {
                if (createdSlot is null) return;
                bool pressed = createdSlot.PointerPressed || createdSlot.KeyboardPressed;
                // 顶栏项不接收指针命中，模板 Pressed 态不会触发，按压底色在这里与侧栏一样显式给出。
                EnsureTopNavHitArea(createdSlot);
                if (createdSlot.HitArea is Border surface)
                {
                    if (pressed) SyncTopNavHitArea(createdSlot);
                    surface.Background = pressed
                        ? StudioMotion.Brush(button, "StudioTopBarCapsulePressedOverlayBrush")
                        : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
                StudioMotion.AnimatePressMotion(pressHost, StudioInteractionMotion.ButtonScale, pressed,
                    snap: !pressed && !releasing);
            }

            createdSlot = new TopNavSlotVisual
            {
                Button = button,
                PageTag = (string)button.Tag,
                PressHost = pressHost,
                LabelSlot = labelSlot,
                LabelText = labelText,
                IconElement = iconEl,
                ButtonVisual = buttonVisual,
                LabelSlotVisual = labelSlotVisual,
                LabelClip = labelClip,
                LabelTextVisual = labelTextVisual,
                Paint = Paint,
                ApplyPressVisual = ApplyPressVisual
            };
            slots[i] = createdSlot;
        }

        _topNavSlots = slots;
        _topNavDock = new TopNavDockLayout(specs, TopNavDockLayout.DefaultSpacing);

        // 仅保留老板键状态浮标提示；其余图标选中/悬停均直接展开名称，无需重复浮窗遮挡。
        var bossTip = new ToolTip
        {
            Content = ToolTipService.GetToolTip(TopBossKeyNav) ?? "老板键",
            Placement = PlacementMode.Bottom,
            VerticalOffset = 8,
            CornerRadius = new(6),
            Padding = new(8, 4, 8, 4),
            Background = StudioMotion.Brush(TopBossKeyNav, "StudioTextPrimaryBrush"),
            Foreground = StudioMotion.Brush(TopBossKeyNav, "StudioWindowBrush")
        };
        ToolTipService.SetToolTip(TopBossKeyNav, bossTip);

        // 4) 静止宿主统一指针跟踪：直接基于真实几何坐标实时判定悬停项，彻底消除动画中按钮命中盒错位、2px 缝隙闪烁与跟手迟钝。
        void TrackDockPointer(PointerRoutedEventArgs args)
        {
            if (_topNavDock is null || _topNavLastState is null) return;
            double x = args.GetCurrentPoint(TopNavCanvas).Position.X;
            int hit = HitTestTopNavDock(x);
            SetTopNavHovered(hit);
        }

        TopNavGrid.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, args) => TrackDockPointer(args)), true);
        TopNavGrid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, args) => TrackDockPointer(args)), true);
        TopNavGrid.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) =>
        {
            if (_topNavPressedIndex >= 0 && _topNavPressedIndex < _topNavSlots.Length)
            {
                _topNavSlots[_topNavPressedIndex].PointerPressed = false;
                _topNavSlots[_topNavPressedIndex].ApplyPressVisual(false);
                _topNavPressedIndex = -1;
            }
            SetTopNavHovered(-1);
        }), true);
        TopNavGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            if (_topNavDock is null || _topNavLastState is null) return;
            var point = args.GetCurrentPoint(TopNavCanvas);
            if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
                && !point.Properties.IsLeftButtonPressed)
                return;
            int hit = HitTestTopNavDock(point.Position.X);
            if (hit < 0) return;
            SetTopNavHovered(hit);
            _topNavPressedIndex = hit;
            PulseTopNavIcon(hit);
            _topNavSlots[hit].PointerPressed = true;
            _topNavSlots[hit].ApplyPressVisual(false);
        }), true);
        TopNavGrid.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, args) =>
        {
            var point = args.GetCurrentPoint(TopNavCanvas);
            if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
                && point.Properties.PointerUpdateKind != Microsoft.UI.Input.PointerUpdateKind.LeftButtonReleased)
                return;
            int pressed = _topNavPressedIndex;
            _topNavPressedIndex = -1;
            if (pressed >= 0 && pressed < _topNavSlots.Length)
            {
                _topNavSlots[pressed].PointerPressed = false;
                _topNavSlots[pressed].ApplyPressVisual(true);
            }
            // 顶栏指针只按坞坐标一次直达目标页，选择指示滑移不得带动真实页面逐项切换。
            if (_topNavDock is null || _topNavLastState is null) return;
            int hit = HitTestTopNavDock(point.Position.X);
            if (hit >= 0 && pressed == hit)
                NavigateTo(_topNavSlots[hit].PageTag);
        }), true);
        TopNavGrid.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            if (_topNavPressedIndex >= 0 && _topNavPressedIndex < _topNavSlots.Length)
            {
                _topNavSlots[_topNavPressedIndex].PointerPressed = false;
                _topNavSlots[_topNavPressedIndex].ApplyPressVisual(true);
                _topNavPressedIndex = -1;
            }
        }), true);

        for (int index = 0; index < slots.Length; index++)
        {
            int capturedIndex = index;
            TopNavSlotVisual slot = slots[index];
            ToggleButton button = slot.Button;

            button.KeyDown += (_, args) =>
            {
                if ((args.Key is global::Windows.System.VirtualKey.Space or global::Windows.System.VirtualKey.Enter) && !slot.KeyboardPressed)
                {
                    slot.KeyboardPressed = true;
                    PulseTopNavIcon(capturedIndex);
                    slot.ApplyPressVisual(false);
                }
            };
            button.KeyUp += (_, args) =>
            {
                if (!slot.KeyboardPressed) return;
                slot.KeyboardPressed = false;
                slot.ApplyPressVisual(true);
                if (args.Key is global::Windows.System.VirtualKey.Space or global::Windows.System.VirtualKey.Enter)
                    NavigateTo(slot.PageTag);
            };
            button.Checked += (_, _) => slot.Paint(_topNavHoveredIndex == capturedIndex);
            button.Unchecked += (_, _) => slot.Paint(_topNavHoveredIndex == capturedIndex);
            button.ActualThemeChanged += (_, _) =>
            {
                slot.Paint(_topNavHoveredIndex == capturedIndex);
                if (ReferenceEquals(button, TopBossKeyNav))
                {
                    bossTip.Background = StudioMotion.Brush(button, "StudioTextPrimaryBrush");
                    bossTip.Foreground = StudioMotion.Brush(button, "StudioWindowBrush");
                }
            };
            button.Loaded += (_, _) =>
            {
                EnsureTopNavHitArea(slot);
                if (_topNavDock is not null && _topNavDock.UpdateLabelWidth(capturedIndex, MeasureTopNavLabelWidth(slot.LabelText)))
                    ApplyTopNavDockStaticGeometry();
                ApplyTopNavDockTarget(animate: false);
            };
            slot.Paint(false);
        }

        if (!_topNavXamlRootHooked && ShellRoot?.XamlRoot is not null)
        {
            ShellRoot.XamlRoot.Changed += OnTopNavXamlRootChanged;
            _topNavXamlRootHooked = true;
        }
        TitleLeftGroup.SizeChanged += (_, _) => UpdateTitleBarCentering();
        TitleActions.SizeChanged += (_, _) => UpdateTitleBarCentering();

        _topNavActiveIndex = FindTopNavIndex(_currentPage);
        ApplyTopNavDockStaticGeometry();
        ApplyTopNavDockTarget(animate: false);
        DispatcherQueue.TryEnqueue(RefreshTopNavLabelMeasurements);
    }

    private void ApplyTopNavThemeColors()
    {
        if (_topNavCompositor is null || ShellRoot is null) return;
        var theme = ShellRoot.ActualTheme;

        if (_activePillFillBrush is not null)
            _activePillFillBrush.Color = ResolveCompositionColor("StudioTopBarActivePillBrush", theme,
                theme == ElementTheme.Dark ? global::Windows.UI.Color.FromArgb(40, 255, 255, 255) : global::Windows.UI.Color.FromArgb(242, 255, 255, 255));

        if (_activePillBorderBrush is not null)
            _activePillBorderBrush.Color = ResolveCompositionColor("StudioTopBarActivePillBorderBrush", theme,
                theme == ElementTheme.Dark ? global::Windows.UI.Color.FromArgb(60, 255, 255, 255) : global::Windows.UI.Color.FromArgb(36, 9, 9, 11));

        if (_hoverPillFillBrush is not null)
            _hoverPillFillBrush.Color = ResolveCompositionColor("StudioTopBarCapsuleHoverOverlayBrush", theme,
                theme == ElementTheme.Dark ? global::Windows.UI.Color.FromArgb(28, 255, 255, 255) : global::Windows.UI.Color.FromArgb(18, 9, 9, 11));

        if (_capsuleBorderBrush is not null)
        {
            if (StudioAccessibility.HighContrast)
                _capsuleBorderBrush.Color = ResolveCompositionColor("StudioBorderBrush", theme, Microsoft.UI.Colors.White);
            else
                _capsuleBorderBrush.Color = theme == ElementTheme.Dark
                    ? global::Windows.UI.Color.FromArgb(42, 255, 255, 255)
                    : global::Windows.UI.Color.FromArgb(40, 9, 9, 11);
        }
    }

    private global::Windows.UI.Color ResolveCompositionColor(string key, ElementTheme theme, global::Windows.UI.Color fallback)
    {
        if (StudioMotion.Brush(ShellRoot, key, theme) is SolidColorBrush solid)
        {
            byte a = (byte)Math.Clamp(Math.Round(solid.Color.A * solid.Opacity), 0, 255);
            return global::Windows.UI.Color.FromArgb(a, solid.Color.R, solid.Color.G, solid.Color.B);
        }
        return fallback;
    }

    private void ApplyTopNavDockStaticGeometry()
    {
        if (_topNavDock is null) return;
        double maxInner = _topNavDock.MaxInnerWidth;
        double maxCapsule = _topNavDock.MaxCapsuleWidth;
        double hostWidth = _topNavDock.HostWidth;

        // 背景胶囊宽为最大展开宽，前景宿主宽额外加两侧 8px 安全边距，圆角与 1px 轮廓永不被裁。
        CenterNavCapsule.Width = maxCapsule;
        TopNavGrid.Width = hostWidth;
        TopNavCanvas.Width = maxInner;

        if (_capsuleBgVisual is not null)
            _capsuleBgVisual.CenterPoint = new Vector3((float)(maxCapsule / 2d), 20f, 0f);
        if (_capsuleOutlineVisual is not null)
            _capsuleOutlineVisual.Size = new Vector2((float)hostWidth, 40f);
        if (_pillRootVisual is not null)
            _pillRootVisual.Size = new Vector2((float)hostWidth, 36f);
        if (_hoverPillVisual is not null)
            _hoverPillVisual.Size = new Vector2((float)hostWidth, 36f);
        if (_activePillVisual is not null)
            _activePillVisual.Size = new Vector2((float)hostWidth, 36f);

        for (int i = 0; i < _topNavSlots.Length; i++)
        {
            TopNavDockItemSpec spec = _topNavDock.GetSpec(i);
            TopNavSlotVisual slot = _topNavSlots[i];
            slot.Button.Width = spec.ExpandedWidth;
            slot.LabelSlot.Width = spec.LabelSlotWidth;
        }

        UpdateTitleBarCentering();
    }

    private void RefreshTopNavLabelMeasurements()
    {
        if (_isClosed || _topNavDock is null) return;
        bool changed = false;
        for (int i = 0; i < _topNavSlots.Length; i++)
        {
            EnsureTopNavHitArea(_topNavSlots[i]);
            if (_topNavDock.UpdateLabelWidth(i, MeasureTopNavLabelWidth(_topNavSlots[i].LabelText)))
                changed = true;
        }
        if (changed) ApplyTopNavDockStaticGeometry();
        // 尺寸没变时保留正在进行的切换弹簧，避免 XamlRoot 通知把过渡打断成跳变。
        if (changed || _topNavPose is null) ApplyTopNavDockTarget(animate: false);
    }

    private int FindTopNavIndex(string page)
    {
        for (int i = 0; i < _topNavSlots.Length; i++)
            if (string.Equals(_topNavSlots[i].PageTag, page, StringComparison.Ordinal))
                return i;
        return -1;
    }

    private static void EnsureTopNavHitArea(TopNavSlotVisual slot)
    {
        if (slot.HitArea is not null) return;
        slot.HitArea = FindVisualChildByName<Border>(slot.Button, "HitArea");
    }

    // 按压底色只在按下时可见，宽度推迟到按下时再同步，悬停与切页不再触发布局。
    private static void SyncTopNavHitArea(TopNavSlotVisual slot)
    {
        if (slot.HitArea is null || slot.HitAreaWidth <= 0 || !(Math.Abs(slot.HitArea.Width - slot.HitAreaWidth) > .25)) return;
        UiPerfCounters.Count("hitAreaWidth");
        slot.HitArea.Width = slot.HitAreaWidth;
    }

    internal void SetTopNavHoveredForTest(int index)
    {
        if (_topNavDock is null) return;
        SetTopNavHovered(index);
    }

    internal (bool ActiveExpandedOk, bool HoverPreviewOk, bool RestoredActiveOk, bool NoClippingOk, double ActiveW, double HoveredW) VerifyTopNavDockForTest()
    {
        if (_topNavDock is null || _topNavSlots.Length < 10)
            return (false, false, false, false, 0, 0);

        int savedActive = _topNavActiveIndex;
        int savedHovered = _topNavHoveredIndex;
        try
        {
            _topNavActiveIndex = 0;
            _topNavHoveredIndex = -1;
            ApplyTopNavDockTarget(animate: false);
            TopNavDockTargetState activeState = _topNavLastState!;
            double activeW = activeState.ItemWidths[0];
            bool activeExpandedOk = activeState.ExpandedIndex == 0
                && activeW > _topNavDock.GetSpec(0).CollapsedWidth + 20d
                && activeState.LabelOpacities[0] >= 0.99
                && activeState.LabelOpacities[3] <= 0.01;

            _topNavHoveredIndex = 3;
            ApplyTopNavDockTarget(animate: false);
            TopNavDockTargetState hoverState = _topNavLastState!;
            double hoveredW = hoverState.ItemWidths[3];
            bool hoverPreviewOk = hoverState.ExpandedIndex == 3
                && hoveredW > _topNavDock.GetSpec(3).CollapsedWidth + 40d
                && hoverState.LabelOpacities[3] >= 0.99
                && hoverState.LabelOpacities[0] <= 0.01
                && hoverState.HoverPillOpacity >= 0.99
                && hoverState.ActivePillOpacity >= 0.99;

            // 校验所有 10 项展开态（含最左 0、最宽 3、最右 9）两端均在宿主与胶囊内部、无父级 Clip 裁切
            bool noClippingOk = ElementCompositionPreview.GetElementVisual(CenterNavCapsule).Clip is null
                && ElementCompositionPreview.GetElementVisual(TopNavGrid).Clip is null;
            for (int probe = 0; probe < _topNavSlots.Length; probe++)
            {
                TopNavDockTargetState st = _topNavDock.ComputeTarget(0, probe);
                double rightEdge = st.ItemOffsets[^1] + st.ItemWidths[^1];
                if (st.ItemOffsets[0] < -0.01
                    || rightEdge > st.MaxInnerWidth + 0.01
                    || st.CapsuleLeft < -0.01
                    || st.CapsuleLeft + st.CapsuleWidth > CenterNavCapsule.Width + 0.01
                    || (TopNavGrid.Visibility == Visibility.Visible && TopNavGrid.ActualWidth < st.CapsuleWidth + TopNavDockLayout.HostSafetyMargin * 2d - 1d))
                {
                    noClippingOk = false;
                    break;
                }
            }

            _topNavHoveredIndex = -1;
            ApplyTopNavDockTarget(animate: false);
            TopNavDockTargetState restoredState = _topNavLastState!;
            bool restoredActiveOk = restoredState.ExpandedIndex == 0
                && Math.Abs(restoredState.ItemWidths[0] - activeW) < 0.5
                && restoredState.LabelOpacities[0] >= 0.99
                && restoredState.LabelOpacities[3] <= 0.01;

            return (activeExpandedOk, hoverPreviewOk, restoredActiveOk, noClippingOk, activeW, hoveredW);
        }
        finally
        {
            _topNavActiveIndex = savedActive;
            _topNavHoveredIndex = savedHovered;
            ApplyTopNavDockTarget(animate: false);
        }
    }

    internal (bool Ok, double MaxDeviation, string Detail) VerifyTopNavContentCenteringForTest()
    {
        if (_topNavDock is null || _topNavSlots.Length < 10)
            return (false, double.PositiveInfinity, "FAIL: dock not installed");
        int savedActive = _topNavActiveIndex;
        int savedHovered = _topNavHoveredIndex;
        var parts = new System.Collections.Generic.List<string>();
        double maxDeviation = 0d;
        try
        {
            for (int i = 0; i < _topNavSlots.Length; i++)
            {
                TopNavSlotVisual slot = _topNavSlots[i];
                _topNavActiveIndex = i;
                _topNavHoveredIndex = -1;
                ApplyTopNavDockTarget(animate: false);
                UpdateLayout();

                bool isBoss = string.Equals(slot.PageTag, "bosskey", StringComparison.Ordinal);
                double left = slot.IconElement is { ActualWidth: > 0 } icon
                    ? icon.TransformToVisual(slot.Button).TransformPoint(new global::Windows.Foundation.Point(0, 0)).X
                    : (isBoss ? 11.5d : 12d);
                // 内容组宽度按模板实际排布计算：图标 +（老板键：间距5+状态点6）+ 标签左边距6 + 实测文字宽。
                double iconWidth = slot.IconElement?.ActualWidth ?? 16d;
                double bossExtra = isBoss ? 5d + (FindVisualChildByName<Ellipse>(slot.Button, "TopBossKeyStatusDot")?.ActualWidth ?? 6d) : 0d;
                double textWidth = slot.LabelText.ActualWidth;
                double groupWidth = iconWidth + bossExtra + slot.LabelText.Margin.Left + textWidth;
                double rightPadding = slot.Button.ActualWidth - left - groupWidth;
                double deviation = (left - rightPadding) / 2d;
                maxDeviation = Math.Max(maxDeviation, Math.Abs(deviation));
                parts.Add($"{slot.PageTag}:{deviation:+0.0;-0.0;0.0}px(left={left:0.#},right={rightPadding:0.#},groupW={groupWidth:0.#},pillW={slot.Button.ActualWidth:0.#})");
            }
            bool ok = maxDeviation <= 1.0d;
            return (ok, maxDeviation, $"topnav content centering maxDev={maxDeviation:0.00}px | " + string.Join(" ", parts));
        }
        finally
        {
            _topNavActiveIndex = savedActive;
            _topNavHoveredIndex = savedHovered;
            ApplyTopNavDockTarget(animate: false);
            UpdateLayout();
        }
    }

    private void SyncTopNavActivePill(string page, bool animate)
    {
        if (_topNavDock is null) return;
        int activeIndex = FindTopNavIndex(page);
        if (_topNavActiveIndex == activeIndex && _topNavLastState is not null)
        {
            if (animate && activeIndex >= 0) PulseTopNavIcon(activeIndex, reselect: true);
            return;
        }
        _topNavActiveIndex = activeIndex;
        ApplyTopNavDockTarget(animate);
    }

    private void PulseTopNavIcon(int index, bool reselect = false)
    {
        if (!StudioMotion.Enabled || _topNavSlots[index].IconElement is not FrameworkElement icon) return;
        var visual = ElementCompositionPreview.GetElementVisual(icon);
        visual.CenterPoint = new((float)icon.ActualWidth / 2, (float)icon.ActualHeight / 2, 0);
        var pulse = visual.Compositor.CreateVector3KeyFrameAnimation();
        float sigma = StudioInteractionMotion.PulseSigmaMilliseconds;
        pulse.Duration = TimeSpan.FromMilliseconds(reselect ? StudioInteractionMotion.ReselectMilliseconds : 3 * sigma);
        for (int frame = 0; frame <= 12; frame++)
        {
            float fraction = frame / 12f;
            float milliseconds = fraction * sigma * 3;
            float amplitude = milliseconds >= sigma * 3 ? 0 : .045f * MathF.Exp(-MathF.Pow((milliseconds - sigma) / (sigma * .82f), 2));
            pulse.InsertKeyFrame(fraction, new(1f + amplitude, 1f + amplitude, 1));
        }
        visual.StartAnimation("Scale", pulse);
    }

    private int HitTestTopNavDock(double canvasX)
    {
        if (_topNavDock is null) return -1;
        TopNavDockTargetState? dest = _topNavPose ?? _topNavLastState;
        if (dest is null) return -1;
        TopNavDockTargetState? hitFrom = _topNavHitFrom;
        if (hitFrom is not null && Environment.TickCount64 >= _topNavHitFromUntil)
            hitFrom = null;
        return _topNavDock.HitTestStable(hitFrom, dest, _topNavHoveredIndex, canvasX);
    }

    private void SetTopNavHovered(int index)
    {
        if (_topNavDock is null || _isClosed) return;
        int normalized = (uint)index < (uint)_topNavSlots.Length ? index : -1;
        if (_topNavHoveredIndex == normalized) return;
        int prev = _topNavHoveredIndex;
        _topNavHoveredIndex = normalized;
        if (prev >= 0 && prev < _topNavSlots.Length) _topNavSlots[prev].Paint(false);
        if (normalized >= 0 && normalized < _topNavSlots.Length) _topNavSlots[normalized].Paint(true);
        ApplyTopNavDockTarget(animate: StudioMotion.Enabled);
    }

    private void ApplyTopNavDockTarget(bool animate)
    {
        if (_topNavDock is null || _topNavCompositor is null) return;
        long started = UiPerfCounters.Start();
        var target = _topNavDock.ComputeTarget(_topNavActiveIndex, _topNavHoveredIndex);
        _topNavLastState = target;
        TopNavDockTargetState? from = _topNavPose;
        bool move = animate && StudioMotion.Enabled && from is not null;
        // 弹簧期间画面仍接近切换前布局；过了这段必须改回终点命中，否则悬停会粘在旧项上。
        _topNavHitFrom = move ? from : null;
        _topNavHitFromUntil = move
            ? Environment.TickCount64 + (long)(StudioInteractionMotion.Selection.Period.TotalMilliseconds * 3d)
            : 0;
        PaintTopNavDock(target, move ? from : null);
        UiPerfCounters.Stop("dockPaint", started);
    }

    /// <summary>
    /// 顶栏坞与侧栏共用 StudioInteractionMotion.Selection 合成器弹簧。
    /// 动画交给合成线程，切页时 UI 线程忙于加载新页面也不会把过渡整段跳过。
    /// </summary>
    private void PaintTopNavDock(TopNavDockTargetState state, TopNavDockTargetState? from)
    {
        _topNavPose = state;
        var spring = StudioInteractionMotion.Selection;
        float hostPad = (float)TopNavDockLayout.HostSafetyMargin;
        float pillOriginX = hostPad + (float)(TopNavDockLayout.CapsuleHorizontalPadding / 2);

        void Translate(Microsoft.UI.Composition.Visual visual, float x, float previous)
        {
            var value = new Vector3(x, 0, 0);
            if (from is not null) { if (x != previous) spring.Move(visual, "Translation", value); }
            else
            {
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", value);
            }
        }

        void Place(Microsoft.UI.Composition.CompositionRoundedRectangleGeometry geometry, Vector2 offset, Vector2 size, bool animate,
            Vector2 previousOffset, Vector2 previousSize)
        {
            if (animate)
            {
                if (offset != previousOffset) spring.Move(geometry, "Offset", offset);
                if (size != previousSize) spring.Move(geometry, "Size", size);
                return;
            }
            geometry.StopAnimation("Offset");
            geometry.StopAnimation("Size");
            geometry.Offset = offset;
            geometry.Size = size;
        }

        if (_capsuleBgVisual is { } background)
        {
            var scale = new Vector3((float)state.CapsuleScaleX, 1, 1);
            if (from is not null) { if ((float)from.CapsuleScaleX != scale.X) spring.Move(background, "Scale", scale); }
            else { background.StopAnimation("Scale"); background.Scale = scale; }
        }
        if (_capsuleOutlineGeometry is { } outline)
        {
            TopNavDockTargetState prior = from ?? state;
            Place(outline, new(hostPad + (float)state.CapsuleLeft + .5f, .5f),
                new(MathF.Max(1, (float)state.CapsuleWidth - 1), 39), from is not null,
                new(hostPad + (float)prior.CapsuleLeft + .5f, .5f), new(MathF.Max(1, (float)prior.CapsuleWidth - 1), 39));
        }

        void PaintPill(Microsoft.UI.Composition.ShapeVisual? visual,
            Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? geometry,
            double x, double width, double opacity, double previousOpacity, float inset, float height,
            double previousX, double previousWidth)
        {
            if (visual is null || geometry is null) return;
            if (from is not null) { if ((float)opacity != (float)previousOpacity) spring.Move(visual, "Opacity", (float)opacity); }
            else { visual.StopAnimation("Opacity"); visual.Opacity = (float)opacity; }
            Vector2 destOffset = new(pillOriginX + (float)x + inset, 2 + inset);
            Vector2 destSize = new(MathF.Max(1, (float)width - 2 * inset), height);
            Vector2 fromOffset = new(pillOriginX + (float)previousX + inset, 2 + inset);
            Vector2 fromSize = new(MathF.Max(1, (float)previousWidth - 2 * inset), height);
            if (opacity <= 0)
            {
                Place(geometry, destOffset, destSize, false, destOffset, destSize);
                return;
            }
            // 首次显形时上一帧透明度为 0，几何还停在旧坐标；先落到切换前该项，再跟图标一起弹簧到终点。
            if (from is not null && previousOpacity <= 0)
            {
                geometry.StopAnimation("Offset");
                geometry.StopAnimation("Size");
                geometry.Offset = fromOffset;
                geometry.Size = fromSize;
            }
            Place(geometry, destOffset, destSize, from is not null, fromOffset, fromSize);
        }

        double PillFromX(double pillX, double pillOpacity, int itemIndex)
        {
            if (from is null) return 0d;
            if (pillOpacity > 0d) return pillX;
            return (uint)itemIndex < (uint)from.ItemOffsets.Length ? from.ItemOffsets[itemIndex] : 0d;
        }
        double PillFromW(double pillW, double pillOpacity, int itemIndex)
        {
            if (from is null) return 0d;
            if (pillOpacity > 0d) return pillW;
            return (uint)itemIndex < (uint)from.ItemWidths.Length ? from.ItemWidths[itemIndex] : 0d;
        }

        PaintPill(_activePillVisual, _activePillGeometry, state.ActivePillX, state.ActivePillWidth,
            state.ActivePillOpacity, from?.ActivePillOpacity ?? 0, .5f, 31,
            PillFromX(from?.ActivePillX ?? 0, from?.ActivePillOpacity ?? 0, state.ActiveIndex),
            PillFromW(from?.ActivePillWidth ?? 0, from?.ActivePillOpacity ?? 0, state.ActiveIndex));
        PaintPill(_hoverPillVisual, _hoverPillGeometry, state.HoverPillX, state.HoverPillWidth,
            state.HoverPillOpacity, from?.HoverPillOpacity ?? 0, 0, 32,
            PillFromX(from?.HoverPillX ?? 0, from?.HoverPillOpacity ?? 0, state.HoveredIndex),
            PillFromW(from?.HoverPillWidth ?? 0, from?.HoverPillOpacity ?? 0, state.HoveredIndex));

        for (int i = 0; i < _topNavSlots.Length; i++)
        {
            TopNavSlotVisual slot = _topNavSlots[i];
            EnsureTopNavHitArea(slot);
            slot.HitAreaWidth = state.ItemWidths[i];
            if (slot.PointerPressed || slot.KeyboardPressed) SyncTopNavHitArea(slot);
            Translate(slot.ButtonVisual, (float)state.ItemOffsets[i], (float)(from?.ItemOffsets[i] ?? 0));
            Translate(slot.LabelTextVisual, (float)state.LabelTranslateXs[i], (float)(from?.LabelTranslateXs[i] ?? 0));

            float inset = (float)state.LabelClipRightInsets[i];
            float opacity = (float)state.LabelOpacities[i];
            if (from is null)
            {
                slot.LabelClip.StopAnimation("RightInset");
                slot.LabelClip.RightInset = inset;
                slot.LabelTextVisual.StopAnimation("Opacity");
                slot.LabelTextVisual.Opacity = opacity;
                continue;
            }
            if (inset != (float)from.LabelClipRightInsets[i]) spring.Move(slot.LabelClip, "RightInset", inset);
            if (from.LabelOpacities[i] == state.LabelOpacities[i]) continue;
            // 显字沿用 LabelRevealStart/End 的延后比例，收字立即淡出，避免文字越过尚未展开的胶囊。
            var compositor = slot.LabelTextVisual.Compositor;
            var fade = compositor.CreateScalarKeyFrameAnimation();
            if (opacity > 0)
            {
                fade.InsertKeyFrame(StudioInteractionMotion.LabelRevealStart, 0f);
                fade.InsertKeyFrame(StudioInteractionMotion.LabelRevealEnd, opacity, StudioInteractionMotion.SmoothStep(compositor));
            }
            else fade.InsertKeyFrame(1f - StudioInteractionMotion.LabelRevealStart, 0f, StudioInteractionMotion.SmoothStep(compositor));
            fade.Duration = spring.Period * 2;
            slot.LabelTextVisual.StartAnimation("Opacity", fade);
        }
    }

    private static double MeasureTopNavLabelWidth(TextBlock label)
    {
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double total = label.DesiredSize.Width;
        double textOnly = Math.Max(0, total - label.Margin.Left - label.Margin.Right);
        // 按实际文字宽度预留，不额外加宽，保证展开态内容组左右留白相等；LabelSlot 自带 8px 尾部余量防截字。
        double floor = Math.Max(28d, label.Text.Length * 13d);
        return textOnly > 1d ? textOnly : floor;
    }

    private static T? FindVisualChildByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && string.Equals(match.Name, name, StringComparison.Ordinal))
                return match;
            T? nested = FindVisualChildByName<T>(child, name);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static T? FindChildByTag<T>(DependencyObject root, string tag) where T : FrameworkElement
    {
        if (root is ContentControl cc && cc.Content is DependencyObject content)
        {
            if (content is T direct && string.Equals(direct.Tag as string, tag, StringComparison.Ordinal))
                return direct;
            T? fromContent = FindChildByTag<T>(content, tag);
            if (fromContent is not null) return fromContent;
        }
        if (root is Panel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                if (child is T match && string.Equals(match.Tag as string, tag, StringComparison.Ordinal))
                    return match;
                T? nested = FindChildByTag<T>(child, tag);
                if (nested is not null) return nested;
            }
        }
        if (root is Border border && border.Child is DependencyObject borderChild)
        {
            if (borderChild is T match && string.Equals(match.Tag as string, tag, StringComparison.Ordinal))
                return match;
            return FindChildByTag<T>(borderChild, tag);
        }
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && string.Equals(match.Tag as string, tag, StringComparison.Ordinal))
                return match;
            T? nested = FindChildByTag<T>(child, tag);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static T? FindFirstVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is ContentControl cc && cc.Content is DependencyObject content)
        {
            if (content is T direct) return direct;
            T? fromContent = FindFirstVisualChild<T>(content);
            if (fromContent is not null) return fromContent;
        }
        if (root is Panel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                if (child is T match) return match;
                T? nested = FindFirstVisualChild<T>(child);
                if (nested is not null) return nested;
            }
        }
        if (root is Border border && border.Child is DependencyObject borderChild)
        {
            if (borderChild is T match) return match;
            return FindFirstVisualChild<T>(borderChild);
        }
        return null;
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
        {
            var rect = new Rect(0, 0, w, h);
            if (element.Clip is not RectangleGeometry existing || existing.Rect != rect || existing.Transform is not null)
                element.Clip = new RectangleGeometry { Rect = rect };
        }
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

    // 统一全站物理动效节拍：按压/抬手跟 StudioInteractionMotion 同一套基准，悬停按时长减半后的同一速率。
    internal const float HoverDamping = 0.78f;
    internal const float HoverPeriodMs = 18f;
    internal static float PressDamping => StudioInteractionMotion.PressDamping;
    internal static float PressPeriodMs => (float)StudioInteractionMotion.ButtonPress.TotalMilliseconds;
    internal static float ReleaseDamping => StudioInteractionMotion.ButtonRelease.DampingRatio;
    internal static float ReleasePeriodMs => (float)StudioInteractionMotion.ButtonRelease.Period.TotalMilliseconds;
    internal const float ToggleDamping = 0.66f;
    internal const float TogglePeriodMs = 17f;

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
        int mergedCount = merged.Count;
        if (_brushCacheMerged != mergedCount)
        {
            if (_brushCacheMerged < 0) AccentResources.ResourcesChanged += (_, _) => BrushCache.Clear();
            BrushCache.Clear();
            _brushCacheMerged = mergedCount;
        }
        if (BrushCache.TryGetValue((name, key), out Brush? cached)) return cached;
        // XAML MergedDictionaries 采用“后合并优先覆盖先合并”，必须倒序查找以免命中 XamlControlsResources 默认旧值。
        for (int i = mergedCount - 1; i >= 0; i--)
        {
            var dictionary = merged[i];
            if (dictionary.ThemeDictionaries.TryGetValue(name, out var value) && value is ResourceDictionary themed && themed.TryGetValue(key, out var item) && item is Brush brush)
            {
                if (name != "HighContrast") BrushCache[(name, key)] = brush;
                return brush;
            }
        }
        return (Brush)Application.Current.Resources[key];
    }

    private static readonly Dictionary<(string Theme, string Key), Brush> BrushCache = new();
    private static int _brushCacheMerged = -1;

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

            if (!Enabled || targetOpacity <= 0f)
            {
                dropShadow.StopAnimation("Opacity");
                dropShadow.StopAnimation("BlurRadius");
                dropShadow.StopAnimation("Offset");
                dropShadow.Opacity = targetOpacity;
                dropShadow.BlurRadius = targetBlur;
                dropShadow.Offset = targetOffset;
                if (shadowVisual is not null) shadowVisual.Opacity = targetOpacity <= 0f ? 0f : 1f;
                return;
            }

            if (shadowVisual is not null) shadowVisual.Opacity = 1f;
            var compositor = dropShadow.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.30f, 1f));
            var duration = TimeSpan.FromMilliseconds(pressed
                ? StudioInteractionMotion.ButtonPress.TotalMilliseconds
                : over ? StudioInteractionMotion.ButtonRelease.Period.TotalMilliseconds * 2
                : StudioInteractionMotion.ButtonRelease.Period.TotalMilliseconds);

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
                float damping = releasing ? ReleaseDamping : HoverDamping;
                float period = releasing ? ReleasePeriodMs : HoverPeriodMs;
                SpringTranslate(tile, new Vector3(0, -4.0f, 0), animate: true, dampingRatio: damping, periodMs: period);
                SpringScale(tile, 1f, animate: true, dampingRatio: damping, periodMs: period);
                AnimateShadow(over: true, pressed: false);
            }
            else
            {
                float damping = releasing ? ReleaseDamping : HoverDamping;
                float period = releasing ? ReleasePeriodMs : HoverPeriodMs;
                SpringTranslate(tile, Vector3.Zero, animate: true, dampingRatio: damping, periodMs: period);
                SpringScale(tile, 1f, animate: true, dampingRatio: damping, periodMs: period);
                AnimateShadow(over: false, pressed: false);
            }
        }

        void ApplyHoverDecor(bool over)
        {
            if (arrow is not null)
            {
                SpringTranslate(arrow, over ? new Vector3(3.5f, -3.5f, 0) : Vector3.Zero, animate: true, dampingRatio: HoverDamping, periodMs: HoverPeriodMs);
                DoubleTo(arrow, "Opacity", over ? 1.0 : 0.62, over ? 85 : 75);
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

    private sealed class TintTarget { public global::Windows.UI.Color Color; }
    private static readonly ConditionalWeakTable<SolidColorBrush, TintTarget> TintedBrushes = new();

    internal static void TintShapes(DependencyObject? root, Brush target, int duration)
    {
        if (root is null || target is not SolidColorBrush color) return;
        SolidColorBrush? shared = null;
        global::Windows.UI.Color sharedStart = default;
        TintShapes(root, color, duration, ref shared, ref sharedStart);
    }

    // 同一图标内起点颜色相同的线条共用一支画刷和一段过渡，视觉结果与逐条过渡一致。
    private static void TintShapes(DependencyObject root, SolidColorBrush color, int duration,
        ref SolidColorBrush? shared, ref global::Windows.UI.Color sharedStart)
    {
        if (root is Shape shape)
        {
            if (shape.Name.EndsWith("StatusDot", StringComparison.Ordinal)) return;
            var current = shape.Stroke as SolidColorBrush;
            if (current is not null && current.Opacity == color.Opacity
                && TintedBrushes.TryGetValue(current, out TintTarget? tinted) && tinted.Color == color.Color
                && (duration > 0 || current.Color == color.Color))
                return;
            global::Windows.UI.Color start = current?.Color ?? color.Color;
            if (shared is null || sharedStart != start)
            {
                shared = new SolidColorBrush(start) { Opacity = color.Opacity };
                sharedStart = start;
                TintedBrushes.Add(shared, new TintTarget { Color = color.Color });
                UiPerfCounters.Count("tintShape");
                if (duration <= 0 || !Enabled || start == color.Color) shared.Color = color.Color;
                else ColorTo(shared, color.Color, duration);
            }
            shape.Stroke = shared;
            return;
        }
        if (root is TextBlock) return;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++) TintShapes(VisualTreeHelper.GetChild(root, i), color, duration, ref shared, ref sharedStart);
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
            void ReleasePointer()
            {
                if (!state.PointerPressed) return;
                state.PointerPressed = false;
                AnimateButtonPress(button, state.KeyboardPressed);
            }
            button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
            {
                if (!button.IsEnabled || !Enabled) return;
                var point = args.GetCurrentPoint(button);
                if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed) return;
                state.PointerPressed = true;
                AnimateButtonPress(button, pressed: true);
            }), true);
            button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => ReleasePointer()), true);
            button.PointerCanceled += (_, _) => ReleasePointer();
            button.PointerCaptureLost += (_, _) => ReleasePointer();
            button.PointerExited += (_, _) => ReleasePointer();
            button.KeyDown += (_, args) =>
            {
                if (!button.IsEnabled || !Enabled || state.KeyboardPressed || args.Key is not (global::Windows.System.VirtualKey.Space or global::Windows.System.VirtualKey.Enter)) return;
                state.KeyboardPressed = true;
                AnimateButtonPress(button, pressed: true);
            };
            button.KeyUp += (_, args) =>
            {
                if (!state.KeyboardPressed || args.Key is not (global::Windows.System.VirtualKey.Space or global::Windows.System.VirtualKey.Enter)) return;
                state.KeyboardPressed = false;
                AnimateButtonPress(button, state.PointerPressed);
            };
            void ClearPress()
            {
                if (!state.PointerPressed && !state.KeyboardPressed && !ButtonShadows.TryGetValue(button, out _)) return;
                state.PointerPressed = state.KeyboardPressed = false;
                AnimateButtonPress(button, pressed: false, snap: true);
            }
            button.IsEnabledChanged += (_, _) => { if (!button.IsEnabled) ClearPress(); };
            button.Unloaded += (_, _) => ClearPress();
            button.LostFocus += (_, _) => { if (state.KeyboardPressed) ClearPress(); };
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
        && button is not ToggleButton
        && !button.Name.EndsWith("Tile", StringComparison.Ordinal)
        && !button.Name.StartsWith("Flow", StringComparison.Ordinal)
        && !button.Name.EndsWith("Nav", StringComparison.Ordinal)
        && button.Name is not "UpdateBanner"
        && !AutomationProperties.GetName(button).StartsWith("录制热键", StringComparison.Ordinal);

    private static void OnDynamicElementLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement element) return;
        element.Loaded -= OnDynamicElementLoaded;
        WireChildren(element);
    }

    private static bool IsPrimaryButton(ButtonBase button)
    {
        Style? style = button.Style;
        while (style is not null)
        {
            foreach (string key in new[] { "StudioPrimaryButtonStyle", "AccentButtonStyle", "StudioCtaButtonStyle" })
                if (Application.Current.Resources.TryGetValue(key, out object? value) && ReferenceEquals(value, style)) return true;
            style = style.BasedOn;
        }
        return false;
    }

    private static readonly ConditionalWeakTable<ButtonBase, Microsoft.UI.Composition.SpriteVisual> ButtonShadows = new();

    private static void ClearButtonShadow(ButtonBase button)
    {
        if (!ButtonShadows.TryGetValue(button, out var shadowVisual)) return;
        shadowVisual.Opacity = 0;
        if (shadowVisual.Shadow is not Microsoft.UI.Composition.DropShadow shadow) return;
        shadow.StopAnimation("Opacity");
        shadow.StopAnimation("BlurRadius");
        shadow.StopAnimation("Offset");
        shadow.Opacity = 0;
    }

    private static void AnimateButtonShadow(ButtonBase button, bool pressed)
    {
        if (!pressed || StudioAccessibility.HighContrast || button is not FrameworkElement element || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            ClearButtonShadow(button);
            return;
        }
        var shadowVisual = ButtonShadows.GetValue(button, target =>
        {
            var host = (FrameworkElement)target;
            var ownerVisual = ElementCompositionPreview.GetElementVisual(host);
            var sprite = ownerVisual.Compositor.CreateSpriteVisual();
            sprite.Shadow = ownerVisual.Compositor.CreateDropShadow();
            ElementCompositionPreview.SetElementChildVisual(host, sprite);
            host.SizeChanged += (_, _) =>
            {
                if (ButtonShadows.TryGetValue((ButtonBase)target, out var live) && host.ActualWidth > 0 && host.ActualHeight > 0)
                    ShapeButtonShadow((ButtonBase)target, live);
            };
            return sprite;
        });
        shadowVisual.Opacity = 1;
        ShapeButtonShadow(button, shadowVisual);
        if (shadowVisual.Shadow is not Microsoft.UI.Composition.DropShadow shadow) return;
        shadow.Color = button.ActualTheme == ElementTheme.Light
            ? global::Windows.UI.Color.FromArgb(255, 15, 23, 42)
            : global::Windows.UI.Color.FromArgb(255, 0, 0, 0);
        shadow.Opacity = .12f;
        shadow.BlurRadius = 3;
        shadow.Offset = new Vector3(0, 1, 0);
    }

    /// <summary>按压底块按按钮自身 CornerRadius 同形裁切，圆角/胶囊按钮四角不再露出方形阴影。</summary>
    private static void ShapeButtonShadow(ButtonBase button, Microsoft.UI.Composition.SpriteVisual shadowVisual)
    {
        float width = (float)button.ActualWidth;
        float height = (float)button.ActualHeight;
        shadowVisual.Size = new(width, height);
        CornerRadius radius = ButtonCornerRadius(button);
        float limit = MathF.Min(width, height) / 2f;
        Vector2 Corner(double value)
        {
            float r = Math.Clamp((float)value, 0f, limit);
            return new(r, r);
        }
        var clip = shadowVisual.Clip as Microsoft.UI.Composition.RectangleClip ?? shadowVisual.Compositor.CreateRectangleClip();
        clip.Left = 0;
        clip.Top = 0;
        clip.Right = width;
        clip.Bottom = height;
        clip.TopLeftRadius = Corner(radius.TopLeft);
        clip.TopRightRadius = Corner(radius.TopRight);
        clip.BottomRightRadius = Corner(radius.BottomRight);
        clip.BottomLeftRadius = Corner(radius.BottomLeft);
        shadowVisual.Clip = clip;
    }

    private static CornerRadius ButtonCornerRadius(ButtonBase button)
    {
        CornerRadius radius = button.CornerRadius;
        if (radius.TopLeft > 0 || radius.TopRight > 0 || radius.BottomRight > 0 || radius.BottomLeft > 0) return radius;
        // 个别模板只在根节点写圆角，按钮本身仍是 0。
        if (VisualTreeHelper.GetChildrenCount(button) == 0) return radius;
        return VisualTreeHelper.GetChild(button, 0) switch
        {
            Border border => border.CornerRadius,
            Grid grid => grid.CornerRadius,
            ContentPresenter presenter => presenter.CornerRadius,
            StackPanel panel => panel.CornerRadius,
            _ => radius
        };
    }

    private static void AnimateButtonPress(ButtonBase button, bool pressed, bool snap = false)
    {
        float scale = IsPrimaryButton(button) ? StudioInteractionMotion.PrimaryScale : StudioInteractionMotion.ButtonScale;
        bool down = pressed && button.IsEnabled && Enabled;
        AnimatePressMotion(button, scale, down, snap || !button.IsEnabled);
        if (down) AnimateButtonShadow(button, pressed: true);
        else ClearButtonShadow(button);
    }

    /// <summary>全站共用的按压/回弹：按下按 ButtonPress 收缩，抬手按 ButtonRelease 弹簧复位。</summary>
    internal static void AnimatePressMotion(FrameworkElement element, float scale, bool pressed, bool snap = false)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (pressed && Enabled)
        {
            visual.CenterPoint = new((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
            visual.StopAnimation("Scale");
            // Translation 只有在 SetIsTranslationEnabled 之后才是可动画属性；按下路径必须先打开再 Stop。
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            visual.StopAnimation("Translation");
            var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
            animation.InsertKeyFrame(0, visual.Scale);
            animation.InsertKeyFrame(1, new Vector3(scale, scale, 1), StudioInteractionMotion.SmoothStep(visual.Compositor));
            animation.Duration = StudioInteractionMotion.ButtonPress;
            visual.StartAnimation("Scale", animation);
            StudioInteractionMotion.SetTranslation(element, new Vector3(0, 1, 0), animate: false);
            return;
        }
        if (snap || !Enabled)
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
        }
        else StudioInteractionMotion.ButtonRelease.Move(visual, "Scale", Vector3.One);
        StudioInteractionMotion.SetTranslation(element, Vector3.Zero, animate: !snap);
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
