#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Lut;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace MediaTools.WinUI.Pages;

public sealed partial class LutSplitPage
{
    private LutFrameRenderer? _frameRenderer;
    private CubeLut? _cachedCube;
    private LutVideoFrame? _cachedFrame;

    private static async Task<LutVideoFrame> DecodeImageAsync(string path, long position, CancellationToken token)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        token.ThrowIfCancellationRequested();
        double scale = Math.Min(1, (double)LutFrameExtraction.DefaultMaxWidth / Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight));
        uint width = Math.Max(1, (uint)Math.Round(decoder.OrientedPixelWidth * scale));
        uint height = Math.Max(1, (uint)Math.Round(decoder.OrientedPixelHeight * scale));
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = width, ScaledHeight = height },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        token.ThrowIfCancellationRequested();
        return new LutVideoFrame(pixels.DetachPixelData(), (int)width, (int)height, position);
    }

    private LutPreviewSettings _playbackSettings;
    private LutPreviewSettings CurrentSettings() => new(Mode, (int)Math.Round(ColorSlider.Value),
        (int)Math.Round(LightSlider.Value), (int)Math.Round(ProtectSlider.Value), SlogBox.IsOn);

    private async Task PresentFrameAsync(LutVideoFrame frame, LutPreviewSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_active || Shutdown.IsCancellationRequested) return;
        var clock = Stopwatch.StartNew();
        var renderer = _frameRenderer ??= new LutFrameRenderer(Shutdown);
        var rendered = await renderer.RenderAsync(frame, _lutReady ? _cachedCube : null, settings,
            _settings.Snapshot.GpuAccelerationEnabled, token);
        token.ThrowIfCancellationRequested();
        if (!_active || renderer != _frameRenderer) return;
        // 两侧来自同一帧。只在 UI 线程提交已完成的像素，不在此处等待 GPU、解码或逐点转换。
        if (!ReferenceEquals(_cachedFrame, frame) || OriginalImage.Source is null)
            PublishPixels(OriginalImage, rendered.OriginalBgra, frame.Width, frame.Height);
        if (rendered.PreviewBgra is byte[] preview) PublishPixels(ResultImage, preview, frame.Width, frame.Height);
        else ResultImage.Source = null;
        _cachedFrame = frame;
        RenderMsText.Text = $"{rendered.Backend} · {clock.ElapsedMilliseconds}ms";
    }

    private static void PublishPixels(Image target, byte[] pixels, int width, int height)
    {
        var bitmap = target.Source as WriteableBitmap;
        if (bitmap is null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            bitmap = new WriteableBitmap(width, height);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels);
        bitmap.Invalidate();
        if (!ReferenceEquals(target.Source, bitmap)) target.Source = bitmap;
    }
}
