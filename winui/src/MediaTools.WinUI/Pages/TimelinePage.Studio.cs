#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using MediaTools.Core.Platform;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Resolve;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using global::Windows.Foundation;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace MediaTools.WinUI.Pages;

public sealed partial class TimelinePage
{
    private List<DraftEntry> _drafts = new();
    private Stage4Timeline _timeline = new();
    private long _timelineVersion;
    private string[] _previewRows = [];
    private string _hiddenLanes = "";
    private bool _scrubbing;
    private double _scrubPercent;
    private CancellationTokenSource? _waveformOperation;
    private readonly Dictionary<(string Lane, double Start), long> _clipCompletedAt = new();
    private readonly HashSet<(string Lane, double Start)> _pendingClips = new();
    private DispatcherTimer? _clipSweepTimer;

    private void ResetClipSweep(bool beginConversion = false)
    {
        _clipSweepTimer?.Stop();
        _clipCompletedAt.Clear();
        _pendingClips.Clear();
        if (beginConversion)
            foreach (var clip in _timeline.Clips) _pendingClips.Add((clip.Lane, clip.Start));
    }

    private void OnClipSweepTick(object? sender, object args)
    {
        if (!_isActive || !StudioMotion.Enabled || !_clipCompletedAt.Values.Any(start => Stopwatch.GetElapsedTime(start).TotalMilliseconds < 350))
            _clipSweepTimer?.Stop();
        DrawTimeline();
    }

    private Color ClipProgressColor(Color color, string lane, double start)
    {
        var key = (lane, start);
        bool pending = _converting && start / _timeline.Duration * 100 > _scrubPercent;
        if (pending) _pendingClips.Add(key);
        else if (_pendingClips.Remove(key) && (_converting || _scrubPercent >= 100) && _isActive && StudioMotion.Enabled)
        {
            _clipCompletedAt[key] = Stopwatch.GetTimestamp();
            if (_clipSweepTimer is null)
            {
                _clipSweepTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _clipSweepTimer.Tick += OnClipSweepTick;
            }
            _clipSweepTimer.Start();
        }
        float progress = pending ? 0 : _clipCompletedAt.TryGetValue(key, out long began) && StudioMotion.Enabled
            ? StudioMotion.Progress(Stopwatch.GetElapsedTime(began).TotalMilliseconds / 350) : 1;
        float gray = .2126f * color.R + .7152f * color.G + .0722f * color.B;
        float saturation = .35f + .65f * progress, brightness = .72f + .28f * progress;
        byte Channel(byte value) => (byte)Math.Clamp(Math.Round((gray + (value - gray) * saturation) * brightness), 0, 255);
        return Color.FromArgb((byte)(105 + (color.A - 105) * progress), Channel(color.R), Channel(color.G), Channel(color.B));
    }
    private void OnToggleAdvanced(object sender, RoutedEventArgs args)
    {
        AdvancedPanel.Visibility = AdvancedPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        StudioMotion.Rotate(AdvancedArrow, AdvancedPanel.Visibility == Visibility.Visible);
    }
    private void OnToggleDetails(object sender, RoutedEventArgs args) => DetailsPanel.Visibility = DetailsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    private void OnDraftSearch(object sender, TextChangedEventArgs args)
    {
        if (DraftList is null || IsLocked) return;
        var selected = DraftList.SelectedItem;
        var filtered = _drafts.Where(draft => draft.DisplayTitle.Contains(DraftSearch.Text, StringComparison.OrdinalIgnoreCase)).ToList();
        DraftList.ItemsSource = filtered;
        DraftList.SelectedItem = selected is DraftEntry entry && filtered.Contains(entry) ? selected : null;
        DraftList.Visibility = filtered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DraftsEmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DraftsEmptyText.Text = "没有匹配的草稿";
    }
    /// <summary>
    /// 时间线提示栏文案。加密草稿自动解密成功后要把「已解密」这件事说出来，
    /// 否则用户看到真实轨道却不知道原件是加密的，容易误判成原件被改写。
    /// </summary>
    private static string TimelineNoticeText(Stage4Timeline timeline)
    {
        if (timeline.Error.Length > 0) return TimelinePageSupport.DescribeFailure(timeline.Error);
        bool missingWaveform = timeline.Clips.Any(clip => clip.Lane.StartsWith('A') && clip.Waveform.Count == 0);
        string tail = missingWaveform ? "音频素材未提供波形数据；不使用模拟波形。" : "拖动标尺或轨道预览位置；转换中跟随服务进度。";
        return timeline.Note.Length > 0 ? timeline.Note + "（原件未改动）；" + tail : tail;
    }
    private async Task LoadSelectedTimelineAsync()
    {
        var shutdown = Shutdown;
        if (shutdown.IsCancellationRequested) return;
        long version = ++_timelineVersion;
        _waveformOperation?.Cancel();
        _scrubbing = false;
        _scrubPercent = 0;
        ResetClipSweep();
        var draft = DraftList.SelectedItem as DraftEntry;
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && draft != null
            && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(draft.JsonPath)) draft = null;
        DraftTitle.Text = draft?.DisplayTitle ?? "尚未选择草稿";
        DraftTag.Text = "剪映草稿";
        _timeline = new Stage4Timeline();
        DrawTimeline();
        Stage4Timeline timeline;
        try
        {
            timeline = draft is Stage4DraftDisplay display ? display.Timeline : draft is null ? _timeline
                : await Task.Run(() => Stage4Timeline.Read(draft.JsonPath), shutdown);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
        if (version != _timelineVersion || shutdown.IsCancellationRequested) return;
        _timeline = timeline;
        var preview = TimelinePageSupport.PreviewLanes(timeline.Clips);
        _previewRows = preview.Rows;
        _hiddenLanes = preview.Hidden == 0 ? "" : $"另有 {preview.Hidden} 条轨道未显示。";
        TimelineBoard.Height = Math.Max(190, 26 + _previewRows.Length * 34);
        DurationText.Text = timeline.Duration > 0 ? timeline.DurationText : "未知";
        FpsText.Text = timeline.Fps > 0 ? timeline.Fps.ToString("0.##", CultureInfo.InvariantCulture) : "未知";
        ResolutionText.Text = timeline.Resolution;
        ClipsText.Text = timeline.Clips.Count.ToString(CultureInfo.InvariantCulture);
        FlagsText.Text = timeline.Flags.Count == 0 ? "无" : timeline.Flags.Count.ToString(CultureInfo.InvariantCulture);
        FlagsText.Foreground = ResourceBrush(timeline.Flags.Count > 0 ? "StudioWarningBrush" : "StudioTextPrimaryBrush");
        TimelineNotice.Text = draft is null ? "请选择草稿。" : draft is not Stage4DraftDisplay && draft.Subtitle.StartsWith("预览失败", StringComparison.Ordinal)
            ? draft.Subtitle : _hiddenLanes + TimelineNoticeText(timeline);
        DrawTimeline();
        if (_isActive && timeline.Clips.Any(clip=>clip.Lane.StartsWith('A') && clip.Waveform.Count==0)) _=LoadWaveformsAsync(timeline,version);
    }
    private async Task LoadWaveformsAsync(Stage4Timeline timeline,long version)
    {
        var shutdown = Shutdown;
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || shutdown.IsCancellationRequested) return;
        using var source=CancellationTokenSource.CreateLinkedTokenSource(shutdown); _waveformOperation=source;
        var ffmpeg=ToolLocator.LocateFfmpeg(_settings.Snapshot.Tools,probeVersion:false);
        try
        {
            for (int index=0;index<timeline.Clips.Count;index++)
            {
                if (source.IsCancellationRequested || version!=_timelineVersion || !_isActive) return;
                var clip=timeline.Clips[index]; if (!clip.Lane.StartsWith('A') || clip.Waveform.Count>0) continue;
                var samples=await Stage4Waveform.ReadAsync(ffmpeg.Path,clip,source.Token);
                if (source.IsCancellationRequested || version!=_timelineVersion || !_isActive) return;
                timeline.Clips[index]=clip with { Waveform=samples }; DrawTimeline();
            }
            if (timeline.Error.Length == 0)
                TimelineNotice.Text = _hiddenLanes + (timeline.Clips.Any(clip=>clip.Lane.StartsWith('A')&&clip.Waveform.Count==0)
                    ? "部分音频素材不可读，未使用模拟波形。" : "真实音频峰值波形 · 拖动标尺或轨道预览位置");
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally { if (_waveformOperation==source) _waveformOperation=null; }
    }
    private void OnStageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        bool narrow = width <= 760;
        // 滚动视口止于底部单行通知上方，避免遮住状态和结果。
        PageRoot.Padding = narrow ? new Thickness(14,18,14,68) : width <= 1080 ? new Thickness(22,24,22,68) : new Thickness(38,30,38,68);
        DraftColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(width <= 1080 ? 236 : 288);
        SettingsColumn.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetRow(SettingsCard, narrow ? 1 : 0); Grid.SetColumn(SettingsCard, narrow ? 0 : 1);
        DraftList.MaxHeight = narrow ? 180 : 500;
        Grid.SetColumn(HeaderActions, narrow ? 0 : 1); Grid.SetRow(HeaderActions, narrow ? 1 : 0);
        Grid.SetColumn(FooterActions, narrow ? 0 : 1); Grid.SetRow(FooterActions, narrow ? 1 : 0);
    }
    private void OnBoardSizeChanged(object sender, SizeChangedEventArgs args) => TimelineBoard.Invalidate();
    private void DrawTimeline() => TimelineBoard?.Invalidate();
    private Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];

    private void OnTimelineDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float width = (float)sender.ActualWidth;
        float height = (float)sender.ActualHeight;
        if (width <= 52 || height <= 0) return;

        var session = args.DrawingSession;
        Color primary = ReadColor("StudioTextPrimaryBrush");
        Color secondary = ReadColor("StudioTextSecondaryBrush");
        Color tertiary = ReadColor("StudioTextTertiaryBrush");
        Color border = ReadColor("StudioBorderBrush");
        Color accent = ReadColor("StudioAccentBrush");
        Color warning = ReadColor("StudioWarningBrush");
        session.Clear(Color.FromArgb(0, 0, 0, 0));

        using var labelFormat = new CanvasTextFormat
        {
            FontFamily = "Cascadia Mono",
            FontSize = 9.5f,
            WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character
        };
        using var clipFormat = new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontSize = 10,
            WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character
        };

        if (_timeline.Duration <= 0)
        {
            using var emptyFormat = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = 12 };
            session.DrawText("选择草稿后显示真实时间线", new Rect(12, 78, width - 24, 24), secondary, emptyFormat);
            return;
        }

        const float leftMargin = 52;
        float laneWidth = width - leftMargin;
        string[] lanes = _previewRows;
        // 刻度按轨道分段映射。短片显示毫秒，保证相邻刻度不会被截成同一秒。
        double duration = _timeline.Duration;
        int intervals = Math.Clamp((int)(laneWidth / 80), 1, 6);
        string format = duration < 10 ? @"mm\:ss\.fff" : duration >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss";
        for (int tick = 0; tick <= intervals; tick++)
        {
            double fraction = (double)tick / intervals;
            float x = leftMargin + laneWidth * (float)fraction;
            var elapsed = TimelinePageSupport.RulerTime(_timeline.DurationMicroseconds, tick, intervals);
            string time = elapsed.ToString(format, CultureInfo.InvariantCulture);
            float labelWidth = time.Length * 6 + 4;
            float labelX = Math.Max(leftMargin + 3, Math.Min(x - labelWidth / 2, width - labelWidth));
            session.DrawText(time, new Rect(labelX, 5, labelWidth, 16), tertiary, labelFormat);
            session.DrawLine(x, 22, x, height - 4, border, .7f);
        }

        for (int row = 0; row < lanes.Length; row++)
        {
            string lane = lanes[row];
            float top = 24 + row * 34;
            session.DrawText(lane, new Rect(0, top + 8, 44, 16), tertiary, labelFormat);
            session.DrawLine(0, top + 33, width, top + 33, border, .7f);
            foreach (var clip in _timeline.Clips.Where(clip => clip.Lane == lane))
            {
                float left = leftMargin + (float)(clip.Start / _timeline.Duration * laneWidth);
                float clipWidth = Math.Max(1, Math.Min((float)(clip.Duration / _timeline.Duration * laneWidth), width - left));
                var bounds = new Rect(left, top + 4, clipWidth, 26);
                Color clipColor = LaneColor(lane, accent, warning);
                clipColor = ClipProgressColor(clipColor, lane, clip.Start);
                session.FillRoundedRectangle(bounds, 4, 4, clipColor);

                if (clip.Waveform.Count > 0 && lane.StartsWith('A'))
                {
                    int bars = Math.Min(clip.Waveform.Count, (int)(clipWidth / 3));
                    Color waveform = WithAlpha(primary, 150);
                    for (int bar = 0; bar < bars; bar++)
                    {
                        float barHeight = Math.Max(1, (float)clip.Waveform[bar * clip.Waveform.Count / bars] * 18);
                        float x = left + 5 + bar * 3;
                        session.DrawLine(x, top + 17 - barHeight / 2, x, top + 17 + barHeight / 2, waveform, 1);
                    }
                }
                if (clipWidth > 24)
                    session.DrawText(clip.Name, new Rect(left + 6, top + 7, Math.Max(0, clipWidth - 12), 18), primary, clipFormat);
            }
        }

        using var dashed = new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash };
        using var flagFormat = new CanvasTextFormat { FontFamily = "Segoe UI", FontSize = 9, WordWrapping = CanvasWordWrapping.NoWrap };
        float flagTop = 24 + 34 * Math.Max(0, Array.IndexOf(lanes, "V1"));
        foreach (var flag in _timeline.Flags)
        {
            float x = leftMargin + (float)(flag.Start / _timeline.Duration * laneWidth);
            session.DrawLine(x, flagTop, x, flagTop + 34, warning, 1, dashed);
            float labelWidth = Math.Min(112, Math.Max(46, flag.Label.Length * 8 + 8));
            float labelX = Math.Min(x + 3, width - labelWidth);
            session.FillRoundedRectangle(new Rect(labelX, flagTop + 2, labelWidth, 18), 3, 3, warning);
            session.DrawText(flag.Label, new Rect(labelX + 4, flagTop + 3, labelWidth - 8, 16), ReadColor("StudioWindowBrush"), flagFormat);
        }

        float playhead = leftMargin + laneWidth * (float)(_scrubPercent / 100);
        session.DrawLine(playhead, 0, playhead, height - 4, accent, 1.5f);
        session.FillRoundedRectangle(new Rect(playhead - 5, 0, 10, 7), 2, 2, accent);
    }

    private static Color LaneColor(string lane, Color accent, Color warning) => lane switch
    {
        _ when lane.StartsWith('T') => warning,
        "V1" => Color.FromArgb(190, accent.R, accent.G, accent.B),
        _ when lane.StartsWith('V') => accent,
        "A1" => ReadColor("StudioSuccessBrush"),
        _ => ReadColor("StudioTextSecondaryBrush")
    };

    private static Color ReadColor(string key)
    {
        if (Application.Current?.Resources[key] is SolidColorBrush brush)
        {
            byte alpha = (byte)Math.Clamp(Math.Round(brush.Opacity * 255), 0, 255);
            return Color.FromArgb(alpha, brush.Color.R, brush.Color.G, brush.Color.B);
        }
        return Color.FromArgb(255, 128, 128, 128);
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);
    private void OnTimelinePressed(object sender, PointerRoutedEventArgs args)
    { if (_converting) return; _scrubbing=true; TimelineBoard.CapturePointer(args.Pointer); ScrubTimeline(args); }
    private void OnTimelineMoved(object sender, PointerRoutedEventArgs args) { if (_scrubbing) ScrubTimeline(args); }
    private void OnTimelineReleased(object sender, PointerRoutedEventArgs args) { _scrubbing=false; TimelineBoard.ReleasePointerCaptures(); }
    private void ScrubTimeline(PointerRoutedEventArgs args)
    {
        _scrubPercent=Stage4Interaction.Percent(args.GetCurrentPoint(TimelineBoard).Position.X, TimelineBoard.ActualWidth, 52);
        ShowSelectedDraft(); OutputPreviewText.Text=$"预览位置 · {_scrubPercent:0.0}% · " + OutputPreviewText.Text; DrawTimeline(); args.Handled=true;
    }
    private void ShowDoneCard(string output)
    {
        DonePath.Text=output; DoneCard.Visibility=Visibility.Visible;
        if (!new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
        StudioMotion.Reveal(DoneCard, 0, (int)TimeSpan.FromMilliseconds(350).TotalMilliseconds);
    }
    private async void OnCopyOutput(object sender, RoutedEventArgs args)
    {
        string path = DonePath.Text;
        if (IsLocked || string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (!File.Exists(path)) throw new IOException("本次导出的 XML 已移动或不可用，请核对输出目录。");
            var data = new DataPackage();
            data.SetText(path);
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                if (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(path)) throw new IOException("输出路径超出隔离目录。");
                // 同一窗口站的虚拟桌面共享剪贴板，隔离验收只读回数据包，保留本机剪贴板。
                string text = await data.GetView().GetTextAsync();
                string target = System.IO.Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, $"clipboard-{Guid.NewGuid():N}.txt");
                await using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
                await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
                MainWindow.ActiveShell?.ShowToast("输出路径已写入隔离目录，系统剪贴板未改动。");
                return;
            }
            Clipboard.SetContent(data);
            MainWindow.ActiveShell?.ShowToast("已复制输出路径");
        }
        catch (Exception error) { ShowPageError("复制输出路径失败", error.Message); }
    }
}
