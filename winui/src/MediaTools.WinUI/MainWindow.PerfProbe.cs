#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using global::Windows.Foundation;

namespace MediaTools.WinUI
{

/// <summary>仅隔离测试且 MEDIATOOLS_UI_PERF_PROBE=1 时运行的界面性能取证。</summary>
internal static class UiPerfCounters
{
    internal static readonly bool Enabled = MediaTools.Core.AppPaths.IsTestIsolationEnabled
        && Environment.GetEnvironmentVariable("MEDIATOOLS_UI_PERF_PROBE") == "1";
    private static readonly Dictionary<string, (long Ticks, long Count)> Values = new(StringComparer.Ordinal);

    internal static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

    internal static void Stop(string key, long started)
    {
        if (!Enabled) return;
        Values.TryGetValue(key, out var value);
        Values[key] = (value.Ticks + Stopwatch.GetTimestamp() - started, value.Count + 1);
    }

    internal static void Count(string key)
    {
        if (!Enabled) return;
        Values.TryGetValue(key, out var value);
        Values[key] = (value.Ticks, value.Count + 1);
    }

    internal static string Drain()
    {
        string text = string.Join(" ", Values.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
            FormattableString.Invariant($"{p.Key}={p.Value.Ticks * 1000.0 / Stopwatch.Frequency:F1}ms/{p.Value.Count}")));
        Values.Clear();
        return text;
    }
}

public sealed partial class MainWindow
{
    private async Task RunIsolatedUiPerfProbeAsync()
    {
        var report = new StringBuilder();
        var frames = new List<double>();
        long last = 0;
        int layouts = 0;
        void OnFrame(object? sender, object args)
        {
            long now = Stopwatch.GetTimestamp();
            if (last != 0) frames.Add((now - last) * 1000.0 / Stopwatch.Frequency);
            last = now;
        }
        void OnLayout(object? sender, object args) => layouts++;

        async Task Measure(string name, Func<Task> body)
        {
            frames.Clear();
            last = 0;
            layouts = 0;
            UiPerfCounters.Drain();
            var clock = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            TimeSpan cpu0 = process.TotalProcessorTime;
            await body();
            process.Refresh();
            double cpu = (process.TotalProcessorTime - cpu0).TotalMilliseconds;
            double[] sorted = frames.OrderBy(v => v).ToArray();
            double P(double q) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * q))];
            double seconds = clock.Elapsed.TotalSeconds;
            report.AppendLine(FormattableString.Invariant(
                $"PHASE {name} seconds={seconds:F2} frames={sorted.Length} fps={sorted.Length / seconds:F1} p50={P(.5):F2} p95={P(.95):F2} p99={P(.99):F2} max={(sorted.Length == 0 ? 0 : sorted[^1]):F1} over25={sorted.Count(v => v > 25)} over33={sorted.Count(v => v > 33.4)} layouts={layouts} cpuMs={cpu:F0}"));
            report.AppendLine("COUNTERS " + name + " " + UiPerfCounters.Drain());
        }

        try
        {
            await Task.Delay(2500);
            report.AppendLine(FormattableString.Invariant($"WINDOW {ShellRoot.ActualWidth:F0}x{ShellRoot.ActualHeight:F0} scale={ShellRoot.XamlRoot.RasterizationScale} motion={StudioMotion.Enabled} customFont={Settings.UiFontRuntime.HasCustomFont}"));
            CompositionTarget.Rendering += OnFrame;
            ShellRoot.LayoutUpdated += OnLayout;

            await Measure("idle", () => Task.Delay(1500));

            await Measure("hover", async () =>
            {
                for (int round = 0; round < 3; round++)
                    for (int i = 0; i < _topNavSlots.Length; i++)
                    {
                        long t = UiPerfCounters.Start();
                        SetTopNavHovered(i);
                        UiPerfCounters.Stop("hoverCall", t);
                        await Task.Delay(120);
                    }
                SetTopNavHovered(-1);
                await Task.Delay(300);
            });

            string[] pages = { "ingest", "sorter", "timeline", "lut", "watermark", "photolayout", "convert", "assetparser", "bosskey", "home" };
            async Task Navigate(string label)
            {
                var costs = new List<string>();
                foreach (string page in pages)
                {
                    int index = FindTopNavIndex(page);
                    SetTopNavHovered(index);
                    await Task.Delay(60);
                    _topNavSlots[index].PointerPressed = true;
                    PulseTopNavIcon(index);
                    _topNavSlots[index].ApplyPressVisual(false);
                    await Task.Delay(50);
                    _topNavSlots[index].PointerPressed = false;
                    _topNavSlots[index].ApplyPressVisual(true);
                    long t = Stopwatch.GetTimestamp();
                    NavigateTo(page);
                    double ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                    costs.Add(FormattableString.Invariant($"{page}={ms:F1}"));
                    await Task.Delay(450);
                    SetTopNavHovered(-1);
                    await Task.Delay(150);
                }
                report.AppendLine("NAV " + label + " " + string.Join(" ", costs));
            }
            await Measure("navCold", () => Navigate("cold"));
            await Measure("navWarm", () => Navigate("warm"));

            NavigateTo("sorter");
            await Task.Delay(800);
            if (ContentFrame.Content is Pages.SorterPage sorter)
            {
                string detail = string.Empty;
                await Measure("sorter", async () => detail = await sorter.RunPerfProbeAsync(ShellRoot));
                report.AppendLine(detail);
            }
            else report.AppendLine("SORTER missing");

            string[] idlePages = { "home", "ingest", "sorter", "timeline", "lut", "watermark", "photolayout", "convert", "assetparser", "bosskey", "settings" };
            foreach (string page in idlePages)
            {
                NavigateTo(page);
                await Task.Delay(500);
                await Measure("idle-" + page, () => Task.Delay(800));
            }

            NavigateTo("timeline");
            await Task.Delay(900);
            if (ContentFrame.Content is Pages.TimelinePage timeline)
            {
                string detail = string.Empty;
                await Measure("timelineDrag", async () => detail = await timeline.RunPerfProbeAsync(ShellRoot));
                report.AppendLine(detail);
            }
            else report.AppendLine("TIMELINE missing");
        }
        catch (Exception error)
        {
            report.AppendLine("ERROR " + error);
        }
        finally
        {
            CompositionTarget.Rendering -= OnFrame;
            ShellRoot.LayoutUpdated -= OnLayout;
            File.WriteAllText(Path.Combine(MediaTools.Core.AppPaths.TestRoot, "ui-perf.log"), report.ToString(), Encoding.UTF8);
            MediaTools.Core.Logging.AppLog.Flush();
            CloseForExit();
        }
    }
}

namespace Pages
{
    public sealed partial class SorterPage
    {
        internal async Task<string> RunPerfProbeAsync(FrameworkElement root)
        {
            ModeSelector.SelectedIndex = 2;
            await Task.Delay(300);
            var feedback = new SorterFeedback();
            _preferCopyStageFlight = false;
            BeginOperation(feedback, "正在准备工具与枚举素材…", hasProgress: true);
            await Task.Delay(400);

            var watched = new (string Name, FrameworkElement Element)[]
            {
                ("status", StatusText), ("statusRow", OperationStatusRow), ("workspace", WorkspaceScroll),
                ("counter", HorizontalLegend), ("counterBtn", FilterHorizontalButton), ("categories", CategoriesText),
                ("running", RunningStateText), ("canvas", VisualizationHost), ("undo", UndoBar)
            };
            var positions = new Dictionary<string, Rect>();
            var moves = new Dictionary<string, int>();
            var maxShift = new Dictionary<string, double>();
            var textChanges = new Dictionary<string, int>();
            var tokens = new List<(TextBlock, long)>();
            foreach (var (name, element) in watched)
            {
                moves[name] = 0;
                maxShift[name] = 0;
                if (element is TextBlock block)
                {
                    textChanges[name] = 0;
                    string key = name;
                    tokens.Add((block, block.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => textChanges[key]++)));
                }
            }
            void Sample(object? sender, object args)
            {
                foreach (var (name, element) in watched)
                {
                    Point p = element.TransformToVisual(root).TransformPoint(new Point());
                    var rect = new Rect(p.X, p.Y, element.ActualWidth, element.ActualHeight);
                    if (positions.TryGetValue(name, out Rect old) && old != rect)
                    {
                        moves[name]++;
                        double shift = Math.Max(Math.Max(Math.Abs(rect.X - old.X), Math.Abs(rect.Y - old.Y)),
                            Math.Max(Math.Abs(rect.Width - old.Width), Math.Abs(rect.Height - old.Height)));
                        maxShift[name] = Math.Max(maxShift[name], shift);
                    }
                    positions[name] = rect;
                }
            }
            CompositionTarget.Rendering += Sample;
            const int total = 160;
            await Task.Run(async () =>
            {
                var counts = new int[5];
                for (int i = 0; i < total; i++)
                {
                    int slot = i % 7 == 6 ? 3 : i % 3 == 0 ? 1 : 0;
                    counts[slot]++;
                    string file = i % 2 == 0 ? $"C{i:D4}.MP4" : $"20261228_索尼素材_长文件名_{i:D4}_A001C003_261228_R1AB.MP4";
                    ReportShellProgress(feedback, new MediaTools.Modules.Sorter.SortProgress
                    {
                        IsBatchProgress = true, Percent = i * 50 / total, Message = "识别方向：" + file,
                        Counts = (int[])counts.Clone(), Stage = "identify", CompletedSlot = slot, TotalPlanned = total
                    });
                    await Task.Delay(20);
                }
                for (int i = 0; i < total; i++)
                {
                    int slot = i % 7 == 6 ? 3 : i % 3 == 0 ? 1 : 0;
                    ReportShellProgress(feedback, new MediaTools.Modules.Sorter.SortProgress
                    {
                        IsBatchProgress = true, Percent = 50 + i * 49 / total, Message = $"处理分类：C{i:D4}.MP4",
                        Counts = (int[])counts.Clone(), Copied = i + 1, Stage = "copy", CompletedSlot = slot, PreviousSlot = slot, TotalPlanned = total
                    });
                    await Task.Delay(20);
                }
            });
            await Task.Delay(600);
            CompositionTarget.Rendering -= Sample;
            foreach (var (block, token) in tokens) block.UnregisterPropertyChangedCallback(TextBlock.TextProperty, token);
            string final = $"final status=[{StatusText.Text}] h={HorizontalLegend.Text} v={VerticalLegend.Text} img={ImageLegend.Text} categories=[{CategoriesText.Text}] progress={OperationProgress.Value}";
            _progressTimer.Stop();
            FlushFeedbackFlights(feedback, emitFlights: true);
            ShowState(SorterViewState.Waiting);
            EndOperation();
            var sb = new StringBuilder("SORTER ");
            foreach (var (name, _) in watched)
                sb.Append(CultureInfo.InvariantCulture, $"{name}:moves={moves[name]},max={maxShift[name]:F1},text={(textChanges.TryGetValue(name, out int c) ? c : 0)} ");
            sb.Append(final);
            return sb.ToString();
        }
    }
}
}
