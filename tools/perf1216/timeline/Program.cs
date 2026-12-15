using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MediaTools.Core.Settings;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Resolve;

internal static class Program
{
    private static string Root => Path.GetFullPath(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT")!);
    private static readonly Dictionary<string, object> Results = new();
    private static string Drafts => Path.Combine(Root, "Drafts");
    private static string Output => Path.Combine(Root, "TimelineOutput");

    private static string WriteJson(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value), new UTF8Encoding(false));
        return path;
    }

    private static string MakeTextDraft()
    {
        string path = Path.Combine(Drafts, "text-convert", "draft_content.json");
        return WriteJson(path, new
        {
            fps = 25,
            canvas_config = new { width = 1920, height = 1080 },
            tracks = new[] { new { type = "text", segments = new[] { new { id = "marker", target_timerange = new { start = 0L, duration = 4004000L } } } } }
        });
    }

    private static string MakeLargeDraft(int segments)
    {
        string path = Path.Combine(Drafts, "large-read", "draft_content.json");
        var items = Enumerable.Range(0, segments).Select(index => new
        {
            id = "s" + index,
            target_timerange = new { start = (long)index * 100_000, duration = 100_000L },
            name = new string('x', 80)
        }).ToArray();
        return WriteJson(path, new { fps = 25, tracks = new[] { new { type = "text", segments = items } } });
    }

    private static void MakeDiscoveryFixtures(int count)
    {
        for (int index = 0; index < count; index++)
            WriteJson(Path.Combine(Drafts, "discovery", $"project-{index:D4}", "draft_content.json"), new { fps = 25, tracks = Array.Empty<object>() });
    }

    private static void MeasureDiscovery(string side)
    {
        var service = new DraftDiscoveryService();
        var coldWatch = Stopwatch.StartNew();
        var cold = service.Scan(Drafts, refresh: true);
        coldWatch.Stop();
        var warmWatch = Stopwatch.StartNew();
        var warm = service.Scan(Drafts);
        warmWatch.Stop();
        Results["47_discovery"] = new { side, projects = cold.Count, drafts = cold.Sum(project => project.Drafts.Count), cold_ms = coldWatch.Elapsed.TotalMilliseconds, warm_ms = warmWatch.Elapsed.TotalMilliseconds, warm_same = warm.Count == cold.Count };
    }

    private static void MeasureRead(string side, string path)
    {
        var process = Process.GetCurrentProcess();
        long beforeWorkingSet = process.WorkingSet64;
        long beforeManaged = GC.GetTotalMemory(forceFullCollection: true);
        var watch = Stopwatch.StartNew();
        Stage4Timeline timeline = Stage4Timeline.Read(path);
        watch.Stop();
        process.Refresh();
        Results["48_read"] = new { side, elapsed_ms = watch.Elapsed.TotalMilliseconds, segments = timeline.Clips.Count, error = timeline.Error, managed_before = beforeManaged, managed_after = GC.GetTotalMemory(false), working_set_before = beforeWorkingSet, working_set_after = process.WorkingSet64 };
    }

    private static void MeasureConvert(string side, string input)
    {
        string output = Path.Combine(Output, side + "-success");
        var progress = new List<ConvertProgress>();
        var process = Process.GetCurrentProcess();
        long beforeWorkingSet = process.WorkingSet64;
        var watch = Stopwatch.StartNew();
        var result = new ResolveConversionService().Convert(new ResolveConversionRequest { InputPath = input, OutputDirectory = output, OutputTypes = "audio_df" }, progress.Add, null, () => false);
        watch.Stop();
        process.Refresh();
        if (!result.Success) throw new IOException(side + " conversion failed: " + result.Message);
        Results["49_convert"] = new { side, elapsed_ms = watch.Elapsed.TotalMilliseconds, output_files = Directory.EnumerateFiles(result.OutputDirectory).Count(), output_directory = result.OutputDirectory, progress_count = progress.Count, final_percent = progress.LastOrDefault()?.Percent ?? 0, working_set_before = beforeWorkingSet, working_set_after = process.WorkingSet64 };
        var values = progress.Select(item => item.Percent).ToArray();
        Results["51_progress"] = new { side, count = progress.Count, final_percent = values.LastOrDefault(), regressions = values.Zip(values.Skip(1), (left, right) => right < left).Count(value => value) };
    }

    private static void MeasureCancel(string side, string input)
    {
        string output = Path.Combine(Output, side + "-cancel");
        bool cancel = false;
        var progress = new List<ConvertProgress>();
        var watch = Stopwatch.StartNew();
        var result = new ResolveConversionService().Convert(new ResolveConversionRequest { InputPath = input, OutputDirectory = output, OutputTypes = "audio_df" }, progress: item => { progress.Add(item); if (item.Percent >= 90) cancel = true; }, isCancelled: () => cancel);
        watch.Stop();
        Results["50_cancel"] = new { side, elapsed_ms = watch.Elapsed.TotalMilliseconds, success = result.Success, message = result.Message, output_directory_exists = Directory.Exists(output), published_files = Directory.Exists(output) ? Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Count() : 0, progress_count = progress.Count, max_percent = progress.Count == 0 ? 0 : progress.Max(item => item.Percent) };
    }

    private static void MeasureEncryptedBoundary(string side)
    {
        string path = Path.Combine(Drafts, "encrypted-boundary", "draft_content.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "encrypted-fixture", Encoding.ASCII);
        var watch = Stopwatch.StartNew();
        var result = new ResolveConversionService().Convert(new ResolveConversionRequest { InputPath = path, OutputDirectory = Path.Combine(Output, side + "-encrypted"), JianyingAppsDirectory = Path.Combine(Root, "NoJianyingComponent") });
        watch.Stop();
        Results["53_encrypted"] = new { side, elapsed_ms = watch.Elapsed.TotalMilliseconds, success = result.Success, message = result.Message, status = "N/A: no real encrypted Jianying sample/component supplied; failure boundary only" };
    }

    public static void Main()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"))) throw new InvalidOperationException("TestRoot required");
        Directory.CreateDirectory(Drafts); Directory.CreateDirectory(Output);
        string large = MakeLargeDraft(20_000);
        string text = MakeTextDraft();
        MakeDiscoveryFixtures(500);
        string side = Environment.GetEnvironmentVariable("PERF_CODE_REV") ?? "unknown";
        MeasureDiscovery(side);
        MeasureRead(side, large);
        MeasureConvert(side, text);
        MeasureCancel(side, text);
        MeasureEncryptedBoundary(side);
        File.WriteAllText(Path.Combine(Root, "timeline-results.json"), JsonSerializer.Serialize(new { at = DateTimeOffset.Now, side, results = Results }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Console.WriteLine(Path.Combine(Root, "timeline-results.json"));
    }
}
