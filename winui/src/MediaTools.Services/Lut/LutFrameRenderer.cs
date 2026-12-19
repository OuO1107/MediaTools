#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

public sealed record LutRenderedFrame(byte[] OriginalBgra, byte[]? PreviewBgra, int Width, int Height, string Backend);

/// <summary>播放和暂停共用同一帧、色表与颜色转换。WinUI 只接收可直接提交的预乘 BGRA。</summary>
public sealed class LutFrameRenderer : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Action<string>? _log;
    private GpuLutPreviewEngine? _engine;
    private bool _enabled;
    private CubeLut? _source;
    private CubeLut? _mapped;
    private LutPreviewSettings _settings;
    private volatile bool _disposed;
    private readonly CancellationTokenRegistration _shutdown;

    public LutFrameRenderer(CancellationToken shutdown = default, Action<string>? log = null)
    {
        _log = log;
        _shutdown = shutdown.Register(static state => { _ = ((LutFrameRenderer)state!).DisposeAsync(); }, this);
    }

    public Task<LutRenderedFrame> RenderAsync(LutVideoFrame frame, CubeLut? source, LutPreviewSettings settings,
        bool enableGpu, CancellationToken token, CubeLut? baseLut = null) => Task.Run(async () =>
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_engine is not null && _enabled != enableGpu)
            {
                _engine.Dispose();
                _engine = null;
            }
            if (frame.Width <= 0 || frame.Height <= 0 || frame.Rgba.Length != checked(frame.Width * frame.Height * 4))
                throw new ArgumentException("参考帧尺寸与像素数据不符。", nameof(frame));
            byte[] original = ToBgra(frame.Rgba, token);
            if (source is null && baseLut is null) return new LutRenderedFrame(original, null, frame.Width, frame.Height, "原图");
            if (_engine is null)
            {
                _engine = new GpuLutPreviewEngine(log: _log, enableGpu: enableGpu);
                _enabled = enableGpu;
            }
            if (baseLut is not null)
            {
                byte[] restored = await _engine.RenderAsync(frame.Rgba, frame.Width, frame.Height, baseLut, 1f, token).ConfigureAwait(false);
                if (source is null)
                    return new LutRenderedFrame(original, ToBgra(restored, token), frame.Width, frame.Height, _engine.DisplayBackend);
                if (_mapped is null || !ReferenceEquals(source, _source) || _settings != settings)
                {
                    _mapped = LutPreviewMapper.Map(source, settings, token);
                    _source = source;
                    _settings = settings;
                }
                token.ThrowIfCancellationRequested();
                byte[] gradedOnBase = await _engine.RenderAsync(restored, frame.Width, frame.Height, _mapped, 1f, token).ConfigureAwait(false);
                return new LutRenderedFrame(ToBgra(restored, token), ToBgra(gradedOnBase, token), frame.Width, frame.Height, _engine.DisplayBackend);
            }
            if (_mapped is null || !ReferenceEquals(source, _source) || _settings != settings)
            {
                _mapped = LutPreviewMapper.Map(source!, settings, token);
                _source = source;
                _settings = settings;
            }
            token.ThrowIfCancellationRequested();
            // 模式和滑杆已应用到色表。这里只做一次全强度采样。
            byte[] graded = await _engine.RenderAsync(frame.Rgba, frame.Width, frame.Height, _mapped, 1f, token).ConfigureAwait(false);
            return new LutRenderedFrame(original, ToBgra(graded, token), frame.Width, frame.Height, _engine.DisplayBackend);
        }
        finally { _gate.Release(); }
    }, token);

    private static byte[] ToBgra(byte[] rgba, CancellationToken token)
    {
        var pixels = GC.AllocateUninitializedArray<byte>(rgba.Length);
        for (int offset = 0; offset < rgba.Length; offset += 4)
        {
            if ((offset & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int alpha = rgba[offset + 3];
            pixels[offset] = (byte)(rgba[offset + 2] * alpha / 255);
            pixels[offset + 1] = (byte)(rgba[offset + 1] * alpha / 255);
            pixels[offset + 2] = (byte)(rgba[offset] * alpha / 255);
            pixels[offset + 3] = (byte)alpha;
        }
        return pixels;
    }

    public async Task ReleaseMediaAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _mapped = _source = null;
            if (_engine is { GpuActive: false })
            {
                // 设备移除后本次会话回退 CPU，重新进页才重新尝试硬件，不逐帧重试。
                _engine.Dispose();
                _engine = null;
            }
            else _engine?.ReleaseMedia();
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        // 先拒绝排队中的旧请求，再等待正在使用 GPU 的一帧结束。
        _disposed = true;
        _shutdown.Unregister();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _engine?.Dispose();
            _engine = null;
            _mapped = _source = null;
        }
        finally { _gate.Release(); }
    }
}
