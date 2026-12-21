#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

/// <summary>
/// LUT 视频预览专用音频播放：FFmpeg 解码任意封装/编码音轨为 48kHz 双声道 16-bit PCM，
/// 通过 Windows 原生 winmm waveOut 输出（由系统音频引擎自动走 WASAPI 混音），
/// 并基于 waveOutGetPosition 提供硬件主时钟用于音画同步。
/// 无音轨或无声卡时静默退化为纯视频时钟，绝不拖垮视频播放。
/// </summary>
public sealed class LutAudioPreview : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BitsPerSample = 16;
    private const int BlockAlign = Channels * (BitsPerSample / 8); // 4 bytes
    private const int BytesPerSecond = SampleRate * BlockAlign;    // 192000 bytes/s
    private const int BufferCount = 8;
    private const int BufferDurationMs = 50;
    private const int BufferBytes = BytesPerSecond * BufferDurationMs / 1000; // 9600 bytes (50ms)

    private const uint CALLBACK_EVENT = 0x00050000;
    private const uint WHDR_DONE = 0x00000001;
    private const uint WHDR_PREPARED = 0x00000002;
    private const uint TIME_BYTES = 0x00000004;
    private const uint WAVE_MAPPER = unchecked((uint)-1);
    private const int MMSYSERR_NOERROR = 0;

    private readonly long _startPositionMs;
    private readonly uint _deviceId;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts;
    private readonly Process _process;
    private readonly Task _pumpTask;
    private readonly object _stateLock = new();
    private nint _waveOut;
    private AutoResetEvent? _doneEvent;
    private volatile bool _disposed;
    private volatile bool _audioActive;
    private volatile bool _failed;
    private long _queuedBytes;
    private long _lastHardwareBytes;
    private bool _hasHardwareClock;

    public bool IsActive => _audioActive && !_failed && !_disposed;
    public long StartPositionMs => _startPositionMs;

    private LutAudioPreview(string ffmpeg, string path, long startPositionMs, uint deviceId, Action<string>? log, CancellationToken token)
    {
        _startPositionMs = Math.Max(0, startPositionMs);
        _deviceId = deviceId;
        _log = log;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(token);

        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("-nostdin");
        start.ArgumentList.Add("-hide_banner");
        start.ArgumentList.Add("-loglevel");
        start.ArgumentList.Add("error");
        start.ArgumentList.Add("-err_detect");
        start.ArgumentList.Add("ignore_err");
        start.ArgumentList.Add("-fflags");
        start.ArgumentList.Add("+discardcorrupt+genpts");
        if (_startPositionMs > 0)
        {
            start.ArgumentList.Add("-ss");
            start.ArgumentList.Add((_startPositionMs / 1000.0).ToString("0.000", CultureInfo.InvariantCulture));
        }
        start.ArgumentList.Add("-i");
        start.ArgumentList.Add(path);
        start.ArgumentList.Add("-map");
        start.ArgumentList.Add("0:a:0?");
        start.ArgumentList.Add("-vn");
        start.ArgumentList.Add("-sn");
        start.ArgumentList.Add("-dn");
        start.ArgumentList.Add("-ac");
        start.ArgumentList.Add(Channels.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("-ar");
        start.ArgumentList.Add(SampleRate.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("-f");
        start.ArgumentList.Add("s16le");
        start.ArgumentList.Add("pipe:1");

        _process = Process.Start(start) ?? throw new IOException("无法启动音频解码 FFmpeg。");
        _pumpTask = Task.Factory.StartNew(PumpLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public static LutAudioPreview? TryStart(string ffmpeg, string path, long startPositionMs,
        CancellationToken token, Action<string>? log = null) =>
        TryStartOnDevice(ffmpeg, path, startPositionMs, token, WAVE_MAPPER, log);

    internal static LutAudioPreview? TryStartOnDevice(string ffmpeg, string path, long startPositionMs,
        CancellationToken token, uint deviceId, Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return new LutAudioPreview(ffmpeg, path, startPositionMs, deviceId, log, token); }
        catch (Exception error)
        {
            log?.Invoke("LUT 音频预览启动失败，已回退静音时钟：" + error.Message);
            return null;
        }
    }

    /// <summary>返回当前真实音频播放位置（毫秒）；尚未出声或设备不可用时返回 null。</summary>
    public long? TryGetPositionMs()
    {
        if (!_audioActive || _failed || _disposed) return null;
        lock (_stateLock)
        {
            if (_waveOut == 0 || _disposed) return null;
            var time = new MMTIME { wType = TIME_BYTES };
            int rc = waveOutGetPosition(_waveOut, ref time, (uint)Marshal.SizeOf<MMTIME>());
            if (rc == MMSYSERR_NOERROR && time.wType == TIME_BYTES)
            {
                long hwBytes = (uint)time.u_cb;
                if (hwBytes > 0)
                {
                    _hasHardwareClock = true;
                    _lastHardwareBytes = Math.Max(_lastHardwareBytes, hwBytes);
                    return _startPositionMs + (_lastHardwareBytes * 1000L) / BytesPerSecond;
                }
            }
            if (_hasHardwareClock)
                return _startPositionMs + (_lastHardwareBytes * 1000L) / BytesPerSecond;
            return null;
        }
    }

    public long TotalQueuedBytes => Interlocked.Read(ref _queuedBytes);

    private void PumpLoop()
    {
        var token = _cts.Token;
        Task<string>? errTask = null;
        GCHandle[]? bufferHandles = null;
        nint[]? headers = null;
        byte[][]? buffers = null;
        bool[]? inFlight = null;

        try
        {
            errTask = _process.StandardError.ReadToEndAsync();
            Stream output = _process.StandardOutput.BaseStream;
            byte[] carry = new byte[BlockAlign];
            int carryLen = 0;

            // 先读第一块 PCM：若视频无音轨，FFmpeg 会直接 EOF，此时不打开声卡设备。
            byte[] firstChunk = new byte[BufferBytes];
            int firstRead = ReadAligned(output, firstChunk, carry, ref carryLen, token);
            if (firstRead <= 0)
            {
                _log?.Invoke("LUT 音频预览：当前素材无音轨或未解码到 PCM 数据。");
                return;
            }

            var doneEvent = new AutoResetEvent(false);
            _doneEvent = doneEvent;

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                nAvgBytesPerSec = BytesPerSecond,
                nBlockAlign = BlockAlign,
                wBitsPerSample = BitsPerSample,
                cbSize = 0
            };

            nint waveOut = 0;
            int openResult = waveOutOpen(out waveOut, _deviceId, ref fmt,
                doneEvent.SafeWaitHandle.DangerousGetHandle(), 0, CALLBACK_EVENT);
            if (openResult != MMSYSERR_NOERROR || waveOut == 0)
            {
                _failed = true;
                _log?.Invoke($"LUT 音频设备打开失败 (waveOutOpen={openResult})，回退静音时钟。");
                return;
            }

            lock (_stateLock)
            {
                if (_disposed)
                {
                    waveOutClose(waveOut);
                    return;
                }
                _waveOut = waveOut;
            }

            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            buffers = new byte[BufferCount][];
            bufferHandles = new GCHandle[BufferCount];
            headers = new nint[BufferCount];
            inFlight = new bool[BufferCount];
            for (int i = 0; i < BufferCount; i++)
            {
                buffers[i] = new byte[BufferBytes];
                bufferHandles[i] = GCHandle.Alloc(buffers[i], GCHandleType.Pinned);
                headers[i] = Marshal.AllocHGlobal(hdrSize);
                Marshal.StructureToPtr(new WAVEHDR
                {
                    lpData = bufferHandles[i].AddrOfPinnedObject(),
                    dwBufferLength = BufferBytes
                }, headers[i], false);
            }

            // 提交首块 PCM
            Buffer.BlockCopy(firstChunk, 0, buffers[0], 0, firstRead);
            SubmitHeader(waveOut, headers[0], (uint)firstRead);
            inFlight[0] = true;
            Interlocked.Add(ref _queuedBytes, firstRead);
            _audioActive = true;

            int nextIdx = 1;
            bool eof = false;
            var waitHandles = new WaitHandle[] { doneEvent, token.WaitHandle };

            while (!token.IsCancellationRequested && !eof)
            {
                // 等待目标缓冲空闲
                while (inFlight[nextIdx] && !token.IsCancellationRequested)
                {
                    var hdr = Marshal.PtrToStructure<WAVEHDR>(headers[nextIdx]);
                    if ((hdr.dwFlags & WHDR_DONE) != 0)
                    {
                        waveOutUnprepareHeader(waveOut, headers[nextIdx], (uint)hdrSize);
                        inFlight[nextIdx] = false;
                        break;
                    }
                    // 回收其它已完成缓冲，保持队列顺畅
                    ReclaimDone(waveOut, headers, inFlight, hdrSize);
                    if (inFlight[nextIdx])
                        WaitHandle.WaitAny(waitHandles, 25);
                }
                if (token.IsCancellationRequested) break;

                int bytesRead = ReadAligned(output, buffers[nextIdx], carry, ref carryLen, token);
                if (bytesRead <= 0)
                {
                    eof = true;
                    break;
                }

                SubmitHeader(waveOut, headers[nextIdx], (uint)bytesRead);
                inFlight[nextIdx] = true;
                Interlocked.Add(ref _queuedBytes, bytesRead);
                nextIdx = (nextIdx + 1) % BufferCount;
            }

            // 正常读到 EOF 时等尾部缓冲播放完（取消时立即退出）。
            if (eof && !token.IsCancellationRequested)
            {
                while (!token.IsCancellationRequested && AnyInFlight(inFlight))
                {
                    ReclaimDone(waveOut, headers, inFlight, hdrSize);
                    if (AnyInFlight(inFlight))
                        WaitHandle.WaitAny(waitHandles, 25);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!_cts.IsCancellationRequested && !_disposed)
            {
                _failed = true;
                _log?.Invoke("LUT 音频播放异常，已回退静音时钟：" + error.Message);
            }
        }
        finally
        {
            _audioActive = false;
            StopProcessQuietly();

            nint waveOut;
            lock (_stateLock)
            {
                waveOut = _waveOut;
                _waveOut = 0;
            }

            if (waveOut != 0)
            {
                try { waveOutReset(waveOut); } catch { }
                if (headers is not null && inFlight is not null)
                {
                    uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
                    for (int i = 0; i < headers.Length; i++)
                    {
                        if (headers[i] != 0)
                        {
                            try { waveOutUnprepareHeader(waveOut, headers[i], hdrSize); } catch { }
                            inFlight[i] = false;
                        }
                    }
                }
                try { waveOutClose(waveOut); } catch { }
            }

            if (headers is not null)
            {
                for (int i = 0; i < headers.Length; i++)
                    if (headers[i] != 0) Marshal.FreeHGlobal(headers[i]);
            }
            if (bufferHandles is not null)
            {
                for (int i = 0; i < bufferHandles.Length; i++)
                    if (bufferHandles[i].IsAllocated) bufferHandles[i].Free();
            }
            _doneEvent?.Dispose();
            _doneEvent = null;

            if (errTask is not null)
            {
                try
                {
                    string errText = errTask.Wait(300) ? errTask.Result : string.Empty;
                    if (!string.IsNullOrWhiteSpace(errText) && !_cts.IsCancellationRequested)
                        _log?.Invoke("LUT 音频 FFmpeg：" + errText.Trim());
                }
                catch { }
            }
        }
    }

    private static void SubmitHeader(nint waveOut, nint headerPtr, uint byteCount)
    {
        var hdr = Marshal.PtrToStructure<WAVEHDR>(headerPtr);
        hdr.dwBufferLength = byteCount;
        hdr.dwFlags = 0;
        Marshal.StructureToPtr(hdr, headerPtr, false);
        uint size = (uint)Marshal.SizeOf<WAVEHDR>();
        int prep = waveOutPrepareHeader(waveOut, headerPtr, size);
        if (prep != MMSYSERR_NOERROR)
            throw new IOException($"waveOutPrepareHeader 失败：{prep}");
        int write = waveOutWrite(waveOut, headerPtr, size);
        if (write != MMSYSERR_NOERROR)
        {
            waveOutUnprepareHeader(waveOut, headerPtr, size);
            throw new IOException($"waveOutWrite 失败：{write}");
        }
    }

    private static void ReclaimDone(nint waveOut, nint[] headers, bool[] inFlight, int hdrSize)
    {
        for (int i = 0; i < headers.Length; i++)
        {
            if (!inFlight[i]) continue;
            var hdr = Marshal.PtrToStructure<WAVEHDR>(headers[i]);
            if ((hdr.dwFlags & WHDR_DONE) != 0)
            {
                waveOutUnprepareHeader(waveOut, headers[i], (uint)hdrSize);
                inFlight[i] = false;
            }
        }
    }

    private static bool AnyInFlight(bool[] inFlight)
    {
        for (int i = 0; i < inFlight.Length; i++)
            if (inFlight[i]) return true;
        return false;
    }

    private static int ReadAligned(Stream stream, byte[] destination, byte[] carry, ref int carryLen, CancellationToken token)
    {
        int total = 0;
        if (carryLen > 0)
        {
            Buffer.BlockCopy(carry, 0, destination, 0, carryLen);
            total = carryLen;
            carryLen = 0;
        }
        while (total < destination.Length)
        {
            token.ThrowIfCancellationRequested();
            int n = stream.Read(destination, total, destination.Length - total);
            if (n <= 0) break;
            total += n;
            // 已凑满至少半块缓冲（25ms）立即返回，兼顾启动速度与吞吐。
            if (total >= BufferBytes / 2) break;
        }
        int rem = total % BlockAlign;
        if (rem != 0)
        {
            total -= rem;
            Buffer.BlockCopy(destination, total, carry, 0, rem);
            carryLen = rem;
        }
        return total;
    }

    private void StopProcessQuietly()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(1500);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        lock (_stateLock)
        {
            if (_waveOut != 0)
            {
                try { waveOutReset(_waveOut); } catch { }
            }
        }
        StopProcessQuietly();
        try { _pumpTask.Wait(1500); } catch { }
        _process.Dispose();
        _cts.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nint reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MMTIME
    {
        public uint wType;
        public uint u_cb;
        public uint u_pad;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out nint phwo, uint uDeviceID, ref WAVEFORMATEX pwfx,
        nint dwCallback, nint dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(nint hwo, nint pwh, uint cbwh);
    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(nint hwo, nint pwh, uint cbwh);
    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(nint hwo, nint pwh, uint cbwh);
    [DllImport("winmm.dll")]
    private static extern int waveOutReset(nint hwo);
    [DllImport("winmm.dll")]
    private static extern int waveOutClose(nint hwo);
    [DllImport("winmm.dll")]
    private static extern int waveOutGetPosition(nint hwo, ref MMTIME pmmt, uint cbmmt);
}
