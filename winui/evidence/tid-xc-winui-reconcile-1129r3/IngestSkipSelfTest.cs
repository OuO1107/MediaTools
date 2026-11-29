#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Ingest;
using MediaTools.WinUI.Settings;

// 全部业务对象均来自真实生产源码；只注入源卡身份、时钟与可观察文件流。
internal static class IngestSkipSelfTest
{
    private static readonly DateTimeOffset Clock = new(2026, 11, 29, 12, 0, 0, TimeSpan.FromHours(8));
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly List<object> Results = new();
    private static Dictionary<string, object?> Details = new();
    private static int Assertions;
    private static int Failures;
    private static int Blocked;
    private static string Work = string.Empty;
    private static string? Filter;

    private sealed class WindowsBlocked : Exception
    {
        internal WindowsBlocked(string message) : base(message) { }
    }

    private static void Check(bool condition, string message)
    {
        Assertions++;
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Ignore(IngestProgress _) { }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static Dictionary<string, string> Snapshot(string directory) => Directory.Exists(directory)
        ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(directory, path), Hash, StringComparer.Ordinal)
        : new(StringComparer.Ordinal);

    private static void Same(Dictionary<string, string> expected, Dictionary<string, string> actual, string message) =>
        Check(expected.Count == actual.Count && expected.All(pair => actual.TryGetValue(pair.Key, out string? digest)
            && pair.Value == digest), message);

    private static string Put(string root, string relative, int seed = 1, int size = 512)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        return path;
    }

    private static void Mutate(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        int first = stream.ReadByte();
        Check(first >= 0, "篡改夹具必须非空");
        stream.Position = 0;
        stream.WriteByte((byte)(first ^ 0x5A));
        stream.Flush(true);
    }

    private sealed class ObservedStream : FileStream
    {
        private readonly Action _closed;
        private int _reported;
        internal ObservedStream(string path, Action closed) : base(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan) => _closed = closed;
        private void Closed()
        {
            if (Interlocked.Exchange(ref _reported, 1) == 0) _closed();
        }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) Closed();
        }
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Closed();
        }
    }

    private sealed class Fixture
    {
        internal string DirectoryPath { get; }
        internal string Source { get; }
        internal string DestinationRoot { get; }
        internal string Data { get; }
        internal string Identity { get; set; } = "isolated-card-A";
        internal DateTimeOffset Time { get; set; } = Clock;
        internal CardIngestService Service { get; }
        internal IngestTaskCoordinator Coordinator { get; } = new();
        internal Action<string, int>? BeforeRead { get; set; }
        internal Action<string>? AfterDispose { get; set; }
        private readonly Dictionary<string, int> _opens = new(StringComparer.Ordinal);
        private readonly object _sync = new();
        private int _active;
        internal int Active => Volatile.Read(ref _active);
        internal string Day => Service.GetDestination(Time);
        internal Fixture(string name)
        {
            DirectoryPath = Path.Combine(Work, name);
            Source = Path.Combine(DirectoryPath, "source");
            DestinationRoot = Path.Combine(DirectoryPath, "destination");
            Data = Path.Combine(DirectoryPath, "app-data");
            Directory.CreateDirectory(Source);
            Directory.CreateDirectory(DestinationRoot);
            Service = new CardIngestService(DestinationRoot, () => Time, _ =>
            {
                if (!Directory.Exists(Source)) throw new IOException("夹具源卡已拔出");
                return Identity;
            }, path =>
            {
                string full = Path.GetFullPath(path);
                int count;
                lock (_sync) { count = _opens.GetValueOrDefault(full) + 1; _opens[full] = count; }
                BeforeRead?.Invoke(full, count);
                var stream = new ObservedStream(path, () =>
                {
                    Interlocked.Decrement(ref _active);
                    AfterDispose?.Invoke(full);
                });
                Interlocked.Increment(ref _active);
                return stream;
            }, dataDirectory: Data);
        }
        internal int Opens(string path) { lock (_sync) return _opens.GetValueOrDefault(Path.GetFullPath(path)); }
        internal Task<IngestSession> Start(IngestOptions? options = null, Action<IngestProgress>? progress = null,
            CancellationToken cancellation = default, string? custom = null) =>
            Service.StartAsync(Source, Day, progress ?? Ignore, cancellation, custom, options);
        internal Task Complete(IngestSession session, Action<IngestProgress>? progress = null,
            CancellationToken cancellation = default, SorterOptions? options = null, SettingsService? settings = null) =>
            new IngestBatchProcessor(Service, Coordinator).CompleteAsync(session,
                options ?? NativeOptions(), progress ?? Ignore, cancellation, settings);
    }

    private static SorterOptions NativeOptions() => new()
    {
        OrientationMode = 0, GroupMode = 1, Workers = 2, AccurateSamples = 5,
        DeleteOriginalsAfterVerify = false
    };

    private static void Copied(IngestSession session, int count)
    {
        Check(session.AllCopied && session.CopyFinished && session.CopiedCount == count && session.Files.Count == count,
            "应只完整拷入保留文件：" + session.Error);
        Check(session.Files.All(file => file.State == IngestState.Copied
            && file.SourceSha256.Length == 0 && file.DestinationSha256.Length == 0), "纯拷阶段不能填入哈希或校验通过状态");
        Check(session.ManifestError.Length == 0 && session.ManifestPaths.Count == 1,
            "仅应用域记录必须在返回前持久化：" + session.ManifestError);
    }

    private static void Passed(IngestSession session)
    {
        Check(session.AllVerified && session.VerificationState == IngestVerificationState.Passed,
            "真实最终位置校验应通过：" + session.VerificationError + " / " + session.SortProjectionError);
        Check(session.Files.All(file => file.State == IngestState.Verified && file.SourceSha256.Length == 64
            && file.SourceSha256 == file.DestinationSha256), "每项必须有相同的完整源卡／副本哈希");
    }

    private static void AppRecords(Fixture f, IngestSession session, bool noSort)
    {
        Check(session.ManifestPaths.All(path => IngestFinalLocations.Within(f.Data, path)), "收卡记录只能位于注入应用数据域");
        Check(!Directory.GetFiles(f.DestinationRoot, "收卡*", SearchOption.AllDirectories).Any(), "目的地零收卡记录");
        if (noSort)
            Check(Directory.GetFiles(f.DestinationRoot, "*", SearchOption.AllDirectories).Length == session.CopiedCount,
                "不整理的目的地只能有素材，不能落 JSON、临时文件或其他记账");
    }

    private sealed record Entry(string Kind, string Source, string Target, string State, string UndoState);
    private static Entry[] Entries(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.GetProperty("Entries").EnumerateArray().Select(item => new Entry(
            item.GetProperty("Kind").GetString()!, item.GetProperty("Source").GetString()!,
            item.GetProperty("Target").GetString()!, item.GetProperty("State").GetString()!,
            item.GetProperty("UndoState").GetString()!)).ToArray();
    }

    private static Dictionary<string, string> ManifestHashes(IngestSession session) => session.SortManifestPaths.ToDictionary(path => path, Hash);
    private static void ManifestsUnchanged(Dictionary<string, string> hashes) =>
        Check(hashes.Count > 0 && hashes.All(pair => Hash(pair.Key) == pair.Value), "只读校验前后整理清单字节 SHA-256 必须完全不变");

    private static async Task Case(string name, int[] clauses, Func<Task> action)
    {
        if (Filter is not null && !name.Contains(Filter, StringComparison.Ordinal)) return;
        int before = Assertions;
        var watch = Stopwatch.StartNew();
        Details = new();
        string result = "PASS";
        string? error = null;
        try { await action(); }
        catch (WindowsBlocked blocked) { result = "BLOCKED_WINDOWS"; error = blocked.Message; Blocked++; }
        catch (Exception failure) { result = "FAIL"; error = failure.ToString(); Failures++; }
        Results.Add(new { name, clauses, result, assertions = Assertions - before, seconds = watch.Elapsed.TotalSeconds, error, details = Details });
        Console.WriteLine(result + " " + name + (error is null ? string.Empty : "：" + error));
    }

    private static async Task Keep300()
    {
        var f = new Fixture("keep-300");
        for (int i = 0; i < 195; i++) Put(f.Source, $"PRIVATE/M4ROOT/CLIP/V{i:D3}.MP4", i);
        for (int i = 0; i < 70; i++) Put(f.Source, $"DCIM/100MSDCF/P{i:D3}.JPG", 300 + i);
        for (int i = 0; i < 35; i++) Put(f.Source, $"DCIM/100MSDCF/R{i:D3}.ARW", 500 + i);
        for (int i = 0; i < 12; i++) Put(f.Source, $"PRIVATE/M4ROOT/THMBNL/T{i:D3}.JPG", 700 + i);
        for (int i = 0; i < 7; i++) Put(f.Source, $"PRIVATE/M4ROOT/CLIP/M{i:D3}.XML", 800 + i);
        foreach (string path in new[] { "AVF_INFO/avf.bin", "AVF_INFO/deep/avf2.bin", "PRIVATE/DATABASE/database.bin",
            "PRIVATE/SONY/SONYCARD.IND", "System Volume Information/volume.bin" }) Put(f.Source, path);
        var baseline = Snapshot(f.Source);
        var progress = new List<IngestProgress>();
        IngestSession session = await f.Start(new(false, false), progress.Add);
        Copied(session, 300);
        Check(session.Files.Count(file => Path.GetExtension(file.Source) == ".MP4") == 195, "195 个视频全部保留");
        Check(session.Files.Count(file => Path.GetExtension(file.Source) is ".JPG" or ".ARW") == 105, "105 个照片全部保留");
        Check(session.SkippedThumbnails == 12 && session.SkippedXml == 7 && session.SkippedSystem == 5, "跳过分类计数必须精确");
        Check(session.SkippedSummary.Contains("XML 7") && session.SkippedSummary.Contains("缩略图 12")
            && session.SkippedSummary.Contains("系统文件 5"), "跳过小结必须含三类数量");
        foreach (IngestFile file in session.Files)
        {
            Check(Path.GetDirectoryName(file.Destination) == f.Day, "原文件名平铺进日期夹，不能保留卡目录");
            Check(Path.GetFileName(file.Destination) == Path.GetFileName(file.Source), "必须保留原文件名");
            Check(Hash(file.Destination) == baseline[file.RelativePath], "独立哈希确认纯拷素材一致");
            Check(f.Opens(file.Source) == 1 && f.Opens(file.Destination) == 0, "纯拷只开源一次，不读回目标");
        }
        Check(progress.Where(p => p.Phase == "拷贝").All(p => p.Total == 300 && p.Index >= 1 && p.Index <= 300), "跳过文件不进拷贝分母");
        AppRecords(f, session, true);
        await f.Complete(session, progress.Add);
        Passed(session);
        Check(progress.Where(p => p.Phase.Contains("SHA-256", StringComparison.Ordinal)).All(p => p.Total == 300), "校验分母只含实际拷入项");
        foreach (IngestFile file in session.Files)
            Check(f.Opens(file.Source) == 2 && f.Opens(file.Destination) == 1, "只校验保留素材，原卡／目标各重读一次");
        Same(baseline, Snapshot(f.Source), "整张夹具卡路径和内容不变");
        IngestSession? latest = await new CardIngestService(f.DestinationRoot, () => Clock, _ => f.Identity,
            dataDirectory: f.Data).LoadLatestAsync();
        Check(latest is not null && latest.Id == session.Id && latest.AllVerified && latest.SkippedXml == 7
            && latest.SkippedThumbnails == 12 && latest.SkippedSystem == 5, "跨服务实例读取应用记录，保留结果及跳过计数");
        AppRecords(f, session, true);
        Details["kept"] = new { video = 195, photo = 105, total = 300 };
        Details["skipped"] = new { xml = session.SkippedXml, thumbnail = session.SkippedThumbnails, system = session.SkippedSystem };
        Details["manifest"] = session.ManifestPaths;
    }

    private static async Task ThumbnailScope()
    {
        var f = new Fixture("thumbnail-scope");
        Put(f.Source, "PRIVATE/M4ROOT/THMBNL/skip.JPG");
        Put(f.Source, "private/m4root/thmbnl/deep/skip2.jPg");
        foreach (string relative in new[] { "DCIM/photo.JPG", "DCIM/raw.ARW", "PRIVATE/M4ROOT/THMBNL/thumbnail-location-raw.ARW",
            "OTHER/THMBNL/real-photo.JPG", "THMBNL/root-photo.JPG", "PRIVATE/M4ROOT/THMBNL-extra/near.JPG" }) Put(f.Source, relative);
        IngestSession session = await f.Start(new(false, false));
        Details["retained"] = session.Files.Select(file => file.RelativePath).ToArray();
        Details["skipped_thumbnails"] = session.SkippedThumbnails;
        Check(session.SkippedThumbnails == 2, "仅 PRIVATE/M4ROOT/THMBNL 内 JPG 跳过，别处同名 THMBNL 不扩大过滤");
        Copied(session, 6);
        Check(session.Files.Any(file => file.RelativePath.Replace('\\', '/') == "OTHER/THMBNL/real-photo.JPG"), "别处真 JPG 必须拷入");
        await f.Complete(session);
        Passed(session);
    }

    private static async Task XmlToggle()
    {
        Check(!new IngestOptions().CopyXml && new IngestOptions().CopyAndSort, "批次开关默认 XML 关、拷贝并整理开");
        foreach (bool copyXml in new[] { false, true })
        {
            var f = new Fixture("xml-" + copyXml);
            Put(f.Source, "PRIVATE/M4ROOT/CLIP/side.XML");
            Put(f.Source, "meta/small.xMl");
            Put(f.Source, "DCIM/picture.JPG");
            IngestSession session = await f.Start(new(copyXml, false));
            Copied(session, copyXml ? 3 : 1);
            Check(session.SkippedXml == (copyXml ? 0 : 2), "XML 开关控制枚举与跳过数");
            Check(session.Files.Count(file => Path.GetExtension(file.Source).Equals(".xml", StringComparison.OrdinalIgnoreCase))
                == (copyXml ? 2 : 0), "XML 开启照拷，默认不进清单");
            await f.Complete(session);
            Passed(session);
            AppRecords(f, session, true);
        }
    }

    private static async Task SystemScope()
    {
        var f = new Fixture("system-scope");
        string[] skip = { "AVF_INFO/a.bin", "avf_info/deep/b.dat", "PRIVATE/DATABASE/c.XML",
            "private/database/deep/d.JPG", "PRIVATE/SONY/SONYCARD.IND", "System Volume Information/f.bin" };
        string[] keep = { "MY/AVF_INFO/keep-avf.bin", "MY/PRIVATE/DATABASE/keep-database.db",
            "MY/System Volume Information/keep-volume.dat", "ELSE/SONYCARD.IND", "PRIVATE/SONY/other.IND",
            "PRIVATE/SONY/SONYCARD.IND.extra", "AVF_INFOextra/near.bin", "PRIVATE/DATABASE-extra/near2.dat" };
        foreach (string path in skip.Concat(keep)) Put(f.Source, path);
        var baseline = Snapshot(f.Source);
        IngestSession session = await f.Start(new(false, false));
        Copied(session, keep.Length);
        Check(session.SkippedSystem == skip.Length && session.SkippedXml == 0 && session.SkippedThumbnails == 0,
            "系统位置优先单列计数，不能按 XML/JPG/IND 后缀全局跳过");
        Check(session.Files.Select(file => file.RelativePath.Replace('\\', '/')).Order().SequenceEqual(keep.Order()), "系统过滤只能作用于指定根位置");
        await f.Complete(session);
        Passed(session);
        Same(baseline, Snapshot(f.Source), "系统跳过不是先拷后删，也不动源卡");
        AppRecords(f, session, true);
    }

    private static async Task FlatConflicts()
    {
        var f = new Fixture("flat-conflicts");
        Put(f.Source, "A/same.JPG", 1);
        Put(f.Source, "B/same.JPG", 2);
        Put(f.Source, "C/existing.ARW", 3);
        string custom = Path.Combine(f.DirectoryPath, "explicit-destination");
        string existing = Put(custom, "existing.ARW", 99);
        string originalHash = Hash(existing);
        var baseline = Snapshot(f.Source);
        IngestSession session = await f.Start(new(false, false), custom: custom);
        Check(session.Files.Count == 3 && session.CopiedCount == 1 && session.Files.Count(file => file.State == IngestState.Conflict) == 2,
            "平铺同名与既有文件都必须冲突，不能覆盖");
        Check(Hash(existing) == originalHash, "已有素材哈希不变");
        Check(session.Files.All(file => Path.GetDirectoryName(file.Destination) == custom), "显式目的地保持原位置且全部平铺");
        IngestFile published = session.Files.Single(file => file.IsCopied);
        Check(Hash(published.Source) == Hash(published.Destination), "同名文件仅有一个完整副本");
        Check(Directory.GetFiles(custom, "*", SearchOption.AllDirectories).Length == 2, "冲突不留下额外文件或收卡记录");
        await f.Complete(session);
        Check(!session.AllVerified && session.Files.Count(file => file.State == IngestState.Verified) == 1, "冲突批次不能假报全量通过");
        Check(Hash(existing) == originalHash, "校验不能修改冲突目的地");
        Same(baseline, Snapshot(f.Source), "冲突与校验都不能移动／修改源文件");
    }

    private static Task SettingsIsolation()
    {
        var f = new Fixture("settings");
        var settings = new SettingsService(new JsonSettingsStore(f.Data));
        Check(!settings.Snapshot.IngestCopyXml && settings.Snapshot.IngestCopyAndSort, "两个设置默认值正确");
        WinUiSettings candidate = settings.Snapshot;
        candidate.IngestCopyXml = true;
        candidate.IngestCopyAndSort = false;
        candidate.Sorter = new SorterOptions { OrientationMode = 1, GroupMode = 2, Workers = 7,
            AccurateSamples = 8, DeleteOriginalsAfterVerify = true, LastRoot = "snapshot-root", LastManifestPath = "snapshot-index" };
        settings.Save(candidate);
        candidate.IngestCopyXml = false;
        candidate.Sorter.Workers = 32;
        var reopened = new SettingsService(new JsonSettingsStore(f.Data));
        Check(reopened.Snapshot.IngestCopyXml && !reopened.Snapshot.IngestCopyAndSort && reopened.Snapshot.Sorter.Workers == 7,
            "跨实例持久化且 Save 不保留外部对象引用");
        WinUiSettings snapshot = reopened.Snapshot;
        SorterOptions options = reopened.CreateSorterOptions();
        Check(options.OrientationMode == 1 && options.GroupMode == 2 && options.Workers == 7
            && options.AccurateSamples == 8 && options.DeleteOriginalsAfterVerify && options.LastRoot == "snapshot-root"
            && options.LastManifestPath == "snapshot-index", "共享整理设置的每个字段都进入启动副本");
        snapshot.Sorter.GroupMode = 0;
        snapshot.IngestCopyAndSort = true;
        options.Workers = 1;
        options.LastManifestPath = "changed-by-consumer";
        Check(reopened.Snapshot.Sorter.GroupMode == 2 && reopened.Snapshot.Sorter.Workers == 7
            && reopened.Snapshot.Sorter.LastManifestPath == "snapshot-index" && !reopened.Snapshot.IngestCopyAndSort,
            "Snapshot／CreateSorterOptions 均不能污染共享设置");
        snapshot = reopened.Snapshot;
        snapshot.IngestCopyXml = false;
        snapshot.IngestCopyAndSort = true;
        reopened.Save(snapshot);
        var third = new SettingsService(new JsonSettingsStore(f.Data));
        Check(!third.Snapshot.IngestCopyXml && third.Snapshot.IngestCopyAndSort, "反向切换同样跨实例持久化");
        Details["settings_file"] = third.FilePath;
        return Task.CompletedTask;
    }

    private static async Task NativeBatch()
    {
        var f = new Fixture("native-batch");
        foreach (string name in new[] { "fresh-a.JPG", "fresh-b.JPG", "fresh-c.ARW", "fresh-d.ARW" }) Put(f.Source, "DCIM/" + name, name.Length);
        string oldRoot = Put(f.Day, "previous.JPG", 80);
        string oldNested = Put(f.Day, "previous-sub/older.ARW", 81);
        string category = new DirectoryInfo(f.Day).Name + "jpg";
        string oldCategory = Put(f.Day, category + "/already.JPG", 82);
        var old = new[] { oldRoot, oldNested, oldCategory }.ToDictionary(path => path, Hash);
        var source = Snapshot(f.Source);
        var shared = new SettingsService(new JsonSettingsStore(f.Data));
        var snapshot = shared.Snapshot;
        snapshot.Sorter = NativeOptions();
        shared.Save(snapshot);
        SorterOptions options = shared.CreateSorterOptions();
        string optionsBefore = JsonSerializer.Serialize(options);
        IngestSession session = await f.Start();
        Copied(session, 4);
        Dictionary<string, string>? manifestBefore = null;
        bool sortedBeforeVerify = false;
        f.BeforeRead = (path, count) =>
        {
            if (count == 2 && IngestFinalLocations.Within(f.Source, path) && manifestBefore is null)
            {
                sortedBeforeVerify = session.SortManifestPaths.Count == 1 && session.Files.All(file => file.SortHandled)
                    && session.Files.All(file => file.FinalPaths.Count == 2);
                manifestBefore = ManifestHashes(session);
            }
        };
        await f.Complete(session, options: options, settings: shared);
        Passed(session);
        Check(sortedBeforeVerify, "必须纯拷返回后先整理全部新文件，再开始最终位置校验");
        Check(session.SortManifestPaths.Count == 1 && f.Coordinator.RecentManifest == session.SortManifestPaths.Single(), "完整批次只调一次真实整理并共享最近撤销索引");
        Entry[] entries = Entries(session.SortManifestPaths.Single());
        Check(entries.Length == 8 && entries.Count(e => e.Kind == "Copy") == 4 && entries.Count(e => e.Kind == "Archive") == 4,
            "真实照片原生路径记录四个分类复制与四个原件归置");
        Check(entries.All(e => session.Files.Any(file => file.CopyDestination == e.Source)), "整理动作只能命中本轮白名单");
        foreach (IngestFile file in session.Files)
        {
            string[] expected = entries.Where(entry => entry.Source == file.CopyDestination).Select(entry => entry.Target).Order().ToArray();
            Check(file.FinalPaths.Order().SequenceEqual(expected), "最终位置必须同时包含分类副本与归置原件");
            Check(!File.Exists(file.CopyDestination) && file.FinalPaths.All(File.Exists), "原平铺路径已归置，校验不能仍验旧落点");
            Check(file.FinalPaths.All(path => f.Opens(path) == 1 && Hash(path) == source[file.RelativePath]), "两个最终保留路径必须都被真实校验读取");
        }
        Check(manifestBefore is not null, "必须捕获真实校验开始前整理清单");
        ManifestsUnchanged(manifestBefore!);
        Check(old.All(pair => File.Exists(pair.Key) && Hash(pair.Key) == pair.Value), "上一批根目录／子目录／分类素材位置与 hash 不变");
        Same(source, Snapshot(f.Source), "原卡路径和 hash 不变");
        Check(JsonSerializer.Serialize(options) == optionsBefore, "真实整理不得污染传入启动选项（包括 LastManifestPath）");
        var persisted = new SettingsService(new JsonSettingsStore(f.Data)).Snapshot;
        Check(persisted.Sorter.LastManifestPath == f.Coordinator.RecentManifest && persisted.Sorter.LastRoot == f.Day,
            "持久化共享最近撤销索引");
        Check(persisted.Sorter.Workers == 2 && persisted.Sorter.GroupMode == 1 && !persisted.IngestCopyXml && persisted.IngestCopyAndSort,
            "写回最近索引不能污染开关和整理选项");
        AppRecords(f, session, false);
        Details["manifest_hashes_before_verify"] = manifestBefore;
        Details["old_materials"] = old;
        Details["final_paths"] = session.Files.ToDictionary(file => file.RelativePath, file => file.FinalPaths);
    }

    private static async Task CorruptFinal(string kind)
    {
        var f = new Fixture("corrupt-final-" + kind);
        Put(f.Source, "DCIM/final.JPG", 57, 2048);
        IngestSession session = await f.Start();
        bool changed = false;
        Dictionary<string, string>? before = null;
        f.BeforeRead = (path, count) =>
        {
            if (count == 2 && path.StartsWith(f.Source + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !changed)
            {
                string manifest = session.SortManifestPaths.Single();
                before = ManifestHashes(session);
                string target = Entries(manifest).Single(entry => entry.Kind == kind).Target;
                Mutate(target);
                changed = true;
                Details["tampered_final"] = target;
            }
        };
        await f.Complete(session);
        Check(changed, "必须在真实整理后、首次校验前篡改最终位置");
        Check(session.VerificationState == IngestVerificationState.Failed && session.Files.Single().State == IngestState.Corrupt
            && !session.AllVerified, "最终 " + kind + " 损坏必须被发现，不能仅验另一份通过");
        ManifestsUnchanged(before!);
    }

    private static async Task EmptyWhitelist()
    {
        var f = new Fixture("empty-whitelist");
        string old = Put(f.Day, "old.JPG", 54);
        string before = Hash(old);
        SortResult result = await f.Coordinator.SortAsync(f.Day, NativeOptions(), Array.Empty<string>(), _ => { }, _ => { }, CancellationToken.None);
        Check(result.Files.Count == 0 && result.Copied == 0 && result.Review == 0, "空白名单不得回退全量");
        Check(File.Exists(old) && Hash(old) == before && Entries(result.ManifestPath).Length == 0, "空白名单不触碰旧素材");
        Put(f.Source, "only.XML");
        IngestSession session = await f.Start();
        Check(session.Files.Count == 0 && session.SkippedXml == 1, "全跳批次应为零项");
        await f.Complete(session);
        Check(session.SortManifestPaths.Count == 0 && File.Exists(old) && Hash(old) == before, "空批次 processor 不允许调用全量整理");
        Check(!Directory.GetFiles(f.DestinationRoot, "收卡*", SearchOption.AllDirectories).Any(), "全跳批次也不能在目的地落收卡账");
    }

    private static async Task SourceRecovery()
    {
        var f = new Fixture("source-recovery");
        Put(f.Source, "DCIM/card.ARW", 77, 2 * 1024 * 1024);
        IngestSession session = await f.Start(new(false, false));
        string destination = session.Files.Single().Destination;
        string hash = Hash(destination);
        string unplugged = Path.Combine(f.DirectoryPath, "unplugged-source");
        Directory.Move(f.Source, unplugged);
        await f.Complete(session);
        Check(session.VerificationState == IngestVerificationState.Incomplete && session.VerificationError.Contains("源卡不在")
            && session.Files.Single().State == IngestState.Copied && !session.AllVerified, "拔卡只报校验未完成，不能假过或把好副本标坏");
        Check(Hash(destination) == hash, "拔卡不撤销已完成副本");
        Directory.Move(unplugged, f.Source);
        f.Identity = "different-card-B";
        await f.Coordinator.VerifyAsync(f.Service, session, Ignore, CancellationToken.None);
        Check(session.VerificationState == IngestVerificationState.Incomplete && !session.AllVerified, "同路径换卡仍不能通过");
        f.Identity = "isolated-card-A";
        await f.Coordinator.VerifyAsync(f.Service, session, Ignore, CancellationToken.None);
        Passed(session);
        Check(Hash(destination) == hash, "原卡恢复后续验只读");
    }

    private static async Task CancellationRecovery()
    {
        var f = new Fixture("cancel-recovery");
        Put(f.Source, "large.JPG", 20, 3 * 1024 * 1024);
        using var copyCancellation = new CancellationTokenSource();
        IngestSession session = await f.Start(new(false, false), p =>
        {
            if (p.Phase == "拷贝" && p.BytesCopied > 0) copyCancellation.Cancel();
        }, copyCancellation.Token);
        Check(session.Cancelled && !session.AllCopied && !File.Exists(session.Files.Single().Destination), "实际复制字节后取消不能发布半文件");
        Check(!Directory.GetFiles(f.DestinationRoot, "*.tmp", SearchOption.AllDirectories).Any() && f.Active == 0, "取消复制排空读流并清理暂存");
        await f.Service.RetryAsync(session, session.Files.Single(), Ignore, CancellationToken.None);
        Copied(session, 1);
        string destination = session.Files.Single().Destination;
        string digest = Hash(destination);
        using var verificationCancellation = new CancellationTokenSource();
        bool actualRead = false;
        await f.Complete(session, p =>
        {
            if (p.Phase.Contains("原卡", StringComparison.Ordinal) && p.BytesCopied > 0)
            { actualRead = true; verificationCancellation.Cancel(); }
        }, verificationCancellation.Token);
        Check(actualRead && session.VerificationState == IngestVerificationState.Incomplete && f.Active == 0, "真实校验读流取消后必须释放，保留未完成状态");
        await f.Coordinator.VerifyAsync(f.Service, session, Ignore, CancellationToken.None);
        Passed(session);
        Check(Hash(destination) == digest, "续验不重拷、不改副本");
    }

    private static async Task UndoDuringRead(bool existingCategory)
    {
        var f = new Fixture(existingCategory ? "undo-archive-only" : "undo-created-category");
        const string name = "undo.JPG";
        string source = Put(f.Source, name, 91, 3 * 1024 * 1024);
        string sourceHash = Hash(source);
        string? preexisting = null;
        if (existingCategory)
        {
            preexisting = Path.Combine(f.Day, new DirectoryInfo(f.Day).Name + "jpg", name);
            Directory.CreateDirectory(Path.GetDirectoryName(preexisting)!);
            File.Copy(source, preexisting);
        }
        IngestSession session = await f.Start();
        Task<SortUndoResult>? undo = null;
        bool requestedWithOpenReader = false;
        bool enteredAfterRelease = false;
        bool verificationIncompleteAtEntry = false;
        Dictionary<string, string>? before = null;
        await f.Complete(session, p =>
        {
            if (p.Phase.Contains("原卡", StringComparison.Ordinal) && p.BytesCopied > 0 && undo is null)
            {
                before = ManifestHashes(session);
                requestedWithOpenReader = f.Active > 0;
                undo = f.Coordinator.MutateAsync(async () =>
                {
                    enteredAfterRelease = f.Active == 0;
                    verificationIncompleteAtEntry = session.VerificationState == IngestVerificationState.Incomplete;
                    ManifestsUnchanged(before);
                    return await Task.Run(() => new SortUndoService().Undo(session.SortManifestPaths.Single(), _ => { }, () => false));
                }, CancellationToken.None);
            }
        });
        Check(undo is not null && requestedWithOpenReader, "必须在真实校验流持有期间请求 coordinator.MutateAsync 撤销");
        SortUndoResult result = await undo!.WaitAsync(TimeSpan.FromSeconds(20));
        Check(enteredAfterRelease && verificationIncompleteAtEntry && f.Active == 0, "原撤销服务只能在校验已取消、全部读流释放后进入");
        Check(File.Exists(source) && Hash(source) == sourceHash, "撤销不能动原卡");
        Details["undo"] = result;
        Details["requested_with_reader"] = requestedWithOpenReader;
        Details["entered_after_stream_release"] = enteredAfterRelease;
        Details["manifest"] = session.SortManifestPaths.Single();
        if (!result.Success && !OperatingSystem.IsWindows() && result.Message.Contains("kernel32", StringComparison.OrdinalIgnoreCase))
        {
            Check(!existingCategory, "只有分类副本删除动作才允许因 Windows API 阻塞");
            Check(!session.AllVerified && session.SortProjectionError.Length > 0, "原撤销部分完成产生 Pending 时必须阻止假通过");
            throw new WindowsBlocked("真实 SortUndoService 已调用并恢复归置原件；删除新建分类副本依赖 kernel32，Linux 无法完成。保留 Pending 原证据，不替身、不改撤销算法。");
        }
        Check(result.Success && result.RestoredCount == 1, "真实撤销必须成功恢复一个原件：" + result.Message);
        IngestFile file = session.Files.Single();
        Check(File.Exists(file.CopyDestination) && Hash(file.CopyDestination) == sourceHash, "撤销恢复原平铺落点且 hash 不变");
        Check(file.FinalPaths.SequenceEqual(new[] { file.CopyDestination }) && file.State == IngestState.Copied
            && !session.AllVerified, "撤销后最终位置重新对账、撤销旧通过结论");
        if (preexisting is not null)
            Check(File.Exists(preexisting) && Hash(preexisting) == sourceHash, "复用既有分类副本不属于本轮，撤销不得删除");
        else
            Check(!File.Exists(Path.Combine(f.Day, new DirectoryInfo(f.Day).Name + "jpg", name)), "真实撤销删除本轮分类副本");
        var afterUndo = ManifestHashes(session);
        int readsBeforeResume = f.Opens(file.CopyDestination);
        await f.Coordinator.VerifyAsync(f.Service, session, Ignore, CancellationToken.None);
        Passed(session);
        Check(f.Opens(file.CopyDestination) == readsBeforeResume + 1, "撤销后必须真实读取恢复路径续验");
        ManifestsUnchanged(afterUndo);
        Details["manifest_hashes_after_undo_before_resume"] = afterUndo;
    }

    private static async Task ManualSortRepairOwnership()
    {
        foreach (bool reused in new[] { true, false })
        {
            var f = new Fixture("manual-sort-repair-" + reused);
            string source = Put(f.Source, "manual.JPG", 123, 2048);
            string category = Path.Combine(f.Day, new DirectoryInfo(f.Day).Name + "jpg", "manual.JPG");
            if (reused)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(category)!);
                File.Copy(source, category);
            }
            IngestSession session = await f.Start(new(false, false));
            f.Coordinator.Register(f.Service, session);
            SortResult sorted = await f.Coordinator.SortAsync(f.Day, NativeOptions(),
                new[] { session.Files.Single().CopyDestination }, _ => { }, _ => { }, CancellationToken.None);
            Check(sorted.Success && !session.Files.Single().SortHandled, "手动整理真实入口不能假设收卡 SortHandled 已置位");
            string target = reused ? category : Entries(sorted.ManifestPath).Single(entry => entry.Kind == "Archive").Target;
            Mutate(target);
            await f.Coordinator.VerifyAsync(f.Service, session, Ignore, CancellationToken.None);
            IngestFile file = session.Files.Single();
            Check(file.State == IngestState.Corrupt && file.Destination == target, "手动整理后目标损坏应真实检出");
            var before = Snapshot(f.DestinationRoot);
            await f.Service.RetryAsync(session, file, Ignore, CancellationToken.None);
            if (reused)
            {
                Check(file.State == IngestState.Corrupt && file.Error.Contains("不属于本轮", StringComparison.Ordinal)
                    && file.CorruptBackup.Length == 0, "SortHandled=false 也不能隔离／覆盖复用的既有分类素材");
                Same(before, Snapshot(f.DestinationRoot), "拒绝补拷时既有素材和整理记录全部字节／位置不变");
            }
            else
            {
                Check(file.State == IngestState.Copied && file.Destination == target && file.CopyDestination != target,
                    "手动整理后本轮自有最终位置应原位补拷，不能回退平铺路径");
                Check(Hash(target) == Hash(source) && !File.Exists(file.CopyDestination), "只修真实最终落点，保留原平铺落点为空");
                await f.Coordinator.VerifyAsync(f.Service, session, Ignore, CancellationToken.None);
                Passed(session);
            }
        }
    }

    private static async Task LatestByStartedAt()
    {
        var f = new Fixture("latest-started-at");
        Put(f.Source, "older.bin", 1);
        IngestSession older = await f.Start(new(false, false));
        f.Coordinator.Register(f.Service, older);
        f.Time = f.Time.AddMinutes(1);
        string secondSource = Path.Combine(f.DirectoryPath, "second-source");
        Put(secondSource, "newer.bin", 2);
        IngestSession newer = await f.Service.StartAsync(secondSource, f.Day, Ignore, CancellationToken.None,
            options: new(false, false));
        f.Coordinator.Register(f.Service, newer);
        await f.Coordinator.MutateAsync(() => Task.FromResult(true), CancellationToken.None);
        await f.Service.PersistAsync(older);
        // 明确放大旧记录被重存后的 mtime，不依赖平台时间戳分辨率或调度顺序。
        File.SetLastWriteTimeUtc(older.ManifestPaths.Single(), Clock.UtcDateTime.AddDays(30));
        Check(File.GetLastWriteTimeUtc(older.ManifestPaths.Single()) > File.GetLastWriteTimeUtc(newer.ManifestPaths.Single()),
            "夹具必须确保旧批记录 mtime 较新");
        IngestSession? latest = await new CardIngestService(f.DestinationRoot, () => f.Time, _ => f.Identity,
            dataDirectory: f.Data).LoadLatestAsync();
        Check(latest is not null && latest.Id == newer.Id && latest.StartedAt > older.StartedAt,
            "LoadLatest 必须按批次 StartedAt，不能让旧登记 session 重存抬高 mtime 抢走最近批次");
        Details["older_id"] = older.Id;
        Details["newer_id"] = newer.Id;
        Details["latest_id"] = latest!.Id;
    }

    private static async Task QueuedSortCancellation()
    {
        var f = new Fixture("queued-sort-cancel");
        Put(f.Source, "queued.JPG", 71);
        IngestSession session = await f.Start();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> holding = f.Coordinator.MutateAsync(async () =>
        {
            entered.SetResult(true);
            await release.Task;
            return true;
        }, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        void WriterQueued() { if (f.Coordinator.IsMutating) queued.TrySetResult(true); }
        f.Coordinator.Changed += WriterQueued;
        using var cancellation = new CancellationTokenSource();
        Task completion = f.Complete(session, cancellation: cancellation.Token);
        bool cancelled = false;
        try
        {
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            try { await completion.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { cancelled = true; }
        }
        finally
        {
            f.Coordinator.Changed -= WriterQueued;
            release.TrySetResult(true);
            await holding.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Check(cancelled && session.SortManifestPaths.Count == 0 && session.Files.All(file => !file.SortHandled),
            "等待写锁被取消且未产出整理记录，不能吞取消或把本批误标已整理");
        await f.Complete(session);
        Passed(session);
        Check(session.SortManifestPaths.Count == 1 && session.Files.All(file => file.SortHandled),
            "取消后重试必须仍能整理此批，不能永远跳过");
    }

    public static async Task<int> Main(string[] args)
    {
        if (args.Length is < 1 or > 2) throw new ArgumentException("参数：隔离夹具绝对目录 [用例名称子串]");
        Work = Path.GetFullPath(args[0]);
        Filter = args.Length == 2 ? args[1] : null;
        Directory.CreateDirectory(Work);
        await Case("八条基准：195视频+105照片=300，跳过数、分母、零目的地账", new[] { 1, 2, 3, 4, 5, 6, 8 }, Keep300);
        await Case("缩略图仅限指定位置，别处JPG与ARW保留", new[] { 1, 5 }, ThumbnailScope);
        await Case("XML默认跳与开启照拷", new[] { 2, 3 }, XmlToggle);
        await Case("系统路径仅指定位置过滤而非全局后缀", new[] { 3, 4, 5 }, SystemScope);
        await Case("平铺同名冲突不覆盖且保持显式目的地", new[] { 5, 6, 8 }, FlatConflicts);
        await Case("两开关默认、跨实例持久化和共享启动快照隔离", new[] { 2, 7 }, SettingsIsolation);
        await Case("照片原生整批白名单，旧素材不动、最终双位置及清单只读", new[] { 7, 8 }, NativeBatch);
        await Case("分类副本损坏必须在最终位置发现", new[] { 7 }, () => CorruptFinal("Copy"));
        await Case("归置原件损坏必须在最终位置发现", new[] { 7 }, () => CorruptFinal("Archive"));
        await Case("空白名单和全跳批次绝不回退全量", new[] { 7 }, EmptyWhitelist);
        await Case("源卡拔出、换卡、原卡恢复与续验", new[] { 7, 8 }, SourceRecovery);
        await Case("实际复制／校验中取消后重拷与续验", new[] { 7 }, CancellationRecovery);
        await Case("真实归置撤销经互斥取消读流，撤销后续验及清单hash不变", new[] { 7 }, () => UndoDuringRead(true));
        await Case("真实新分类副本撤销经互斥取消读流（Windows删除原语）", new[] { 7 }, () => UndoDuringRead(false));
        await Case("审查回归：手动整理既有分类素材不隔离，自有最终位置可补拷", new[] { 7 }, ManualSortRepairOwnership);
        await Case("审查回归：最近记录按StartedAt而非旧批重存mtime", new[] { 8 }, LatestByStartedAt);
        await Case("审查回归：等待整理写锁取消不能误标SortHandled", new[] { 7 }, QueuedSortCancellation);
        if (Results.Count == 0) { Failures++; Console.WriteLine("FAIL 用例筛选结果为空"); }
        File.WriteAllText(Path.Combine(Work, "service-results.json"), JsonSerializer.Serialize(new
        {
            task_id = "tid-xc-winui-ingestskip-1129r4", result = Failures == 0 ? "PASS_EXECUTABLE_CASES" : "FAIL",
            assertions = Assertions, failed = Failures, selected_cases = Results.Count,
            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            not_run = new[] { "Windows 原生 WinUI/XAML 构建与截图", "真实卡吞吐及真实素材解码" }, cases = Results
        }, Json) + "\n");
        return Failures == 0 ? 0 : 1;
    }
}
