#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Modules.Lut;
using MediaTools.Services.Lut;
using MediaTools.WinUI.Pages;
using MediaTools.Windows.BossKey;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using static MediaTools.WinUI.MainWindow;

namespace MediaTools.WinUI
{
    public sealed partial class MainWindow
    {
        internal static long WireCalls;
        internal static readonly Dictionary<string, object> Metrics = new();
        internal static string Fixture(string path) => Path.GetFullPath(path, AppPaths.TestRoot);
        internal static long Now() => Stopwatch.GetTimestamp();
        internal static double Ms(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        private readonly string[] _benchPages = ["ingest", "sorter", "timeline", "lut", "watermark", "bosskey", "settings", "home"];
        private readonly Dictionary<string, Page> _firstPages = new();
        private readonly List<object> _transitions = new();

        internal static async Task WaitFor(Func<bool> ready, string label, int timeout = 15000)
        {
            long start = Now();
            while (!ready())
            {
                if (Ms(start) > timeout) throw new TimeoutException(label);
                await Task.Delay(5);
            }
        }

        internal static async Task<double[]> SampleFrames(int count, Action<int>? action = null, int timeoutMilliseconds = 0)
        {
            var timestamps = new List<double>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long start = Now();
            void Collect(object? sender, object args)
            {
                if (timestamps.Count >= count) return;
                timestamps.Add(Ms(start));
                try { action?.Invoke(timestamps.Count); }
                catch (Exception error) { done.TrySetException(error); }
                if (timestamps.Count >= count) done.TrySetResult();
            }
            CompositionTarget.Rendering += Collect;
            try
            {
                await Task.WhenAny(done.Task, Task.Delay(timeoutMilliseconds > 0 ? timeoutMilliseconds : 750 + count * 60));
                if (done.Task.IsFaulted) await done.Task;
            }
            finally { CompositionTarget.Rendering -= Collect; }
            return timestamps.ToArray();
        }

        private async Task Visit(string page, int round, Action? via = null)
        {
            long visits = WireCalls;
            long start = Now();
            if (via is null) NavigateTo(page); else via();
            double dispatch = Ms(start);
            if (_currentPage != page || ContentFrame.Content is not Page actual) throw new InvalidOperationException(page);
            bool reused = _firstPages.TryGetValue(page, out var original) && ReferenceEquals(original, actual);
            _firstPages.TryAdd(page, actual);
            var loaded = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            void LoadedOnce(object sender, RoutedEventArgs args) => loaded.TrySetResult(Ms(start));
            actual.Loaded += LoadedOnce;
            if (actual.IsLoaded) loaded.TrySetResult(dispatch);
            long renderStart = Now();
            var frames = SampleFrames(round <= 3 ? 12 : 2);
            try
            {
                double loadedMs = await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
                double[] samples = await frames;
                if (actual.ActualWidth <= 0 || actual.ActualHeight <= 0 || !actual.IsLoaded) throw new InvalidOperationException("空白页面 " + page);
                _transitions.Add(new { page, round, dispatch, loadedMs, reused, wire = WireCalls - visits,
                    render = samples.Select(time => time + Stopwatch.GetElapsedTime(start, renderStart).TotalMilliseconds).ToArray(),
                    type = actual.GetType().Name, width = actual.ActualWidth, height = actual.ActualHeight });
            }
            finally { actual.Loaded -= LoadedOnce; }
        }

        private async Task Snapshot(string name)
        {
            var shot = new RenderTargetBitmap();
            long start = Now();
            await shot.RenderAsync(ShellRoot);
            double elapsed = Ms(start);
            var buffer = await shot.GetPixelsAsync();
            using var reader = DataReader.FromBuffer(buffer);
            var pixels = new byte[buffer.Length];
            reader.ReadBytes(pixels);
            if (shot.PixelWidth < 500 || pixels.Distinct().Take(32).Count() < 32) throw new IOException("截图无效 " + name);
            using var stream = File.Open(Fixture(name + ".png"), FileMode.CreateNew, FileAccess.ReadWrite).AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)shot.PixelWidth, (uint)shot.PixelHeight, 96, 96, pixels);
            await encoder.FlushAsync();
            Metrics[name] = new { elapsed, scale = ShellRoot.XamlRoot.RasterizationScale, width = shot.PixelWidth, height = shot.PixelHeight };
        }

        private async Task ExerciseShell()
        {
            using var process = Process.GetCurrentProcess();
            _firstPages.Add("home", (Page)ContentFrame.Content);
            Metrics["transitions"] = _transitions;
            var memory = new List<object>();
            for (int round = 1; round <= 8; round++)
            {
                foreach (string page in _benchPages) await Visit(page, round);
                await Task.Delay(200);
                process.Refresh();
                memory.Add(new { round, handles = process.HandleCount, working = process.WorkingSet64,
                    privateBytes = process.PrivateMemorySize64, managed = GC.GetTotalMemory(false) });
            }
            Metrics["memory"] = memory;
            var timings = new List<double>();
            for (int index = 0; index < 6; index++)
            {
                long start = Now();
                OpenCommands();
                CommandOverlay.UpdateLayout();
                if (CommandOverlay.Visibility != Visibility.Visible || CommandResults.Items.Count < 8) throw new InvalidOperationException("命令面板");
                timings.Add(Ms(start));
                CloseCommands();
                await Task.Delay(190);
            }
            Metrics["command"] = timings;
            var home = (HomePage)ContentFrame.Content;
            await home.ProbeHome();
            await Visit("ingest", 9, home.OpenIngest);
            var ingest = (IngestPage)ContentFrame.Content;
            await ingest.ProbeCopy();
            long folderStart = Now();
            var result = await StorageFolder.GetFolderFromPathAsync(ingest.ProbeDestination);
            Metrics["resolveFolder"] = Ms(folderStart);
            if (!AppPaths.IsPathWithinTestRoot(result.Path)) throw new IOException("收卡输出越界");
            await Visit("sorter", 10, () => NavigateTo("sorter", Fixture("SorterInput")));
            var sorter = (SorterPage)ContentFrame.Content;
            await sorter.ProbeList();
            await Visit("lut", 11);
            await ((LutSplitPage)ContentFrame.Content).ProbeLibrary();
            await Visit("home", 12);
            var file = await StorageFile.GetFileFromPathAsync(Fixture("WatermarkFixture/01-landscape.jpg"));
            var folder = await StorageFolder.GetFolderFromPathAsync(Fixture("WatermarkFixture"));
            foreach (IStorageItem item in new IStorageItem[] { file, folder })
            {
                var package = new DataPackage();
                package.SetStorageItems([item]);
                long start = Now();
                var items = await package.GetView().GetStorageItemsAsync();
                var paths = items.Select(entry => entry.Path).Where(AppPaths.IsPathWithinTestRoot).ToArray();
                if (paths.Length != 1) throw new InvalidOperationException("文件传递");
                NavigateTo("watermark", paths);
                var watermark = (WatermarkPage)ContentFrame.Content;
                Metrics[item is StorageFile ? "fileDispatch" : "folderDispatch"] = Ms(start);
                await watermark.ProbeQueue(item is StorageFile ? 1 : 100, start);
                if (item is StorageFile) await Visit("home", 13);
                else await watermark.ProbeMotion();
            }
            await Visit("home", 14);
            var themes = new List<double>();
            for (int index = 0; index < 4; index++)
            {
                ElementTheme previous = ShellRoot.ActualTheme;
                long start = Now();
                ToggleTheme();
                ShellRoot.UpdateLayout();
                if (previous == ShellRoot.ActualTheme) throw new InvalidOperationException("主题未变");
                themes.Add(Ms(start));
                await Task.Delay(250);
            }
            Metrics["theme"] = themes;
            var size = AppWindow.Size;
            var resize = new List<double>();
            for (int index = 0; index < 6; index++)
            {
                double previous = ShellRoot.ActualWidth;
                long start = Now();
                AppWindow.Resize(new(size.Width - (index % 2 == 0 ? 120 : 0), size.Height));
                await WaitFor(() => Math.Abs(previous - ShellRoot.ActualWidth) > 1, "窗口尺寸");
                ShellRoot.UpdateLayout();
                resize.Add(Ms(start));
            }
            Metrics["resize"] = resize;
            await Host.Settings.FlushAsync();
            var saves = new List<double>();
            var errors = new List<double>();
            for (int index = 0; index < 12; index++)
            {
                var settings = Host.Settings.Snapshot;
                long start = Now();
                Host.Settings.Save(settings);
                saves.Add(Ms(start));
                start = Now();
                UiErrorBlackBox.Record("PerfFixture", "Synthetic", new IOException("TestOnly"));
                errors.Add(Ms(start));
            }
            if (File.ReadAllText(Fixture("ui_error_log.txt")).Split("TestOnly").Length != 13) throw new IOException("错误日志数量");
            Metrics["save"] = saves;
            Metrics["error"] = errors;
            await ProbeWindows();
        }

        private sealed class TestWindow(MainWindow shell) : IBossKeyPlatform
        {
            public int Registration { get; private set; }
            public bool IsVisible => shell.AppWindow.IsVisible;
            public bool Register(int id, BossKeyChord chord, out int error)
            {
                Registration = id;
                error = 0;
                return true;
            }
            public bool Unregister(int id, out int error)
            {
                Registration = 0;
                error = 0;
                return true;
            }
            public bool Hide(out int error, out string detail)
            {
                shell.AppWindow.Hide();
                error = 0;
                detail = "";
                return !IsVisible;
            }
            public bool Restore(out int error, out string detail)
            {
                shell.AppWindow.Show(false);
                error = 0;
                detail = "";
                return IsVisible;
            }
        }

        private async Task ProbeWindows()
        {
            var start = Now();
            var platform = new TestWindow(this);
            var session = new BossKeySession(platform);
            session.Apply(BossKeyChord.Default);
            Metrics["bossInit"] = Ms(start);
            var samples = new List<object>();
            for (int round = 0; round < 5; round++)
            {
                start = Now();
                var dispatched = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
                DispatcherQueue.TryEnqueue(() =>
                {
                    session.Toggle(platform.Registration);
                    dispatched.TrySetResult(Ms(start));
                });
                double post = await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(4));
                await WaitFor(() => !platform.IsVisible, "窗口未隐藏");
                double hide = Ms(start);
                start = Now();
                session.Restore();
                await WaitFor(() => platform.IsVisible, "窗口未恢复");
                samples.Add(new { post, hide, restore = Ms(start) });
                await Task.Delay(120);
            }
            Metrics["windows"] = samples;
            AppWindow.Hide();
            start = Now();
            var shown = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            DispatcherQueue.TryEnqueue(() => { ShowFromTray(); shown.TrySetResult(Ms(start)); });
            Metrics["trayDispatch"] = await shown.Task.WaitAsync(TimeSpan.FromSeconds(4));
            if (!AppWindow.IsVisible) throw new InvalidOperationException("托盘恢复");
        }

        private static async Task ProbeLut()
        {
            string cube = Fixture("Media/sample.cube");
            using (var output = new StreamWriter(cube))
            {
                output.WriteLine("LUT_3D_SIZE 33");
                for (int blue = 0; blue < 33; blue++)
                    for (int green = 0; green < 33; green++)
                        for (int red = 0; red < 33; red++)
                            output.WriteLine(FormattableString.Invariant($"{1-red/32d:F6} {green/32d:F6} {blue/32d:F6}"));
            }
            var lut = CubeLut.Load(cube);
            var parse = new List<double>();
            var export = new List<double>();
            var extract = new List<double>();
            var decode = new List<double>();
            var cancel = new List<double>();
            for (int index = 0; index < 5; index++)
            {
                long start = Now();
                lut = CubeLut.Load(cube);
                parse.Add(Ms(start));
                string destination = Directory.CreateDirectory(Fixture("Export" + index)).FullName;
                var service = new LutSplitService();
                start = Now();
                var result = service.Run(new("export", cube, destination, "all"));
                export.Add(Ms(start));
                if (!result.Success || result.Outputs.Count != 4 || result.Outputs.Any(path => CubeLut.Load(path).Size != 33)) throw new IOException(result.Message);
                string aborted = Directory.CreateDirectory(Fixture("Cancel" + index)).FullName;
                long requested = 0;
                var stopped = service.Run(new("export", cube, aborted, "all"),
                    progress => { if (progress.Percent >= 5 && requested == 0) requested = Now(); }, () => requested != 0);
                cancel.Add(Ms(requested));
                if (requested == 0 || !stopped.Cancelled || Directory.EnumerateFiles(aborted).Any()) throw new IOException("取消异常");
                string png = Fixture($"Media/frame{index}.png");
                start = Now();
                bool success = LutFrameExtraction.TryExtract(Fixture("Tools/ffmpeg.exe"), Fixture("Media/video.mp4"), 1200, 3000, png, 900, out string error);
                extract.Add(Ms(start));
                if (!success || !LutFrameExtraction.IsValidPng(png)) throw new IOException(error);
                start = Now();
                var frame = await LutSplitPage.ProbeDecode(Fixture("Media/large.jpg"));
                decode.Add(Ms(start));
                GC.KeepAlive(frame);
            }
            Metrics["parse"] = parse;
            Metrics["export"] = export;
            Metrics["extract"] = extract;
            Metrics["decode"] = decode;
            Metrics["cancel"] = cancel;
            byte[] pixels = new byte[1280 * 720 * 4];
            new Random(1216).NextBytes(pixels);
            byte[]? gpu = null;
            foreach (bool accelerated in new[] { true, false })
            {
                using var engine = new GpuLutPreviewEngine(enableGpu: accelerated);
                var rendered = await engine.RenderAsync(pixels, 1280, 720, lut);
                var durations = new List<double>();
                for (int index = 0; index < 32; index++)
                {
                    long start = Now();
                    rendered = await engine.RenderAsync(pixels, 1280, 720, lut);
                    durations.Add(Ms(start));
                }
                if (accelerated && engine.GpuFrameCount != 33) throw new IOException(engine.DisplayBackend);
                if (accelerated) gpu = rendered;
                else if (gpu!.Zip(rendered).Any(pair => Math.Abs(pair.First - pair.Second) > 1)) throw new IOException("GPU 输出不一致");
                Metrics[accelerated ? "gpu" : "cpu"] = new { durations, engine.DisplayBackend, engine.GpuFrameCount, engine.CpuFrameCount };
            }
        }

        private async void RunDesktopProbe()
        {
            string? mode = Environment.GetEnvironmentVariable("MT_BENCH_MODE");
            if (!AppPaths.IsTestIsolationEnabled || mode is not ("cold" or "warm" or "ui" or "lut" or "shots" or "scroll")) return;
            try
            {
                if (Stopwatch.Frequency != 10000000) throw new InvalidOperationException("QPC 频率");
                long start = long.Parse(Environment.GetEnvironmentVariable("MT_BENCH_START")!);
                await WaitFor(() => ContentFrame.Content is Page { IsLoaded: true } && TopHomeNav.IsEnabled, "首次加载");
                Metrics["startup"] = Ms(start);
                Metrics["motion"] = StudioMotion.Enabled;
                await Task.Delay(1400);
                if (mode == "ui") await ExerciseShell();
                else if (mode == "scroll")
                {
                    await Visit("sorter", 1, () => NavigateTo("sorter", Fixture("SorterInput")));
                    await ((SorterPage)ContentFrame.Content).ProbeList();
                }
                else if (mode == "lut") await Task.Run(ProbeLut);
                else if (mode == "shots")
                {
                    foreach (string page in _benchPages)
                    {
                        if (!NavigateTo(page)) throw new InvalidOperationException(page);
                        await Task.Delay(650);
                        if (_currentPage != page || ContentFrame.Content is not Page { IsLoaded: true }) throw new InvalidOperationException(page);
                        await Snapshot(page);
                    }
                }
                else
                {
                    using var process = Process.GetCurrentProcess();
                    var cpu = process.TotalProcessorTime;
                    long began = Now();
                    await Task.Delay(5000);
                    process.Refresh();
                    Metrics["idleCorePercent"] = (process.TotalProcessorTime - cpu).TotalMilliseconds * 100 / Ms(began);
                    Metrics["workingSet"] = process.WorkingSet64;
                }
            }
            catch (Exception error) { Metrics["failure"] = error.ToString(); }
            finally
            {
                File.WriteAllText(Fixture(mode + ".json"), JsonSerializer.Serialize(Metrics));
                File.WriteAllText(Fixture(mode + ".exit"), Now().ToString());
                CloseForExit();
            }
        }
    }
}

namespace MediaTools.WinUI.Pages
{
    public sealed partial class HomePage
    {
        internal void OpenIngest() => OnNavigate(IngestTile, new RoutedEventArgs());

        internal async Task ProbeHome()
        {
            await WaitFor(() => !_refreshing, "概览刷新");
            _lastDraftRead = DateTime.MinValue;
            long start = Now();
            await RefreshAsync();
            Metrics["homeRefresh"] = Ms(start);
            if (_drafts.Length != 12) throw new IOException("概览草稿数量 " + _drafts.Length);
            start = Now();
            DrawDraft();
            UpdateLayout();
            Metrics["drawDraft"] = Ms(start);
        }
    }

    public sealed partial class IngestPage
    {
        internal string ProbeDestination => Path.GetDirectoryName(_session!.Files.First().Destination)!;
        internal async Task ProbeCopy()
        {
            var ticks = new List<double>();
            var gaps = new List<double>();
            long start = Now();
            void CountTick(object? sender, object args) => ticks.Add(Ms(start));
            _timer.Tick += CountTick;
            try
            {
                OnStart(StartButton, new RoutedEventArgs());
                Metrics["copyDispatch"] = Ms(start);
                while (IsBusy && Ms(start) < 60000)
                {
                    long pulse = Now();
                    await Task.Delay(16);
                    gaps.Add(Ms(pulse));
                }
                if (IsBusy || _session is not { AllCopied: true } || _session.Files.Count() != 320) throw new IOException("未完成 320 项收卡 " + StatusText.Text);
                Metrics["copy"] = new { ticks, gaps, elapsed = Ms(start), count = _session.Files.Count() };
            }
            finally { _timer.Tick -= CountTick; }
        }
    }

    public sealed partial class SorterPage
    {
        private static ScrollViewer? ScrollHost(DependencyObject root)
        {
            if (root is ScrollViewer scroll) return scroll;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
                if (ScrollHost(VisualTreeHelper.GetChild(root, index)) is { } child) return child;
            return null;
        }

        internal async Task ProbeList()
        {
            await ScanAsync();
            Metrics["retainedPreview"] = _scanPreview.Count;
            if (ScanGroups.Items.Count != 1000) throw new IOException("扫描 " + ScanStateText.Text);
            var groups = ScanGroups.ItemsSource;
            ScanGroups.ItemsSource = null;
            UpdateLayout();
            ScanResultsPanel.Visibility = Visibility.Visible;
            long start = Now();
            ScanGroups.ItemsSource = groups;
            UpdateLayout();
            Metrics["list"] = Ms(start);
            await Task.Delay(300);
            var host = ScrollHost(ScanGroups) ?? throw new IOException("未找到滚动区");
            const double scrollDistance = 630;
            if (host.ScrollableHeight < scrollDistance || ScanGroups.Items.Count != 1000) throw new IOException("千行列表");
            Metrics["scrollListItems"] = ScanGroups.Items.Count;
            host.ChangeView(null, 0, null, true);
            await Task.Delay(150);
            double startOffset = host.VerticalOffset;
            var scrollSamples = await SampleFrames(64, index =>
            {
                if (index % 2 == 0) host.ChangeView(null, (index / 2) * (scrollDistance / 32), null, true);
            }, 15000);
            Metrics["scroll"] = scrollSamples;
            Metrics["scrollSampleCount"] = scrollSamples.Length;
            Metrics["scrollStartOffset"] = startOffset;
            Metrics["scrollRequestedDistance"] = scrollDistance;
            await Task.Delay(150);
            Metrics["scrollOffset"] = host.VerticalOffset;
            if (scrollSamples.Length != 64 || Math.Abs((host.VerticalOffset - startOffset) - scrollDistance) > 1)
                throw new IOException("等位移滚动探针");
        }
    }

    public sealed partial class LutSplitPage
    {
        internal static async Task<object> ProbeDecode(string path) => await DecodeImageAsync(path, 0, CancellationToken.None);
        internal async Task ProbeLibrary()
        {
            _lutLibraryFolder = Fixture("Library");
            long start = Now();
            if (!await RefreshSiblingCubesAsync(string.Empty) || _siblingCubes.Count != 600) throw new IOException("LUT 库 " + _siblingCubes.Count);
            Metrics["library"] = Ms(start);
            var timings = new List<double>();
            for (int index = 0; index < 8; index++)
            {
                _lutSortMode = 1 + index % 2;
                start = Now();
                ApplyLutSearchFilter();
                timings.Add(Ms(start));
                if (_visibleSwitchItems.Count < 600 || !_visibleSwitchItems[0].IsFavorite) throw new IOException("收藏排序");
            }
            Metrics["favorite"] = timings;
        }
    }

    public sealed partial class WatermarkPage
    {
        internal async Task ProbeQueue(int expected, long start)
        {
            await WaitFor(() => _rows.Count == expected && Photo.Source != null, "预览 " + expected);
            UpdateLayout();
            Metrics["preview" + expected] = Ms(start);
            await WaitFor(() => !_busy, "入队 " + expected);
            Metrics["queue" + expected] = Ms(start);
        }

        internal async Task ProbeMotion()
        {
            var center = new Point(Viewport.ActualWidth / 2, Viewport.ActualHeight / 2);
            ZoomAt(center, center, 2.5);
            await Task.Delay(150);
            Metrics["zoom"] = await SampleFrames(60, index => ZoomAt(new Point(CanvasView.Width / 2, CanvasView.Height / 2), center, index % 2 == 0 ? 0.95 : 1 / 0.95));
            var offset = new Point(Viewport.HorizontalOffset, Viewport.VerticalOffset);
            Metrics["pan"] = await SampleFrames(60, index => PanPhoto(offset, center, new Point(center.X - index * 2, center.Y - index)));
            await Task.Delay(100);
            Metrics["panPixels"] = Viewport.HorizontalOffset - offset.X;
            if (Math.Abs(Viewport.HorizontalOffset - offset.X) <= 1) throw new IOException("未平移");
        }
    }
}
