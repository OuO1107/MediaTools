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
    private LutBufferPool? _cachedFramePool;
    private bool _lastRenderedWithSlog3Base;

    private void ReleaseCachedFrame()
    {
        if (_cachedFrame is not null && _cachedFramePool is not null)
            _cachedFramePool.Return(_cachedFrame.Rgba);
        _cachedFrame = null;
        _cachedFramePool = null;
    }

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

    private async Task PresentFrameAsync(LutVideoFrame frame, LutPreviewSettings settings, CancellationToken token, LutBufferPool? framePool = null)
    {
        token.ThrowIfCancellationRequested();
        if (!_active || Shutdown.IsCancellationRequested)
        {
            if (framePool is not null && !ReferenceEquals(_cachedFrame, frame)) framePool.Return(frame.Rgba);
            return;
        }
        var clock = Stopwatch.StartNew();
        var renderer = _frameRenderer ??= new LutFrameRenderer(Shutdown, message => MediaTools.Core.Logging.AppLog.Warn("LUT.GPU", message));
        bool applySlog3Base = _slog3BaseEnabled && !IsBuiltInSlog3Active;
        CubeLut? baseLut = applySlog3Base ? BuiltInLuts.Get(BuiltInLuts.Slog3ToRec709Id) : null;
        LutRenderedFrame? rendered = null;
        try
        {
            rendered = await renderer.RenderAsync(frame, _lutReady ? _cachedCube : null, settings,
                _settings.Snapshot.GpuAccelerationEnabled, token, baseLut, poolOutput: true);
            token.ThrowIfCancellationRequested();
            if (!_active || renderer != _frameRenderer)
            {
                if (framePool is not null && !ReferenceEquals(_cachedFrame, frame)) framePool.Return(frame.Rgba);
                return;
            }
            // 两侧来自同一帧。只在 UI 线程提交已完成的像素，不在此处等待 GPU、解码或逐点转换。
            bool frameChanged = !ReferenceEquals(_cachedFrame, frame) || OriginalImage.Source is null;
            // 当开启 S-Log3 前置还原且加载了创意 LUT 时，OriginalBgra 可能是还原后的基线，必须同步刷新左侧图。
            if (frameChanged || applySlog3Base || _lastRenderedWithSlog3Base)
                PublishPixels(OriginalImage, rendered.OriginalBgra, frame.Width, frame.Height);
            _lastRenderedWithSlog3Base = applySlog3Base;
            if (rendered.PreviewBgra is byte[] preview) PublishPixels(ResultImage, preview, frame.Width, frame.Height);
            else ResultImage.Source = null;

            OriginalSideImage.Source = OriginalImage.Source;
            ResultSideImage.Source = ResultImage.Source;
            if (!ReferenceEquals(_cachedFrame, frame))
            {
                if (_cachedFrame is not null && _cachedFramePool is not null)
                    _cachedFramePool.Return(_cachedFrame.Rgba);
                _cachedFrame = frame;
                _cachedFramePool = framePool;
            }
            UpdateDeltaScope(rendered.OriginalBgra, rendered.PreviewBgra);
            if (frameChanged) ApplyZoomMode();
            UpdateWipe();
            // 按实际链路区分输入解码（FFmpeg 软解 / 图片解码）与 D3D11-GPU LUT 后处理，不显示显卡型号。
            string decodeLabel = _videoPath.Length > 0 ? "FFmpeg 解码" : "图片解码";
            string displayLabel = rendered.Backend == "原图"
                ? (_videoPath.Length > 0 ? $"{decodeLabel} · 原帧" : "原图")
                : rendered.Backend == "CPU 回退"
                    ? $"{decodeLabel} · CPU 回退"
                    : $"{decodeLabel} · {rendered.Backend} LUT";
            RenderMsText.Text = $"{displayLabel} · {clock.ElapsedMilliseconds}ms";
            Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(RenderMsText,
                renderer.LastFallbackReason is string reason
                    ? $"解码：{decodeLabel}；LUT 后处理：CPU 回退（{reason}）"
                    : $"解码：{decodeLabel}；LUT 后处理：{rendered.Backend}");
        }
        catch
        {
            if (framePool is not null && !ReferenceEquals(_cachedFrame, frame)) framePool.Return(frame.Rgba);
            throw;
        }
        finally
        {
            renderer.ReturnFrameBuffers(rendered);
        }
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
