#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

public sealed record LutRenderedFrame(byte[] OriginalBgra, byte[]? PreviewBgra, int Width, int Height, string Backend);

/// <summary>
/// 精确长度帧缓冲池：避免 900×506×4（~1.82MB，超过 85KB LOH 阈值）每帧分配触发 Gen2 Full GC。
/// 每次借出都精确匹配 byteLength，100% 兼容现有长度校验。
/// </summary>
public sealed class LutBufferPool
{
    private const int MaxCachedPerSize = 6;

    private sealed class ReferenceComparer : IEqualityComparer<byte[]>
    {
        public static readonly ReferenceComparer Instance = new ReferenceComparer();
        public bool Equals(byte[]? x, byte[]? y) => ReferenceEquals(x, y);
        public int GetHashCode(byte[] obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private readonly object _trackGate = new();
    private readonly HashSet<byte[]> _outstanding = new(ReferenceComparer.Instance);
    private long _rentCount;
    private long _returnCount;
    private long _newAllocationCount;
    private long _duplicateReturnCount;
    private long _rentTotalBytes;
    private int _cachedSize;
    private readonly ConcurrentQueue<byte[]> _buffers = new();

    public long RentCount => Interlocked.Read(ref _rentCount);
    public long ReturnCount => Interlocked.Read(ref _returnCount);
    public long NewAllocationCount => Interlocked.Read(ref _newAllocationCount);
    public long DuplicateReturnCount => Interlocked.Read(ref _duplicateReturnCount);
    public long RentTotalBytes => Interlocked.Read(ref _rentTotalBytes);
    public int OutstandingCount { get { lock (_trackGate) return _outstanding.Count; } }
    public int CachedCount => _buffers.Count;

    public byte[] Rent(int length)
    {
        if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
        byte[]? buffer = null;
        if (Volatile.Read(ref _cachedSize) == length)
        {
            while (_buffers.TryDequeue(out var existing))
            {
                if (existing.Length == length) { buffer = existing; break; }
            }
        }
        if (buffer is null)
        {
            buffer = GC.AllocateUninitializedArray<byte>(length);
            Interlocked.Increment(ref _newAllocationCount);
        }
        lock (_trackGate)
        {
            if (!_outstanding.Add(buffer))
                throw new InvalidOperationException("帧缓冲池检测到同一缓冲被重复借出。");
        }
        Interlocked.Increment(ref _rentCount);
        Interlocked.Add(ref _rentTotalBytes, buffer.Length);
        return buffer;
    }

    public void Return(byte[]? buffer)
    {
        if (buffer is null || buffer.Length == 0) return;
        lock (_trackGate)
        {
            if (!_outstanding.Remove(buffer))
            {
                Interlocked.Increment(ref _duplicateReturnCount);
                throw new InvalidOperationException("帧缓冲被重复归还或并非来自本缓冲池。");
            }
        }
        Interlocked.Increment(ref _returnCount);
        int current = Volatile.Read(ref _cachedSize);
        if (current != buffer.Length)
        {
            // 分辨率切换时直接清空旧尺寸缓存，防止内存堆积。
            if (Interlocked.CompareExchange(ref _cachedSize, buffer.Length, current) == current)
            {
                while (_buffers.TryDequeue(out _)) { }
            }
            else if (Volatile.Read(ref _cachedSize) != buffer.Length) return;
        }
        if (_buffers.Count < MaxCachedPerSize) _buffers.Enqueue(buffer);
    }

    public void Clear()
    {
        while (_buffers.TryDequeue(out _)) { }
        Volatile.Write(ref _cachedSize, 0);
    }
}

/// <summary>播放和暂停共用同一帧、色表与颜色转换。WinUI 只接收可直接提交的预乘 BGRA。</summary>
public sealed class LutFrameRenderer : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Action<string>? _log;
    private readonly LutBufferPool _pool = new();
    private GpuLutPreviewEngine? _engine;
    private bool _enabled;
    private CubeLut? _source;
    private CubeLut? _mapped;
    private LutPreviewSettings _settings;
    private volatile bool _disposed;
    private readonly CancellationTokenRegistration _shutdown;

    public string? LastFallbackReason => _engine?.LastFallbackReason;

    public LutFrameRenderer(CancellationToken shutdown = default, Action<string>? log = null)
    {
        _log = log;
        _shutdown = shutdown.Register(static state => { _ = ((LutFrameRenderer)state!).DisposeAsync(); }, this);
    }

    public Task<LutRenderedFrame> RenderAsync(LutVideoFrame frame, CubeLut? source, LutPreviewSettings settings,
        bool enableGpu, CancellationToken token, CubeLut? baseLut = null) =>
        RenderAsync(frame, source, settings, enableGpu, token, baseLut, poolOutput: false);

    public Task<LutRenderedFrame> RenderAsync(LutVideoFrame frame, CubeLut? source, LutPreviewSettings settings,
        bool enableGpu, CancellationToken token, CubeLut? baseLut, bool poolOutput) => Task.Run(async () =>
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        byte[]? original = null;
        byte[]? graded = null;
        byte[]? restored = null;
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
            int byteCount = frame.Rgba.Length;
            original = poolOutput ? _pool.Rent(byteCount) : GC.AllocateUninitializedArray<byte>(byteCount);
            if (source is null && baseLut is null)
            {
                ToBgra(frame.Rgba, original, token);
                var result = new LutRenderedFrame(original, null, frame.Width, frame.Height, "原图");
                original = null;
                return result;
            }
            if (_engine is null)
            {
                _engine = new GpuLutPreviewEngine(log: _log, enableGpu: enableGpu);
                _enabled = enableGpu;
            }
            if (baseLut is not null)
            {
                restored = _pool.Rent(byteCount);
                _engine.RenderCore(frame.Rgba, frame.Width, frame.Height, baseLut, 1f, restored, bgraPremultiplied: false, token);
                if (source is null)
                {
                    ToBgra(frame.Rgba, original, token);
                    graded = poolOutput ? _pool.Rent(byteCount) : GC.AllocateUninitializedArray<byte>(byteCount);
                    ToBgra(restored, graded, token);
                    var result = new LutRenderedFrame(original, graded, frame.Width, frame.Height, _engine.ShortDisplayBackend);
                    original = graded = null;
                    return result;
                }
                if (_mapped is null || !ReferenceEquals(source, _source) || _settings != settings)
                {
                    _mapped = LutPreviewMapper.Map(source, settings, token);
                    _source = source;
                    _settings = settings;
                }
                token.ThrowIfCancellationRequested();
                graded = poolOutput ? _pool.Rent(byteCount) : GC.AllocateUninitializedArray<byte>(byteCount);
                _engine.RenderCore(restored, frame.Width, frame.Height, _mapped, 1f, graded, bgraPremultiplied: true, token);
                ToBgra(restored, original, token);
                var baseResult = new LutRenderedFrame(original, graded, frame.Width, frame.Height, _engine.ShortDisplayBackend);
                original = graded = null;
                return baseResult;
            }
            if (_mapped is null || !ReferenceEquals(source, _source) || _settings != settings)
            {
                _mapped = LutPreviewMapper.Map(source!, settings, token);
                _source = source;
                _settings = settings;
            }
            token.ThrowIfCancellationRequested();
            // 模式和滑杆已应用到色表。这里直接由 GPU 输出预乘 BGRA，省去 CPU 逐像素重排。
            graded = poolOutput ? _pool.Rent(byteCount) : GC.AllocateUninitializedArray<byte>(byteCount);
            _engine.RenderCore(frame.Rgba, frame.Width, frame.Height, _mapped, 1f, graded, bgraPremultiplied: true, token);
            ToBgra(frame.Rgba, original, token);
            var rendered = new LutRenderedFrame(original, graded, frame.Width, frame.Height, _engine.ShortDisplayBackend);
            original = graded = null;
            return rendered;
        }
        finally
        {
            if (restored is not null) _pool.Return(restored);
            if (poolOutput)
            {
                if (original is not null) _pool.Return(original);
                if (graded is not null) _pool.Return(graded);
            }
            _gate.Release();
        }
    }, token);

    public void ReturnFrameBuffers(LutRenderedFrame? frame)
    {
        if (frame is null) return;
        _pool.Return(frame.OriginalBgra);
        _pool.Return(frame.PreviewBgra);
    }

    private static unsafe void ToBgra(byte[] rgba, byte[] destination, CancellationToken token)
    {
        int length = rgba.Length;
        int offset = 0;
        // 播放视频帧绝大多数像素 alpha == 255：用 AVX2/SSSE3 批量做 RGBA -> BGRA 字节重排，
        // 碰到非 255 透明像素立即退回精确预乘，保持与原标量路径逐字节一致。
        if (length >= 32 && Avx2.IsSupported)
        {
            Vector256<byte> shuffle = Vector256.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector256<byte> alphaMask = Vector256.Create(
                (byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255,
                0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
            fixed (byte* src = rgba)
            fixed (byte* dst = destination)
            {
                int vectorEnd = length & ~31;
                for (; offset < vectorEnd; offset += 32)
                {
                    if ((offset & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    Vector256<byte> chunk = Avx.LoadVector256(src + offset);
                    if (Avx2.MoveMask(Avx2.CompareEqual(Avx2.And(chunk, alphaMask), alphaMask)) == -1)
                    {
                        Avx.Store(dst + offset, Avx2.Shuffle(chunk, shuffle));
                    }
                    else
                    {
                        ToBgraScalar(rgba, destination, offset, offset + 32);
                    }
                }
            }
        }
        else if (length >= 16 && Ssse3.IsSupported)
        {
            Vector128<byte> shuffle = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            Vector128<byte> alphaMask = Vector128.Create((byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
            fixed (byte* src = rgba)
            fixed (byte* dst = destination)
            {
                int vectorEnd = length & ~15;
                for (; offset < vectorEnd; offset += 16)
                {
                    if ((offset & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    Vector128<byte> chunk = Sse2.LoadVector128(src + offset);
                    if (Sse2.MoveMask(Sse2.CompareEqual(Sse2.And(chunk, alphaMask), alphaMask)) == 0xffff)
                    {
                        Sse2.Store(dst + offset, Ssse3.Shuffle(chunk, shuffle));
                    }
                    else
                    {
                        ToBgraScalar(rgba, destination, offset, offset + 16);
                    }
                }
            }
        }
        if (offset < length)
        {
            token.ThrowIfCancellationRequested();
            ToBgraScalar(rgba, destination, offset, length);
        }
    }

    private static void ToBgraScalar(byte[] rgba, byte[] destination, int start, int end)
    {
        for (int offset = start; offset < end; offset += 4)
        {
            int alpha = rgba[offset + 3];
            if (alpha == 255)
            {
                destination[offset] = rgba[offset + 2];
                destination[offset + 1] = rgba[offset + 1];
                destination[offset + 2] = rgba[offset];
                destination[offset + 3] = 255;
            }
            else if (alpha == 0)
            {
                destination[offset] = destination[offset + 1] = destination[offset + 2] = destination[offset + 3] = 0;
            }
            else
            {
                destination[offset] = (byte)(rgba[offset + 2] * alpha / 255);
                destination[offset + 1] = (byte)(rgba[offset + 1] * alpha / 255);
                destination[offset + 2] = (byte)(rgba[offset] * alpha / 255);
                destination[offset + 3] = (byte)alpha;
            }
        }
    }

    public async Task ReleaseMediaAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _mapped = _source = null;
            _pool.Clear();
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
            _pool.Clear();
        }
        finally { _gate.Release(); }
    }
}
