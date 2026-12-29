#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using MediaTools.Services.Gpu;

namespace MediaTools.Modules.Sorter
{
    internal sealed partial class OrientationContentAnalyzer
    {
        private const int HardwareBatchSize = 4;
        private const int HardwareCoalesceMilliseconds = 20;
        private const int HardwareFailureLimit = 2;

        private readonly object _hardwareGate = new();
        private List<HardwareRequest>? _hardwareCollecting;
        private SorterPool? _hardwarePool;
        private int _hardwareDevice = -1;
        private int _hardwareFailures;
        private int _hardwareFrames;
        private int _softwareFrames;

        private sealed class HardwareRequest
        {
            internal HardwareRequest(string path, double seconds) { Path = path; Seconds = seconds; }
            internal string Path { get; }
            internal double Seconds { get; }
            internal byte[]? Rgb;
            internal bool Done;
        }

        private bool _hardwareConfigured;

        private void ConfigureHardwareDecode()
        {
            lock (_hardwareGate)
            {
                if (_hardwareConfigured) return;
                if (_options.EnableDirectMl && OperatingSystem.IsWindows())
                {
                    var (device, adapter) = OnnxOrientationClassifier.SelectBestDirectMlAdapter();
                    if (!string.IsNullOrEmpty(adapter) && adapter != "CPU")
                    {
                        _hardwarePool = new SorterPool(Math.Clamp((_decodeWorkers + 1) / 2, 1, 8));
                        _hardwareDevice = device;
                    }
                }
                Volatile.Write(ref _hardwareConfigured, true);
            }
        }

        private bool UseHardware(string path)
        {
            if (!_options.EnableDirectMl) return false;
            if (!Volatile.Read(ref _hardwareConfigured)) ConfigureHardwareDecode();
            return _hardwareDevice >= 0 && Volatile.Read(ref _hardwareFailures) < HardwareFailureLimit
                && HardwareDecodeSupport.IsSupported(path);
        }

        private bool TryReadHardwareFrame(string path, double seconds, Func<bool>? isCancelled, out byte[] rgb)
        {
            rgb = Array.Empty<byte>();
            var request = new HardwareRequest(path, seconds);
            List<HardwareRequest>? batch = null;
            lock (_hardwareGate)
            {
                if (_hardwareCollecting is { Count: < HardwareBatchSize } open)
                {
                    open.Add(request);
                    if (open.Count == HardwareBatchSize) Monitor.PulseAll(_hardwareGate);
                }
                else _hardwareCollecting = batch = new List<HardwareRequest>(HardwareBatchSize) { request };
            }

            if (batch is not null)
            {
                lock (_hardwareGate)
                {
                    int target = Math.Min(HardwareBatchSize, Math.Clamp(_options.Workers, 1, 32));
                    long deadline = Stopwatch.GetTimestamp() + HardwareCoalesceMilliseconds * Stopwatch.Frequency / 1000;
                    while (batch.Count < target)
                    {
                        double remaining = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
                        if (remaining <= 0) break;
                        Monitor.Wait(_hardwareGate, Math.Max(1, (int)Math.Ceiling(remaining)));
                    }
                    _hardwareCollecting = null;
                }
                byte[]? frames = null;
                try
                {
                    long waitStart = SorterPerfTrace.Start();
                    using (_hardwarePool!.Enter(isCancelled))
                    {
                        SorterPerfTrace.Stop("decode_wait", waitStart);
                        long decodeStart = SorterPerfTrace.Start();
                        try { frames = RunHardwareBatch(batch, isCancelled); }
                        finally { SorterPerfTrace.Stop("decode_hw", decodeStart); }
                    }
                    if (frames is null) Interlocked.Increment(ref _hardwareFailures);
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Interlocked.Increment(ref _hardwareFailures);
                }
                finally
                {
                    lock (_hardwareGate)
                    {
                        for (int index = 0; index < batch.Count; index++)
                        {
                            if (frames is not null) batch[index].Rgb = frames.AsSpan(index * FrameBytes, FrameBytes).ToArray();
                            batch[index].Done = true;
                        }
                        Monitor.PulseAll(_hardwareGate);
                    }
                }
            }
            else
            {
                lock (_hardwareGate)
                {
                    while (!request.Done)
                    {
                        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                        Monitor.Wait(_hardwareGate, 50);
                    }
                }
            }
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            if (request.Rgb is null) return false;
            rgb = request.Rgb;
            Interlocked.Increment(ref _hardwareFrames);
            return true;
        }

        private void AppendHardwareInput(IList<string> args, string path, double seconds)
        {
            args.Add("-probesize"); args.Add("32768");
            args.Add("-analyzeduration"); args.Add("0");
            args.Add("-noaccurate_seek");
            args.Add("-hwaccel"); args.Add("d3d11va");
            args.Add("-hwaccel_device"); args.Add("hw");
            args.Add("-skip_frame"); args.Add("nokey");
            args.Add("-threads"); args.Add("1");
            args.Add("-extra_hw_frames"); args.Add("0");
            args.Add("-ss"); args.Add(seconds.ToString("0.######", CultureInfo.InvariantCulture));
            args.Add("-noautorotate");
            args.Add("-i"); args.Add(path);
        }

        private byte[]? RunHardwareBatch(IReadOnlyList<HardwareRequest> batch, Func<bool>? isCancelled)
        {
            var start = new ProcessStartInfo(_options.FfmpegPath)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            OrientationFileSafety.RestrictIsolatedProcess(start);
            IList<string> args = start.ArgumentList;
            args.Add("-hide_banner"); args.Add("-v"); args.Add("error"); args.Add("-nostdin");
            args.Add("-init_hw_device");
            args.Add("d3d11va=hw:" + _hardwareDevice.ToString(CultureInfo.InvariantCulture));
            for (int index = 0; index < batch.Count; index++)
            {
                if (index > 0) OrientationFileSafety.RestrictIsolatedProcess(start);
                AppendHardwareInput(args, batch[index].Path, batch[index].Seconds);
            }
            int count = batch.Count;
            const string scale = "scale=416:416:flags=fast_bilinear,crop=384:384";
            if (count == 1)
            {
                args.Add("-map"); args.Add("0:v:0");
                args.Add("-vf"); args.Add(scale);
            }
            else
            {
                var graph = new StringBuilder();
                for (int index = 0; index < count; index++)
                    graph.Append(CultureInfo.InvariantCulture, $"[{index}:v:0]trim=end_frame=1,setpts=PTS-STARTPTS,{scale},format=rgb24[v{index}];");
                for (int index = 0; index < count; index++) graph.Append(CultureInfo.InvariantCulture, $"[v{index}]");
                graph.Append(CultureInfo.InvariantCulture, $"concat=n={count}:v=1:a=0");
                args.Add("-filter_complex"); args.Add(graph.ToString());
            }
            args.Add("-an"); args.Add("-sn"); args.Add("-dn");
            args.Add("-fps_mode"); args.Add("passthrough");
            args.Add("-frames:v"); args.Add(count.ToString(CultureInfo.InvariantCulture));
            args.Add("-threads"); args.Add("1");
            args.Add("-pix_fmt"); args.Add("rgb24");
            args.Add("-f"); args.Add("rawvideo");
            args.Add("pipe:1");
            var frames = new byte[FrameBytes * count];
            using var process = Process.Start(start) ?? throw new IOException("无法启动 FFmpeg。");
            var output = process.StandardOutput.BaseStream.ReadExactlyAsync(frames).AsTask();
            var errorTask = process.StandardError.ReadToEndAsync();
            var timer = Stopwatch.StartNew();
            while (!process.WaitForExit(50))
            {
                bool cancelled = isCancelled?.Invoke() == true;
                if (!cancelled && timer.ElapsedMilliseconds < 15000) continue;
                try { process.Kill(true); } catch (InvalidOperationException) { }
                bool exited = process.WaitForExit(3000);
                ObserveQuietly(output);
                ObserveQuietly(errorTask);
                if (!exited) throw new IOException("FFmpeg 停止后未能确认退出。");
                if (cancelled) throw new OperationCanceledException();
                return null;
            }
            _ = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
            {
                ObserveQuietly(output);
                return null;
            }
            try { output.GetAwaiter().GetResult(); return frames; }
            catch (EndOfStreamException) { return null; }
        }

        private bool TryReadHardwarePair(string path, double first, double second, Func<bool>? isCancelled, out byte[] pairRgb)
        {
            pairRgb = Array.Empty<byte>();
            long waitStart = SorterPerfTrace.Start();
            using (_hardwarePool!.Enter(isCancelled))
            {
                SorterPerfTrace.Stop("decode_wait", waitStart);
                long decodeStart = SorterPerfTrace.Start();
                try
                {
                    byte[]? frames = RunHardwareBatch(new[] { new HardwareRequest(path, first), new HardwareRequest(path, second) }, isCancelled);
                    if (frames is null) { Interlocked.Increment(ref _hardwareFailures); return false; }
                    pairRgb = frames;
                    Interlocked.Add(ref _hardwareFrames, 2);
                    return true;
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    Interlocked.Increment(ref _hardwareFailures);
                    return false;
                }
                finally { SorterPerfTrace.Stop("decode_hw", decodeStart); }
            }
        }
    }
}
