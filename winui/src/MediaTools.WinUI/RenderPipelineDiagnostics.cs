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
    private bool _disposed;

    internal static RenderPipelineDiagnostics? TryStart(Window window, FrameworkElement root, Frame frame)
    {
        string? mode = Environment.GetEnvironmentVariable("MEDIATOOLS_RENDER_DIAGNOSTICS");
        if (mode is not ("passive" or "probe")) return null;
        try { return new(window, root, frame, mode == "probe"); }
        catch (Exception error) { StartupTrace.Failure("RenderDiag.Start.failed", error); return null; }
    }

    private RenderPipelineDiagnostics(Window window, FrameworkElement root, Frame frame, bool probe)
    {
        _root = root;
        _frame = frame;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        _probe = probe;
        Log("Start", $"mode={(probe ? "probe" : "passive")} qpcFrequency={Stopwatch.Frequency} appWindowId={window.AppWindow.Id.Value}");
        _timer.Tick += OnTick;
        CompositionTarget.Rendering += OnRendering;
        _timer.Start();
        Sample();
    }

    private void OnRendering(object? sender, object args) => _frames++;

    private void OnTick(object? sender, object args)
    {
        Sample();
        if (_probe && _samples == 6) _ = ProbeCommitAsync();
        if (_probe && _samples == 11) _ = ProbeBitmapAsync();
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

    private async Task ProbeCommitAsync()
    {
        Log("Commit.begin", "主动探针；完成不等于屏幕呈现");
        try
        {
            Task action = ElementCompositionPreview.GetElementVisual(_root).Compositor.RequestCommitAsync().AsTask();
            if (await Task.WhenAny(action, Task.Delay(5000)) != action) Log("Commit.timeout", "5秒尚未完成；不取消底层提交，继续观察迟到结果");
            await action;
            Log("Commit.completed", "HRESULT=0x00000000；仅表示请求完成，须关联ETW");
        }
        catch (Exception error) { Failure("Commit.failed", error); }
    }

    private async Task ProbeBitmapAsync()
    {
        Log("Bitmap.begin", "主动离屏探针；不是桌面截图");
        try
        {
            string? directory = Environment.GetEnvironmentVariable("MEDIATOOLS_DIAGNOSTICS_DIRECTORY");
            if (string.IsNullOrWhiteSpace(directory)) { Log("Bitmap.skipped", "缺少显式诊断目录"); return; }
            var bitmap = new RenderTargetBitmap();
            Task action = bitmap.RenderAsync(_root).AsTask();
            if (await Task.WhenAny(action, Task.Delay(5000)) != action) Log("Bitmap.timeout", "5秒尚未完成；继续观察迟到结果");
            await action;
            var pixels = await bitmap.GetPixelsAsync();
            byte[] bytes = new byte[pixels.Length];
            using (var reader = DataReader.FromBuffer(pixels)) reader.ReadBytes(bytes);
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
            await encoder.FlushAsync();
            stream.Seek(0);
            using var pngReader = new DataReader(stream.GetInputStreamAt(0));
            await pngReader.LoadAsync((uint)stream.Size);
            byte[] png = new byte[stream.Size];
            pngReader.ReadBytes(png);
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"xaml-offscreen-p{Environment.ProcessId}.png");
            await File.WriteAllBytesAsync(path, png);
            Log("Bitmap.completed", $"HRESULT=0x00000000 width={bitmap.PixelWidth} height={bitmap.PixelHeight} bytes={bytes.Length} path={path}");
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
