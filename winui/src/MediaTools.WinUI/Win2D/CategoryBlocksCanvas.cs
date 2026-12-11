#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Diagnostics;
using System.Numerics;
using Microsoft.Graphics.Canvas.Brushes;
using MediaTools.Modules.Sorter;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using global::Windows.Foundation;
using global::Windows.UI;

namespace MediaTools.WinUI.Win2D;

/// <summary>
/// 画布占位态。改造前只有“有数据/没数据”两种，于是**运行中**也画“拖入素材文件夹”，
/// 用户看到“副本已写入 19”配一张空态图。现在把空态、运行态、结果态分开。
/// </summary>
public enum CategoryPlaceholder
{
    /// <summary>还没选目录：上传图标 + 拖入素材文件夹。</summary>
    Empty,
    /// <summary>正在识别/写入：不画误导性的空态，改画进度说明。</summary>
    Running,
    /// <summary>已经有结果，但没有可显示的分类块（例如本批全部无法识别）。</summary>
    Results
}

/// <summary>素材整理页五分类几何块宿主。生产数据只来自 SortResult；空数据使用网页同构空态。</summary>
public sealed class CategoryBlocksCanvas : UserControl
{
    private readonly CanvasControl _canvas = new();
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private IReadOnlyList<CategoryBlockKind> _items = Array.Empty<CategoryBlockKind>();
    private IReadOnlyList<CategoryBlockGroup> _groups = Array.Empty<CategoryBlockGroup>();
    private bool _running;
    private bool _grouped;
    private bool _subscribed;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<double> _births = new();
    private double _scanStarted;
    private double _groupsStarted;
    private bool _animating;
    private CategoryPlaceholder _placeholder = CategoryPlaceholder.Empty;
    private string _placeholderDetail = string.Empty;

    public CategoryBlocksCanvas()
    {
        _canvas.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
        _canvas.Draw += OnDraw;
        _scroll.Content = _canvas;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_scroll, "CategoryResultsScroll");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_scroll, "素材分组结果");
        Content = _scroll;
        SizeChanged += (_, _) => UpdateContentHeight();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) => _canvas.Invalidate();
        MinHeight = 154;
    }

    public bool IsEmpty => _items.Count == 0;

    /// <summary>设置空态语义与说明文字；有分类块时该设置不参与绘制。</summary>
    public void SetPlaceholder(CategoryPlaceholder mode, string? detail = null)
    {
        string text = detail ?? string.Empty;
        if (_placeholder == mode && string.Equals(_placeholderDetail, text, StringComparison.Ordinal)) return;
        _placeholder = mode;
        _placeholderDetail = text;
        _canvas.Invalidate();
    }

    public void SetItems(IEnumerable<MediaOrientation>? items, bool running = false)
    {
        var next = (items ?? Array.Empty<MediaOrientation>()).Select(Map).ToArray();
        int unchanged = 0;
        while (unchanged < next.Length && unchanged < _items.Count && next[unchanged] == _items[unchanged] && !_grouped) unchanged++;
        if (_births.Count > unchanged) _births.RemoveRange(unchanged, _births.Count - unchanged);
        while (_births.Count < next.Length) _births.Add(_clock.Elapsed.TotalMilliseconds);
        _items = next;
        _groups = Array.Empty<CategoryBlockGroup>();
        _grouped = false;
        SetRunning(running);
        UpdateContentHeight();
        _canvas.Invalidate();
    }

    public void SetGroups(IEnumerable<MediaFile>? files, bool running = false)
    {
        _groups = files is null ? Array.Empty<CategoryBlockGroup>() : CategoryBlockProjection.GroupFiles(files);
        _groupsStarted = _clock.Elapsed.TotalMilliseconds;
        _items = _groups.SelectMany(group => group.Items).ToArray();
        _grouped = true;
        SetRunning(running);
        UpdateContentHeight();
        _canvas.Invalidate();
    }

    private void UpdateContentHeight()
    {
        double width = Math.Max(80, ActualWidth - 60);
        double Rows(IReadOnlyList<CategoryBlockKind> items)
        {
            double used = 0;
            int rows = 1;
            foreach (CategoryBlockKind item in items)
            {
                double size = item == CategoryBlockKind.Horizontal ? 36 : item == CategoryBlockKind.Vertical ? 11 : 20;
                if (used + size > width) { rows++; used = 0; }
                used += size + 4;
            }
            return rows * 27;
        }
        _canvas.Width = Math.Max(80, ActualWidth - 16);
        _canvas.Height = Math.Max(310, _grouped ? 40 + _groups.Sum(group => Rows(group.Items) + 76) : 48 + Rows(_items));
    }

    public void SetRunning(bool running)
    {
        if (running && !_running) _scanStarted = _clock.Elapsed.TotalMilliseconds;
        _running = running;
        _canvas.Invalidate();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_subscribed) return;
        AccentResources.ResourcesChanged += OnResourcesChanged;
        _subscribed = true;
        _canvas.Invalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (!_subscribed) return;
        AccentResources.ResourcesChanged -= OnResourcesChanged;
        _subscribed = false;
    }

    private void OnResourcesChanged(object? sender, EventArgs args)
    {
        _canvas.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
        _canvas.Invalidate();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float width = (float)sender.ActualWidth;
        float height = (float)sender.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var session = args.DrawingSession;
        _animating = false;
        Color surface = ReadColor("StudioSurfaceInsetBrush", Color.FromArgb(255, 22, 22, 26));
        Color border = ReadColor("StudioBorderStrongBrush", Color.FromArgb(90, 255, 255, 255));
        Color primary = ReadColor("StudioTextPrimaryBrush", Color.FromArgb(255, 244, 244, 245));
        Color secondary = ReadColor("StudioTextSecondaryBrush", Color.FromArgb(255, 156, 156, 166));
        Color accent = ReadColor("StudioAccentBrush", primary);
        session.Clear(surface);
        if (_items.Count == 0)
        {
            DrawGrid(session, width, height, border);
            using var dash = new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash };
            session.DrawRoundedRectangle(new Rect(16, 16, Math.Max(0, width - 32), Math.Max(0, height - 32)), 12, 12, border, 1, dash);
            using var title = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = 14, HorizontalAlignment = CanvasHorizontalAlignment.Center };
            using var caption = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = 11, HorizontalAlignment = CanvasHorizontalAlignment.Center, WordWrapping = CanvasWordWrapping.Wrap };
            if (_placeholder == CategoryPlaceholder.Running)
            {
                // 运行中绝不画“拖入素材文件夹”：那正是用户看到“已写入 19 + 空态”的根因。
                float cx = width / 2, cy = height / 2 - 24;
                Color pulse = accent;
                pulse.A = (byte)(70 + 130 * Math.Abs(Math.Sin(_clock.Elapsed.TotalMilliseconds / 600d)));
                session.DrawCircle(cx, cy, 22, pulse, 1.6f);
                session.FillCircle(cx, cy, 7, accent);
                session.DrawText("正在整理本批素材…", new Rect(24, height / 2 + 18, Math.Max(0, width - 48), 24), primary, title);
                session.DrawText(_placeholderDetail.Length > 0
                    ? _placeholderDetail : "五项计数与画布会实时刷新，完成后显示结果。",
                    new Rect(24, height / 2 + 48, Math.Max(0, width - 48), 40), secondary, caption);
            }
            else if (_placeholder == CategoryPlaceholder.Results)
            {
                session.DrawText("本批没有可显示的分类块", new Rect(24, height / 2 - 10, Math.Max(0, width - 48), 24), primary, title);
                session.DrawText(_placeholderDetail.Length > 0
                    ? _placeholderDetail : "全部文件都在待确认里，原件已留在原地。",
                    new Rect(24, height / 2 + 20, Math.Max(0, width - 48), 40), secondary, caption);
            }
            else
            {
                DrawUploadGlyph(session, width / 2, height / 2 - 24, border, primary);
                session.DrawText("拖入素材文件夹", new Rect(24, height / 2 + 18, Math.Max(0, width - 48), 24), primary, title);
                session.DrawText(_placeholderDetail.Length > 0 ? _placeholderDetail : "或点击这里选择 · 图片和视频只按后缀归类",
                    new Rect(24, height / 2 + 48, Math.Max(0, width - 48), 40), secondary, caption);
            }
        }
        else if (_grouped)
        {
            DrawGrouped(session, width, height, primary, secondary);
        }
        else
        {
            DrawItems(session, _items, width, height, primary);
        }
        bool animationsEnabled = StudioMotion.Enabled;
        if (_running && animationsEnabled)
        {
            float scanY = (float)(((_clock.Elapsed.TotalMilliseconds - _scanStarted) % 1500) / 1500d * (height + 80)) - 80;
            using var gradient = new CanvasLinearGradientBrush(sender, new[]
            {
                new CanvasGradientStop { Position = 0, Color = Color.FromArgb(0, accent.R, accent.G, accent.B) },
                new CanvasGradientStop { Position = .5f, Color = Color.FromArgb(31, accent.R, accent.G, accent.B) },
                new CanvasGradientStop { Position = 1, Color = Color.FromArgb(0, accent.R, accent.G, accent.B) }
            }) { StartPoint = new Vector2(0, scanY), EndPoint = new Vector2(0, scanY + 80) };
            session.FillRectangle(new Rect(0, scanY, width, 80), gradient);
        }
        if (_subscribed && animationsEnabled && (_running || _animating)) _canvas.Invalidate();
    }

    private void DrawGrouped(Microsoft.Graphics.Canvas.CanvasDrawingSession session, float width, float height, Color primary, Color secondary)
    {
        float y = 20;
        using var label = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = 11,
            WordWrapping = CanvasWordWrapping.NoWrap, TrimmingGranularity = CanvasTextTrimmingGranularity.Character };
        using var folder = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = 13.5f,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            WordWrapping = CanvasWordWrapping.NoWrap, TrimmingGranularity = CanvasTextTrimmingGranularity.Character };
        using var path = new CanvasTextFormat { FontFamily = "Consolas", FontSize = 11,
            WordWrapping = CanvasWordWrapping.EmergencyBreak, TrimmingGranularity = CanvasTextTrimmingGranularity.Character };
        int groupIndex = 0;
        foreach (CategoryBlockGroup group in _groups)
        {
            double elapsed = _clock.Elapsed.TotalMilliseconds - _groupsStarted - groupIndex++ * 50;
            float progress = StudioMotion.Enabled ? StudioMotion.Progress(elapsed / 400, false) : 1;
            _animating |= progress < .999f;
            var originalTransform = session.Transform;
            session.Transform = Matrix3x2.CreateTranslation(0, 10 * (1 - progress)) * originalTransform;
            using var groupLayer = session.CreateLayer(progress);
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(group.Name));
            if (string.IsNullOrEmpty(name)) name = group.Name;
            float available = Math.Max(0, width - 44);
            using var title = new CanvasTextLayout(session, name, folder, Math.Max(0, available - 70), 20);
            session.DrawTextLayout(title, 22, y, primary);
            session.DrawText($"{group.Items.Count} 项", new Rect(width - 78, y + 2, 56, 18), secondary, label);
            session.DrawText("→ " + group.Target, new Rect(22, y + 24, available, 30), secondary, path);
            y += 58;
            DrawItems(session, group.Items, width, height, primary, y);
            float used = 0;
            int rows = 1;
            foreach (CategoryBlockKind item in group.Items)
            {
                float size = item == CategoryBlockKind.Horizontal ? 36 : item == CategoryBlockKind.Vertical ? 11 : 20;
                if (used + size > width - 44) { rows++; used = 0; }
                used += size + 4;
            }
            y += rows * 27 + 18;
            session.Transform = originalTransform;
        }
    }

    private void DrawItems(Microsoft.Graphics.Canvas.CanvasDrawingSession session, IReadOnlyList<CategoryBlockKind> items, float width, float height, Color primary, float? startY = null)
    {
        float x = 22;
        float y = startY ?? 24;
        int itemIndex = 0;
        foreach (CategoryBlockKind item in items)
        {
            float blockWidth = item switch { CategoryBlockKind.Horizontal => 36, CategoryBlockKind.Vertical => 11, _ => 20 };
            if (x + blockWidth > width - 22) { x = 22; y += 27; }
            if (y + 20 > height - 18) break;
            Color color = ColorFor(item, primary);
            double elapsed = _grouped ? 400 : _clock.Elapsed.TotalMilliseconds - _births[itemIndex];
            itemIndex++;
            float opacity = StudioMotion.Enabled ? StudioMotion.Progress(elapsed / 250) : 1;
            float scale = StudioMotion.Enabled ? .4f + .6f * StudioMotion.Progress(elapsed / 400, false) : 1;
            _animating |= scale < .999f;
            color.A = (byte)(color.A * opacity);
            var originalTransform = session.Transform;
            session.Transform = Matrix3x2.CreateScale(scale, new Vector2(x + blockWidth / 2, y + 10)) * originalTransform;
            if (item == CategoryBlockKind.Review)
            {
                using var dash = new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash };
                session.DrawRoundedRectangle(new Rect(x, y, blockWidth, 20), 3, 3, color, 1, dash);
            }
            else if (item == CategoryBlockKind.Image)
                session.FillCircle(x + 10, y + 10, 10, color);
            else
                session.FillRoundedRectangle(new Rect(x, y, blockWidth, 20), 3, 3, color);
            session.Transform = originalTransform;
            x += blockWidth + 4;
        }
    }

    private void DrawUploadGlyph(Microsoft.Graphics.Canvas.CanvasDrawingSession session, float cx, float cy, Color border, Color primary)
    {
        session.FillRoundedRectangle(new Rect(cx - 28, cy - 28, 56, 56), 16, 16, ReadColor("StudioSurfaceControlBrush", border));
        session.DrawRoundedRectangle(new Rect(cx - 28, cy - 28, 56, 56), 16, 16, border, 1);
        session.DrawLine(cx, cy + 12, cx, cy - 10, primary, 1.8f);
        session.DrawLine(cx - 7, cy - 3, cx, cy - 10, primary, 1.8f);
        session.DrawLine(cx + 7, cy - 3, cx, cy - 10, primary, 1.8f);
        session.DrawLine(cx - 14, cy + 12, cx + 14, cy + 12, primary, 1.8f);
    }

    private static CategoryBlockKind Map(MediaOrientation item) => item switch
    {
        MediaOrientation.Horizontal => CategoryBlockKind.Horizontal,
        MediaOrientation.Vertical => CategoryBlockKind.Vertical,
        MediaOrientation.Square => CategoryBlockKind.Square,
        MediaOrientation.Image => CategoryBlockKind.Image,
        _ => CategoryBlockKind.Review
    };

    private Color ColorFor(CategoryBlockKind item, Color primary) => item switch
    {
        CategoryBlockKind.Vertical => ReadColor("StudioAccentBrush", primary),
        CategoryBlockKind.Square => ReadColor("StudioSuccessBrush", Color.FromArgb(255, 74, 222, 128)),
        CategoryBlockKind.Image => Color.FromArgb(255, 124, 140, 255),
        CategoryBlockKind.Review => ReadColor("StudioWarningBrush", Color.FromArgb(255, 251, 191, 36)),
        _ => Color.FromArgb(190, primary.R, primary.G, primary.B)
    };

    private static void DrawGrid(Microsoft.Graphics.Canvas.CanvasDrawingSession session, float width, float height, Color color)
    {
        for (float x = 0; x < width; x += 32) session.DrawLine(x, 0, x, height, color, 0.5f);
        for (float y = 0; y < height; y += 32) session.DrawLine(0, y, width, y, color, 0.5f);
    }

    private Color ReadColor(string key, Color fallback)
    {
        if (Application.Current?.Resources is not ResourceDictionary resources) return fallback;
        string theme = ActualTheme == ElementTheme.Light ? "Light" : "Default";
        foreach (ResourceDictionary dictionary in resources.MergedDictionaries.Reverse())
        {
            if (dictionary.ThemeDictionaries.TryGetValue(theme, out object? themed)
                && themed is ResourceDictionary themeDictionary
                && themeDictionary.TryGetValue(key, out object? value)
                && value is SolidColorBrush brush) return brush.Color;
            if (dictionary.TryGetValue(key, out object? direct) && direct is SolidColorBrush directBrush) return directBrush.Color;
        }
        return fallback;
    }
}
