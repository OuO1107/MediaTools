#nullable enable

using System;
using System.Collections.Generic;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using global::Windows.Graphics;
using global::Windows.Foundation;

namespace MediaTools.WinUI;

public sealed partial class MainWindow
{
    private InputNonClientPointerSource? _nonClient;
    private void ConfigureTitleBar()
    {
        if (SafeMode.Has("no-titlebar"))
        {
            ExtendsContentIntoTitleBar = false;
            StartupTrace.Mark("Studio.TitleBar.system");
            MediaTools.Core.Logging.AppLog.Info("WinUI", "标题栏：使用系统默认（自定义标题栏已禁用）");
            return;
        }
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetTitleBar(AppTitleBar);
        try { _nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id); }
        catch (Exception error) { Host.ReportRuntimeFailure("标题栏透传接口不可用，使用排除交互区的原生拖拽矩形。", error); }
        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarRegions();
        AppTitleBar.LayoutUpdated += (_, _) => UpdateTitleBarRegions();
    }

    private string _regionSignature = string.Empty;
    private bool _titleBarRegionsFailed;
    private void UpdateTitleBarRegions()
    {
        if (_isClosed || _titleBarRegionsFailed || !ExtendsContentIntoTitleBar || ShellRoot.XamlRoot is null) return;
        double scale = ShellRoot.XamlRoot.RasterizationScale;
        var bar = AppWindow.TitleBar;
        // 原生三键高度由系统/DPI 决定；按实读高度贴齐顶部，图标中线一致。
        double titleHeight = bar.Height > 0 ? bar.Height / scale : 48;
        AppTitleBar.Height = titleHeight;
        ShellRoot.RowDefinitions[0].Height = new GridLength(titleHeight);
        ThemeButton.Height = titleHeight;
        ThemeButton.VerticalAlignment = VerticalAlignment.Center;
        // 网页 .cmdk 相对整个窗口居中；窄屏按钮仍留在中间可用列。
        if (SearchTrigger.Width == 340)
        {
            Grid.SetColumn(SearchTrigger, 0); Grid.SetColumnSpan(SearchTrigger, 3);
            SearchTrigger.Translation = new System.Numerics.Vector3((float)((bar.RightInset - bar.LeftInset) / scale - 16) / 2, 0, 0);
        }
        else { Grid.SetColumn(SearchTrigger, 1); Grid.SetColumnSpan(SearchTrigger, 1); SearchTrigger.Translation = System.Numerics.Vector3.Zero; }
        var margin = new Thickness(16 + bar.LeftInset / scale, 0, bar.RightInset / scale, 0);
        if (AppTitleBar.Margin != margin) AppTitleBar.Margin = margin;
        int right = Math.Max(0, (int)Math.Floor(ShellRoot.ActualWidth * scale) - bar.RightInset);
        int height = (int)Math.Round(titleHeight * scale);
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
        // 标题栏透传是可选增强：虚拟机上接口偶发拒绝时不能让 LayoutUpdated 把整个窗口带崩。
        try
        {
            bar.SetDragRectangles(drag.ToArray());
            _nonClient?.SetRegionRects(NonClientRegionKind.Passthrough, inputs.ToArray());
        }
        catch (Exception error)
        {
            _titleBarRegionsFailed = true;
            StartupTrace.Failure("Studio.TitleBarRegions", error);
        }
    }

    private void OnShellActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_isClosed) return;
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            if (CommandOverlay.Visibility == Visibility.Visible) CloseCommands(restoreFocus: false);
            return;
        }
        ApplyShellSurfaces();
        UpdateTitleBarColors();
    }
    private void OnShellActualThemeChanged(FrameworkElement sender, object args)
    {
        // 主题一变就把外壳底色、标题栏一起打齐；只刷标题栏就是拼花的来源。
        ApplyShellSurfaces();
        if (!_isClosed) UpdateTitleBarColors();
    }
    private void UpdateTitleBarColors()
    {
        string path = ShellRoot.ActualTheme == ElementTheme.Dark
            ? "M12 8 A4 4 0 1 1 11.999 8 M12 2.5v2 M12 19.5v2 M2.5 12h2 M19.5 12h2 M5.3 5.3l1.4 1.4 M17.3 17.3l1.4 1.4 M5.3 18.7l1.4-1.4 M17.3 6.7l1.4-1.4"
            : "M20 14.5A8 8 0 1 1 9.5 4a6.5 6.5 0 0 0 10.5 10.5z";
        // WinUI 只在 Path.Data 上解析路径简写；PathGeometry.Figures 是集合，不能接收字符串。
        var icon = (Microsoft.UI.Xaml.Shapes.Path)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Data='" + path + "' />");
        var geometry = icon.Data;
        icon.Data = null; // 几何对象先脱离临时 Path，避免被两个父对象占用。
        ThemeIcon.Data = geometry;
        if (_isClosed || !AppWindowTitleBar.IsCustomizationSupported()) return;
        var bar = AppWindow.TitleBar;
        // 高对比度让系统绘制；正常主题全部用令牌色显式给值，深色/浅色来回切不残留半套颜色。
        bar.BackgroundColor = bar.ForegroundColor = bar.InactiveBackgroundColor = bar.InactiveForegroundColor = null;
        bar.ButtonInactiveForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = null;
        bar.PreferredTheme = ShellRoot.ActualTheme == ElementTheme.Dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        if (StudioAccessibility.HighContrast)
        {
            bar.ButtonForegroundColor = bar.ButtonBackgroundColor = bar.InactiveBackgroundColor = null;
            bar.ButtonHoverBackgroundColor = bar.ButtonPressedBackgroundColor = null;
            return;
        }
        var primary = ThemeColor("StudioTextPrimaryBrush");
        var tertiary = ThemeColor("StudioTextTertiaryBrush");
        var hover = ThemeColor("StudioSurfaceControlBrush");
        bar.ButtonForegroundColor = primary;
        bar.ButtonInactiveForegroundColor = tertiary;
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        // 系统三键的悬浮/按下底一律取令牌表面色，浅色下不会再出现"白底白钮"或"深色残影"。
        bar.ButtonHoverBackgroundColor = bar.ButtonPressedBackgroundColor = hover;
        bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = primary;
    }

    private global::Windows.UI.Color ThemeColor(string key)
    {
        if (StudioMotion.Brush(ShellRoot, key) is Microsoft.UI.Xaml.Media.SolidColorBrush brush)
            return global::Windows.UI.Color.FromArgb(255, brush.Color.R, brush.Color.G, brush.Color.B);
        return ShellRoot.ActualTheme == ElementTheme.Dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
    }
}
