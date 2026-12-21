#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Content;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MediaTools.WinUI;

internal sealed class RenderPipelineDiagnostics : IDisposable
{
    private readonly FrameworkElement _root;
    private readonly Frame _frame;
    private readonly nint _hwnd;
    private readonly bool _probe;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private long _frames;
    private int _samples;
    private bool _disposed, _capturing;
    private DateTime _lastRequest;
    private readonly bool _snapshots;

    internal static RenderPipelineDiagnostics? TryStart(Window window, FrameworkElement root, Frame frame)
    {
        string? mode = Environment.GetEnvironmentVariable("MEDIATOOLS_RENDER_DIAGNOSTICS");
        bool snapshots = mode == "isolated-snapshots" && MediaTools.Core.AppPaths.IsTestIsolationEnabled;
        if (!snapshots && mode is not ("passive" or "probe")) return null;
        try { return new(window, root, frame, mode == "probe", snapshots); }
        catch (Exception error) { StartupTrace.Failure("RenderDiag.Start.failed", error); return null; }
    }

    private RenderPipelineDiagnostics(Window window, FrameworkElement root, Frame frame, bool probe, bool snapshots)
    {
        _root = root;
        _frame = frame;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _probe = probe;
        _snapshots = snapshots;
        if (snapshots) _timer.Interval = TimeSpan.FromMilliseconds(200);
        Log("Start", $"mode={(probe ? "probe" : "passive")} qpcFrequency={Stopwatch.Frequency} appWindowId={window.AppWindow.Id.Value}");
        _timer.Tick += OnTick;
        CompositionTarget.Rendering += OnRendering;
        _timer.Start();
        Sample();
    }

    private void OnRendering(object? sender, object args) => _frames++;

    private void OnTick(object? sender, object args)
    {
        if (_snapshots)
        {
            if (!_capturing) _ = CaptureIsolatedAsync();
            return;
        }
        Sample();
        if (_probe && _samples == 6) Log("Commit.skipped", "C4单因素诊断：本包probe仅执行离屏渲染，不请求合成提交");
        if (_probe && _samples == 11)
        {
            _ = ProbeBitmapAsync();
        }
        if (_samples >= 31) Dispose();
    }

    private void Sample()
    {
        _samples++;
        Read("Sample", () => $"sample={_samples} elapsedMs={_elapsed.ElapsedMilliseconds} renderingCallbacks={_frames}");
        Read("Root", () => Describe(_root));
        Read("Frame", () => Describe(_frame));
        Read("Page", () => _frame.Content is FrameworkElement page ? Describe(page) : "missing");
        Read("XamlRoot", () => _root.XamlRoot is { } root
            ? FormattableString.Invariant($"size={root.Size} scale={root.RasterizationScale} hostVisible={root.IsHostVisible} content={root.Content?.GetType().Name} appWindowId={root.ContentIslandEnvironment.AppWindowId.Value}")
            : "missing");
        Read("Islands", () =>
        {
            var islands = ContentIsland.FindAllForCurrentThread();
            var states = new List<string>();
            foreach (var island in islands)
                states.Add(FormattableString.Invariant($"id={island.Id} appWindowId={island.Environment.AppWindowId.Value} connected={island.IsConnected} closed={island.IsClosed} islandVisible={island.IsIslandVisible} siteVisible={island.IsSiteVisible} size={island.ActualSize} scale={island.RasterizationScale}"));
            return $"count={islands.Length} " + string.Join(" | ", states);
        });
        Read("RootVisual", () => DescribeVisual(ElementCompositionPreview.GetElementVisual(_root)));
        Read("FrameVisual", () => DescribeVisual(ElementCompositionPreview.GetElementVisual(_frame)));
        if (_samples == 1 || _samples % 5 == 0) Read("Tree", DescribeTree);
    }

    private static string Describe(FrameworkElement element) => FormattableString.Invariant(
        $"type={element.GetType().Name} name={element.Name} loaded={element.IsLoaded} size={element.ActualWidth}x{element.ActualHeight} visibility={element.Visibility} opacity={element.Opacity} hitTest={element.IsHitTestVisible}");

    private static string DescribeVisual(Visual visual)
    {
        var states = new List<string>();
        Visual? current = visual;
        for (int depth = 0; current is not null && depth < 16; depth++, current = current.Parent)
            states.Add(FormattableString.Invariant($"depth={depth} type={current.GetType().Name} size={current.Size} offset={current.Offset} opacity={current.Opacity} visible={current.IsVisible} clip={current.Clip?.GetType().Name ?? "none"} transform={current.TransformMatrix}"));
        return string.Join(" | ", states);
    }

    private string DescribeTree()
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(_root);
        int nodes = 0, loaded = 0, nonzero = 0, text = 0;
        while (pending.Count > 0 && nodes < 4096)
        {
            var current = pending.Pop();
            nodes++;
            if (current is FrameworkElement element)
            {
                if (element.IsLoaded) loaded++;
                if (element.ActualWidth > 0 && element.ActualHeight > 0) nonzero++;
            }
            if (current is TextBlock block && block.Text.Length > 0) text++;
            for (int child = 0; child < VisualTreeHelper.GetChildrenCount(current); child++)
                pending.Push(VisualTreeHelper.GetChild(current, child));
        }
        return $"nodes={nodes} loaded={loaded} nonzeroLayout={nonzero} nonemptyTextBlocks={text} capped={pending.Count > 0}";
    }

    // 私有桌面下 PrintWindow 可能一直是首帧。只在显式隔离诊断模式响应固定文件请求。
    private async Task CaptureIsolatedAsync()
    {
        string request = Path.Combine(MediaTools.Core.AppPaths.TestRoot, "snapshot.request");
        if (!File.Exists(request) || !MediaTools.Core.AppPaths.IsPathWithinTestRoot(request)) return;
        _capturing = true;
        try
        {
            DateTime created = File.GetLastWriteTimeUtc(request);
            if (_lastRequest == created) return;
            _lastRequest = created;
            string reqText = File.ReadAllText(request).Trim();
            UIElement targetElement = _root;
            if (reqText.StartsWith("popup:", StringComparison.OrdinalIgnoreCase) && _root.XamlRoot is not null)
            {
                var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(_root.XamlRoot);
                UIElement? dialogElement = null;
                UIElement? fallbackElement = null;
                for (int i = popups.Count - 1; i >= 0; i--)
                {
                    if (popups[i].Child is not FrameworkElement child || child.ActualWidth <= 0 || child.ActualHeight <= 0) continue;
                    fallbackElement ??= child;
                    if (FindContentDialog(child) is { } dialog)
                    {
                        dialogElement = dialog;
                        break;
                    }
                }
                if (dialogElement is not null || fallbackElement is not null)
                    targetElement = dialogElement ?? fallbackElement!;
            }
            string path = Path.Combine(MediaTools.Core.AppPaths.TestRoot, $"snapshot-{Guid.NewGuid():N}.png");
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(targetElement);
            var pixels = await bitmap.GetPixelsAsync();
            var data = new byte[pixels.Length];
            using (var reader = DataReader.FromBuffer(pixels)) reader.ReadBytes(data);
            if (_disposed || !MediaTools.Core.AppPaths.IsPathWithinTestRoot(path)) return;
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using var output = file.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, data);
            await encoder.FlushAsync();
        }
        catch (Exception error) { Failure("IsolatedSnapshot", error); }
        finally { _capturing = false; }
    }

    private static ContentDialog? FindContentDialog(DependencyObject root)
    {
        if (root is ContentDialog dialog) return dialog;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            if (FindContentDialog(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        }
        return null;
    }

    private async Task ProbeBitmapAsync()
    {
        Log("Bitmap.begin", "C4单因素诊断：只执行RenderTargetBitmap.RenderAsync，不读取或编码像素");
        try
        {
            var bitmap = new RenderTargetBitmap();
            Task action = bitmap.RenderAsync(_root).AsTask();
            if (await Task.WhenAny(action, Task.Delay(5000)) != action) Log("Bitmap.timeout", "5秒尚未完成；继续观察迟到结果");
            await action;
            Log("Bitmap.completed", $"HRESULT=0x00000000 width={bitmap.PixelWidth} height={bitmap.PixelHeight}; pixels-not-read");
        }
        catch (Exception error) { Failure("Bitmap.failed", error); }
    }

    private void Read(string stage, Func<string> read)
    {
        try { Log(stage, read()); }
        catch (Exception error) { Failure(stage + ".failed", error); }
    }

    private void Log(string stage, string detail) => StartupTrace.Mark($"RenderDiag.{stage} hwnd=0x{_hwnd:X} qpc={Stopwatch.GetTimestamp()} {detail}");
    private void Failure(string stage, Exception error) => StartupTrace.Failure($"RenderDiag.{stage} hwnd=0x{_hwnd:X} qpc={Stopwatch.GetTimestamp()}", error);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        CompositionTarget.Rendering -= OnRendering;
        Log("Stop", $"elapsedMs={_elapsed.ElapsedMilliseconds} samples={_samples} renderingCallbacks={_frames}");
    }
}
