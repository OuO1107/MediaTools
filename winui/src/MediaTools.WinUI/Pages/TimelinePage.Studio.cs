#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using MediaTools.Core.Platform;
using MediaTools.Modules.Resolve;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace MediaTools.WinUI.Pages;

public sealed partial class TimelinePage
{
    private List<DraftEntry> _drafts = new();
    private Stage4Timeline _timeline = new();
    private long _timelineVersion;
    private bool _scrubbing;
    private double _scrubPercent;
    private CancellationTokenSource? _waveformOperation;
    private void OnToggleAdvanced(object sender, RoutedEventArgs args) => AdvancedPanel.Visibility = AdvancedPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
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
    private async Task LoadSelectedTimelineAsync()
    {
        long version = ++_timelineVersion;
        var draft = DraftList.SelectedItem as DraftEntry;
        var timeline = draft is Stage4DraftDisplay display ? display.Timeline : draft is null ? new Stage4Timeline() : await Task.Run(() => Stage4Timeline.Read(draft.JsonPath));
        if (version != _timelineVersion) return;
        _timeline = timeline;
        _waveformOperation?.Cancel();
        _scrubPercent = 0;
        DraftTitle.Text = draft?.DisplayTitle ?? "选择草稿";
        DraftTag.Text = "剪映草稿";
        DoneCard.Visibility = Visibility.Collapsed;
        DurationText.Text = timeline.Duration > 0 ? timeline.DurationText : "未知";
        FpsText.Text = timeline.Fps > 0 ? timeline.Fps.ToString("0.##", CultureInfo.InvariantCulture) : "未知";
        ResolutionText.Text = timeline.Resolution;
        ClipsText.Text = timeline.Clips.Count.ToString(CultureInfo.InvariantCulture);
        FlagsText.Text = timeline.Flags.Count == 0 ? "无" : timeline.Flags.Count.ToString(CultureInfo.InvariantCulture);
        FlagsText.Foreground = ResourceBrush(timeline.Flags.Count > 0 ? "StudioWarningBrush" : "StudioTextPrimaryBrush");
        TimelineNotice.Text = timeline.Error.Length > 0 ? timeline.Error : timeline.Clips.Any(clip => clip.Lane.StartsWith('A') && clip.Waveform.Count == 0) ? "音频素材未提供波形数据；不使用模拟波形。" : "拖动标尺或轨道预览位置；转换中跟随服务进度。";
        DrawTimeline();
        if (_isActive && timeline.Clips.Any(clip=>clip.Lane.StartsWith('A') && clip.Waveform.Count==0)) _=LoadWaveformsAsync(timeline,version);
    }
    private async Task LoadWaveformsAsync(Stage4Timeline timeline,long version)
    {
        using var source=new CancellationTokenSource(); _waveformOperation=source;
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
            TimelineNotice.Text=timeline.Clips.Any(clip=>clip.Lane.StartsWith('A')&&clip.Waveform.Count==0) ? "部分音频素材不可读，未使用模拟波形。" : "真实音频峰值波形 · 拖动标尺或轨道预览位置";
        }
        finally { if (_waveformOperation==source) _waveformOperation=null; }
    }
    private Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key];
    private void OnStageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = args.NewSize.Width;
        bool narrow = width <= 760;
        PageRoot.Padding = width <= 760 ? new Thickness(14,18,14,30) : width <= 1080 ? new Thickness(22,24,22,36) : new Thickness(38,30,38,44);
        DraftColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(width <= 1080 ? 236 : 288);
        SettingsColumn.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetRow(SettingsCard, narrow ? 1 : 0); Grid.SetColumn(SettingsCard, narrow ? 0 : 1);
        DraftList.MaxHeight = narrow ? 180 : 500;
        Grid.SetColumn(HeaderActions, narrow ? 0 : 1); Grid.SetRow(HeaderActions, narrow ? 1 : 0);
        Grid.SetColumn(FooterActions, narrow ? 0 : 1); Grid.SetRow(FooterActions, narrow ? 1 : 0);
    }
    private void OnBoardSizeChanged(object sender, SizeChangedEventArgs args) => DrawTimeline();
    private void Place(FrameworkElement element, double left, double top)
    { Canvas.SetLeft(element, left); Canvas.SetTop(element, top); TimelineBoard.Children.Add(element); }
    private void DrawTimeline()
    {
        if (TimelineBoard is null || TimelineBoard.ActualWidth <= 52) return;
        TimelineBoard.Children.Clear();
        double laneWidth = TimelineBoard.ActualWidth - 52;
        string[] lanes = { "T1", "V2", "V1", "A1", "A2" };
        for (int tick = 0; tick <= 6; tick++)
        {
            double fraction = .06 + tick * .146;
            var label = new TextBlock { Text = TimeSpan.FromSeconds(_timeline.Duration * fraction).ToString(@"mm\:ss", CultureInfo.InvariantCulture), FontSize = 9.5, FontFamily = new FontFamily("Cascadia Mono"), Foreground = ResourceBrush("StudioTextTertiaryBrush") };
            Place(label, Math.Clamp(52 + laneWidth * fraction - 14, 52, TimelineBoard.ActualWidth - 32), 6);
        }
        for (int row = 0; row < lanes.Length; row++)
        {
            double top = 24 + row * 34;
            Place(new TextBlock { Text = lanes[row], Width = 52, TextAlignment = TextAlignment.Center, FontSize = 10, FontFamily = new FontFamily("Cascadia Mono"), Foreground = ResourceBrush("StudioTextTertiaryBrush") }, 0, top + 9);
            Place(new Rectangle { Width = TimelineBoard.ActualWidth, Height = 1, Fill = ResourceBrush("StudioBorderBrush") }, 0, top + 33);
            foreach (var clip in _timeline.Clips.Where(clip => clip.Lane == lanes[row]))
            {
                if (_timeline.Duration <= 0) continue;
                double left = 52 + clip.Start / _timeline.Duration * laneWidth;
                double width = Math.Max(1, Math.Min(clip.Duration / _timeline.Duration * laneWidth, TimelineBoard.ActualWidth - left));
                var content = new Grid();
                if (clip.Waveform.Count > 0)
                {
                    var waveform = new Canvas();
                    int bars = Math.Min(clip.Waveform.Count, (int)(width / 3));
                    for (int bar = 0; bar < bars; bar++)
                    {
                        double height = Math.Max(1, clip.Waveform[bar * clip.Waveform.Count / bars] * 18);
                        var line = new Rectangle { Width = 1, Height = height, Fill = new SolidColorBrush(Color.FromArgb(100,255,255,255)) };
                        Canvas.SetLeft(line, bar * 3); Canvas.SetTop(line, (26-height)/2); waveform.Children.Add(line);
                    }
                    content.Children.Add(waveform);
                }
                content.Children.Add(new TextBlock { Text = clip.Name, FontSize = 10, Foreground = new SolidColorBrush(Color.FromArgb(235,255,255,255)), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6,0,6,0), VerticalAlignment = VerticalAlignment.Center });
                var block = new Border { Width = width, Height = 26, CornerRadius = new CornerRadius(4), Background = TrackBrush(lanes[row]), Child = content, Opacity = _converting && clip.Start / _timeline.Duration * 100 > _scrubPercent ? .45 : 1 };
                ToolTipService.SetToolTip(block, clip.Name); Place(block, left, top+4);
            }
        }
        foreach (var flag in _timeline.Flags)
        {
            double left = 52 + (_timeline.Duration > 0 ? flag.Start / _timeline.Duration : 0) * laneWidth;
            var line = new Line { X1=0, X2=0, Y1=0, Y2=34, Stroke = ResourceBrush("StudioWarningBrush"), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 2 } };
            Place(line, left, 92);
            Place(new Border { Background = ResourceBrush("StudioWarningBrush"), CornerRadius = new CornerRadius(3), Padding = new Thickness(4,1,4,1), Child = new TextBlock { Text = flag.Label, FontSize=9, Foreground=new SolidColorBrush(Color.FromArgb(255,0,0,0)) } }, Math.Min(left+3, TimelineBoard.ActualWidth-62), 94);
        }
        double head = 52 + laneWidth * _scrubPercent / 100;
        Place(new Rectangle { Width=1, Height=194, Fill=ResourceBrush("StudioAccentBrush") }, head, 0);
        Place(new Polygon { Points = new PointCollection { new(0,0), new(10,0), new(5,7) }, Fill=ResourceBrush("StudioAccentBrush") }, head-5, 0);
    }
    private static LinearGradientBrush TrackBrush(string lane)
    {
        (byte Red, byte Green, byte Blue) first = lane switch { "T1" => (181,118,58), "V2" => (139,92,200), "V1" => (84,100,200), _ => (47,143,106) };
        (byte Red, byte Green, byte Blue) last = lane switch { "T1" => (142,90,42), "V2" => (108,63,168), "V1" => (63,75,160), _ => (34,107,79) };
        return new LinearGradientBrush { StartPoint=new(0,0), EndPoint=new(0,1), GradientStops = { new GradientStop { Color=Color.FromArgb(255,first.Red,first.Green,first.Blue), Offset=0 }, new GradientStop { Color=Color.FromArgb(255,last.Red,last.Green,last.Blue), Offset=1 } } };
    }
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
        DoneCard.RenderTransform = new TranslateTransform();
        var story = new Storyboard();
        var fade = new DoubleAnimation { From=0, To=1, Duration=new Duration(TimeSpan.FromMilliseconds(350)) };
        Storyboard.SetTarget(fade, DoneCard); Storyboard.SetTargetProperty(fade,"Opacity"); story.Children.Add(fade);
        var rise = new DoubleAnimation { From=10, To=0, Duration=new Duration(TimeSpan.FromMilliseconds(350)), EnableDependentAnimation=true, EasingFunction=new ExponentialEase { EasingMode=EasingMode.EaseOut, Exponent=5 } };
        Storyboard.SetTarget(rise, DoneCard.RenderTransform); Storyboard.SetTargetProperty(rise,"Y"); story.Children.Add(rise); story.Begin();
    }
    private void OnCopyOutput(object sender, RoutedEventArgs args)
    { if (string.IsNullOrWhiteSpace(_resultOutput)) return; var data=new DataPackage(); data.SetText(_resultOutput); Clipboard.SetContent(data); MainWindow.ActiveShell?.ShowToast("已复制输出路径"); }
}
