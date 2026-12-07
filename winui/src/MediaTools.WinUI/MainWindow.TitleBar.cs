#nullable enable

using System;
using System.Collections.Generic;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using global::Windows.Graphics;
using global::Windows.Foundation;

namespace MediaTools.WinUI;

public sealed partial class MainWindow
{
    private InputNonClientPointerSource? _nonClient;
    private void ConfigureTitleBar()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        try { _nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id); }
        catch (Exception error) { Host.ReportRuntimeFailure("标题栏透传接口不可用，使用排除交互区的原生拖拽矩形。", error); }
        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarRegions();
        AppTitleBar.LayoutUpdated += (_, _) => UpdateTitleBarRegions();
    }

    private string _regionSignature = string.Empty;
    private void UpdateTitleBarRegions()
    {
        if (_isClosed || !ExtendsContentIntoTitleBar || ShellRoot.XamlRoot is null) return;
        double scale = ShellRoot.XamlRoot.RasterizationScale;
        var bar = AppWindow.TitleBar;
        var margin = new Thickness(16 + bar.LeftInset / scale, 0, bar.RightInset / scale, 0);
        if (AppTitleBar.Margin != margin) AppTitleBar.Margin = margin;
        int right = Math.Max(0, (int)Math.Floor(ShellRoot.ActualWidth * scale) - bar.RightInset);
        int height = (int)Math.Round(44 * scale);
        var inputs = new List<RectInt32>();
        foreach (FrameworkElement element in new FrameworkElement[] { SearchTrigger, BackgroundTaskButton, ThemeButton, TitleBarPaneToggleButton })
        {
            if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0) continue;
            Point point = element.TransformToVisual(ShellRoot).TransformPoint(new Point());
            int x = Math.Max(bar.LeftInset, (int)Math.Floor(point.X * scale));
            int end = Math.Min(right, (int)Math.Ceiling((point.X + element.ActualWidth) * scale));
            if (end > x) inputs.Add(new RectInt32(x, 0, end - x, height));
        }
        inputs.Sort((a, b) => a.X.CompareTo(b.X));
        string signature = $"{right},{height},{CommandOverlay.Visibility}:" + string.Join(";", inputs.ConvertAll(r => $"{r.X},{r.Width}"));
        if (_regionSignature == signature) return;
        _regionSignature = signature;
        // 矩形全部是物理像素；同时排除交互区和系统三键，跨 DPI 重新计算。
        var drag = new List<RectInt32>();
        int left = bar.LeftInset;
        foreach (var input in inputs)
        {
            if (input.X > left) drag.Add(new RectInt32(left, 0, input.X - left, height));
            left = Math.Max(left, input.X + input.Width);
        }
        if (right > left) drag.Add(new RectInt32(left, 0, right - left, height));
        if (CommandOverlay.Visibility == Visibility.Visible)
        {
            drag.Clear(); inputs.Clear();
            if (right > bar.LeftInset) inputs.Add(new RectInt32(bar.LeftInset, 0, right - bar.LeftInset, height));
        }
        bar.SetDragRectangles(drag.ToArray());
        _nonClient?.SetRegionRects(NonClientRegionKind.Passthrough, inputs.ToArray());
    }

    private void OnShellActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_isClosed || args.WindowActivationState == WindowActivationState.Deactivated) return;
        _hasActivated = true;
        UpdateTitleBarColors();
    }
    private void OnShellActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_loaded) UpdateNoise();
        if (_hasActivated && !_isClosed) UpdateTitleBarColors();
    }
    private void UpdateTitleBarColors()
    {
        ThemeIcon.Glyph = ShellRoot.ActualTheme == ElementTheme.Dark ? "\uE706" : "\uE708";
        if (_isClosed || !AppWindowTitleBar.IsCustomizationSupported()) return;
        var bar = AppWindow.TitleBar;
        bar.BackgroundColor = bar.ForegroundColor = bar.InactiveBackgroundColor = bar.InactiveForegroundColor = null;
        bar.ButtonHoverBackgroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedBackgroundColor = bar.ButtonPressedForegroundColor = null;
        bar.ButtonInactiveForegroundColor = null;
        bar.PreferredTheme = ShellRoot.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        // 高对比度让系统绘制；正常主题只设置常态透明底，关闭按钮仍采用系统危险色。
        bool highContrast = new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        bar.ButtonForegroundColor = highContrast ? null : ShellRoot.ActualTheme == ElementTheme.Dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = highContrast ? null : Microsoft.UI.Colors.Transparent;
    }
}
