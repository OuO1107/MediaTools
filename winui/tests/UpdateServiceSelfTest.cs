#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Native;
using MediaTools.Services.Updates;
using MediaTools.WinUI;

/// <summary>独立可运行；只在显式给定的隔离目录写夹具，不访问用户令牌，不替换真实应用。</summary>
public static class UpdateServiceSelfTest
{
    private static int _checks;
    private static void Check(bool condition, string name) { if (!condition) throw new Exception(name); _checks++; }
    private static SemVersion V(string value) { Check(SemVersion.TryParse(value, out var version), "版本应合法：" + value); return version!; }
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--live") return await Live(args[1]);
        if (args.Length != 1) throw new ArgumentException("请传入独立夹具目录。");
        string root = Path.GetFullPath(args[0]);
        if (Directory.Exists(root)) throw new IOException("夹具目录已存在，拒绝覆盖。");
        Directory.CreateDirectory(root);
        try
        {
            Versions(); TaskReservation();
            VerifyProgress(root);
            await States(root); await Rejections(root); await Installation(root); await ZipSafety(root); await Transport(root);
            Console.WriteLine($"PASS UpdateServiceSelfTest: {_checks} assertions; {DateTimeOffset.Now:o}; fixtures={root}"); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL UpdateServiceSelfTest: " + error); return 1; }
    }
    private sealed record ByteProgress(long Bytes, long Total);

    private static void VerifyProgress(string root)
    {
        var file = Path.Combine(root, "progress.bin");
        var bytes = new byte[1_048_577];
        File.WriteAllBytes(file, bytes);
        var request = new { file, expected = Convert.ToHexString(SHA256.HashData(bytes)) };
        var events = new List<ByteProgress>();
        const string operation = "updates.package.verify";
        var result = NativeBackendHost.ExecuteWithProgress<object, object, ByteProgress>(operation, request, events.Add);
        Check(result.Success && events.Count > 1 && events[^1].Bytes == bytes.Length
            && events.All(e => e.Total == bytes.Length) && events.Zip(events.Skip(1)).All(pair => pair.First.Bytes < pair.Second.Bytes),
            "更新包逐块校验跨 ABI 报告真实累计字节");
        events.Clear();
        result = NativeBackendHost.ExecuteWithProgress<object, object, ByteProgress>(operation, request, events.Add,
            () => events.Count > 0 ? 1 : 0);
        Check(result.Cancelled && !result.Success && events.Count == 1 && events[0].Bytes < bytes.Length,
            "进度接收者触发取消后立即停止读取");
        var fault = new IOException("进度异常");
        bool observed = false;
        try { NativeBackendHost.ExecuteWithProgress<object, object, ByteProgress>(operation, request, _ => throw fault); }
        catch (InvalidOperationException error) { observed = error.InnerException == fault; }
        Check(observed, "进度异常保留原始异常并安全返回托管端");
        File.Delete(file);
    }

    private static void Versions()
    {
        Check(GitHubReleaseSource.Repository == "OuO1107/MediaTools", "更新固定到改名后的仓库");
        Check(GitHubReleaseSource.ReleasesPage == "https://github.com/OuO1107/MediaTools/releases", "发布页使用改名后的仓库");
        foreach (string valid in new[] { "v1.2.3", "0.0.0", "1.2.3-rc.1+001", "999999999999999999999.2.3", "1.0.0-0" }) V(valid);
        foreach (string invalid in new[] { "1.2", "1.2.3.4", "01.2.3", "1.02.3", "1.2.3-01", "1.2.3-", "1.2.3+", " 1.2.3", "1.2.3\n", "V1.2.3", "1.2.3-a..b" })
            Check(!SemVersion.TryParse(invalid, out _), "严格拒绝非法版本");
        var ordered = new[] { "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "1.0.1", "1.2.0", "1.10.0" }.Select(V).ToArray();
        for (int i = 1; i < ordered.Length; i++) Check(ordered[i - 1].CompareTo(ordered[i]) < 0, "SemVer 优先级");
        Check(V("1.2.3+aaa").CompareTo(V("1.2.3+bbb")) == 0, "构建标识不参与比较");
        Check(UpdateSchedulePolicy.DefaultIntervalHours == 6
            && UpdateSchedulePolicy.NormalizeIntervalHours(12) == 12
            && UpdateSchedulePolicy.NormalizeIntervalHours(0) == 6
            && UpdateSchedulePolicy.NormalizeIntervalHours(169) == 6
            && UpdateSchedulePolicy.Delay(1) == TimeSpan.FromHours(1),
            "更新间隔默认 6 小时、允许 1–168 小时并回退默认");
        Check(UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.Available)
            && UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.Downloading)
            && UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.ReadyToInstall)
            && !UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.UpToDate)
            && !UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.Checking)
            && !UpdateSchedulePolicy.ShouldShowHomeHint(UpdateState.Error),
            "首页更新提示仅随可用/下载/待安装态显示");
    }
    private static void TaskReservation()
    {
        var hub = new StudioTaskHub();
        using (var task = hub.Begin("sorter", "真实任务")) Check(hub.TryReserveInstallation() is null, "在途不能占用安装");
        using (var reservation = hub.TryReserveInstallation())
        {
            Check(reservation is not null, "空闲可原子占用");
            Check(hub.TryReserveInstallation() is null, "不能重复占用");
            bool refused = false; try { hub.Begin("ingest", "晚到任务"); } catch (InvalidOperationException) { refused = true; }
            Check(refused, "占用期间阻止晚到任务");
        }
        using var resumed = hub.Begin("timeline", "安装取消后恢复"); Check(hub.Snapshot.Length == 1, "占用释放恢复任务创建");
    }
    private static async Task States(string root)
    {
        var source = new FixtureSource(); using var service = New(source, root, "states");
        var seen = new List<UpdateState>(); service.Changed += s => seen.Add(s.State);
        Check(service.Snapshot.State == UpdateState.UpToDate, "初始未检查");
        await service.CheckAsync(UpdateChannel.Stable); Check(service.Snapshot.State == UpdateState.Available, "发现新版本");
        await service.DownloadAsync(); Check(service.Snapshot.State == UpdateState.ReadyToInstall, "强制哈希通过");
        Check(seen.Contains(UpdateState.Checking) && seen.Contains(UpdateState.Downloading), "检查与下载态可观察");
        Check(service.Snapshot.Message.Contains("SHA-256 一致"), "真实校验状态");
        await service.CheckAsync(UpdateChannel.Stable, "2.0.0"); Check(service.Snapshot.State == UpdateState.UpToDate, "跳过持久化版本");
        source.Release = null; await service.CheckAsync(UpdateChannel.Prerelease); Check(service.Snapshot.State == UpdateState.UpToDate, "无发布版本");
        source.Release = source.CreateRelease("0.9.0"); await service.CheckAsync(UpdateChannel.Stable); Check(service.Snapshot.State == UpdateState.UpToDate, "禁止降级");
        source.Release = source.CreateRelease("2.1.0"); await service.CheckAsync(UpdateChannel.Stable, "2.0.0"); Check(service.Snapshot.State == UpdateState.Available, "更高版本重新提醒");
        service.MarkSkipped(); Check(service.Snapshot.State == UpdateState.UpToDate, "手动跳过");
        source.FailQuery = true; await service.CheckAsync(UpdateChannel.Stable); Check(service.Snapshot.State == UpdateState.Error, "网络错误态");
        Check(Enum.GetValues<UpdateState>().All(seen.Contains), "六态全部覆盖");
        int downloadPublishes = seen.Count(s => s == UpdateState.Downloading);
        Check(downloadPublishes >= 3, "下载阶段 Changed 高频触发可记录（开始/进度/校验多次发布）");
        Console.WriteLine($"UPDATE_CHANGED_SEQUENCE: total={seen.Count} downloading={downloadPublishes} sequence={string.Join(">", seen)}");
    }
    private static async Task Rejections(string root)
    {
        foreach (string mode in new[] { "tamper", "missing", "unlisted", "duplicate", "cancel" })
        {
            var source = new FixtureSource();
            if (mode == "tamper") source.Package = Encoding.UTF8.GetBytes("篡改后的 ZIP");
            if (mode == "missing") source.Release = source.Release! with { Checksums = null };
            if (mode == "unlisted") source.Sums = source.Sums.Replace(source.Release!.Package.Name, "different.zip");
            if (mode == "duplicate") source.Sums += "\n" + source.Sums;
            using var service = New(source, root, mode); await service.CheckAsync(UpdateChannel.Stable);
            using var cancel = new CancellationTokenSource();
            if (mode == "cancel") source.BeforePackage = cancel.Cancel;
            await service.DownloadAsync(cancel.Token);
            Check(service.Snapshot.State == (mode == "cancel" ? UpdateState.Available : UpdateState.Error), "拒绝/取消状态 " + mode);
            Check(!Directory.Exists(Path.Combine(root, mode)) || !Directory.EnumerateFiles(Path.Combine(root, mode), "*", SearchOption.AllDirectories).Any(), "删除本轮所有临时文件 " + mode);
            var host = new FixtureHost(); await service.InstallAsync(host); Check(host.Calls.Count == 0, "坏包绝不触发安装 " + mode);
        }
        byte[] bytes = Encoding.UTF8.GetBytes("good"); string file = Path.Combine(root, "hash.bin"); File.WriteAllBytes(file, bytes);
        string hash = Convert.ToHexString(SHA256.HashData(bytes)); await UpdateService.VerifyHashAsync(file, hash); Check(true, "SHA-256 正例");
        File.WriteAllText(file, "changed"); bool refused = false; try { await UpdateService.VerifyHashAsync(file, hash); } catch (InvalidDataException) { refused = true; }
        Check(refused, "SHA-256 篡改拦截");
        Check(UpdateService.ParseChecksum($"SHA256 (asset.zip) = {hash}", "asset.zip") == hash, "BSD 校验清单");
    }
    private static async Task Installation(string root)
    {
        foreach (string mode in new[] { "busy", "reservation", "ok", "restore-failed", "stop-failed", "late-task", "tampered-after-ready" })
        {
            using var service = New(new FixtureSource(), root, "install-" + mode); await service.CheckAsync(UpdateChannel.Stable); await service.DownloadAsync();
            var host = new FixtureHost { Busy = mode == "busy", ReservationUnavailable = mode == "reservation", Failure = mode };
            if (mode == "tampered-after-ready") File.AppendAllText(Directory.GetFiles(Path.Combine(root, "install-" + mode), "package.zip", SearchOption.AllDirectories).Single(), "tampered");
            await service.InstallAsync(host);
            if (mode == "ok") Check(string.Join(",", host.Calls) == "reserve,restore,stop,launch,exit,release", "恢复→停止→辅助进程→退出的完整调用顺序");
            else Check(!host.Calls.Contains("launch") && !host.Calls.Contains("exit"), "门禁/恢复失败绝不退出 " + mode);
            if (mode == "busy") Check(host.Calls.Count == 0 && service.Snapshot.State == UpdateState.ReadyToInstall, "有任务保留待安装并提示等待");
            if (mode is "restore-failed" or "stop-failed" or "tampered-after-ready") Check(service.Snapshot.State == UpdateState.Error, "安装安全错误状态");
            if (mode == "restore-failed") Check(!host.Calls.Contains("stop"), "恢复未确认不得停止 Agent");
        }
    }
    private static async Task ZipSafety(string root)
    {
        foreach (string mode in new[] { "good", "traversal", "link", "duplicate", "incomplete" })
        {
            string work = Path.Combine(root, "zip-" + mode); Directory.CreateDirectory(work);
            string zip = Path.Combine(work, "package.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                foreach (string name in new[] { "MediaTools.WinUI.exe", "MediaTools.WinUI.dll", "MediaTools.WinUI.deps.json", "MediaTools.WinUI.runtimeconfig.json" })
                { if (mode == "incomplete" && name.EndsWith(".exe")) continue; using var writer = new StreamWriter(archive.CreateEntry(name).Open()); writer.Write("fixture"); }
                if (mode == "traversal") { using var writer = new StreamWriter(archive.CreateEntry("../outside.txt").Open()); writer.Write("escape"); }
                if (mode == "link") archive.CreateEntry("link").ExternalAttributes = unchecked((int)0xA1FF0000);
                if (mode == "duplicate") archive.CreateEntry("MediaTools.WinUI.dll");
            }
            bool rejected = false; try { await UpdateInstaller.StageAsync(zip, work, default); } catch (InvalidDataException) { rejected = true; }
            Check(rejected == (mode != "good"), "ZIP 边界 " + mode);
            Check(mode == "good" || !Directory.Exists(Path.Combine(work, "staged")), "坏 ZIP 清除 staging");
            Check(!File.Exists(Path.Combine(work, "outside.txt")), "拒绝写出 staging");
        }
    }
    private static async Task Transport(string root)
    {
        const string atom = """
<?xml version="1.0" encoding="UTF-8"?>
<feed xmlns="http://www.w3.org/2005/Atom">
  <entry><updated>2026-12-20T00:00:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/v0.9.0-test.1"/><content type="html">&lt;p&gt;旧预发布&lt;/p&gt;</content></entry>
  <entry><updated>2026-12-20T01:00:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/v0.9.1"/><content type="html">&lt;p&gt;旧正式版&lt;/p&gt;</content></entry>
  <entry><updated>2026-12-21T10:00:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/mpv-libmpv-20261221"/><content type="html">&lt;p&gt;libmpv 依赖包&lt;/p&gt;</content></entry>
  <entry><updated>2026-12-21T10:01:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/app-v1.0.82"/><content type="html">&lt;p&gt;旧 tag 命名&lt;/p&gt;</content></entry>
  <entry><updated>2026-12-21T10:02:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/v1.2.0"/><content type="html">&lt;p&gt;正式版&lt;/p&gt;&lt;ul&gt;&lt;li&gt;修复 A&lt;/li&gt;&lt;/ul&gt;</content></entry>
  <entry><updated>2026-12-21T10:03:00Z</updated><link rel="alternate" href="https://github.com/OuO1107/MediaTools/releases/tag/v1.3.0-rc.1"/><content type="html">&lt;p&gt;支线尝鲜&lt;/p&gt;</content></entry>
</feed>
""";
        var requests = new List<string>();
        var calls = new List<string>();
        string dirtyAtom = atom
            .Replace("<entry>", "<entry><title>控制字符\u0001&#x1;</title>", StringComparison.Ordinal)
            .Replace("&lt;li&gt;修复 A", "&lt;li&gt;修复 A\u0001&#x7F;", StringComparison.Ordinal);
        using var handler = new FixtureHandler(request =>
        {
            requests.Add(request.RequestUri!.ToString());
            Check(request.Headers.Authorization is null, "更新通道匿名访问，不带令牌");
            Check(!request.RequestUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase), "不再访问限流 API");
            Check(request.Headers.UserAgent.ToString().StartsWith("MediaTools/1.0.0"), "GitHub User-Agent");
            string path = request.RequestUri.AbsolutePath;
            calls.Add(path);
            if (path == "/OuO1107/MediaTools/releases.atom") return Html(dirtyAtom);
            if (path == "/OuO1107/MediaTools/releases/tag/v1.3.0-rc.1")
                return Html("<span class=\"Label Label--warning\">Pre-release</span>");
            if (path == "/OuO1107/MediaTools/releases/tag/v1.2.0") return Html("<h1>MediaTools v1.2.0</h1>");
            if (path == "/OuO1107/MediaTools/releases/expanded_assets/v1.3.0-rc.1")
                return Html(AssetLinks("v1.3.0-rc.1", "MediaTools-1.3.0-rc.1-win-x64.zip"));
            if (path == "/OuO1107/MediaTools/releases/expanded_assets/v1.2.0")
                return Html(AssetLinks("v1.2.0", "MediaTools-1.2.0-win-x64.zip"));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler); using var source = new GitHubReleaseSource("1.0.0", http);
        var stable = await source.GetLatestAsync(UpdateChannel.Stable, default);
        Check(stable is not null && stable.Version.Value == "1.2.0", "正式版通道跳过 Pre-release 并取最高 SemVer 正式版");
        Check(stable!.Notes == "正式版\n• 修复 A", "Atom 正文转成可读发行说明");
        Check(!stable.Notes.Any(character => char.IsControl(character) && character is not '\n' and not '\r' and not '\t'),
            "Atom 控制字符先清洗，单个发布说明错字符不阻断更新检查");
        Check(stable.Package.Name == "MediaTools-1.2.0-win-x64.zip"
            && stable.Package.DownloadUri.ToString() == "https://github.com/OuO1107/MediaTools/releases/download/v1.2.0/MediaTools-1.2.0-win-x64.zip"
            && stable.Checksums?.Name == "SHA256SUMS.txt", "正式版资产名与发布页直链符合发版合同");
        var prerelease = await source.GetLatestAsync(UpdateChannel.Prerelease, default);
        Check(prerelease is not null && prerelease.Version.Value == "1.3.0-rc.1"
            && prerelease.Package.Name == "MediaTools-1.3.0-rc.1-win-x64.zip", "尝鲜版通道查到支线 prerelease 及对应包");
        Check(calls.All(path => !path.Contains("mpv-libmpv") && !path.Contains("app-v1.0.82") && !path.Contains("v0.9.")),
            "非 SemVer tag 与不高于当前版本的旧版不占通道");
        Check(!requests.Any(uri => uri.Contains("api.github.com", StringComparison.OrdinalIgnoreCase)), "请求记录中没有 api.github.com");
        using var publicHandler = new FixtureHandler(request => { Check(request.Headers.Authorization is null, "失败请求也不带令牌"); return new(HttpStatusCode.NotFound); });
        using var publicHttp = new HttpClient(publicHandler); using var publicSource = new GitHubReleaseSource("1.0.0", publicHttp);
        bool notFound = false; try { await publicSource.GetLatestAsync(UpdateChannel.Stable, default); } catch (HttpRequestException error) { notFound = error.StatusCode == HttpStatusCode.NotFound; }
        Check(notFound, "发布页 HTTP 错误保留状态码 404");
        byte[] payload = Encoding.UTF8.GetBytes("resumable-download"); int payloadAttempts = 0; int redirects = 0;
        using var resumeHandler = new FixtureHandler(request =>
        {
            Check(request.Headers.Authorization is null, "下载跳转全程不带令牌");
            if (request.RequestUri!.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            {
                redirects++;
                return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://release-assets.githubusercontent.com/signed/resume.zip") } };
            }
            payloadAttempts++;
            if (request.Headers.Range is not null)
            {
                Check(request.Headers.Range.Ranges.Single().From == 5, "发送真实 Range 断点");
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(payload[5..]) };
                partial.Content.Headers.ContentRange = new(5, payload.Length - 1, payload.Length);
                return partial;
            }
            if (payloadAttempts != 1) throw new Exception("第二次资产请求必须带 Range");
            return new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptStream(payload, 5)) };
        });
        using var resumeHttp = new HttpClient(resumeHandler); using var resumeSource = new GitHubReleaseSource("1.0.0", resumeHttp);
        string resumed = Path.Combine(root, "resumed.bin");
        await resumeSource.DownloadAssetAsync(new("MediaTools-1.2.0-win-x64.zip",
            new Uri("https://github.com/OuO1107/MediaTools/releases/download/v1.2.0/MediaTools-1.2.0-win-x64.zip"), payload.Length), resumed, null, default);
        Check(redirects == 2 && payloadAttempts == 2 && File.ReadAllBytes(resumed).SequenceEqual(payload), "302 跳转后断线仍无重复字节续传");
        using var evilHandler = new FixtureHandler(_ => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://evil.example/asset.zip") } });
        using var evilHttp = new HttpClient(evilHandler); using var evilSource = new GitHubReleaseSource("1.0.0", evilHttp);
        bool rejectedRedirect = false;
        try
        {
            await evilSource.DownloadAssetAsync(new("MediaTools-1.2.0-win-x64.zip",
                new Uri("https://github.com/OuO1107/MediaTools/releases/download/v1.2.0/MediaTools-1.2.0-win-x64.zip"), 7),
                Path.Combine(root, "evil.bin"), null, default);
        }
        catch (InvalidDataException) { rejectedRedirect = true; }
        Check(rejectedRedirect, "拒绝跳转到非 GitHub 分发域");
    }

    private static HttpResponseMessage Html(string text) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text))
    };

    private static string AssetLinks(string tag, string package)
        => $"<a href=\"/OuO1107/MediaTools/releases/download/{tag}/{package}\">{package}</a>"
         + $"<a href=\"/OuO1107/MediaTools/releases/download/{tag}/SHA256SUMS.txt\">SHA256SUMS.txt</a>";

    private static async Task<int> Live(string directory)
    {
        string root = Path.GetFullPath(directory);
        if (Directory.Exists(root)) throw new IOException("实测目录已存在，拒绝覆盖。");
        Directory.CreateDirectory(root);
        try
        {
            const string current = "1.0.88";
            using var source = new GitHubReleaseSource(current);
            using var service = new UpdateService(source, current, Path.Combine(root, "cache"));
            await service.CheckAsync(UpdateChannel.Stable);
            Console.WriteLine($"LIVE stable state={service.Snapshot.State} release={(service.Snapshot.Release is null ? "<none>" : "v" + service.Snapshot.Release.Version)} message={service.Snapshot.Message}");
            Check(service.Snapshot.State == UpdateState.UpToDate, "正式版通道不把支线 prerelease 当正式版");
            await service.CheckAsync(UpdateChannel.Prerelease);
            UpdateRelease? release = service.Snapshot.Release;
            Console.WriteLine($"LIVE prerelease state={service.Snapshot.State} release={(release is null ? "<none>" : "v" + release.Version)} package={release?.Package.Name} checksums={release?.Checksums?.Name} message={service.Snapshot.Message}");
            Check(service.Snapshot.State == UpdateState.Available && release is not null, "尝鲜版通道从公开 release 页查到新版");
            Check(release!.Version.Value == "1.0.89", "尝鲜版通道查到 v1.0.89");
            Check(release.Package.Name == "MediaTools-1.0.89-win-x64.zip", "更新包命名符合发版合同");
            Check(release.Checksums?.Name == "SHA256SUMS.txt", "校验清单命名符合发版合同");
            await service.DownloadAsync();
            Console.WriteLine($"LIVE download state={service.Snapshot.State} message={service.Snapshot.Message}");
            Check(service.Snapshot.State == UpdateState.ReadyToInstall, "尝鲜版更新包下载并校验 SHA-256 通过");
            Console.WriteLine($"PASS UpdateServiceSelfTest LIVE: {_checks} assertions; {DateTimeOffset.Now:o}; fixtures={root}");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL UpdateServiceSelfTest LIVE: " + error); return 1; }
    }
    private static UpdateService New(FixtureSource source, string root, string name) => new(source, "1.0.0", Path.Combine(root, name));
    private sealed class FixtureSource : IReleaseSource
    {
        public byte[] Package = Encoding.UTF8.GetBytes("已核对的测试包"); public string Sums;
        public UpdateRelease? Release; public bool FailQuery; public Action? BeforePackage;
        public FixtureSource() { Release = CreateRelease("2.0.0"); Sums = Convert.ToHexString(SHA256.HashData(Package)) + " *" + Release.Package.Name; }
        public UpdateRelease CreateRelease(string version) => new(V(version), DateTimeOffset.Now, "自测发行说明", new("MediaTools-" + version + "-win-x64.zip", new Uri("https://api.github.com/fixture"), Package.Length), new("SHA256SUMS.txt", new Uri("https://api.github.com/sums"), 0));
        public Task<UpdateRelease?> GetLatestAsync(UpdateChannel channel, CancellationToken token) => FailQuery ? throw new HttpRequestException("模拟离线") : Task.FromResult(Release);
        public async Task DownloadAssetAsync(ReleaseAsset asset, string destination, IProgress<DownloadProgress>? progress, CancellationToken token)
        {
            if (asset.Name.EndsWith(".txt")) { await File.WriteAllTextAsync(destination, Sums, token); return; }
            await File.WriteAllBytesAsync(destination, Package, token); progress?.Report(new(Package.Length, Package.Length, 1));
            BeforePackage?.Invoke(); token.ThrowIfCancellationRequested();
        }
    }
    private sealed class FixtureHost : IUpdateInstallHost
    {
        public readonly List<string> Calls = []; public bool Busy, ReservationUnavailable; public string Failure = "";
        public bool HasRunningTasks => Busy;
        public IDisposable? TryAcquireInstallLease() { Calls.Add("reserve"); return ReservationUnavailable ? null : new Lease(() => Calls.Add("release")); }
        public Task RestoreHiddenWindowsAsync(CancellationToken token) { Calls.Add("restore"); if (Failure == "restore-failed") throw new InvalidOperationException("恢复失败"); return Task.CompletedTask; }
        public Task StopBossKeyAgentAsync(CancellationToken token) { Calls.Add("stop"); if (Failure == "stop-failed") throw new InvalidOperationException("退出失败"); if (Failure == "late-task") Busy = true; return Task.CompletedTask; }
        public Task LaunchUpdaterAsync(string file, string work, CancellationToken token) { Calls.Add("launch"); Check(File.Exists(file), "交接真实已核验包"); return Task.CompletedTask; }
        public void ExitApplication() => Calls.Add("exit");
    }
    private sealed class Lease(Action release) : IDisposable { public void Dispose() => release(); }
    private sealed class FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(respond(request)); }
    private sealed class InterruptStream(byte[] bytes, int cut) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { if (Position >= cut) throw new IOException("模拟传输断线"); return base.ReadAsync(buffer[..Math.Min(buffer.Length, cut - (int)Position)], token); }
    }
}
