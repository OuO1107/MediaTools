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
        if (args.Length != 1) throw new ArgumentException("请传入独立夹具目录。");
        string root = Path.GetFullPath(args[0]);
        if (Directory.Exists(root)) throw new IOException("夹具目录已存在，拒绝覆盖。");
        Directory.CreateDirectory(root);
        try
        {
            Versions(); Dpapi(root); TaskReservation();
            await States(root); await Rejections(root); await Installation(root); await ZipSafety(root); await Transport(root);
            Console.WriteLine($"PASS UpdateServiceSelfTest: {_checks} assertions; {DateTimeOffset.Now:o}; fixtures={root}"); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL UpdateServiceSelfTest: " + error); return 1; }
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
    }
    private static void Dpapi(string root)
    {
        string directory = Path.Combine(root, "credential");
        var store = new DpapiTokenStore(directory);
        string secret = "selftest_" + Guid.NewGuid().ToString("N");
        Check(!store.IsConfigured && store.Read() is null, "空凭据");
        store.Save(secret); Check(store.IsConfigured && store.Read() == secret, "CurrentUser DPAPI 往返");
        foreach (string file in Directory.GetFiles(directory))
        {
            byte[] bytes = File.ReadAllBytes(file);
            Check(!Encoding.UTF8.GetString(bytes).Contains(secret) && !Encoding.Unicode.GetString(bytes).Contains(secret), "磁盘绝无令牌明文");
            Check(!file.EndsWith(".json"), "凭据独立于 JSON");
        }
        Check(Directory.GetFiles(directory).Length == 1, "原子写不留临时文件");
        File.WriteAllText(Path.Combine(directory, "github-token.dpapi"), "broken-ciphertext");
        bool rejected = false; try { store.Read(); } catch (CryptographicException) { rejected = true; }
        Check(rejected, "损坏密文拒绝读取"); store.Clear(); Check(!store.IsConfigured, "清除密文");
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
        var calls = new List<(string Host, string? Auth)>();
        using var handler = new FixtureHandler(request =>
        {
            calls.Add((request.RequestUri!.Host, request.Headers.Authorization?.ToString()));
            Check(request.Headers.UserAgent.ToString().StartsWith("MediaTools/1.0.0"), "GitHub User-Agent");
            if (request.RequestUri.Host == "api.github.com") return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://release-assets.githubusercontent.com/fixture.zip") } };
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("fixture")) };
        });
        using var http = new HttpClient(handler); using var source = new GitHubReleaseSource("1.0.0", () => "selftest-not-a-real-token", http);
        await source.DownloadAssetAsync(new("asset.zip", new Uri("https://api.github.com/repos/OuO1107/MediaTools/releases/assets/1"), 7), Path.Combine(root, "http.bin"), null, default);
        Check(calls[0].Auth == "Bearer selftest-not-a-real-token", "私仓 API 鉴权"); Check(calls[1].Auth is null, "重定向不泄露鉴权");
        using var publicHandler = new FixtureHandler(request => { Check(request.Headers.Authorization is null, "公开检查无需令牌"); return new(HttpStatusCode.NotFound); });
        using var publicHttp = new HttpClient(publicHandler); using var publicSource = new GitHubReleaseSource("1.0.0", () => null, publicHttp);
        bool notFound = false; try { await publicSource.GetLatestAsync(UpdateChannel.Stable, default); } catch (HttpRequestException error) { notFound = error.StatusCode == HttpStatusCode.NotFound; }
        Check(notFound, "真实 HTTP 错误保留状态码");
        byte[] payload = Encoding.UTF8.GetBytes("resumable-download"); int attempts = 0;
        using var resumeHandler = new FixtureHandler(request =>
        {
            attempts++;
            if (attempts == 1) return new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptStream(payload, 5)) };
            Check(request.Headers.Range?.Ranges.Single().From == 5, "发送真实 Range 断点");
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(payload[5..]) };
            response.Content.Headers.ContentRange = new(5, payload.Length - 1, payload.Length); return response;
        });
        using var resumeHttp = new HttpClient(resumeHandler); using var resumeSource = new GitHubReleaseSource("1.0.0", () => null, resumeHttp);
        string resumed = Path.Combine(root, "resumed.bin");
        await resumeSource.DownloadAssetAsync(new("resume.zip", new Uri("https://api.github.com/repos/OuO1107/MediaTools/releases/assets/2"), payload.Length), resumed, null, default);
        Check(attempts == 2 && File.ReadAllBytes(resumed).SequenceEqual(payload), "断线后无重复字节续传");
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
