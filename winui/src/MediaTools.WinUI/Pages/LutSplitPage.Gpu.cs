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
    // 缓存帧 owner 仅保存在单槽 _frameCache 中；后台 loan 经由槽/交付复合体借出。
    // 只有最后一个后台 loan 也释放后，LutFrameLease 才会真正 Return 到池，避免后台仍读取帧时被复用。
    private readonly LutFrameCacheSlot _frameCache = new();
    private LutFrameLease? _cachedFrameLease => _frameCache.Owner;
    private LutVideoFrame? _cachedFrame => _cachedFrameLease?.Frame;
    private bool _lastRenderedWithSlog3Base;
    private long _lastPlaybackTelemetryTick;
    private string _lastRenderDisplayLabel = string.Empty;
    private string? _lastRenderTooltip;

    /// <summary>清空缓存槽并释放其 owner 引用一次；若后台仍持有 loan，池会等到最后一个 loan 释放后才真正 Return。</summary>
    private void ReleaseCachedFrame()
    {
        var lease = _frameCache.Take();
        lease?.Release();
        if (lease?.Pool is { } pool)
            MediaTools.Core.Logging.AppLog.Info("LUT.Ownership", $"cache-release leaseReturned={lease.IsReturned} refs={lease.ReferenceCount} rent={pool.RentCount} return={pool.ReturnCount} outstanding={pool.OutstandingCount} duplicate={pool.DuplicateReturnCount}");
    }

    private static async Task<LutVideoFrame> DecodeImageAsync(string path, long position, CancellationToken token,
        double viewportWidthPx = 1920, double viewportHeightPx = 1080)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        token.ThrowIfCancellationRequested();
        int sourceWidth = decoder.OrientedPixelWidth > int.MaxValue ? int.MaxValue : (int)decoder.OrientedPixelWidth;
        int sourceHeight = decoder.OrientedPixelHeight > int.MaxValue ? int.MaxValue : (int)decoder.OrientedPixelHeight;
        LutPreviewDimensions target = LutPreviewSizing.Resolve(sourceWidth, sourceHeight, viewportWidthPx, viewportHeightPx);
        uint width = (uint)target.Width;
        uint height = (uint)target.Height;
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = width, ScaledHeight = height },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        token.ThrowIfCancellationRequested();
        return new LutVideoFrame(pixels.DetachPixelData(), (int)width, (int)height, position);
    }

    private LutPreviewSettings _playbackSettings;
    private LutPreviewSettings CurrentSettings() => new(Mode, (int)Math.Round(ColorSlider.Value),
        (int)Math.Round(LightSlider.Value), (int)Math.Round(ProtectSlider.Value), SlogBox.IsOn);

    /// <summary>
    /// 消费传入 <see cref="LutFrameDelivery"/> 的全部所有权：进入后由本方法独占，并在 finally 中恰好 Complete 一次。
    /// 唯一转移点：UI Action 成功发布像素后调用 delivery.TransferToCache(_frameCache)，把初始引用交给缓存槽；
    /// 此前任何取消/inactive/渲染异常/dispatcher 拒绝或取消/dispatcher 等待中 cancel 都未转移，由 Complete
    /// 释放初始引用（最后一个后台 loan 释放后池才真正 Return）。调用方在交出 delivery 后不得再触及帧缓冲。
    /// </summary>
    private async Task PresentFrameAsync(LutFrameDelivery delivery, LutPreviewSettings settings, CancellationToken token)
    {
        var lease = delivery.Lease;
        var frame = lease.Frame;
        LutRenderedFrame? rendered = null;
        LutFrameRenderer? renderer = null;
        try
        {
            if (token.IsCancellationRequested || !_active || Shutdown.IsCancellationRequested) return;
            var queue = DispatcherQueue;
            var clockForUi = Stopwatch.StartNew();
            using (var loan = delivery.AcquireLoan())
            {
                renderer = _frameRenderer ??= new LutFrameRenderer(Shutdown, message => MediaTools.Core.Logging.AppLog.Warn("LUT.GPU", message));
                bool applySlog3Base = _slog3BaseEnabled && !IsBuiltInSlog3Active;
                CubeLut? baseLut = applySlog3Base ? BuiltInLuts.Get(BuiltInLuts.Slog3ToRec709Id) : null;
                rendered = await renderer.RenderAsync(frame, _lutReady ? _cachedCube : null, settings,
                    _settings.Snapshot.GpuAccelerationEnabled, token, baseLut, poolOutput: true).ConfigureAwait(false);
                if (token.IsCancellationRequested || !_active || Shutdown.IsCancellationRequested || renderer != _frameRenderer) return;
                var renderedFrame = rendered;
                var rendererForUi = renderer;
                var deliveryForUi = delivery;
                await LutUiDispatch.DispatchAsync(action => queue.TryEnqueue(() => action()), () =>
                {
                    if (!_active || token.IsCancellationRequested || Shutdown.IsCancellationRequested || rendererForUi != _frameRenderer) return;
                    bool frameChanged = !ReferenceEquals(_cachedFrame, frame) || OriginalImage.Source is null;
                    if (frameChanged || applySlog3Base || _lastRenderedWithSlog3Base)
                        PublishPixels(OriginalImage, renderedFrame.OriginalBgra, frame.Width, frame.Height);
                    _lastRenderedWithSlog3Base = applySlog3Base;
                    if (renderedFrame.PreviewBgra is byte[] preview) PublishPixels(ResultImage, preview, frame.Width, frame.Height);
                    else ResultImage.Source = null;
                    OriginalSideImage.Source = OriginalImage.Source;
                    ResultSideImage.Source = ResultImage.Source;
                    if (frameChanged) ApplyZoomMode();
                    UpdateWipe();
                    _cachedFrameViaMpv = _playing && _previewBackend == "mpv";
                    string decodeLabel = DecodeLabel(_cachedFrameViaMpv);
                    string displayLabel = renderedFrame.Backend == "原图"
                        ? (_videoPath.Length > 0 ? $"{decodeLabel} · 原帧" : "原图")
                        : renderedFrame.Backend == "CPU 回退"
                            ? $"{decodeLabel} · CPU 回退"
                            : $"{decodeLabel} · {renderedFrame.Backend} LUT";
                    long nowTick = Environment.TickCount64;
                    bool labelChanged = !string.Equals(_lastRenderDisplayLabel, displayLabel, StringComparison.Ordinal);
                    bool refreshTelemetry = !_playing || labelChanged || nowTick - _lastPlaybackTelemetryTick >= 100;
                    if (refreshTelemetry)
                    {
                        _lastPlaybackTelemetryTick = nowTick;
                        _lastRenderDisplayLabel = displayLabel;
                        UpdateDeltaScope(renderedFrame.OriginalBgra, renderedFrame.PreviewBgra);
                        RenderMsText.Text = $"{displayLabel} · {clockForUi.ElapsedMilliseconds}ms";
                    }
                    string tooltip = rendererForUi.LastFallbackReason is string reason
                        ? $"解码：{decodeLabel}；LUT 后处理：CPU 回退（{reason}）"
                        : $"解码：{decodeLabel}；LUT 后处理：{renderedFrame.Backend}";
                    if (!string.Equals(_lastRenderTooltip, tooltip, StringComparison.Ordinal))
                    {
                        _lastRenderTooltip = tooltip;
                        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(RenderMsText, tooltip);
                    }
                    // 像素已全部发布成功，最后一步才原子转移缓存 owner；旧缓存 owner 在槽外释放一次。
                    var oldLease = deliveryForUi.TransferToCache(_frameCache);
                    if (oldLease is not null && !ReferenceEquals(oldLease, lease)) oldLease.Release();
                    if (ReferenceEquals(oldLease, lease)) throw new InvalidOperationException("帧交付转移返回了自身旧 owner。");
                }, token).ConfigureAwait(false);
            }
        }
        finally
        {
            if (renderer is not null) renderer.ReturnFrameBuffers(rendered);
            // 若未走到 TransferToCache，此处恰好释放初始引用；若已转移，Complete 只闭合状态，不释放缓存 owner。
            delivery.Complete();
        }
    }

    /// <summary>
    /// 复用已缓存帧做设置预览：只通过缓存槽原子借 loan，不取得/释放缓存 owner。
    /// LeaveStudioPage 提前 ReleaseCachedFrame 时，后台渲染仍持有 loan，池不会提前把该 RGBA 借给其他消费者；
    /// 若槽已被替换/清空，AcquireLoan 返回 null，不再触碰旧帧。
    /// </summary>
    private async Task PresentCachedFrameAsync(LutPreviewSettings settings, CancellationToken token)
    {
        var lease = _frameCache.Owner;
        if (lease is null) return;
        var frame = lease.Frame;
        LutRenderedFrame? rendered = null;
        LutFrameRenderer? renderer = null;
        try
        {
            if (token.IsCancellationRequested || !_active || Shutdown.IsCancellationRequested) return;
            var queue = DispatcherQueue;
            var clockForUi = Stopwatch.StartNew();
            // 槽内验证 owner 身份与加引用在同一把锁内完成，与 ReleaseCachedFrame 的 Take 互斥；
            // Take 若先发生，这里返回 null，绝不借出已归还缓冲。loan 覆盖全部后台渲染与 UI 发布读取。
            using (var loan = _frameCache.AcquireLoan(lease))
            {
                if (loan is null) return;
                renderer = _frameRenderer ??= new LutFrameRenderer(Shutdown, message => MediaTools.Core.Logging.AppLog.Warn("LUT.GPU", message));
                bool applySlog3Base = _slog3BaseEnabled && !IsBuiltInSlog3Active;
                CubeLut? baseLut = applySlog3Base ? BuiltInLuts.Get(BuiltInLuts.Slog3ToRec709Id) : null;
                rendered = await renderer.RenderAsync(frame, _lutReady ? _cachedCube : null, settings,
                    _settings.Snapshot.GpuAccelerationEnabled, token, baseLut, poolOutput: true).ConfigureAwait(false);
                if (token.IsCancellationRequested || !_active || Shutdown.IsCancellationRequested
                    || !_frameCache.IsOwner(lease) || renderer != _frameRenderer) return;
                var renderedFrame = rendered;
                var rendererForUi = renderer;
                var leaseForUi = lease;
                await LutUiDispatch.DispatchAsync(action => queue.TryEnqueue(() => action()), () =>
                {
                    if (!_active || token.IsCancellationRequested || Shutdown.IsCancellationRequested
                        || !_frameCache.IsOwner(leaseForUi) || rendererForUi != _frameRenderer) return;
                    bool frameChanged = !ReferenceEquals(_cachedFrame, frame) || OriginalImage.Source is null;
                    if (frameChanged || applySlog3Base || _lastRenderedWithSlog3Base)
                        PublishPixels(OriginalImage, renderedFrame.OriginalBgra, frame.Width, frame.Height);
                    _lastRenderedWithSlog3Base = applySlog3Base;
                    if (renderedFrame.PreviewBgra is byte[] preview) PublishPixels(ResultImage, preview, frame.Width, frame.Height);
                    else ResultImage.Source = null;
                    OriginalSideImage.Source = OriginalImage.Source;
                    ResultSideImage.Source = ResultImage.Source;
                    UpdateDeltaScope(renderedFrame.OriginalBgra, renderedFrame.PreviewBgra);
                    if (frameChanged) ApplyZoomMode();
                    UpdateWipe();
                    string decodeLabel = DecodeLabel(_cachedFrameViaMpv);
                    string displayLabel = renderedFrame.Backend == "原图"
                        ? (_videoPath.Length > 0 ? $"{decodeLabel} · 原帧" : "原图")
                        : renderedFrame.Backend == "CPU 回退"
                            ? $"{decodeLabel} · CPU 回退"
                            : $"{decodeLabel} · {renderedFrame.Backend} LUT";
                    _lastRenderDisplayLabel = displayLabel;
                    _lastPlaybackTelemetryTick = Environment.TickCount64;
                    RenderMsText.Text = $"{displayLabel} · {clockForUi.ElapsedMilliseconds}ms";
                    string tooltip = rendererForUi.LastFallbackReason is string reason
                        ? $"解码：{decodeLabel}；LUT 后处理：CPU 回退（{reason}）"
                        : $"解码：{decodeLabel}；LUT 后处理：{renderedFrame.Backend}";
                    if (!string.Equals(_lastRenderTooltip, tooltip, StringComparison.Ordinal))
                    {
                        _lastRenderTooltip = tooltip;
                        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(RenderMsText, tooltip);
                    }
                }, token).ConfigureAwait(false);
            }
        }
        finally
        {
            if (renderer is not null) renderer.ReturnFrameBuffers(rendered);
            // using 已释放 loan；若缓存槽在后台期间被清空，这里日志记录延迟到最后 loan 释放才真正归还池。
            if (lease.Pool is { } pool && _frameCache.IsEmpty && lease.IsReturned)
                MediaTools.Core.Logging.AppLog.Info("LUT.Ownership", $"deferred-return-complete refs={lease.ReferenceCount} rent={pool.RentCount} return={pool.ReturnCount} outstanding={pool.OutstandingCount} duplicate={pool.DuplicateReturnCount}");
        }
    }

    private bool _cachedFrameViaMpv;
    private string DecodeLabel(bool viaMpv)
        => _videoPath.Length == 0 ? "图片解码" : viaMpv ? "MPV 解码" : "FFmpeg 解码";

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
