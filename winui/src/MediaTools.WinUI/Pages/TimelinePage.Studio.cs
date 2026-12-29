#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
    private readonly ObservableCollection<DraftEntry> _visibleDrafts = new();
    private string _draftFilterMode = "all";
    private int _draftSortMode;
    private bool _expandAllTracks;
    private int _hiddenLaneCount;
    private List<Stage4DetailItem> _detailItems = new();
    private string _detailFilterMode = "all";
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
    private void OnDraftSearch(object sender, TextChangedEventArgs args)
    {
        if (DraftList is null || IsLocked) return;
        ApplyDraftFilterAndSort();
    }

    private void OnDraftFilterClick(object sender, RoutedEventArgs args)
    {
        if (IsLocked || sender is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Tag: string mode }) return;
        _draftFilterMode = mode;
        FilterAllButton.IsChecked = mode == "all";
        FilterReadyButton.IsChecked = mode == "ready";
        FilterFlagsButton.IsChecked = mode == "flags";
        ApplyDraftFilterAndSort();
    }

    private void OnDraftSortChanged(object sender, SelectionChangedEventArgs args)
    {
        if (DraftSortBox is null || DraftSortBox.SelectedIndex < 0 || DraftList is null) return;
        _draftSortMode = DraftSortBox.SelectedIndex;
        if (!IsLocked) ApplyDraftFilterAndSort();
    }

    /// <summary>按 JsonPath 原地合并新扫描结果：未变复用实例，改动原地更新，新增补充，删除移除。</summary>
    private void ReconcileDraftsInPlace(IReadOnlyList<Stage4DraftDisplay> freshList)
    {
        var existingByPath = _drafts
            .OfType<Stage4DraftDisplay>()
            .ToDictionary(d => d.JsonPath, StringComparer.OrdinalIgnoreCase);
        var next = new List<DraftEntry>(freshList.Count);
        foreach (var fresh in freshList)
        {
            if (existingByPath.TryGetValue(fresh.JsonPath, out var existing))
            {
                bool metaChanged = existing.FileLength != fresh.FileLength
                    || existing.LastWriteTimeUtcTicks != fresh.LastWriteTimeUtcTicks
                    || existing.Title != fresh.Title
                    || existing.Subtitle != fresh.Subtitle
                    || existing.IsSubTimeline != fresh.IsSubTimeline
                    || existing.ParentTimelinePath != fresh.ParentTimelinePath
                    || existing.HasError != fresh.HasError
                    || !string.Equals(existing.ErrorMessage, fresh.ErrorMessage, StringComparison.Ordinal)
                    || !string.Equals(existing.Thumbnail, fresh.Thumbnail, StringComparison.OrdinalIgnoreCase);
                // 若磁盘未变且内存已有完整明细（非摘要态），保留完整明细避免丢掉右侧轨道预览。
                if (metaChanged)
                {
                    existing.ApplyFresh(fresh);
                }
                else if (existing.IsFromCache && !fresh.IsFromCache)
                {
                    existing.ApplyFresh(fresh);
                }
                next.Add(existing);
            }
            else
            {
                next.Add(fresh);
            }
        }
        _drafts = next;
    }

    private void ApplyDraftFilterAndSort(string? preferSelectedPath = null)
    {
        if (DraftList is null) return;
        string? currentPath = preferSelectedPath ?? (DraftList.SelectedItem as DraftEntry)?.JsonPath;
        string query = DraftSearch?.Text?.Trim() ?? string.Empty;

        bool Matches(DraftEntry draft)
        {
            if (query.Length > 0 && !draft.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !(draft is Stage4DraftDisplay d && d.ParentName.Contains(query, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (_draftFilterMode == "ready")
                return draft is Stage4DraftDisplay ready && ready.IsConvertible;
            if (_draftFilterMode == "flags")
                return draft is Stage4DraftDisplay flagged && flagged.HasFlags;
            return true;
        }

        // 先按工程分组排序，工程内部始终保持「主时间线在前、子时间线紧随其后」的父子层级。
        var groups = _drafts
            .Where(Matches)
            .GroupBy(d => string.IsNullOrWhiteSpace(d.ProjectPath) ? d.JsonPath : d.ProjectPath, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var list = g.ToList();
                var main = list.FirstOrDefault(d => !d.IsSubTimeline) ?? list[0];
                DateTime latestMod = list.Max(d => d.Modified);
                double maxDur = list.Max(d => d is Stage4DraftDisplay sd ? sd.DurationSeconds : 0);
                int maxClips = list.Max(d => d is Stage4DraftDisplay sd ? sd.ClipCount : 0);
                var orderedChildren = list
                    .OrderBy(d => d.IsSubTimeline ? 1 : 0)
                    .ThenByDescending(d => _draftSortMode == 0 ? d.Modified.Ticks : 0L)
                    .ThenByDescending(d => _draftSortMode == 2 ? (d is Stage4DraftDisplay sd ? sd.DurationSeconds : 0) : 0)
                    .ThenByDescending(d => _draftSortMode == 3 ? (d is Stage4DraftDisplay sd ? sd.ClipCount : 0) : 0)
                    .ThenBy(d => d.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                var children = orderedChildren.ToLookup(item => item.ParentTimelinePath, StringComparer.OrdinalIgnoreCase);
                var visible = orderedChildren.Select(item => System.IO.Path.GetDirectoryName(item.JsonPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var hierarchy = new List<DraftEntry>();
                void Append(DraftEntry item)
                {
                    hierarchy.Add(item);
                    foreach (var child in children[System.IO.Path.GetDirectoryName(item.JsonPath)!]) Append(child);
                }
                foreach (var item in orderedChildren.Where(item => !visible.Contains(item.ParentTimelinePath))) Append(item);
                return (MainTitle: main.Title, LatestMod: latestMod, MaxDur: maxDur, MaxClips: maxClips, Items: hierarchy);
            });

        var sortedGroups = _draftSortMode switch
        {
            1 => groups.OrderBy(g => g.MainTitle, StringComparer.CurrentCultureIgnoreCase),
            2 => groups.OrderByDescending(g => g.MaxDur).ThenByDescending(g => g.LatestMod),
            3 => groups.OrderByDescending(g => g.MaxClips).ThenByDescending(g => g.LatestMod),
            _ => groups.OrderByDescending(g => g.LatestMod).ThenBy(g => g.MainTitle, StringComparer.CurrentCultureIgnoreCase)
        };

        var filtered = sortedGroups.SelectMany(g => g.Items).ToList();
        SyncVisibleDrafts(filtered);
        StudioAutomationIds.Hook(DraftList, "TimelineDraft", item => (item as DraftEntry)?.JsonPath,
            item => (item as DraftEntry)?.DisplayTitle);
        if (DraftCountText is not null)
            DraftCountText.Text = filtered.Count == _drafts.Count ? $"{_drafts.Count} 条" : $"{filtered.Count}/{_drafts.Count}";
        var targetSelection = currentPath is null ? null
            : filtered.FirstOrDefault(draft => string.Equals(draft.JsonPath, currentPath, StringComparison.OrdinalIgnoreCase));
        if (!ReferenceEquals(DraftList.SelectedItem, targetSelection))
            DraftList.SelectedItem = targetSelection;
        DraftList.Visibility = filtered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DraftsEmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (filtered.Count == 0 && _drafts.Count > 0)
            DraftsEmptyText.Text = "当前筛选条件下没有匹配的草稿";
    }

    /// <summary>差量同步 ObservableCollection，避免重建 ItemsSource 造成整页闪烁与滚动丢失。</summary>
    private void SyncVisibleDrafts(List<DraftEntry> target)
    {
        var desiredSet = new HashSet<DraftEntry>(target);
        for (int i = _visibleDrafts.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(_visibleDrafts[i]))
                _visibleDrafts.RemoveAt(i);
        }
        for (int i = 0; i < target.Count; i++)
        {
            var item = target[i];
            if (i < _visibleDrafts.Count && ReferenceEquals(_visibleDrafts[i], item)) continue;
            int existingIndex = -1;
            for (int j = i + 1; j < _visibleDrafts.Count; j++)
            {
                if (ReferenceEquals(_visibleDrafts[j], item)) { existingIndex = j; break; }
            }
            if (existingIndex >= 0) _visibleDrafts.Move(existingIndex, i);
            else _visibleDrafts.Insert(i, item);
        }
    }

    private void OnDetailFilterClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Tag: string mode }) return;
        _detailFilterMode = mode;
        ApplyDetailFilter();
    }

    private void RefreshDetailPanel()
    {
        _detailItems = TimelinePageSupport.BuildDetails(_timeline);
        if (TimelineDetailSection is null) return;
        bool hasAny = _detailItems.Count > 0;
        TimelineDetailSection.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
        if (!hasAny)
        {
            DetailList.ItemsSource = null;
            DetailSummaryText.Text = string.Empty;
            return;
        }
        DetailSummaryText.Text = $"变速 {_timeline.Speeds.Count} · 转场 {_timeline.Transitions.Count} · 特效 {_timeline.Effects.Count} · 关键帧 {_timeline.Keyframes.Count}";
        DetailFilterAllButton.Content = $"全部 {_detailItems.Count}";
        DetailFilterSpeedButton.Content = $"变速 {_timeline.Speeds.Count}";
        DetailFilterTransitionButton.Content = $"转场 {_timeline.Transitions.Count}";
        DetailFilterEffectButton.Content = $"特效 {_timeline.Effects.Count}";
        DetailFilterKeyframeButton.Content = $"关键帧 {_timeline.Keyframes.Count}";
        ApplyDetailFilter();
    }

    private void ApplyDetailFilter()
    {
        if (DetailList is null) return;
        DetailFilterAllButton.IsChecked = _detailFilterMode == "all";
        DetailFilterSpeedButton.IsChecked = _detailFilterMode == "speed";
        DetailFilterTransitionButton.IsChecked = _detailFilterMode == "transition";
        DetailFilterEffectButton.IsChecked = _detailFilterMode == "effect";
        DetailFilterKeyframeButton.IsChecked = _detailFilterMode == "keyframe";
        var filtered = _detailFilterMode == "all"
            ? _detailItems
            : _detailItems.Where(item => item.Kind == _detailFilterMode).ToList();
        DetailList.ItemsSource = filtered;
        DetailList.Visibility = filtered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailEmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnDetailSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_converting || _timeline.Duration <= 0 || DetailList?.SelectedItem is not Stage4DetailItem item) return;
        _scrubPercent = Math.Clamp(item.JumpSeconds / _timeline.Duration * 100.0, 0, 100);
        ShowSelectedDraft();
        OutputPreviewText.Text = $"已定位 {item.TimeText} · {item.Title} · " + OutputPreviewText.Text;
        DrawPlayhead();
    }

    private void OnToggleExpandTracks(object sender, RoutedEventArgs args)
    {
        string detail = TimelineNotice.Text.StartsWith(_hiddenLanes, StringComparison.Ordinal)
            ? TimelineNotice.Text[_hiddenLanes.Length..] : TimelineNotice.Text;
        _expandAllTracks = !_expandAllTracks;
        ApplyTimelineRows();
        TimelineNotice.Text = _hiddenLanes + detail;
        DrawTimeline();
    }

    private void ApplyTimelineRows()
    {
        var preview = TimelinePageSupport.PreviewLanes(_timeline.Clips);
        _hiddenLaneCount = preview.Hidden;
        string[] allRows = TimelinePageSupport.AllLanes(_timeline.Clips);
        _previewRows = _expandAllTracks && _hiddenLaneCount > 0 ? allRows : preview.Rows;
        _hiddenLanes = _hiddenLaneCount == 0 ? ""
            : _expandAllTracks ? $"已展开全部 {allRows.Length} 条轨道。"
            : $"另有 {_hiddenLaneCount} 条轨道未显示（可点右上角展开全部）。";
        if (ExpandTracksButton is not null)
        {
            ExpandTracksButton.Visibility = _hiddenLaneCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            ExpandTracksButton.Content = _expandAllTracks ? $"收起轨道（{allRows.Length} 条）" : $"展开全部轨道（共 {allRows.Length} 条）";
        }
        bool hasMarkerBand = _timeline.Flags.Count > 0;
        bool hasVaGap = HasAudioDivider(_previewRows);
        double boardHeight = 26 + (hasMarkerBand ? 24 : 0) + _previewRows.Length * 32 + (hasVaGap ? 14 : 0) + 8;
        double height = Math.Max(198, boardHeight);
        if (Math.Abs(TimelineBoard.Height - height) > 0.01) TimelineBoard.Height = height;
        if (TimelinePlayhead is not null && Math.Abs(TimelinePlayhead.Height - height) > 0.01) TimelinePlayhead.Height = height;
    }

    private static bool HasAudioDivider(string[] lanes)
    {
        bool seenVisual = false;
        foreach (string lane in lanes)
        {
            if (lane.StartsWith('A')) return seenVisual;
            seenVisual = true;
        }
        return false;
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
            if (draft is null)
            {
                timeline = _timeline;
            }
            else if (draft is Stage4DraftDisplay display)
            {
                bool stale = !TimelineDraftCache.TryStat(display.JsonPath, out long diskLen, out long diskTicks)
                    || !display.MatchesDisk(diskLen, diskTicks);
                if (!display.IsFromCache && !stale)
                {
                    timeline = display.Timeline;
                }
                else
                {
                    // 缓存摘要项或文件已变动：仅对当前选中草稿按需异步加载完整轨道/明细。
                    Stage4DraftDisplay loaded;
                    try
                    {
                        loaded = await Task.Run(() => Stage4DraftDisplay.Create(display), shutdown);
                    }
                    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
                    catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                    {
                        loaded = Stage4DraftDisplay.CreateFallback(display, error.Message);
                    }
                    if (version != _timelineVersion || shutdown.IsCancellationRequested) return;
                    display.ApplyFresh(loaded);
                    timeline = loaded.Timeline;
                    if (stale && _activeCacheRoot.Length > 0)
                    {
                        var snapshot = _drafts.OfType<Stage4DraftDisplay>().Select(d => d.ToCacheEntry()).ToList();
                        _ = Task.Run(() => _draftCache.SaveForRoot(_activeCacheRoot, snapshot));
                    }
                }
            }
            else
            {
                timeline = await Task.Run(() => Stage4Timeline.Read(draft.JsonPath), shutdown);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return; }
        if (version != _timelineVersion || shutdown.IsCancellationRequested) return;
        _timeline = timeline;
        _expandAllTracks = false;
        ApplyTimelineRows();
        DurationText.Text = timeline.Duration > 0 ? timeline.DurationText : "未知";
        FpsText.Text = timeline.Fps > 0 ? timeline.Fps.ToString("0.##", CultureInfo.InvariantCulture) : "未知";
        ResolutionText.Text = timeline.Resolution;
        ClipsText.Text = timeline.Clips.Count.ToString(CultureInfo.InvariantCulture);
        FlagsText.Text = timeline.Flags.Count == 0 ? "无" : timeline.Flags.Count.ToString(CultureInfo.InvariantCulture);
        FlagsText.Foreground = ResourceBrush(timeline.Flags.Count > 0 ? "StudioWarningBrush" : "StudioTextPrimaryBrush");
        RefreshDetailPanel();
        TimelineNotice.Text = draft is null ? "请选择草稿。"
            : draft.Subtitle.StartsWith("预览失败", StringComparison.Ordinal) ? draft.Subtitle
            : _hiddenLanes + TimelineNoticeText(timeline);
        DrawTimeline();
        UpdateControls();
        if (_isActive && timeline.Clips.Any(clip=>clip.Lane.StartsWith('A') && clip.Waveform.Count==0)) _=LoadWaveformsAsync(timeline,version);
    }
    private async Task LoadWaveformsAsync(Stage4Timeline timeline,long version)
    {
        var shutdown = Shutdown;
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || shutdown.IsCancellationRequested) return;
        using var source=CancellationTokenSource.CreateLinkedTokenSource(shutdown); _waveformOperation=source;
        var ffmpeg=ToolLocator.LocateFfmpeg(_settings.Snapshot.Tools,probeVersion:false);
        if (!ffmpeg.Found)
        {
            if (timeline.Error.Length == 0 && version == _timelineVersion && _isActive)
                TimelineNotice.Text = _hiddenLanes + (timeline.Note.Length > 0 ? timeline.Note + "（原件未改动）；" : "")
                    + "未下载 ffmpeg，暂不生成音频波形（不影响转换）。";
            if (_waveformOperation == source) _waveformOperation = null;
            return;
        }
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
        double sidePad = narrow ? 14 : width <= 1080 ? 20 : 28;
        double topPad = 56 + (narrow ? 12 : 14);
        double bottomPad = narrow ? 28 : width <= 1080 ? 28 : 32;
        HeaderGrid.Margin = new Thickness(sidePad, topPad, sidePad, 16);
        WorkspaceGrid.Padding = new Thickness(sidePad, 0, sidePad, bottomPad);
        DraftColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(width <= 1080 ? 236 : 288);
        SettingsColumn.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        WorkspaceScroll.VerticalContentAlignment = narrow ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        WorkspacePrimaryRow.Height = narrow ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        Grid.SetRow(SettingsCard, narrow ? 1 : 0); Grid.SetColumn(SettingsCard, narrow ? 0 : 1);
        DraftList.MaxHeight = narrow ? 200 : Math.Max(300, args.NewSize.Height - 321);
        HeaderGrid.WrapActions = narrow;
        Grid.SetColumn(FooterActions, narrow ? 0 : 1); Grid.SetRow(FooterActions, narrow ? 1 : 0);
    }
    private void OnBoardSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!SizeMovedByPixel(TimelineBoard, args)) return;
        TimelineBoard.Invalidate();
        TimelinePlayhead?.Invalidate();
    }
    private void OnPlayheadSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (TimelinePlayhead is null || !SizeMovedByPixel(TimelinePlayhead, args)) return;
        TimelinePlayhead.Invalidate();
    }
    private static bool SizeMovedByPixel(FrameworkElement element, SizeChangedEventArgs args)
    {
        double scale = element.XamlRoot?.RasterizationScale ?? 1d;
        if (scale <= 0) scale = 1;
        return Math.Abs(args.NewSize.Width - args.PreviousSize.Width) * scale >= 0.5
            || Math.Abs(args.NewSize.Height - args.PreviousSize.Height) * scale >= 0.5;
    }
    private void DrawTimeline()
    {
        TimelineBoard?.Invalidate();
        TimelinePlayhead?.Invalidate();
    }
    private void DrawPlayhead() => TimelinePlayhead?.Invalidate();
    private static float SnapDip(CanvasControl sender, float value)
    {
        float scale = (float)(sender.XamlRoot?.RasterizationScale ?? 1d);
        if (scale <= 0) scale = 1;
        return MathF.Round(value * scale) / scale;
    }
    private static float QuantizedSize(CanvasControl sender, double value) => SnapDip(sender, (float)value);
    private Brush ResourceBrush(string key) => StudioMotion.Brush(this, key);

    private const float TimelinePadLeft = 16f;
    private const float TimelinePadRight = 16f;
    private const float TimelineTrackLeft = 56f;

    private static bool IsLightColor(Color color)
    {
        double luma = (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255.0;
        return luma > 0.45;
    }

    private void OnTimelineDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        long drawStarted = UiPerfCounters.Start();
        UiPerfCounters.Count("timelineBoardDraw");
        float width = QuantizedSize(sender, sender.ActualWidth);
        float height = QuantizedSize(sender, sender.ActualHeight);
        if (width <= TimelineTrackLeft + TimelinePadRight + 12 || height <= 0)
        {
            UiPerfCounters.Stop("timelineBoardDraw", drawStarted);
            return;
        }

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
            FontSize = 10f,
            WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character
        };
        using var clipFormat = new CanvasTextFormat
        {
            FontFamily = Settings.UiFontRuntime.CanvasFontFamily,
            FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Normal),
            FontSize = 10.5f,
            WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character
        };

        if (_timeline.Duration <= 0)
        {
            using var emptyFormat = new CanvasTextFormat { FontFamily = Settings.UiFontRuntime.CanvasFontFamily, FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Normal), FontSize = 12 };
            session.DrawText("选择草稿后显示真实时间线", new Rect(SnapDip(sender, TimelinePadLeft), SnapDip(sender, 78), Math.Max(0, width - TimelinePadLeft - TimelinePadRight), 24), secondary, emptyFormat);
            UiPerfCounters.Stop("timelineBoardDraw", drawStarted);
            return;
        }

        const float leftMargin = TimelineTrackLeft;
        float rightEdge = width - TimelinePadRight;
        float laneWidth = rightEdge - leftMargin;
        string[] lanes = _previewRows;
        bool hasFlags = _timeline.Flags.Count > 0;
        const float rulerHeight = 24f;
        float markerBandHeight = hasFlags ? 24f : 0f;
        float tracksTop = rulerHeight + markerBandHeight;
        const float rowHeight = 32f;
        const float vaDividerGap = 14f;

        Color primaryInk = ReadColor("StudioTextPrimaryBrush");
        Color inverseInk = ReadColor("StudioPrimaryActionForegroundBrush");
        Color darkInk = IsLightColor(primaryInk) ? inverseInk : primaryInk;
        Color lightInk = IsLightColor(primaryInk) ? primaryInk : inverseInk;
        Color success = ReadColor("StudioSuccessBrush");

        // 刻度按轨道分段映射。长短片都显示毫秒，避免长片标签被截成同一秒。
        double duration = _timeline.Duration;
        int intervals = Math.Clamp((int)(laneWidth / 80), 1, 6);
        for (int tick = 0; tick <= intervals; tick++)
        {
            double fraction = (double)tick / intervals;
            float x = SnapDip(sender, leftMargin + laneWidth * (float)fraction);
            var elapsed = TimelinePageSupport.RulerTime(_timeline.DurationMicroseconds, tick, intervals);
            string time = TimelinePageSupport.FormatRulerTime(elapsed, duration);
            float labelWidth = time.Length * 6.4f + 6;
            float labelX = SnapDip(sender, Math.Max(leftMargin + 2, Math.Min(x - labelWidth / 2, rightEdge - labelWidth)));
            session.DrawText(time, new Rect(labelX, SnapDip(sender, 5), labelWidth, 16), tertiary, labelFormat);
            UiPerfCounters.Count("timelineRulerText");
            session.DrawLine(x, rulerHeight - 2, x, height - 4, WithAlpha(border, 150), .7f);
        }
        session.DrawLine(TimelinePadLeft, rulerHeight, rightEdge, rulerHeight, border, .85f);

        // 独立顶部标记带：把变速/转场等提示旗从 V1 轨抽离到专属通道，永不遮挡视频素材名。
        using var dashed = new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash };
        using var markerTagFormat = new CanvasTextFormat
        {
            FontFamily = Settings.UiFontRuntime.CanvasFontFamily,
            FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Normal),
            FontSize = 9.5f,
            HorizontalAlignment = CanvasHorizontalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap
        };
        using var vaDividerFormat = new CanvasTextFormat
        {
            FontFamily = "Cascadia Mono",
            FontSize = 8.5f,
            WordWrapping = CanvasWordWrapping.NoWrap
        };
        if (hasFlags)
        {
            session.FillRectangle(new Rect(leftMargin, rulerHeight, laneWidth, markerBandHeight), WithAlpha(warning, 16));
            session.FillRoundedRectangle(new Rect(TimelinePadLeft, rulerHeight + 4, 30, 16), 4, 4, WithAlpha(warning, 34));
            session.DrawText("标记", new Rect(TimelinePadLeft + 3, rulerHeight + 5, 26, 15), warning, markerTagFormat);
            session.DrawLine(TimelinePadLeft, tracksTop, rightEdge, tracksTop, WithAlpha(warning, 90), .8f);
        }

        // 预计算每条轨的纵坐标（在视觉轨 T/V 与音频轨 A 之间插入清晰的 V/A 分界带）
        float[] rowTops = new float[lanes.Length];
        float cursorY = tracksTop;
        bool dividerDrawn = false;
        bool seenVisualLane = false;
        for (int row = 0; row < lanes.Length; row++)
        {
            string lane = lanes[row];
            bool isAudio = lane.StartsWith('A');
            if (isAudio && seenVisualLane && !dividerDrawn)
            {
                float divY = cursorY + vaDividerGap / 2f;
                session.DrawLine(TimelinePadLeft + 36, divY, rightEdge, divY, WithAlpha(secondary, 110), 1.1f);
                session.DrawText("V/A", new Rect(TimelinePadLeft, cursorY + 1, 32, 12), tertiary, vaDividerFormat);
                cursorY += vaDividerGap;
                dividerDrawn = true;
            }
            if (!isAudio) seenVisualLane = true;
            rowTops[row] = cursorY;
            cursorY += rowHeight;
        }

        for (int row = 0; row < lanes.Length; row++)
        {
            string lane = lanes[row];
            float top = rowTops[row];
            bool isAudio = lane.StartsWith('A');
            if (isAudio)
                session.FillRectangle(new Rect(leftMargin, top, laneWidth, rowHeight), WithAlpha(success, 10));

            Color laneBadgeColor = lane.StartsWith('T') ? warning : lane.StartsWith('V') ? accent : success;
            session.FillRoundedRectangle(new Rect(TimelinePadLeft, top + 7, 30, 18), 4, 4, WithAlpha(laneBadgeColor, 28));
            session.DrawText(lane, new Rect(TimelinePadLeft + 4, top + 9, 24, 15), laneBadgeColor, labelFormat);
            session.DrawLine(TimelinePadLeft, top + rowHeight - 0.5f, rightEdge, top + rowHeight - 0.5f, WithAlpha(border, 140), .7f);

            foreach (var clip in _timeline.Clips.Where(clip => clip.Lane == lane))
            {
                float left = leftMargin + (float)(clip.Start / _timeline.Duration * laneWidth);
                float clipWidth = Math.Max(1.5f, Math.Min((float)(clip.Duration / _timeline.Duration * laneWidth), rightEdge - left));
                if (left >= rightEdge) continue;
                var bounds = new Rect(left, top + 3.5, clipWidth, rowHeight - 7);
                Color clipColor = LaneColor(lane, accent, warning);
                clipColor = ClipProgressColor(clipColor, lane, clip.Start);
                session.FillRoundedRectangle(bounds, 4, 4, clipColor);
                Color clipInk = IsLightColor(clipColor) ? darkInk : lightInk;

                if (clip.Waveform.Count > 0 && isAudio)
                {
                    int bars = Math.Min(clip.Waveform.Count, Math.Max(0, (int)((clipWidth - 8) / 3)));
                    Color waveform = WithAlpha(clipInk, 96);
                    for (int bar = 0; bar < bars; bar++)
                    {
                        float barHeight = Math.Max(1.5f, (float)clip.Waveform[bar * clip.Waveform.Count / bars] * 14);
                        float x = left + 4 + bar * 3;
                        if (x >= left + clipWidth - 3) break;
                        session.DrawLine(x, top + rowHeight / 2f - barHeight / 2f, x, top + rowHeight / 2f + barHeight / 2f, waveform, 1);
                    }
                }
                if (clipWidth > 26)
                    session.DrawText(clip.Name, new Rect(left + 6, top + 6, Math.Max(0, clipWidth - 12), 18), clipInk, clipFormat);
            }
        }

        if (hasFlags)
        {
            using var flagFormat = new CanvasTextFormat
            {
                FontFamily = Settings.UiFontRuntime.CanvasFontFamily,
                FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Normal),
                FontSize = 9.5f,
                WordWrapping = CanvasWordWrapping.NoWrap,
                TrimmingGranularity = CanvasTextTrimmingGranularity.Character
            };
            var orderedFlags = _timeline.Flags.OrderBy(f => f.Start).ToArray();
            float lastTickX = float.NegativeInfinity;
            foreach (var flag in orderedFlags)
            {
                float x = Math.Clamp(leftMargin + (float)(flag.Start / _timeline.Duration * laneWidth), leftMargin, rightEdge);
                if (x - lastTickX < 3f) continue;
                lastTickX = x;
                session.DrawLine(x, rulerHeight + 2, x, height - 6, WithAlpha(warning, 85), 1, dashed);
            }

            Color flagInk = IsLightColor(warning) ? darkInk : lightInk;
            float occupiedRight = leftMargin;
            int flagIndex = 0;
            while (flagIndex < orderedFlags.Length)
            {
                var first = orderedFlags[flagIndex];
                float startX = Math.Clamp(leftMargin + (float)(first.Start / _timeline.Duration * laneWidth), leftMargin, rightEdge);
                float baseX = Math.Max(occupiedRight + (occupiedRight > leftMargin ? 4f : 2f), startX + 2f);
                float minSpan = Math.Clamp(first.Label.Length * 11f + 16f, 44f, 92f);
                int count = 1;
                while (flagIndex + count < orderedFlags.Length)
                {
                    float nextX = Math.Clamp(leftMargin + (float)(orderedFlags[flagIndex + count].Start / _timeline.Duration * laneWidth), leftMargin, rightEdge);
                    if (nextX - baseX < minSpan + 18f) count++;
                    else break;
                }
                string badgeText = count > 1 ? $"{first.Label} +{count - 1}" : first.Label;
                float badgeWidth = Math.Clamp(badgeText.Length * 9.5f + 14f, 42f, 114f);
                float labelX = baseX;
                if (labelX + badgeWidth > rightEdge)
                {
                    labelX = Math.Max(occupiedRight + 4f, rightEdge - badgeWidth);
                    if (rightEdge - labelX < 32f) break;
                    badgeWidth = rightEdge - labelX;
                }
                session.FillRoundedRectangle(new Rect(labelX, rulerHeight + 4, badgeWidth, 16), 3.5f, 3.5f, warning);
                session.DrawText(badgeText, new Rect(labelX + 5, rulerHeight + 4, Math.Max(0, badgeWidth - 10), 16), flagInk, flagFormat);
                occupiedRight = labelX + badgeWidth;
                flagIndex += count;
            }
        }

        UiPerfCounters.Stop("timelineBoardDraw", drawStarted);
    }

    private void OnPlayheadDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        long drawStarted = UiPerfCounters.Start();
        UiPerfCounters.Count("timelinePlayheadDraw");
        float width = QuantizedSize(sender, sender.ActualWidth);
        float height = QuantizedSize(sender, sender.ActualHeight);
        var session = args.DrawingSession;
        session.Clear(Color.FromArgb(0, 0, 0, 0));
        if (_timeline.Duration <= 0 || width <= TimelineTrackLeft + TimelinePadRight + 12 || height <= 0)
        {
            UiPerfCounters.Stop("timelinePlayheadDraw", drawStarted);
            return;
        }

        const float leftMargin = TimelineTrackLeft;
        float rightEdge = width - TimelinePadRight;
        float laneWidth = rightEdge - leftMargin;
        Color primaryInk = ReadColor("StudioTextPrimaryBrush");
        Color inverseInk = ReadColor("StudioPrimaryActionForegroundBrush");
        Color darkInk = IsLightColor(primaryInk) ? inverseInk : primaryInk;
        Color lightInk = IsLightColor(primaryInk) ? primaryInk : inverseInk;
        Color accent = ReadColor("StudioAccentBrush");
        using var labelFormat = new CanvasTextFormat
        {
            FontFamily = "Cascadia Mono",
            FontSize = 10f,
            WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character
        };

        float playhead = SnapDip(sender, leftMargin + laneWidth * (float)(_scrubPercent / 100));
        session.DrawLine(playhead, 0, playhead, height - 4, accent, 1.5f);
        if (_scrubbing || _converting || _scrubPercent > 0.01)
        {
            long posUs = (long)Math.Round(_timeline.DurationMicroseconds * Math.Clamp(_scrubPercent / 100.0, 0, 1));
            var posSpan = TimeSpan.FromMilliseconds(Math.Round(posUs / 1000.0));
            double duration = _timeline.Duration;
            string tc = TimelinePageSupport.FormatRulerTime(posSpan, duration);
            float bubbleW = tc.Length * 6.4f + 12f;
            float bubbleX = SnapDip(sender, Math.Clamp(playhead - bubbleW / 2f, leftMargin, Math.Max(leftMargin, rightEdge - bubbleW)));
            Color bubbleInk = IsLightColor(accent) ? darkInk : lightInk;
            session.FillRoundedRectangle(new Rect(bubbleX, SnapDip(sender, 2), bubbleW, 18), 4, 4, accent);
            session.DrawText(tc, new Rect(SnapDip(sender, bubbleX + 6), SnapDip(sender, 4), bubbleW - 10, 15), bubbleInk, labelFormat);
            UiPerfCounters.Count("timelinePlayheadText");
        }
        else
        {
            float handleX = SnapDip(sender, Math.Clamp(playhead - 5, leftMargin - 5, rightEdge - 5));
            session.FillRoundedRectangle(new Rect(handleX, 0, 10, 7), 2, 2, accent);
        }
        UiPerfCounters.Stop("timelinePlayheadDraw", drawStarted);
    }

    private Color LaneColor(string lane, Color accent, Color warning) => lane switch
    {
        _ when lane.StartsWith('T') => warning,
        "V1" => Color.FromArgb(190, accent.R, accent.G, accent.B),
        _ when lane.StartsWith('V') => accent,
        "A1" => ReadColor("StudioSuccessBrush"),
        _ => ReadColor("StudioTextSecondaryBrush")
    };

    private Color ReadColor(string key)
    {
        if (StudioMotion.Brush(this, key) is SolidColorBrush brush)
        {
            byte alpha = (byte)Math.Clamp(Math.Round(brush.Opacity * 255), 0, 255);
            return Color.FromArgb(alpha, brush.Color.R, brush.Color.G, brush.Color.B);
        }
        if (!string.Equals(key, "StudioTextTertiaryBrush", StringComparison.Ordinal)
            && StudioMotion.Brush(this, "StudioTextTertiaryBrush") is SolidColorBrush fallback)
            return Color.FromArgb((byte)Math.Clamp(Math.Round(fallback.Opacity * 255), 0, 255), fallback.Color.R, fallback.Color.G, fallback.Color.B);
        return Color.FromArgb(255, 128, 128, 128);
    }

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);
    private void OnTimelinePressed(object sender, PointerRoutedEventArgs args)
    { if (_converting) return; _scrubbing=true; TimelineBoard.CapturePointer(args.Pointer); ScrubTimeline(args); }
    private void OnTimelineMoved(object sender, PointerRoutedEventArgs args) { if (_scrubbing) ScrubTimeline(args); }
    private void OnTimelineReleased(object sender, PointerRoutedEventArgs args) { _scrubbing = false; TimelineBoard.ReleasePointerCaptures(); DrawPlayhead(); }
    private void ScrubTimeline(PointerRoutedEventArgs args)
    {
        _scrubPercent=Stage4Interaction.Percent(args.GetCurrentPoint(TimelineBoard).Position.X, TimelineBoard.ActualWidth - TimelinePadRight, TimelineTrackLeft);
        RefreshScrubPreviewText();
        DrawPlayhead();
        args.Handled=true;
    }

    private void RefreshScrubPreviewText()
    {
        if (DraftList.SelectedItem is not DraftEntry draft) return;
        string baseText = _resultOutput.Length > 0 ? "本次输出目录：" + _resultOutput
            : "将在此目录新建版本：" + TimelinePageSupport.OutputFor(draft, OutputPathBox.Text);
        string next = $"预览位置 · {_scrubPercent:0.0}% · " + baseText;
        if (!string.Equals(OutputPreviewText.Text, next, StringComparison.Ordinal))
            OutputPreviewText.Text = next;
    }

    internal void ScrubForTest(double percent)
    {
        _scrubbing = true;
        _scrubPercent = Math.Clamp(percent, 0, 100);
        RefreshScrubPreviewText();
        DrawPlayhead();
    }

    internal async Task<string> RunPerfProbeAsync(FrameworkElement root)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (TimelineBoard.ActualWidth > 80 && (_timeline.Duration > 0 || DraftList.SelectedItem is not null))
                break;
            await Task.Delay(100);
        }
        if (_timeline.Duration <= 0)
        {
            _timeline = Stage4Timeline.FromSummary(new TimelineDraftCacheEntry(
                "probe", "probe.json", string.Empty, string.Empty, string.Empty, string.Empty, false,
                DateTime.UtcNow, 0, 0, false, string.Empty, false, string.Empty, string.Empty,
                8_000_000, 30, "1920x1080", 1, 0, 0, 0, 0, 0, true, null));
            _previewRows = ["V1"];
            ApplyTimelineRows();
        }
        if (_timeline.Duration <= 0 || TimelineBoard.ActualWidth <= 80)
            return "TIMELINE missing-draft duration=0";

        var boardMoves = 0;
        var previewMoves = 0;
        double boardMax = 0, previewMax = 0;
        Rect? board0 = null, preview0 = null;
        void Sample(object? sender, object args)
        {
            Point bp = TimelineBoard.TransformToVisual(root).TransformPoint(new Point());
            var board = new Rect(bp.X, bp.Y, TimelineBoard.ActualWidth, TimelineBoard.ActualHeight);
            Point pp = OutputPreviewText.TransformToVisual(root).TransformPoint(new Point());
            var preview = new Rect(pp.X, pp.Y, OutputPreviewText.ActualWidth, OutputPreviewText.ActualHeight);
            if (board0 is Rect oldBoard && oldBoard != board)
            {
                boardMoves++;
                boardMax = Math.Max(boardMax, Math.Max(Math.Abs(board.Y - oldBoard.Y), Math.Abs(board.X - oldBoard.X)));
            }
            if (preview0 is Rect oldPreview && oldPreview != preview)
            {
                previewMoves++;
                previewMax = Math.Max(previewMax, Math.Max(Math.Abs(preview.Y - oldPreview.Y), Math.Abs(preview.X - oldPreview.X)));
            }
            board0 = board;
            preview0 = preview;
        }

        DrawTimeline();
        await Task.Delay(250);
        const int steps = 80;

        async Task<(double Ms, int Frames, double P95, string Counters)> DragLoop(bool redrawBoard)
        {
            var frames = new List<double>();
            long last = 0;
            void OnFrame(object? sender, object args)
            {
                long now = Stopwatch.GetTimestamp();
                if (last != 0) frames.Add((now - last) * 1000.0 / Stopwatch.Frequency);
                last = now;
            }
            UiPerfCounters.Drain();
            CompositionTarget.Rendering += OnFrame;
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < steps; i++)
            {
                _scrubbing = true;
                _scrubPercent = i * 100.0 / (steps - 1);
                RefreshScrubPreviewText();
                if (redrawBoard) DrawTimeline();
                else DrawPlayhead();
                await Task.Delay(8);
            }
            await Task.Delay(220);
            CompositionTarget.Rendering -= OnFrame;
            double[] sorted = frames.OrderBy(v => v).ToArray();
            double p95 = sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * 0.95))];
            return (clock.Elapsed.TotalMilliseconds, sorted.Length, p95, UiPerfCounters.Drain());
        }

        var legacy = await DragLoop(redrawBoard: true);
        boardMoves = 0;
        previewMoves = 0;
        boardMax = 0;
        previewMax = 0;
        board0 = null;
        preview0 = null;
        CompositionTarget.Rendering += Sample;
        var fixedDrag = await DragLoop(redrawBoard: false);
        CompositionTarget.Rendering -= Sample;
        _scrubbing = false;
        DrawTimeline();
        return FormattableString.Invariant(
            $"TIMELINE steps={steps} duration={_timeline.Duration:F3} legacyMs={legacy.Ms:F0} legacyFrames={legacy.Frames} legacyP95={legacy.P95:F2} legacyCounters={legacy.Counters} fixedMs={fixedDrag.Ms:F0} fixedFrames={fixedDrag.Frames} fixedP95={fixedDrag.P95:F2} boardMoves={boardMoves} boardMax={boardMax:F2} previewMoves={previewMoves} previewMax={previewMax:F2} fixedCounters={fixedDrag.Counters}");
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
                Shell?.ShowToast("输出路径已写入隔离目录，系统剪贴板未改动。");
                return;
            }
            Clipboard.SetContent(data);
            Shell?.ShowToast("已复制输出路径");
        }
        catch (Exception error) { ShowPageError("复制输出路径失败", error.Message); }
    }
}
