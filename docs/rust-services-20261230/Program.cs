using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Services.FormatConvert;
using MediaTools.Services.Ingest;
using MediaTools.Services.Resolve;
using MediaTools.Services.Updates;
using MediaTools.Shared.Cache;
using MediaTools.Windows.BossKey;
using MediaTools.WinUI.Pages;
using MediaTools.WinUI.Settings;

// 仅在指定合成库下运行，平台替身从不操作真实热键或窗口。
var root = Path.GetFullPath(args[0]);
var scenario = args[1];
var input = Path.Combine(root, "input");
var tools = Path.Combine(root, "tools");
var output = Path.Combine(root, "out", scenario, Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(output);
Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", output);
Environment.SetEnvironmentVariable("MEDIA_TOOLS_TEST_NO_BOSSKEY", "1");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var token = deadline.Token;
var ffmpeg = Path.Combine(tools, "svc137ffmpeg.exe");
var ffprobe = Path.Combine(tools, "svc137ffprobe.exe");
var sample = Path.Combine(input, "synthetic.mkv");
var pipeName = "mt-svc-" + Guid.NewGuid().ToString("N");
var clock = new Stopwatch();
var version = FileVersionInfo.GetVersionInfo(typeof(FormatConversionService).Assembly.Location).ProductVersion;
void Report(object data) => Console.WriteLine(JsonSerializer.Serialize(new { scenario, version, data }));

switch (scenario)
{
    case "transcode":
    case "remux":
    {
        var service = new FormatConversionService();
        var source = scenario == "transcode" ? sample : Path.Combine(input, "large_1080p60_60s.mp4");
        var target = scenario == "transcode" ? "mp4" : "mkv";
        var request = new FormatConvertRequest(source, FormatMediaCategory.Video, target, output, ffmpeg, ffprobe);
        var paths = new FormatOutputPathResolver();
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(token);
        var monitor = Task.Run(() => MonitorToolsAsync([ffprobe, ffmpeg], watch.Token));
        clock.Start();
        var result = await service.ConvertAsync(request, paths, cancellationToken: token);
        clock.Stop();
        watch.Cancel();
        var children = await monitor;
        if (!result.Success || result.UsedTranscode != (scenario == "transcode")) throw new Exception(result.ErrorMessage);
        Report(new { ms = clock.Elapsed.TotalMilliseconds, result.UsedTranscode, bytes = new FileInfo(result.OutputPath).Length, children });
        break;
    }
    case "worker-ipc":
    {
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(Path.Combine(root, "baseline", "decrypt-worker", "MediaTools.DecryptWorker.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "--pipe", pipeName, "--parent-pid", Environment.ProcessId.ToString() }
        };
        clock.Start();
        using var child = Process.Start(start)!;
        await pipe.WaitForConnectionAsync(token);
        var connectedMs = clock.Elapsed.TotalMilliseconds;
        pipe.Dispose();
        await child.WaitForExitAsync(token);
        clock.Stop();
        Report(new { connectedMs, ms = clock.Elapsed.TotalMilliseconds, child.ExitCode, cpuMs = child.TotalProcessorTime.TotalMilliseconds });
        if (child.ExitCode != 0) throw new InvalidOperationException($"Worker exit {child.ExitCode}");
        break;
    }
    case "boss-ipc":
    {
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(token), client.ConnectAsync(token));
        var session = new BossKeySession(new IsolatedPlatform());
        var status = new Stopwatch();
        var wire = new Stopwatch();
        const int rounds = 1000;
        for (int id = 0; id <= rounds; id++)
        {
            if (id == 1) { clock.Restart(); status.Reset(); wire.Reset(); }
            var ping = new BossKeyPacket { Kind = "ping", Id = id };
            wire.Start();
            var readPing = BossKeyWire.ReadAsync(client, token);
            await BossKeyWire.WriteAsync(server, ping, token);
            var received = await readPing;
            wire.Stop();
            status.Start();
            var snapshot = session.Status(received.Id);
            status.Stop();
            wire.Start();
            var readStatus = BossKeyWire.ReadStatusAsync(server, id, false, token);
            await BossKeyWire.WriteStatusAsync(client, snapshot, token);
            var answer = await readStatus;
            wire.Stop();
            if (!answer.Ok || answer.Hidden || answer.Registered) throw new InvalidDataException();
        }
        clock.Stop();
        Report(new { rounds, ms = clock.Elapsed.TotalMilliseconds, statusMs = status.Elapsed.TotalMilliseconds, wireMs = wire.Elapsed.TotalMilliseconds });
        break;
    }
    case "ingest":
    {
        clock.Start();
        var verification = await Sha256IngestVerifier.VerifyAsync(sample, Path.Combine(input, "ingest-copy.mkv"), token);
        clock.Stop();
        if (!verification.Passed) throw new InvalidDataException();
        Report(new { ms = clock.Elapsed.TotalMilliseconds, verification.SourceHash, verification.SourceLength });
        break;
    }
    case "settings":
    {
        var store = new JsonSettingsStore(output);
        var settings = store.Load();
        store.Save(settings);
        const int rounds = 100;
        clock.Start();
        for (int i = 0; i < rounds; i++)
        {
            settings.ThemeMode = i % 2 == 0 ? "Dark" : "Light";
            store.Save(settings);
            var read = store.Load();
            if (settings.ThemeMode != read.ThemeMode) throw new InvalidDataException();
            settings = read;
        }
        clock.Stop();
        Report(new { rounds, ms = clock.Elapsed.TotalMilliseconds, settings.ThemeMode, bytes = new FileInfo(store.FilePath).Length });
        break;
    }
    case "updates":
    {
        if (!SemVersion.TryParse("v1.0.137", out var current)) throw new InvalidDataException();
        const int rounds = 10000;
        clock.Start();
        for (int i = 0; i < rounds; i++)
            if (!SemVersion.TryParse("v1.0.138-rc.2+test", out var candidate) || candidate!.CompareTo(current) <= 0)
                throw new InvalidDataException();
        clock.Stop();
        Report(new { rounds, ms = clock.Elapsed.TotalMilliseconds });
        break;
    }
    case "mpv":
    case "ffmpeg":
        Report(await Playback.Measure(input, tools, ffmpeg, args, token));
        break;
    case "common":
    {
        var audio = Path.Combine(input, "wave-test.wav");
        var clip = new Stage4Clip("A1", 0, 1.75, "test", [], audio, 0.125);
        var peaks = await Stage4Waveform.ReadAsync(ffmpeg, clip, token);
        var cancelled = await Stage4Waveform.ReadAsync(ffmpeg, clip, new CancellationToken(true));
        if (peaks.Count != 256 || peaks.Max() == 0 || cancelled.Count != 0) throw new InvalidDataException();
        var cache = new LocalJsonCache<string[]>("fixture.json", 4, Path.Combine(output, "cache.json"));
        string[] fixture = ["路径", "value", "1.25"];
        if (cache.Load() != null || !cache.Save(fixture) || !cache.Load()!.Payload.SequenceEqual(fixture))
            throw new InvalidDataException();
        File.WriteAllText(cache.CachePath, "{bad json");
        if (cache.Load() != null || !cache.Save(fixture)) throw new InvalidDataException();
        var wrong = new LocalJsonCache<string[]>("fixture.json", 5, cache.CachePath);
        if (wrong.Load() != null) throw new InvalidDataException();
        cache.Clear();
        if (File.Exists(cache.CachePath)) throw new InvalidDataException();
        var options = new ToolOptions { FfmpegPath = ffmpeg, FfprobePath = ffprobe };
        var probe = ToolLocator.LocateFfprobe(options);
        var decoder = ToolLocator.LocateFfmpeg(options);
        if (decoder.Path != ffmpeg || probe.Path != ffprobe || probe.Version.Length == 0)
            throw new InvalidDataException($"ffmpeg={decoder.Path}, ffprobe={probe.Path}, version={probe.Version}");
        Report(new { peaks, cancelled = cancelled.Count, probe.Version, cacheRoundtrip = true });
        break;
    }
    default: throw new ArgumentException(scenario);
}

// 仅观测隔离工具副本。进程句柄保留到退出，取 Windows 记录的起止时间。
static async Task<List<object>> MonitorToolsAsync(string[] executables, CancellationToken stop)
{
    var seen = new Dictionary<int, Process>();
    while (!stop.IsCancellationRequested)
    {
        foreach (string exe in executables)
        {
            foreach (var proc in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
            {
                if (seen.ContainsKey(proc.Id)) { proc.Dispose(); continue; }
                try
                {
                    _ = proc.Handle;
                    if (string.Equals(proc.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                        seen.Add(proc.Id, proc);
                    else proc.Dispose();
                }
                catch (InvalidOperationException) { proc.Dispose(); }
            }
        }
        await Task.Delay(1);
    }
    var processes = new List<object>();
    foreach (var proc in seen.Values)
    {
        using (proc)
        {
            await proc.WaitForExitAsync();
            processes.Add(new { proc.ProcessName, proc.ExitCode, ms = (proc.ExitTime - proc.StartTime).TotalMilliseconds,
                cpuMs = proc.TotalProcessorTime.TotalMilliseconds });
        }
    }
    return processes;
}

sealed class IsolatedPlatform : IBossKeyPlatform
{
    public bool IsVisible => true;
    public bool Register(int id, BossKeyChord chord, out int error) => throw new NotSupportedException();
    public bool Unregister(int id, out int error) => throw new NotSupportedException();
    public bool Hide(out int error, out string detail) => throw new NotSupportedException();
    public bool Restore(out int error, out string detail) => throw new NotSupportedException();
}
