#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using MediaTools.Modules.Sorter;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using global::Windows.Foundation;
using global::Windows.UI;

namespace MediaTools.WinUI.Win2D;

/// <summary>
/// 画布占位态。把空态、运行态、结果态分开，避免运行中误画“拖入素材文件夹”。
/// </summary>
public enum CategoryPlaceholder
{
    /// <summary>还没选目录：上传图标 + 拖入素材文件夹。</summary>
    Empty,
    /// <summary>正在扫描/识别/归类：显示温和扫描或实时分类飞入舞台。</summary>
    Running,
    /// <summary>已经有结果，但没有可显示的分类块（例如本批全部无法识别）。</summary>
    Results
}

/// <summary>素材整理页五分类几何块宿主：支持空态、重构后的静谧扫描态、并发飞入分类态与可交互结果态。</summary>
public sealed class CategoryBlocksCanvas : UserControl
{
    private const int MaximumVisualGroups = 96;
    private readonly CanvasControl _canvas = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Top
    };
    private readonly ScrollViewer _scroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Top
    };
    private IReadOnlyList<CategoryBlockKind> _items = Array.Empty<CategoryBlockKind>();
    private IReadOnlyList<MediaFile> _flatFiles = Array.Empty<MediaFile>();
    private IReadOnlyList<CategoryBlockGroup> _groups = Array.Empty<CategoryBlockGroup>();
    public int HiddenGroupCount { get; private set; }
    private readonly List<(Rect Bounds, MediaFile? File, CategoryBlockKind Kind)> _hitBoxes = new();
    private int _hoveredIndex = -1;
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

    // 实时扫描与整理飞入可视化状态
    private readonly SorterFlightEngine _flightEngine = new();
    private SorterVisualActivity _activity = SorterVisualActivity.Idle;
    private bool _directionMode = true;
    private int _workerCount = 1;
    private int _liveTotalPlanned;
    private int _livePercent;
    private string _liveStageText = string.Empty;
    private bool _finishingFlights;
    private Action? _onFlightsSettled;
    private double? _isolatedPreviewFrozenTimeMs;
    private int[]? _pendingIsolatedFlights;

    public event Action<MediaFile?>? HoveredFileChanged;

    public CategoryBlocksCanvas()
    {
        _canvas.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
        _canvas.Draw += OnDraw;
        _canvas.PointerMoved += OnCanvasPointerMoved;
        _canvas.PointerExited += OnCanvasPointerExited;
        _scroll.Content = _canvas;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_scroll, "CategoryResultsScroll");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_scroll, "素材分组结果");
        Content = _scroll;
        UseLayoutRounding = true;
        _canvas.UseLayoutRounding = true;
        SizeChanged += (_, _) => UpdateContentHeight();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) => { ResetBrushCache(); _canvas.Invalidate(); };
        MinHeight = 154;
    }

    public bool IsEmpty => _items.Count == 0;
    public bool HasActiveFlights => _flightEngine.HasActiveFlights;

    /// <summary>同步当前整理模式（按方向五桶 / 按后缀视频+图片），供扫描和实时分类分区排版使用。</summary>
    public void SetDirectionMode(bool directionMode)
    {
        if (_directionMode == directionMode) return;
        _directionMode = directionMode;
        if (_activity is SorterVisualActivity.Scanning or SorterVisualActivity.Sorting)
        {
            UpdateContentHeight();
            _canvas.Invalidate();
        }
    }

    /// <summary>进入扫描/整理/撤销等实时活动视图。</summary>
    public void BeginLiveActivity(SorterVisualActivity activity, bool directionMode, int workers = 1, string? detail = null)
    {
        _onFlightsSettled = null;
        _finishingFlights = false;
        _activity = activity;
        _directionMode = directionMode;
        _workerCount = Math.Clamp(workers, 1, 32);
        _liveTotalPlanned = 0;
        _livePercent = 0;
        _liveStageText = detail ?? string.Empty;
        _flightEngine.Reset();
        _items = Array.Empty<CategoryBlockKind>();
        _flatFiles = Array.Empty<MediaFile>();
        _groups = Array.Empty<CategoryBlockGroup>();
        HiddenGroupCount = 0;
        _grouped = false;
        ClearHover();
        _placeholder = activity == SorterVisualActivity.Idle ? CategoryPlaceholder.Empty : CategoryPlaceholder.Running;
        if (detail is not null) _placeholderDetail = detail;
        _scanStarted = _clock.Elapsed.TotalMilliseconds;
        _running = activity is SorterVisualActivity.Scanning or SorterVisualActivity.Sorting or SorterVisualActivity.Undoing;
        UpdateContentHeight();
        _canvas.Invalidate();
    }

    /// <summary>投递后台增量，触发逐个/并发飞入或大批量自动降级聚合。</summary>
    public void PushLiveBatch(ReadOnlySpan<int> deltas, int[]? absoluteCounts, int totalPlanned, int percent, string? stageText, bool emitFlights)
    {
        double now = _clock.Elapsed.TotalMilliseconds;
        bool changed = false;
        if (totalPlanned > 0 && _liveTotalPlanned != totalPlanned) { _liveTotalPlanned = totalPlanned; changed = true; }
        if (percent > 0)
        {
            int nextPercent = Math.Clamp(percent, 0, 100);
            if (_livePercent != nextPercent) { _livePercent = nextPercent; changed = true; }
        }
        if (!string.IsNullOrWhiteSpace(stageText) && !string.Equals(_liveStageText, stageText, StringComparison.Ordinal))
        {
            _liveStageText = stageText;
            changed = true;
        }

        if (emitFlights)
        {
            _flightEngine.EnqueueDeltas(deltas, now, StudioMotion.Enabled, ComputeFlightPath);
            changed = true;
        }
        else if (absoluteCounts is { Length: >= 5 })
        {
            if (_flightEngine.SyncFloorCounts(absoluteCounts, now)) changed = true;
        }
        else if (deltas.Length >= 5)
        {
            bool anyDelta = false;
            for (int i = 0; i < 5; i++) if (deltas[i] > 0) { anyDelta = true; break; }
            if (anyDelta)
            {
                _flightEngine.EnqueueDeltas(deltas, now, animationsEnabled: false, ComputeFlightPath);
                changed = true;
            }
        }

        if (changed) _canvas.Invalidate();
    }

    /// <summary>整理收尾：若仍有块在空中，等待其自然落地（<=420ms）再切换到结果交互视图，避免急促闪切。</summary>
    public void CompleteLiveActivity(Action onSettled)
    {
        _running = false;
        double now = _clock.Elapsed.TotalMilliseconds;
        bool stillFlying = _flightEngine.Advance(now);
        if (stillFlying && StudioMotion.Enabled && _activity == SorterVisualActivity.Sorting)
        {
            _finishingFlights = true;
            _onFlightsSettled = onSettled;
            _canvas.Invalidate();
            return;
        }
        _finishingFlights = false;
        _onFlightsSettled = null;
        _flightEngine.FlushAllToSettled(now);
        onSettled();
    }

    /// <summary>仅限测试隔离模式：注入指定画面状态以供真实 Win2D 截图自审。</summary>
    internal void SeedIsolatedVisualPreview(SorterVisualActivity activity, bool directionMode, int[] settled, int[] inFlightDeltas, int totalPlanned, int percent, string stageText)
    {
        if (!MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
        BeginLiveActivity(activity, directionMode, workers: 8, detail: stageText);
        double now = _clock.Elapsed.TotalMilliseconds;
        _liveTotalPlanned = totalPlanned;
        _livePercent = percent;
        _liveStageText = stageText;
        if (settled.Length >= 5) _flightEngine.SyncFloorCounts(settled, now);
        if (inFlightDeltas.Length >= 5 && inFlightDeltas.Any(v => v > 0))
        {
            // 待画布完成真实布局后按实际宽高起飞并定格在飞行中段，确保测试截图还原真实弧线。
            _pendingIsolatedFlights = (int[])inFlightDeltas.Clone();
            _isolatedPreviewFrozenTimeMs = now;
        }
        else
        {
            _pendingIsolatedFlights = null;
            _isolatedPreviewFrozenTimeMs = null;
        }
        _canvas.Invalidate();
    }

    /// <summary>异常、取消或撤销结束后立即退出实时动画舞台，避免画布残留“正在撤销/归类”。</summary>
    public void EndLiveActivity(CategoryPlaceholder placeholder, string? detail = null)
    {
        CancelPendingSettlement();
        _running = false;
        _activity = placeholder == CategoryPlaceholder.Results && _items.Count > 0
            ? SorterVisualActivity.Results
            : SorterVisualActivity.Idle;
        _placeholder = placeholder;
        _placeholderDetail = detail ?? string.Empty;
        UpdateContentHeight();
        _canvas.Invalidate();
    }

    /// <summary>设置空态语义与说明文字；有分类块时该设置不参与绘制。</summary>
    public void SetPlaceholder(CategoryPlaceholder mode, string? detail = null)
    {
        string text = detail ?? string.Empty;
        if (mode == CategoryPlaceholder.Empty)
        {
            _activity = SorterVisualActivity.Idle;
            _finishingFlights = false;
            _onFlightsSettled = null;
        }
        else if (mode == CategoryPlaceholder.Results && !_finishingFlights)
        {
            _activity = SorterVisualActivity.Results;
        }
        if (_placeholder == mode && string.Equals(_placeholderDetail, text, StringComparison.Ordinal)) return;
        _placeholder = mode;
        _placeholderDetail = text;
        _canvas.Invalidate();
    }

    public void SetItems(IEnumerable<MediaOrientation>? items, bool running = false)
    {
        CancelPendingSettlement();
        var next = (items ?? Array.Empty<MediaOrientation>()).Select(Map).ToArray();
        int unchanged = 0;
        while (unchanged < next.Length && unchanged < _items.Count && next[unchanged] == _items[unchanged] && !_grouped) unchanged++;
        if (_births.Count > unchanged) _births.RemoveRange(unchanged, _births.Count - unchanged);
        while (_births.Count < next.Length) _births.Add(_clock.Elapsed.TotalMilliseconds);
        _items = next;
        _flatFiles = Array.Empty<MediaFile>();
        _groups = Array.Empty<CategoryBlockGroup>();
        HiddenGroupCount = 0;
        _grouped = false;
        if (next.Length > 0) _activity = SorterVisualActivity.Results;
        else if (!running) _activity = SorterVisualActivity.Idle;
        ClearHover();
        SetRunning(running);
        UpdateContentHeight();
        _canvas.Invalidate();
    }

    public void SetFlatFiles(IEnumerable<MediaFile>? files, bool running = false)
    {
        CancelPendingSettlement();
        var list = (files ?? Array.Empty<MediaFile>()).ToArray();
        var next = CategoryBlockProjection.ProjectFiles(list);
        _births.Clear();
        double now = _clock.Elapsed.TotalMilliseconds;
        for (int i = 0; i < next.Count; i++) _births.Add(now);
        _flatFiles = list;
        _items = next;
        _groups = Array.Empty<CategoryBlockGroup>();
        HiddenGroupCount = 0;
        _grouped = false;
        _activity = next.Count > 0 ? SorterVisualActivity.Results : SorterVisualActivity.Idle;
        ClearHover();
        SetRunning(running);
        UpdateContentHeight();
        _canvas.Invalidate();
    }

    public void SetGroups(IEnumerable<MediaFile>? files, bool running = false, int sortMode = 0)
    {
        CancelPendingSettlement();
        var groups = files is null ? Array.Empty<CategoryBlockGroup>() : CategoryBlockProjection.GroupFiles(files, sortMode).ToArray();
        HiddenGroupCount = Math.Max(0, groups.Length - MaximumVisualGroups);
        _groups = groups.Take(MaximumVisualGroups).ToArray();
        _groupsStarted = _clock.Elapsed.TotalMilliseconds;
        _flatFiles = Array.Empty<MediaFile>();
        _items = _groups.SelectMany(group => group.Items).ToArray();
        _grouped = true;
        _activity = _items.Count > 0 ? SorterVisualActivity.Results : SorterVisualActivity.Idle;
        ClearHover();
        SetRunning(running);
        UpdateContentHeight();
        _canvas.Invalidate();
    }

    private void CancelPendingSettlement()
    {
        _finishingFlights = false;
        _onFlightsSettled = null;
        if (_flightEngine.HasActiveFlights)
            _flightEngine.FlushAllToSettled(_clock.Elapsed.TotalMilliseconds);
    }

    private void ClearHover()
    {
        if (_hoveredIndex != -1)
        {
            _hoveredIndex = -1;
            HoveredFileChanged?.Invoke(null);
        }
    }

    private void OnCanvasPointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    {
        if (_hitBoxes.Count == 0) { ClearHover(); return; }
        Point pt = args.GetCurrentPoint(_canvas).Position;
        int hit = -1;
        for (int i = _hitBoxes.Count - 1; i >= 0; i--)
        {
            Rect r = _hitBoxes[i].Bounds;
            if (pt.X >= r.X && pt.X <= r.X + r.Width && pt.Y >= r.Y && pt.Y <= r.Y + r.Height)
            {
                hit = i;
                break;
            }
        }
        if (hit != _hoveredIndex)
        {
            _hoveredIndex = hit;
            HoveredFileChanged?.Invoke(hit >= 0 ? _hitBoxes[hit].File : null);
            _canvas.Invalidate();
        }
    }

    private void OnCanvasPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args)
    {
        if (_hoveredIndex != -1)
        {
            _hoveredIndex = -1;
            HoveredFileChanged?.Invoke(null);
            _canvas.Invalidate();
        }
    }

    private static (float Width, float Height) BlockMetrics(CategoryBlockKind kind) => kind switch
    {
        CategoryBlockKind.Horizontal => (32f, 18f),
        CategoryBlockKind.Vertical => (11f, 20f),
        CategoryBlockKind.Square => (18f, 18f),
        CategoryBlockKind.Image => (22f, 17f),
        _ => (20f, 18f)
    };

    private void UpdateContentHeight()
    {
        UiPerfCounters.Count("canvasHeight");
        double canvasWidth = Math.Max(80, ActualWidth);
        double viewportHeight = ActualHeight > 0 ? ActualHeight : 320;
        if (_activity is SorterVisualActivity.Scanning or SorterVisualActivity.Sorting or SorterVisualActivity.Undoing || _finishingFlights)
        {
            double liveMin = _directionMode && canvasWidth < 520 ? 536 : 310;
            double liveHeight = Math.Max(viewportHeight, liveMin);
            bool sizeChanged = false;
            if (_canvas.Width != canvasWidth) { _canvas.Width = canvasWidth; sizeChanged = true; }
            if (_canvas.Height != liveHeight) { _canvas.Height = liveHeight; sizeChanged = true; }
            if (sizeChanged) _canvas.Invalidate();
            return;
        }
        double width = Math.Max(80, canvasWidth - 68);
        double Rows(IReadOnlyList<CategoryBlockKind> items)
        {
            if (items.Count == 0) return 28;
            double used = 0;
            int rows = 1;
            foreach (CategoryBlockKind item in items)
            {
                float size = BlockMetrics(item).Width;
                if (used + size > width) { rows++; used = 0; }
                used += size + 5;
            }
            return rows * 28;
        }
        double required = _items.Count == 0
            ? viewportHeight
            : _grouped
                ? 24 + _groups.Sum(group => Rows(group.Items) + 84)
                : 48 + Rows(_items);
        double nextHeight = Math.Max(viewportHeight, required);
        if (_canvas.Width != canvasWidth) _canvas.Width = canvasWidth;
        if (_canvas.Height != nextHeight) _canvas.Height = nextHeight;
        _canvas.Invalidate();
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
        ResetBrushCache();
        _canvas.Invalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (!_subscribed) return;
        AccentResources.ResourcesChanged -= OnResourcesChanged;
        _subscribed = false;
        ResetBrushCache();
        _liveFormats?.Dispose();
        _liveFormats = null;
    }

    private void OnResourcesChanged(object? sender, EventArgs args)
    {
        _canvas.ForceSoftwareRenderer = CanvasAcceleration.ForceSoftwareRenderer;
        ResetBrushCache();
        _canvas.Invalidate();
    }

    private bool IsLiveVisualActive =>
        _finishingFlights || _activity is SorterVisualActivity.Scanning or SorterVisualActivity.Sorting or SorterVisualActivity.Undoing;

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        long started = UiPerfCounters.Start();
        OnDrawCore(sender, args);
        UiPerfCounters.Stop("canvasDraw", started);
    }

    private void OnDrawCore(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float width = (float)sender.ActualWidth;
        float height = (float)sender.ActualHeight;
        if (width <= 0 || height <= 0) return;

        double now = _isolatedPreviewFrozenTimeMs ?? _clock.Elapsed.TotalMilliseconds;
        if (_pendingIsolatedFlights is int[] pending && width > 200f && height > 200f)
        {
            _pendingIsolatedFlights = null;
            _flightEngine.EnqueueDeltas(pending, now - 195, animationsEnabled: true, ComputeFlightPath);
        }
        var session = args.DrawingSession;
        _animating = false;
        string brushTheme = CurrentBrushTheme();
        if (brushTheme != _brushTheme) { _brushes.Clear(); _brushTheme = brushTheme; }

        Color surface = ReadColor("StudioSurfaceInsetBrush", Color.FromArgb(255, 22, 22, 26));
        Color border = ReadColor("StudioBorderBrush", Color.FromArgb(72, 160, 160, 175));
        Color strongBorder = ReadColor("StudioBorderStrongBrush", Color.FromArgb(90, 255, 255, 255));
        Color primary = ReadColor("StudioTextPrimaryBrush", Color.FromArgb(255, 244, 244, 245));
        Color secondary = ReadColor("StudioTextSecondaryBrush", Color.FromArgb(255, 156, 156, 166));
        Color tertiary = ReadColor("StudioTextTertiaryBrush", Color.FromArgb(255, 128, 128, 140));
        Color accent = ReadColor("StudioAccentBrush", primary);

        session.Clear(surface);
        _hitBoxes.Clear();

        if (IsLiveVisualActive && _items.Count == 0)
        {
            bool hasFlights = _flightEngine.Advance(now);
            UiPerfCounters.Count("scanBannerDraw");
            DrawLiveStage(session, sender, width, height, now, primary, secondary, tertiary, border, accent);
            if (_finishingFlights && !hasFlights)
            {
                Action? callback = _onFlightsSettled;
                _finishingFlights = false;
                _onFlightsSettled = null;
                if (callback is not null)
                    DispatcherQueue.TryEnqueue(() => callback());
                return;
            }
            bool anyPulse = false;
            for (int s = 0; s < 5; s++)
                if (_flightEngine.LandingPulse(s, now) > 0f) { anyPulse = true; break; }
            _animating = hasFlights || anyPulse || _running;
            if (_subscribed && StudioMotion.Enabled && _animating) _canvas.Invalidate();
            return;
        }

        if (_items.Count == 0)
        {
            using var title = new CanvasTextFormat { FontFamily = Settings.UiFontRuntime.CanvasFontFamily, FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Medium), FontSize = 14, HorizontalAlignment = CanvasHorizontalAlignment.Center };
            using var caption = new CanvasTextFormat { FontFamily = Settings.UiFontRuntime.CanvasFontFamily, FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Normal), FontSize = 11.5f, HorizontalAlignment = CanvasHorizontalAlignment.Center, WordWrapping = CanvasWordWrapping.Wrap };
            if (_placeholder == CategoryPlaceholder.Results)
            {
                session.DrawText("本批没有可显示的分类块", new Rect(24, height / 2 - 14, Math.Max(0, width - 48), 24), primary, title);
                session.DrawText(_placeholderDetail.Length > 0
                    ? _placeholderDetail : "全部文件都在待确认里，原件已留在原地。",
                    new Rect(24, height / 2 + 16, Math.Max(0, width - 48), 40), secondary, caption);
            }
            else if (_placeholderDetail != " ")
            {
                using var dash = new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash };
                session.DrawRoundedRectangle(new Rect(14, 14, Math.Max(0, width - 28), Math.Max(0, height - 28)), 10, 10, border, 1f, dash);
                DrawUploadGlyph(session, width / 2, height / 2 - 26, border, primary);
                session.DrawText("拖入素材文件夹", new Rect(24, height / 2 + 14, Math.Max(0, width - 48), 24), primary, title);
                session.DrawText(_placeholderDetail.Length > 0 ? _placeholderDetail : "或点击这里选择 · 图片和视频自动归类",
                    new Rect(24, height / 2 + 42, Math.Max(0, width - 48), 40), secondary, caption);
            }
        }
        else if (_grouped)
        {
            DrawGrouped(session, width, height, primary, secondary, accent);
        }
        else
        {
            DrawItems(session, _items, _flatFiles, width, height, primary, accent);
        }

        // 若旧路径仍有运行标志（非实时舞台模式），仅在顶沿绘制克制的 2.5px 精密进度细线，绝不扫整屏大光柱。
        bool animationsEnabled = StudioMotion.Enabled;
        if (_running && animationsEnabled)
            DrawTopScanFilament(session, sender, 0, 0, width, 2.5f, accent, now, determinateRatio: null);
        if (_subscribed && animationsEnabled && (_running || _animating)) _canvas.Invalidate();
    }

    // ─── 实时扫描与并发飞入分类舞台 ──────────────────────────────────────────────

    private sealed record ZoneLayout(int Slot, string Title, Rect CardRect, Rect BodyRect);

    private (float Width, float Height, bool Direction, bool Review) _layoutKey;
    private (Rect SourceStrip, List<ZoneLayout> Zones)? _layout;

    private (Rect SourceStrip, List<ZoneLayout> Zones) ComputeLiveLayout(float width, float height)
    {
        var key = (width, height, _directionMode, _flightEngine.TotalCount(4) > 0);
        if (_layout is { } cached && _layoutKey == key) return cached;
        _layoutKey = key;
        var layout = BuildLiveLayout(width, height);
        _layout = layout;
        return layout;
    }

    private (Rect SourceStrip, List<ZoneLayout> Zones) BuildLiveLayout(float width, float height)
    {
        const float pad = 14f;
        const float stripH = 44f;
        const float gap = 10f;
        float contentW = Math.Max(140f, width - pad * 2f);
        var strip = SnapRect(new Rect(pad, pad, contentW, stripH));

        float gridTop = pad + stripH + gap;
        bool showReview = _flightEngine.TotalCount(4) > 0;
        float reviewH = showReview ? 68f : 0f;
        float gridH = Math.Max(160f, height - gridTop - pad - (showReview ? reviewH + gap : 0f));

        var zones = new List<ZoneLayout>(5);
        if (_directionMode)
        {
            (int Slot, string Title)[] primarySlots =
            {
                (0, "横版素材"),
                (1, "竖版素材"),
                (2, "方版素材"),
                (3, "图片 / RAW")
            };
            bool twoCol = contentW >= 480f;
            int cols = twoCol ? 2 : 1;
            int rows = twoCol ? 2 : 4;
            float cellW = (contentW - gap * (cols - 1)) / cols;
            float cellH = Math.Max(82f, (gridH - gap * (rows - 1)) / rows);
            for (int i = 0; i < primarySlots.Length; i++)
            {
                int col = i % cols;
                int row = i / cols;
                var card = SnapRect(new Rect(pad + col * (cellW + gap), gridTop + row * (cellH + gap), cellW, cellH));
                var body = SnapRect(new Rect(card.X + 12, card.Y + 42, Math.Max(24, card.Width - 24), Math.Max(22, card.Height - 52)));
                zones.Add(new ZoneLayout(primarySlots[i].Slot, primarySlots[i].Title, card, body));
            }
            if (showReview)
            {
                float reviewTop = gridTop + rows * cellH + (rows - 1) * gap + gap;
                var reviewCard = SnapRect(new Rect(pad, reviewTop, contentW, reviewH));
                var reviewBody = SnapRect(new Rect(reviewCard.X + 12, reviewCard.Y + 38, Math.Max(24, reviewCard.Width - 24), Math.Max(20, reviewCard.Height - 44)));
                zones.Add(new ZoneLayout(4, "需处理", reviewCard, reviewBody));
            }
        }
        else
        {
            (int Slot, string Title)[] extSlots =
            {
                (0, "视频"),
                (3, "图片 / RAW")
            };
            bool twoCol = contentW >= 420f;
            int cols = twoCol ? 2 : 1;
            int rows = twoCol ? 1 : 2;
            float cellW = (contentW - gap * (cols - 1)) / cols;
            float cellH = Math.Max(110f, (gridH - gap * (rows - 1)) / rows);
            for (int i = 0; i < extSlots.Length; i++)
            {
                int col = i % cols;
                int row = i / cols;
                var card = SnapRect(new Rect(pad + col * (cellW + gap), gridTop + row * (cellH + gap), cellW, cellH));
                var body = SnapRect(new Rect(card.X + 12, card.Y + 42, Math.Max(24, card.Width - 24), Math.Max(22, card.Height - 52)));
                zones.Add(new ZoneLayout(extSlots[i].Slot, extSlots[i].Title, card, body));
            }
            if (showReview)
            {
                float reviewTop = gridTop + rows * cellH + (rows - 1) * gap + gap;
                var reviewCard = SnapRect(new Rect(pad, reviewTop, contentW, reviewH));
                var reviewBody = SnapRect(new Rect(reviewCard.X + 12, reviewCard.Y + 38, Math.Max(24, reviewCard.Width - 24), Math.Max(20, reviewCard.Height - 44)));
                zones.Add(new ZoneLayout(4, "需处理", reviewCard, reviewBody));
            }
        }

        return (strip, zones);
    }

    private float SnapDip(double value)
    {
        float scale = _canvas.DpiScale;
        if (scale <= 0) scale = 1f;
        return MathF.Round((float)value * scale) / scale;
    }

    private Rect SnapRect(Rect rect)
    {
        double x = SnapDip(rect.X);
        double y = SnapDip(rect.Y);
        return new Rect(x, y, Math.Max(1, SnapDip(rect.Right) - x), Math.Max(1, SnapDip(rect.Bottom) - y));
    }

    private (Vector2 Start, Vector2 Control, Vector2 Target) ComputeFlightPath(CategoryBlockKind kind, int cursor, int batchSize)
    {
        float width = (float)Math.Max(260, _canvas.ActualWidth > 0 ? _canvas.ActualWidth : ActualWidth);
        float height = (float)Math.Max(260, _canvas.ActualHeight > 0 ? _canvas.ActualHeight : ActualHeight);
        (Rect strip, List<ZoneLayout> zones) = ComputeLiveLayout(width, height);

        int slot = (int)kind;
        ZoneLayout? zone = zones.FirstOrDefault(z => z.Slot == slot);
        if (zone is null)
        {
            // 若需处理区在计算瞬间尚未加入，使用底部宽槽坐标。
            var fallbackBody = new Rect(strip.X + 12, height - 42, Math.Max(40, strip.Width - 24), 24);
            zone = new ZoneLayout(slot, "需处理", fallbackBody, fallbackBody);
        }

        // 从顶部源素材入口条沿水平错开位置启飞，并发时自然扇形展开。
        float laneSpread = Math.Min(160f, (float)strip.Width * 0.34f);
        float spreadNorm = ((cursor % 7) - 3f) / 3f;
        float startX = (float)(strip.X + strip.Width * 0.50 + spreadNorm * laneSpread);
        float startY = (float)(strip.Y + strip.Height - 4);
        var start = new Vector2(startX, startY);

        int visualIndex = _flightEngine.SettledCount(slot) + _flightEngine.InFlightCount(slot);
        Vector2 target = ComputeSlotCellCenter(kind, zone.BodyRect, visualIndex);

        // 柔和拱形二阶贝塞尔控制点：微向上抬起后顺滑拐向目标分类槽。
        float midX = (start.X + target.X) * 0.5f + (target.X - start.X) * 0.12f;
        float arcLift = Math.Clamp(Math.Abs(target.X - start.X) * 0.14f + 22f, 18f, 64f);
        float midY = Math.Min(start.Y, target.Y) + (target.Y - start.Y) * 0.32f - arcLift * 0.35f;
        var control = new Vector2(midX, midY);
        return (start, control, target);
    }

    private static Vector2 ComputeSlotCellCenter(CategoryBlockKind kind, Rect body, int index)
    {
        (float bw, float bh) = BlockMetrics(kind);
        float stepX = bw + 5f;
        float stepY = bh + 6f;
        int cols = Math.Max(1, (int)Math.Floor((body.Width + 5f) / stepX));
        int rows = Math.Max(1, (int)Math.Floor((body.Height + 6f) / stepY));
        int capacity = Math.Max(1, cols * rows);
        int clamped = Math.Min(Math.Max(0, index), capacity - 1);
        int col = clamped % cols;
        int row = clamped / cols;
        return new Vector2(
            (float)body.X + col * stepX + bw * 0.5f,
            (float)body.Y + row * stepY + bh * 0.5f);
    }

    private void DrawLiveStage(
        CanvasDrawingSession session,
        CanvasControl sender,
        float width,
        float height,
        double now,
        Color primary,
        Color secondary,
        Color tertiary,
        Color border,
        Color accent)
    {
        Color cardBg = ReadColor("StudioSurfaceCardBrush", Color.FromArgb(255, 28, 28, 34));
        Color subtleBorder = ReadColor("StudioBorderSubtleBrush", Color.FromArgb(44, border.R, border.G, border.B));
        Color controlBg = ReadColor("StudioSurfaceControlBrush", Color.FromArgb(255, 36, 36, 44));

        (Rect strip, List<ZoneLayout> zones) = ComputeLiveLayout(width, height);

        // 1. 顶部源素材入口与静谧扫描细轨（无大光柱、无呼吸光晕）
        session.FillRoundedRectangle(strip, 9, 9, cardBg);
        session.DrawRoundedRectangle(strip, 9, 9, border, 1f);

        // 顶沿 2.5px 精密进度细丝
        float? determinate = _activity == SorterVisualActivity.Sorting && _livePercent > 0
            ? Math.Clamp(_livePercent / 100f, 0.03f, 1f)
            : null;
        if (_running || _finishingFlights)
        {
            DrawTopScanFilament(
                session,
                sender,
                (float)strip.X + 9f,
                (float)strip.Y + 0.8f,
                Math.Max(20f, (float)strip.Width - 18f),
                2.4f,
                accent,
                now,
                determinate);
        }

        // 状态左侧：克制三点扫描指示器（扫描态）或实心状态点（整理态）
        float leftX = (float)strip.X + 14f;
        float midY = (float)(strip.Y + strip.Height * 0.52);
        if (_activity == SorterVisualActivity.Scanning)
        {
            for (int d = 0; d < 3; d++)
            {
                double phase = (now - _scanStarted) / 360.0 - d * 0.65;
                float alpha = StudioMotion.Enabled ? 0.30f + 0.65f * (float)(0.5 + 0.5 * Math.Sin(phase)) : 0.72f;
                session.FillCircle(leftX + d * 7f, midY, 2.3f, WithAlpha(accent, (byte)(alpha * 255)));
            }
            leftX += 26f;
        }
        else
        {
            session.FillCircle(leftX + 3f, midY, 3.2f, accent);
            leftX += 14f;
        }

        string headline = _activity switch
        {
            SorterVisualActivity.Scanning => "正在扫描素材目录",
            SorterVisualActivity.Undoing => "正在核验并安全撤销",
            _ => "正在按类型实时归类"
        };

        int settledTotal = _flightEngine.TotalSettled;
        int accountedTotal = _flightEngine.TotalAccounted;
        string subText = _activity == SorterVisualActivity.Scanning
            ? (accountedTotal > 0 ? $"已发现 {accountedTotal:N0} 项 · 只统计不写入" : "只统计不写入文件")
            : _activity == SorterVisualActivity.Undoing
                ? (_liveStageText.Length > 0 ? _liveStageText : "校验清单并安全恢复原件")
                : _liveTotalPlanned > 0
                    ? $"已归位 {settledTotal:N0} / {_liveTotalPlanned:N0}" + (_directionMode && _workerCount > 1 ? $" · {_workerCount} 路并发" : string.Empty)
                    : (settledTotal > 0 ? $"已归位 {settledTotal:N0} 项" : (_liveStageText.Length > 0 ? _liveStageText : "等待素材完成归类…"));

        LiveFormats formats = EnsureLiveFormats();
        CanvasTextFormat headFmt = formats.Head, subFmt = formats.Sub, monoFmt = formats.Mono, smallMonoFmt = formats.SmallMono;

        float rightLimit = (float)(strip.X + strip.Width - 14);

        // 右侧：待归位队列小块（整理中且总数已知）或大批量聚合徽标
        if (_activity == SorterVisualActivity.Sorting)
        {
            int remaining = Math.Max(0, _liveTotalPlanned - accountedTotal);
            if (_flightEngine.IsAggregating)
            {
                const float badgeW = 68f;
                var badgeRect = new Rect(rightLimit - badgeW, midY - 10, badgeW, 20);
                session.FillRoundedRectangle(badgeRect, 5, 5, controlBg);
                session.DrawRoundedRectangle(badgeRect, 5, 5, border, 1f);
                session.DrawText("聚合加速", badgeRect, secondary, smallMonoFmt);
                rightLimit -= badgeW + 8f;
            }
            if (remaining > 0 && rightLimit - leftX > 220f)
            {
                string remLabel = $"待处理 {remaining:N0}";
                float remW = Math.Clamp(remLabel.Length * 7.2f + 10f, 56f, 108f);
                session.DrawText(remLabel, new Rect(rightLimit - remW, strip.Y + 4, remW, strip.Height - 8), tertiary, monoFmt);
                rightLimit -= remW + 8f;

                int chips = Math.Min(remaining, 5);
                for (int c = 0; c < chips; c++)
                {
                    float cx = rightLimit - (c + 1) * 11f;
                    session.FillRoundedRectangle(new Rect(cx, midY - 4.5f, 8f, 9f), 2f, 2f, WithAlpha(tertiary, (byte)(155 - c * 22)));
                }
                rightLimit -= chips * 11f + 10f;
            }
        }

        float titleW = SnapDip(Math.Min(126f, Math.Max(60f, rightLimit - leftX)));
        float textY = SnapDip(strip.Y + 3);
        float textH = SnapDip(strip.Height - 4);
        float titleX = SnapDip(leftX);
        session.DrawText(headline, new Rect(titleX, textY, titleW, textH), primary, headFmt);
        float subLeft = titleX + titleW + SnapDip(8f);
        if (rightLimit - subLeft > 48f)
            session.DrawText(subText, new Rect(SnapDip(subLeft), textY, SnapDip(rightLimit - subLeft), textH), secondary, subFmt);

        // 2. 分类目标区卡片与已着陆几何块
        if (_activity == SorterVisualActivity.Undoing)
        {
            var undoCard = new Rect(strip.X, strip.Y + strip.Height + 10f, strip.Width, Math.Max(140f, height - (strip.Y + strip.Height + 24f)));
            session.FillRoundedRectangle(undoCard, 10, 10, cardBg);
            session.DrawRoundedRectangle(undoCard, 10, 10, border, 1f);
            using var centerFmt = new CanvasTextFormat
            {
                FontFamily = Settings.UiFontRuntime.CanvasFontFamily,
                FontSize = 13f,
                HorizontalAlignment = CanvasHorizontalAlignment.Center,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.Wrap
            };
            session.DrawText(_placeholderDetail.Length > 0 ? _placeholderDetail : "正在核验清单并安全恢复原件位置…",
                new Rect(undoCard.X + 24, undoCard.Y + 16, Math.Max(40, undoCard.Width - 48), undoCard.Height - 32), secondary, centerFmt);
            return;
        }

        for (int z = 0; z < zones.Count; z++)
        {
            ZoneLayout zone = zones[z];
            CategoryBlockKind kind = (CategoryBlockKind)zone.Slot;
            Color kindColor = ColorFor(kind, primary);
            int settled = _flightEngine.SettledCount(zone.Slot);
            float landingPulse = _flightEngine.LandingPulse(zone.Slot, now);

            Color zoneBorder = landingPulse > 0.01f
                ? BlendColor(border, kindColor, landingPulse * 0.45f)
                : border;

            session.FillRoundedRectangle(zone.CardRect, 10, 10, cardBg);
            session.DrawRoundedRectangle(zone.CardRect, 10, 10, zoneBorder, 1f);

            // 分区头部：对应形状微型图例 + 分区名 + 等宽实时计数
            float headerY = SnapDip(zone.CardRect.Y + 10f);
            float iconX = SnapDip(zone.CardRect.X + 12f);
            DrawMiniShapeGlyph(session, kind, iconX, SnapDip(headerY + 3f), kindColor, cardBg);
            session.DrawText(zone.Title,
                new Rect(SnapDip(iconX + 22f), headerY, Math.Max(40, zone.CardRect.Width - 96), 20),
                primary, headFmt);
            session.DrawText(settled.ToString("N0"),
                new Rect(SnapDip(zone.CardRect.X + zone.CardRect.Width - 76), headerY, 64, 20),
                settled > 0 ? primary : tertiary, monoFmt);

            float dividerY = SnapDip(zone.CardRect.Y + 34f);
            session.DrawLine(SnapDip(zone.CardRect.X + 12f), dividerY, SnapDip(zone.CardRect.X + zone.CardRect.Width - 12f), dividerY, subtleBorder, 1f);

            // 分区体：扫描态静谧骨架槽 / 已着陆对应形状小块
            if (settled == 0)
            {
                DrawZoneSkeletonSlots(session, kind, zone.BodyRect, border, now, z, isScanning: _activity == SorterVisualActivity.Scanning);
            }
            else
            {
                DrawSettledZoneBlocks(session, kind, zone.BodyRect, settled, kindColor, cardBg, controlBg, border, secondary, smallMonoFmt);
            }
        }

        // 3. 前景飞行层：每个已整理素材按对应形状沿柔和弧线飞入目标分类区（并发时一起飞来）
        IReadOnlyList<SorterFlyingToken> flights = _flightEngine.ActiveFlights;
        for (int i = 0; i < flights.Count; i++)
        {
            SorterFlyingToken token = flights[i];
            SorterFlightEngine.Evaluate(token, now, out Vector2 pos, out float scale, out float opacity, out float rotation);
            if (opacity <= 0.01f) continue;

            Color tokenColor = ColorFor(token.Kind, primary);
            // 轻柔短拖尾轨迹线（仅指示来路，无发光/无光晕）
            double trailT = Math.Max(0.0, (now - token.LaunchMs) / Math.Max(1.0, token.DurationMs) - 0.22);
            SorterFlightEngine.Evaluate(token, token.LaunchMs + trailT * token.DurationMs, out Vector2 prevPos, out _, out _, out _);
            if (Vector2.DistanceSquared(prevPos, pos) > 16f)
            {
                using var tailBrush = new CanvasLinearGradientBrush(sender, new[]
                {
                    new CanvasGradientStop { Position = 0f, Color = WithAlpha(tokenColor, 0) },
                    new CanvasGradientStop { Position = 1f, Color = WithAlpha(tokenColor, (byte)(105 * opacity)) }
                })
                {
                    StartPoint = prevPos,
                    EndPoint = pos
                };
                session.DrawLine(prevPos, pos, tailBrush, 1.5f);
            }

            tokenColor.A = (byte)Math.Clamp(Math.Round(tokenColor.A * opacity), 0, 255);
            (float bw, float bh) = BlockMetrics(token.Kind);

            var prevTransform = session.Transform;
            session.Transform =
                Matrix3x2.CreateScale(scale)
                * Matrix3x2.CreateRotation(rotation)
                * Matrix3x2.CreateTranslation(pos)
                * prevTransform;

            // 克制的浮空阴影偏移（增强离地空间层次，不发光）
            Color shadowColor = Color.FromArgb((byte)(34 * opacity), 9, 9, 11);
            DrawShapedBlockAtOrigin(session, token.Kind, bw, bh, shadowColor, cardBg, offsetX: 1.5f, offsetY: 3.5f, drawDetails: false);

            // 大批量自动聚合包（Weight > 1）：绘制轻盈双层叠片与 ×N 紧凑徽标，绝不发光。
            if (token.Weight > 1)
            {
                Color stackColor = WithAlpha(tokenColor, (byte)(tokenColor.A * 0.36f));
                DrawShapedBlockAtOrigin(session, token.Kind, bw, bh, stackColor, cardBg, offsetX: 3f, offsetY: 3f, drawDetails: false);
            }
            DrawShapedBlockAtOrigin(session, token.Kind, bw, bh, tokenColor, cardBg, offsetX: 0f, offsetY: 0f, drawDetails: true);

            if (token.Weight > 1)
            {
                string tag = "×" + token.Weight;
                float tagW = Math.Clamp(tag.Length * 6.5f + 8f, 22f, 44f);
                var pill = new Rect(bw * 0.5f - 6f, -bh * 0.5f - 7f, tagW, 15f);
                session.FillRoundedRectangle(pill, 4f, 4f, WithAlpha(cardBg, (byte)(242 * opacity)));
                session.DrawRoundedRectangle(pill, 4f, 4f, WithAlpha(tokenColor, (byte)(200 * opacity)), 1f);
                session.DrawText(tag, pill, WithAlpha(primary, (byte)(255 * opacity)), smallMonoFmt);
            }

            session.Transform = prevTransform;
        }
    }

    private sealed class LiveFormats : IDisposable
    {
        internal LiveFormats(string family, global::Windows.UI.Text.FontWeight semiBold, global::Windows.UI.Text.FontWeight normal)
        {
            Family = family; SemiBold = semiBold.Weight; Normal = normal.Weight;
            Head = new CanvasTextFormat
            {
                FontFamily = family,
                FontWeight = semiBold,
                FontSize = 12.5f,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
            Sub = new CanvasTextFormat
            {
                FontFamily = family,
                FontWeight = normal,
                FontSize = 11.5f,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.NoWrap,
                TrimmingGranularity = CanvasTextTrimmingGranularity.Character
            };
            Mono = new CanvasTextFormat
            {
                FontFamily = "Cascadia Mono",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 12.5f,
                HorizontalAlignment = CanvasHorizontalAlignment.Right,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
            SmallMono = new CanvasTextFormat
            {
                FontFamily = "Cascadia Mono",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 10.5f,
                HorizontalAlignment = CanvasHorizontalAlignment.Center,
                VerticalAlignment = CanvasVerticalAlignment.Center,
                WordWrapping = CanvasWordWrapping.NoWrap
            };
        }

        internal string Family { get; }
        internal ushort SemiBold { get; }
        internal ushort Normal { get; }
        internal CanvasTextFormat Head { get; }
        internal CanvasTextFormat Sub { get; }
        internal CanvasTextFormat Mono { get; }
        internal CanvasTextFormat SmallMono { get; }

        public void Dispose()
        {
            Head.Dispose(); Sub.Dispose(); Mono.Dispose(); SmallMono.Dispose();
        }
    }

    private LiveFormats? _liveFormats;

    private LiveFormats EnsureLiveFormats()
    {
        string family = Settings.UiFontRuntime.CanvasFontFamily;
        var semiBold = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.SemiBold);
        var normal = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Normal);
        if (_liveFormats is { } cached && cached.Family == family && cached.SemiBold == semiBold.Weight && cached.Normal == normal.Weight)
            return cached;
        _liveFormats?.Dispose();
        return _liveFormats = new LiveFormats(family, semiBold, normal);
    }

    private static readonly CanvasStrokeStyle DashStroke = new() { DashStyle = CanvasDashStyle.Dash };

    private static void DrawTopScanFilament(
        CanvasDrawingSession session,
        CanvasControl sender,
        float x,
        float y,
        float width,
        float height,
        Color accent,
        double nowMs,
        float? determinateRatio)
    {
        if (width <= 8f) return;
        session.FillRoundedRectangle(new Rect(x, y, width, height), height * 0.5f, height * 0.5f, WithAlpha(accent, 22));
        if (determinateRatio is float ratio)
        {
            float fillW = Math.Max(height * 2f, width * Math.Clamp(ratio, 0f, 1f));
            session.FillRoundedRectangle(new Rect(x, y, fillW, height), height * 0.5f, height * 0.5f, WithAlpha(accent, 195));
            return;
        }
        // 柔和往复光丝：缓入缓出，仅占顶沿 2.4px，完全不遮挡不干扰观感。
        double phase = (nowMs % 1800.0) / 1800.0;
        double smooth = phase < 0.5
            ? 4.0 * phase * phase * phase
            : 1.0 - Math.Pow(-2.0 * phase + 2.0, 3) / 2.0;
        float segW = Math.Clamp(width * 0.28f, 42f, 160f);
        float segX = x + (float)((width - segW) * smooth);
        using var brush = new CanvasLinearGradientBrush(sender, new[]
        {
            new CanvasGradientStop { Position = 0f, Color = WithAlpha(accent, 0) },
            new CanvasGradientStop { Position = 0.5f, Color = WithAlpha(accent, 190) },
            new CanvasGradientStop { Position = 1f, Color = WithAlpha(accent, 0) }
        })
        {
            StartPoint = new Vector2(segX, y),
            EndPoint = new Vector2(segX + segW, y)
        };
        session.FillRoundedRectangle(new Rect(segX, y, segW, height), height * 0.5f, height * 0.5f, brush);
    }

    private static void DrawZoneSkeletonSlots(
        CanvasDrawingSession session,
        CategoryBlockKind kind,
        Rect body,
        Color border,
        double nowMs,
        int zoneOrder,
        bool isScanning)
    {
        (float bw, float bh) = BlockMetrics(kind);
        float stepX = bw + 5f;
        int cols = Math.Clamp((int)Math.Floor((body.Width + 5f) / stepX), 1, 5);
        for (int c = 0; c < cols; c++)
        {
            float wave = isScanning && StudioMotion.Enabled
                ? 0.5f + 0.5f * (float)Math.Sin(nowMs / 520.0 - (zoneOrder * 0.7 + c * 0.45))
                : 0.35f;
            byte alpha = (byte)(36 + wave * 34);
            var rect = new Rect(body.X + c * stepX, body.Y, bw, bh);
            session.DrawRoundedRectangle(rect, 3f, 3f, WithAlpha(border, alpha), 1f);
        }
    }

    private static void DrawSettledZoneBlocks(
        CanvasDrawingSession session,
        CategoryBlockKind kind,
        Rect body,
        int count,
        Color color,
        Color cardBg,
        Color pillBg,
        Color border,
        Color secondary,
        CanvasTextFormat monoFmt)
    {
        (float bw, float bh) = BlockMetrics(kind);
        float stepX = bw + 5f;
        float stepY = bh + 6f;
        int cols = Math.Max(1, (int)Math.Floor((body.Width + 5f) / stepX));
        int rows = Math.Max(1, (int)Math.Floor((body.Height + 6f) / stepY));
        int capacity = Math.Max(1, cols * rows);
        bool overflow = count > capacity;
        int visibleBlocks = overflow ? Math.Max(0, capacity - 1) : count;

        for (int i = 0; i < visibleBlocks; i++)
        {
            int col = i % cols;
            int row = i / cols;
            float cx = (float)body.X + col * stepX + bw * 0.5f;
            float cy = (float)body.Y + row * stepY + bh * 0.5f;
            var prev = session.Transform;
            session.Transform = Matrix3x2.CreateTranslation(cx, cy) * prev;
            DrawShapedBlockAtOrigin(session, kind, bw, bh, color, cardBg, 0f, 0f, drawDetails: true);
            session.Transform = prev;
        }

        if (overflow)
        {
            int hidden = count - visibleBlocks;
            string more = "+" + hidden.ToString("N0");
            int col = visibleBlocks % cols;
            int row = visibleBlocks / cols;
            float px = (float)body.X + col * stepX;
            float py = (float)body.Y + row * stepY;
            float pw = Math.Min((float)(body.X + body.Width - px), Math.Max(bw, more.Length * 6.8f + 10f));
            if (pw < 28f && col > 0) { px = (float)(body.X + body.Width - 40f); pw = 40f; }
            var moreRect = new Rect(px, py, Math.Max(28f, pw), bh);
            session.FillRoundedRectangle(moreRect, 4f, 4f, pillBg);
            session.DrawRoundedRectangle(moreRect, 4f, 4f, border, 1f);
            session.DrawText(more, moreRect, secondary, monoFmt);
        }
    }

    private static void DrawMiniShapeGlyph(CanvasDrawingSession session, CategoryBlockKind kind, float x, float y, Color color, Color cardBg)
    {
        switch (kind)
        {
            case CategoryBlockKind.Horizontal:
                session.FillRoundedRectangle(new Rect(x, y + 2f, 16f, 10f), 2f, 2f, color);
                break;
            case CategoryBlockKind.Vertical:
                session.FillRoundedRectangle(new Rect(x + 4f, y, 8f, 14f), 2f, 2f, color);
                break;
            case CategoryBlockKind.Square:
                session.FillRoundedRectangle(new Rect(x + 2f, y + 1f, 12f, 12f), 2f, 2f, color);
                break;
            case CategoryBlockKind.Image:
                session.FillRoundedRectangle(new Rect(x + 1f, y + 1.5f, 14f, 11f), 2.5f, 2.5f, color);
                session.FillCircle(x + 5f, y + 5f, 1.4f, WithAlpha(cardBg, 190));
                break;
            default:
                session.DrawRoundedRectangle(new Rect(x + 1f, y + 1.5f, 14f, 11f), 2f, 2f, color, 1.3f, DashStroke);
                break;
        }
    }

    private static void DrawShapedBlockAtOrigin(
        CanvasDrawingSession session,
        CategoryBlockKind kind,
        float bw,
        float bh,
        Color color,
        Color contrastInk,
        float offsetX,
        float offsetY,
        bool drawDetails)
    {
        var rect = new Rect(-bw * 0.5f + offsetX, -bh * 0.5f + offsetY, bw, bh);
        float rx = kind == CategoryBlockKind.Vertical ? 2.5f : 3f;
        if (kind == CategoryBlockKind.Review)
        {
            session.FillRoundedRectangle(rect, rx, rx, WithAlpha(color, (byte)(color.A * 0.14f)));
            session.DrawRoundedRectangle(rect, rx, rx, color, 1.25f, DashStroke);
            return;
        }

        session.FillRoundedRectangle(rect, rx, rx, color);

        if (drawDetails && kind == CategoryBlockKind.Image)
        {
            // 极简照片取景微记号，一眼区分于横版/方版视频块。
            Color glyph = WithAlpha(contrastInk, (byte)(color.A * 0.55f));
            session.FillCircle((float)rect.X + 5.2f, (float)rect.Y + 5.0f, 1.5f, glyph);
            session.DrawLine((float)rect.X + 4f, (float)(rect.Y + rect.Height - 4f), (float)rect.X + 10f, (float)(rect.Y + rect.Height - 8.5f), glyph, 1.15f);
            session.DrawLine((float)rect.X + 10f, (float)(rect.Y + rect.Height - 8.5f), (float)(rect.X + rect.Width - 4f), (float)(rect.Y + rect.Height - 4f), glyph, 1.15f);
        }
    }

    // ─── 分组与平铺结果态绘制（完整保留悬停检视、筛选与排序交互） ──────────────────

    private void DrawGrouped(CanvasDrawingSession session, float width, float height, Color primary, Color secondary, Color accent)
    {
        float y = 14;
        Color cardBg = ReadColor("StudioSurfaceCardBrush", Color.FromArgb(255, 28, 28, 34));
        Color cardBorder = ReadColor("StudioBorderBrush", Color.FromArgb(64, 255, 255, 255));
        Color pillBg = ReadColor("StudioSurfaceControlBrush", Color.FromArgb(255, 36, 36, 44));
        using var label = new CanvasTextFormat { FontFamily = Settings.UiFontRuntime.CanvasFontFamily, FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Normal), FontSize = 11.5f,
            HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap, TrimmingGranularity = CanvasTextTrimmingGranularity.Character };
        using var folder = new CanvasTextFormat { FontFamily = Settings.UiFontRuntime.CanvasFontFamily, FontSize = 13.5f,
            FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.SemiBold),
            WordWrapping = CanvasWordWrapping.NoWrap, TrimmingGranularity = CanvasTextTrimmingGranularity.Character };
        using var path = new CanvasTextFormat { FontFamily = Settings.UiFontRuntime.CanvasFontFamily, FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Normal), FontSize = 11,
            WordWrapping = CanvasWordWrapping.NoWrap, TrimmingGranularity = CanvasTextTrimmingGranularity.Character };
        int groupIndex = 0;
        float cardLeft = 14;
        float cardWidth = Math.Max(120, width - 28);
        float innerLeft = cardLeft + 14;
        float innerWidth = Math.Max(80, cardWidth - 28);
        foreach (CategoryBlockGroup group in _groups)
        {
            int animationIndex = groupIndex++;
            double elapsed = _clock.Elapsed.TotalMilliseconds - _groupsStarted - animationIndex * 20;
            float progress = StudioMotion.Enabled && animationIndex < 2 ? StudioMotion.Progress(elapsed / 220, false) : 1;
            _animating |= progress < .999f;
            float used = 0;
            int rows = 1;
            foreach (CategoryBlockKind item in group.Items)
            {
                float size = BlockMetrics(item).Width;
                if (used + size > innerWidth) { rows++; used = 0; }
                used += size + 5;
            }
            float cardHeight = 56 + rows * 28 + 14;
            var originalTransform = session.Transform;
            session.Transform = Matrix3x2.CreateTranslation(0, 8 * (1 - progress)) * originalTransform;
            using var groupLayer = session.CreateLayer(progress);
            session.FillRoundedRectangle(new Rect(cardLeft, y, cardWidth, cardHeight), 10, 10, cardBg);
            session.DrawRoundedRectangle(new Rect(cardLeft, y, cardWidth, cardHeight), 10, 10, cardBorder, 1);
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(group.Name));
            if (string.IsNullOrEmpty(name)) name = group.Name;
            string pillText = group.TotalBytes > 0 ? $"{group.Items.Count} 项 · {FormatSizeCompact(group.TotalBytes)}" : $"{group.Items.Count} 项";
            float pillW = Math.Clamp(pillText.Length * 7.2f + 16f, 58f, 148f);
            using var title = new CanvasTextLayout(session, name, folder, Math.Max(0, innerWidth - pillW - 14), 20);
            session.DrawTextLayout(title, innerLeft, y + 12, primary);
            var pillRect = new Rect(cardLeft + cardWidth - pillW - 14, y + 10, pillW, 22);
            session.FillRoundedRectangle(pillRect, 6, 6, pillBg);
            session.DrawRoundedRectangle(pillRect, 6, 6, cardBorder, 1);
            session.DrawText(pillText, pillRect, secondary, label);
            session.DrawText("→ " + group.Target, new Rect(innerLeft, y + 34, innerWidth, 18), secondary, path);
            DrawItems(session, group.Items, group.Files, cardLeft + cardWidth - 14, height, primary, accent, y + 58, innerLeft);
            y += cardHeight + 10;
            session.Transform = originalTransform;
        }
    }

    private static string FormatSizeCompact(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824.0:0.0} GB",
        >= 1048576 => $"{bytes / 1048576.0:0.#} MB",
        >= 1024 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B"
    };

    private void DrawItems(CanvasDrawingSession session, IReadOnlyList<CategoryBlockKind> items, IReadOnlyList<MediaFile> files, float rightLimit, float height, Color primary, Color accent, float? startY = null, float startX = 22)
    {
        Color cardBg = ReadColor("StudioSurfaceCardBrush", Color.FromArgb(255, 28, 28, 34));
        float x = startX;
        float y = startY ?? 24;
        float maxRight = startY.HasValue ? rightLimit : rightLimit - 22;
        int itemIndex = 0;
        foreach (CategoryBlockKind item in items)
        {
            (float blockWidth, float blockHeight) = BlockMetrics(item);
            if (x + blockWidth > maxRight) { x = startX; y += 28; }
            if (y + 20 > height - 10) break;
            MediaFile? file = itemIndex < files.Count ? files[itemIndex] : null;
            int hitIdx = _hitBoxes.Count;
            float yOffset = (20f - blockHeight) * 0.5f;
            bool hovered = hitIdx == _hoveredIndex;

            Color color = ColorFor(item, primary);
            double elapsed = _grouped ? 400 : itemIndex < _births.Count ? _clock.Elapsed.TotalMilliseconds - _births[itemIndex] : 400;
            itemIndex++;
            float opacity = StudioMotion.Enabled ? StudioMotion.Progress(elapsed / 240) : 1;
            float scale = StudioMotion.Enabled ? .6f + .4f * StudioMotion.Progress(elapsed / 320, false) : 1;
            _animating |= scale < .999f;
            color.A = (byte)(color.A * opacity);

            float cx = x + blockWidth * 0.5f;
            float cy = y + yOffset + blockHeight * 0.5f;
            var originalTransform = session.Transform;
            session.Transform = Matrix3x2.CreateScale(hovered ? scale * 1.12f : scale) * Matrix3x2.CreateTranslation(cx, cy) * originalTransform;

            var topLeft = Vector2.Transform(new Vector2(-blockWidth * 0.5f, -blockHeight * 0.5f), session.Transform);
            var bottomRight = Vector2.Transform(new Vector2(blockWidth * 0.5f, blockHeight * 0.5f), session.Transform);
            _hitBoxes.Add((new Rect(topLeft.X, topLeft.Y, bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y), file, item));

            DrawShapedBlockAtOrigin(session, item, blockWidth, blockHeight, color, cardBg, 0f, 0f, drawDetails: true);
            if (hovered)
            {
                session.DrawRoundedRectangle(
                    new Rect(-blockWidth * 0.5f - 1.5f, -blockHeight * 0.5f - 1.5f, blockWidth + 3f, blockHeight + 3f),
                    4f, 4f, accent, 1.6f);
            }
            session.Transform = originalTransform;
            x += blockWidth + 5;
        }
    }

    private void DrawUploadGlyph(CanvasDrawingSession session, float cx, float cy, Color border, Color primary)
    {
        session.FillRoundedRectangle(new Rect(cx - 24, cy - 24, 48, 48), 12, 12, ReadColor("StudioSurfaceCardBrush", border));
        session.DrawRoundedRectangle(new Rect(cx - 24, cy - 24, 48, 48), 12, 12, border, 1);
        session.DrawLine(cx, cy + 9, cx, cy - 9, primary, 1.6f);
        session.DrawLine(cx - 6, cy - 3, cx, cy - 9, primary, 1.6f);
        session.DrawLine(cx + 6, cy - 3, cx, cy - 9, primary, 1.6f);
        session.DrawLine(cx - 11, cy + 9, cx + 11, cy + 9, primary, 1.6f);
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
        CategoryBlockKind.Horizontal => ReadColor("StudioCategoryHorizontalBrush", Color.FromArgb(190, primary.R, primary.G, primary.B)),
        CategoryBlockKind.Vertical => ReadColor("StudioCategoryVerticalBrush", ReadColor("StudioAccentBrush", primary)),
        CategoryBlockKind.Square => ReadColor("StudioCategorySquareBrush", ReadColor("StudioSuccessBrush", Color.FromArgb(255, 74, 222, 128))),
        CategoryBlockKind.Image => ReadColor("StudioCategoryImageBrush", Color.FromArgb(255, 124, 140, 255)),
        CategoryBlockKind.Review => ReadColor("StudioCategoryReviewBrush", ReadColor("StudioWarningBrush", Color.FromArgb(255, 251, 191, 36))),
        _ => Color.FromArgb(190, primary.R, primary.G, primary.B)
    };

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color BlendColor(Color from, Color to, float ratio)
    {
        float t = Math.Clamp(ratio, 0f, 1f);
        return Color.FromArgb(
            (byte)Math.Clamp(from.A + (to.A - from.A) * t, 0, 255),
            (byte)Math.Clamp(from.R + (to.R - from.R) * t, 0, 255),
            (byte)Math.Clamp(from.G + (to.G - from.G) * t, 0, 255),
            (byte)Math.Clamp(from.B + (to.B - from.B) * t, 0, 255));
    }

    // 缓存查到的画刷实例，颜色仍逐帧读取；主题或资源变化时清空。
    private readonly Dictionary<string, SolidColorBrush?> _brushes = new(StringComparer.Ordinal);
    private string? _brushTheme;

    private void ResetBrushCache()
    {
        _brushes.Clear();
        _brushTheme = null;
    }

    private Color ReadColor(string key, Color fallback)
    {
        if (_brushTheme is not null && _brushes.TryGetValue(key, out SolidColorBrush? cached)) return cached?.Color ?? fallback;
        if (Application.Current?.Resources is not ResourceDictionary resources) return fallback;
        string theme = _brushTheme ?? CurrentBrushTheme();
        SolidColorBrush? found = null;
        IList<ResourceDictionary> merged = resources.MergedDictionaries;
        for (int index = merged.Count - 1; index >= 0; index--)
        {
            ResourceDictionary dictionary = merged[index];
            if (dictionary.ThemeDictionaries.TryGetValue(theme, out object? themed)
                && themed is ResourceDictionary themeDictionary
                && themeDictionary.TryGetValue(key, out object? value)
                && value is SolidColorBrush brush) { found = brush; break; }
            if (dictionary.TryGetValue(key, out object? direct) && direct is SolidColorBrush directBrush) { found = directBrush; break; }
        }
        if (_brushTheme is not null) _brushes[key] = found;
        return found?.Color ?? fallback;
    }

    private string CurrentBrushTheme() =>
        StudioAccessibility.HighContrast ? "HighContrast" : ActualTheme == ElementTheme.Light ? "Light" : "Default";
}
