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
using Microsoft.UI.Xaml.Media.Imaging;
using global::Windows.Foundation;
using global::Windows.Storage.Streams;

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

            NavigateTo("sorter");
            await Task.Delay(500);
            if (ContentFrame.Content is Pages.SorterPage sorterPrescan)
            {
                string prescanDetail = string.Empty;
                await Measure("sorterPrescan", async () => prescanDetail = await sorterPrescan.RunPrescanProbeAsync(ShellRoot));
                report.AppendLine(prescanDetail);
                string clickDetail = string.Empty;
                await Measure("sorterClick", async () => clickDetail = await sorterPrescan.RunClickFlashProbeAsync(ShellRoot));
                report.AppendLine(clickDetail);
            }
            else report.AppendLine("SORTER_PRESCAN missing");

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

        internal async Task<string> RunPrescanProbeAsync(FrameworkElement root)
        {
            const int fileCount = 3600;
            string input = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "SorterInput");
            Directory.CreateDirectory(input);
            byte[] stub = { 0xFF, 0xD8, 0xFF, 0xD9 };
            for (int i = 0; i < fileCount; i++)
            {
                string path = Path.Combine(input, $"prescan_{i:D4}.jpg");
                if (!File.Exists(path)) File.WriteAllBytes(path, stub);
            }
            ShowPaths();
            RefreshOptions();
            if (ModeSelector.SelectedIndex != 1) ModeSelector.SelectedIndex = 1;
            await Task.Delay(200);

            var watched = new (string Name, FrameworkElement Element)[]
            {
                ("banner", VisualizationHost), ("status", StatusText), ("statusRow", OperationStatusRow),
                ("running", RunningStateText), ("categories", CategoriesText), ("capsule", root)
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
            int layouts = 0;
            void OnLayout(object? sender, object args)
            {
                if (_viewState == SorterViewState.Scanning) layouts++;
            }
            LayoutUpdated += OnLayout;
            void Sample(object? sender, object args)
            {
                if (_viewState != SorterViewState.Scanning) return;
                foreach (var (name, element) in watched)
                {
                    if (element.XamlRoot is null) continue;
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

            byte[]? previousStrip = null;
            byte[]? previousCorner = null;
            int stripSamples = 0, stripDiffs = 0, stripPixels = 0, cornerDiffs = 0, firstDiffSample = 0;
            async Task SampleStrip()
            {
                var captured = await CaptureBannerStripAsync();
                if (captured is null || _viewState != SorterViewState.Scanning) return;
                byte[] pixels = captured.Value.Pixels;
                stripSamples++;
                if (previousStrip is not null && previousStrip.Length == pixels.Length)
                {
                    int changed = CountVisiblePixelChanges(previousStrip, pixels, 12);
                    if (changed > 24)
                    {
                        stripDiffs++;
                        stripPixels += changed;
                        if (firstDiffSample == 0) firstDiffSample = stripSamples;
                        try
                        {
                            WriteBgraBmp(Path.Combine(MediaTools.Core.AppPaths.TestRoot, $"headline-diff-prev-{stripSamples}.bmp"),
                                previousStrip, captured.Value.Width, captured.Value.Height);
                            WriteBgraBmp(Path.Combine(MediaTools.Core.AppPaths.TestRoot, $"headline-diff-{stripSamples}.bmp"),
                                pixels, captured.Value.Width, captured.Value.Height);
                        }
                        catch { }
                    }
                }
                previousStrip = pixels;
                if (captured.Value.Corner is byte[] corner)
                {
                    if (previousCorner is not null && previousCorner.Length == corner.Length)
                    {
                        int changed = CountVisiblePixelChanges(previousCorner, corner, 12);
                        if (changed > 8) cornerDiffs++;
                    }
                    previousCorner = corner;
                }
                if (stripSamples <= 2)
                {
                    try
                    {
                        WriteBgraBmp(Path.Combine(MediaTools.Core.AppPaths.TestRoot, $"headline-crop-{stripSamples}.bmp"),
                            pixels, captured.Value.Width, captured.Value.Height);
                    }
                    catch { }
                }
            }

            var scan = ScanAsync();
            var clock = Stopwatch.StartNew();
            while (!scan.IsCompleted && clock.Elapsed.TotalSeconds < 90)
            {
                if (_viewState == SorterViewState.Scanning) await SampleStrip();
                await Task.Delay(80);
            }
            await scan;
            await Task.Delay(200);
            CompositionTarget.Rendering -= Sample;
            LayoutUpdated -= OnLayout;
            foreach (var (block, token) in tokens) block.UnregisterPropertyChangedCallback(TextBlock.TextProperty, token);

            var sb = new StringBuilder("PRESCAN ");
            sb.Append(CultureInfo.InvariantCulture, $"files={fileCount} seconds={clock.Elapsed.TotalSeconds:F2} layouts={layouts} headlineSamples={stripSamples} headlineDiffs={stripDiffs} headlinePixels={stripPixels} firstDiffSample={firstDiffSample} cornerDiffs={cornerDiffs} ");
            foreach (var (name, _) in watched)
                sb.Append(CultureInfo.InvariantCulture, $"{name}:moves={moves[name]},max={maxShift[name]:F1},text={(textChanges.TryGetValue(name, out int c) ? c : 0)} ");
            sb.Append(CultureInfo.InvariantCulture, $"statusText=[{StatusText.Text}] scanState=[{ScanStateText.Text}]");
            return sb.ToString();
        }

        internal async Task<string> RunClickFlashProbeAsync(FrameworkElement root)
        {
            await Task.Delay(600);
            bool startEnabledBefore = StartButton.IsEnabled;
            int modeBefore = ModeSelector.SelectedIndex;
            int layouts = 0;
            void OnLayout(object? sender, object args) => layouts++;
            LayoutUpdated += OnLayout;
            int textWrites = 0;
            long token = StatusText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => textWrites++);
            byte[]? previous = (await CaptureElementAsync(OperationStatusRow))?.Pixels;
            var previousPageCapture = await CaptureElementAsync(SorterRoot);
            byte[]? previousPage = previousPageCapture?.Pixels;
            int flashes = 0, samples = 0, changedPixels = 0, pageFlashes = 0, pageChangedPixels = 0, firstPageFlash = 0;
            var flashAt = new List<int>();
            const int clicks = 80;
            for (int i = 0; i < clicks; i++)
            {
                UpdateControls();
                RefreshOptions();
                ShowPaths(scheduleCheck: false);
                await Task.Delay(16);
                byte[]? now = (await CaptureElementAsync(OperationStatusRow))?.Pixels;
                if (now is not null)
                {
                    samples++;
                    if (previous is not null && previous.Length == now.Length)
                    {
                        int changed = CountVisiblePixelChanges(previous, now, 12);
                        if (changed > 40) { flashes++; changedPixels += changed; }
                    }
                    previous = now;
                }
                var pageCapture = await CaptureElementAsync(SorterRoot);
                byte[]? pageNow = pageCapture?.Pixels;
                if (pageNow is not null)
                {
                    if (previousPage is not null && previousPage.Length == pageNow.Length)
                    {
                        int changed = CountVisiblePixelChanges(previousPage, pageNow, 12);
                        if (changed > 80)
                        {
                            pageFlashes++;
                            pageChangedPixels += changed;
                            flashAt.Add(i + 1);
                            if (pageCapture is { } shot && previousPageCapture is { } prior)
                            {
                                if (firstPageFlash == 0) firstPageFlash = i + 1;
                                try
                                {
                                    WriteBgraBmp(Path.Combine(MediaTools.Core.AppPaths.TestRoot, $"page-flash-prev-{i + 1}.bmp"), prior.Pixels, prior.Width, prior.Height);
                                    WriteBgraBmp(Path.Combine(MediaTools.Core.AppPaths.TestRoot, $"page-flash-{i + 1}.bmp"), shot.Pixels, shot.Width, shot.Height);
                                }
                                catch { }
                            }
                        }
                    }
                    previousPage = pageNow;
                    previousPageCapture = pageCapture;
                }
            }
            LayoutUpdated -= OnLayout;
            StatusText.UnregisterPropertyChangedCallback(TextBlock.TextProperty, token);
            return FormattableString.Invariant(
                $"CLICK clicks={clicks} layouts={layouts} flashes={flashes} samples={samples} changedPixels={changedPixels} pageFlashes={pageFlashes} pageChangedPixels={pageChangedPixels} firstPageFlash={firstPageFlash} flashAt={string.Join(',', flashAt)} modeBefore={modeBefore} mode={ModeSelector.SelectedIndex} startEnabledBefore={startEnabledBefore} startEnabled={StartButton.IsEnabled} locked={IsLocked} scanState=[{ScanStateText.Text}] statusTextWrites={textWrites} bannerMovesHint={VisualizationHost.ActualWidth:F0}x{VisualizationHost.ActualHeight:F0}");
        }

        private async Task<(byte[] Pixels, int Width, int Height, byte[]? Corner)?> CaptureBannerStripAsync()
        {
            var captured = await CaptureElementAsync(VisualizationHost);
            if (captured is null) return null;
            byte[] all = captured.Value.Pixels;
            int width = captured.Value.Width;
            int height = captured.Value.Height;
            if (width < 80 || height < 60) return (all, width, height, null);
            double scale = VisualizationHost.XamlRoot?.RasterizationScale ?? 1;
            if (scale <= 0) scale = 1;
            // 只取「正在扫描素材目录」标题字形，避开三点动画、顶沿光丝和会随计数变化的副标题。
            int stride = width * 4;
            if (all.Length < stride * height) return (all, width, height, null);
            int x0 = Math.Min(width - 8, (int)Math.Round(58 * scale));
            int x1 = Math.Min(width - 4, (int)Math.Round(176 * scale));
            int y0 = (int)Math.Round(22 * scale);
            int y1 = Math.Min(height, (int)Math.Round(50 * scale));
            int rowBytes = Math.Max(4, (x1 - x0) * 4);
            var strip = new byte[rowBytes * Math.Max(1, y1 - y0)];
            int o = 0;
            for (int y = y0; y < y1; y++)
            {
                System.Buffer.BlockCopy(all, y * stride + x0 * 4, strip, o, rowBytes);
                o += rowBytes;
            }
            // 画布左上角色块在扫描期间应保持静止，用来区分截图噪声和标题真抖。
            int cx0 = Math.Max(0, (int)Math.Round(2 * scale));
            int cy0 = Math.Max(0, (int)Math.Round(2 * scale));
            int cx1 = Math.Min(width, cx0 + Math.Max(4, (int)Math.Round(8 * scale)));
            int cy1 = Math.Min(height, cy0 + Math.Max(4, (int)Math.Round(8 * scale)));
            int cornerRow = Math.Max(4, (cx1 - cx0) * 4);
            var corner = new byte[cornerRow * Math.Max(1, cy1 - cy0)];
            int c = 0;
            for (int y = cy0; y < cy1; y++)
            {
                System.Buffer.BlockCopy(all, y * stride + cx0 * 4, corner, c, cornerRow);
                c += cornerRow;
            }
            return (strip, x1 - x0, Math.Max(1, y1 - y0), corner);
        }

        private static int CountVisiblePixelChanges(byte[] previous, byte[] current, int threshold)
        {
            int changed = 0;
            int limit = Math.Min(previous.Length, current.Length);
            for (int i = 0; i + 3 < limit; i += 4)
            {
                int delta = Math.Max(
                    Math.Max(Math.Abs(current[i] - previous[i]), Math.Abs(current[i + 1] - previous[i + 1])),
                    Math.Max(Math.Abs(current[i + 2] - previous[i + 2]), Math.Abs(current[i + 3] - previous[i + 3])));
                if (delta >= threshold) changed++;
            }
            return changed;
        }

        private static void WriteBgraBmp(string path, byte[] bgra, int width, int height)
        {
            if (width <= 0 || height <= 0 || bgra.Length < width * height * 4) return;
            int stride = width * 4;
            int pixelBytes = stride * height;
            using var stream = File.Create(path);
            using var writer = new BinaryWriter(stream);
            writer.Write((byte)'B'); writer.Write((byte)'M');
            writer.Write(54 + pixelBytes);
            writer.Write(0);
            writer.Write(54);
            writer.Write(40);
            writer.Write(width);
            writer.Write(height);
            writer.Write((short)1);
            writer.Write((short)32);
            writer.Write(0);
            writer.Write(pixelBytes);
            writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
            for (int y = height - 1; y >= 0; y--)
                writer.Write(bgra, y * stride, stride);
        }

        private static async Task<(byte[] Pixels, int Width, int Height)?> CaptureElementAsync(FrameworkElement element)
        {
            try
            {
                if (element.ActualWidth < 2 || element.ActualHeight < 2) return null;
                var bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(element);
                IBuffer buffer = await bitmap.GetPixelsAsync();
                var bytes = new byte[buffer.Length];
                using var reader = DataReader.FromBuffer(buffer);
                reader.ReadBytes(bytes);
                return (bytes, bitmap.PixelWidth, bitmap.PixelHeight);
            }
            catch
            {
                return null;
            }
        }
    }
}
}
