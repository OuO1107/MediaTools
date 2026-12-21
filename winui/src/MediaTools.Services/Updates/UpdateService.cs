#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Logging;

namespace MediaTools.Services.Updates;

/// <summary>与页面无关的真实更新状态机；测试替身只通过 IReleaseSource / IUpdateInstallHost 注入。</summary>
public sealed class UpdateService : IDisposable
{
    private readonly IReleaseSource _source;
    private readonly SemVersion _current;
    private readonly string _cacheRoot;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _stateGate = new();
    private UpdateSnapshot _snapshot = new(UpdateState.UpToDate);
    private string? _workingDirectory, _packagePath, _expectedHash;
    private FileStream? _cacheLock;
    public UpdateSnapshot Snapshot { get { lock (_stateGate) return _snapshot; } }
    public event Action<UpdateSnapshot>? Changed;
    public UpdateService(IReleaseSource source, string currentVersion, string cacheRoot)
    {
        if (!SemVersion.TryParse(currentVersion, out var version)) throw new ArgumentException("当前程序集版本不是有效 SemVer。");
        _source = source; _current = version!; _cacheRoot = Path.GetFullPath(cacheRoot);
    }
    private void Publish(UpdateSnapshot snapshot)
    {
        lock (_stateGate) _snapshot = snapshot;
        Changed?.Invoke(snapshot);
    }
    public async Task CheckAsync(UpdateChannel channel, string? skippedVersion = null, CancellationToken cancellationToken = default)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            CleanDownload();
            RemoveOldCache();
            Publish(new(UpdateState.Checking, Message: "正在查询 GitHub 发布页…"));
            var release = await _source.GetLatestAsync(channel, linked.Token).ConfigureAwait(false);
            var at = DateTimeOffset.Now;
            bool skipped = release is not null && SemVersion.TryParse(skippedVersion, out var skippedValue) && release.Version.CompareTo(skippedValue) <= 0;
            if (release is null || release.Version.CompareTo(_current) <= 0 || skipped)
            {
                AppLog.Info("Update", $"检查完成 channel={channel} state=UpToDate release={(release is null ? "<none>" : "v" + release.Version)}");
                Publish(new(UpdateState.UpToDate, Message: skipped ? "已跳过此版本，下次发布再提醒" : "已是最新版本", CheckedAt: at));
            }
            else
            {
                AppLog.Info("Update", $"检查完成 channel={channel} state=Available release=v{release.Version} package={release.Package.Name}");
                Publish(new(UpdateState.Available, release, "新版本 v" + release.Version + " 可用", at));
            }
        }
        catch (OperationCanceledException error)
        {
            string message = linked.IsCancellationRequested ? "检查已取消" : "查询超时，请稍后重试";
            AppLog.Warn("Update", "检查更新未完成：" + message, error);
            Publish(new(UpdateState.Error, Message: message));
        }
        catch (Exception error)
        {
            string message = Describe(error);
            AppLog.Error("Update", "检查更新失败：" + message, error);
            Publish(new(UpdateState.Error, Message: message));
        }
        finally { _gate.Release(); }
    }
    public void MarkSkipped()
    {
        if (Snapshot.State != UpdateState.Available) return;
        Publish(new(UpdateState.UpToDate, Message: "已跳过此版本，下次发布再提醒", CheckedAt: Snapshot.CheckedAt));
    }
    public async Task DownloadAsync(CancellationToken cancellationToken = default)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var previous = Snapshot;
        try
        {
            if (previous.State != UpdateState.Available || previous.Release is not UpdateRelease release) return;
            CleanDownload();
            _workingDirectory = Path.Combine(_cacheRoot, release.Version.Value, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workingDirectory);
            _cacheLock = new FileStream(Path.Combine(_workingDirectory, ".active.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Publish(previous with { State = UpdateState.Downloading, Message = "正在下载并校验更新", Total = release.Package.Size });
            if (release.Checksums is null) throw new InvalidDataException("Release 缺少 SHA256SUMS.txt 或 VERSION.txt，已拒绝下载和安装。");
            string checksumPath = Path.Combine(_workingDirectory, "checksums.txt");
            await _source.DownloadAssetAsync(release.Checksums, checksumPath, null, linked.Token).ConfigureAwait(false);
            _expectedHash = ParseChecksum(await File.ReadAllTextAsync(checksumPath, linked.Token).ConfigureAwait(false), release.Package.Name);
            _packagePath = Path.Combine(_workingDirectory, "package.zip");
            await _source.DownloadAssetAsync(release.Package, _packagePath, new InlineProgress(progress =>
            {
                Publish(previous with { State = UpdateState.Downloading, Message = "正在下载 v" + release.Version,
                    Bytes = progress.Bytes, Total = progress.Total > 0 ? progress.Total : release.Package.Size, BytesPerSecond = progress.BytesPerSecond });
            }), linked.Token).ConfigureAwait(false);
            Publish(Snapshot with { Message = "正在校验 SHA-256…", BytesPerSecond = 0 });
            await VerifyHashAsync(_packagePath, _expectedHash, linked.Token).ConfigureAwait(false);
            AppLog.Info("Update", $"更新包下载并校验通过 v{release.Version} package={release.Package.Name} sha256={_expectedHash}");
            Publish(previous with { State = UpdateState.ReadyToInstall, Message = "v" + release.Version + " 已下载并校验通过 · SHA-256 一致" });
        }
        catch (OperationCanceledException)
        {
            string? failure = TryCleanDownload();
            string message = failure ?? "已取消下载，可重新下载";
            AppLog.Warn("Update", "下载已取消：" + message);
            Publish(previous with { State = failure is null ? UpdateState.Available : UpdateState.Error, Message = message });
        }
        catch (Exception error)
        {
            string? failure = TryCleanDownload();
            string message = Describe(error) + (failure is null ? "" : " " + failure);
            AppLog.Error("Update", "下载或校验失败：" + message, error);
            Publish(previous with { State = UpdateState.Error, Message = message });
        }
        finally { _gate.Release(); }
    }
    public async Task InstallAsync(IUpdateInstallHost host, CancellationToken cancellationToken = default)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            if (Snapshot.State != UpdateState.ReadyToInstall || _packagePath is null || _workingDirectory is null || _expectedHash is null) return;
            if (host.HasRunningTasks) { Publish(Snapshot with { Message = "还有后台任务正在运行，请等待任务结束后再重启安装。" }); return; }
            using var reservation = host.TryAcquireInstallLease();
            if (reservation is null) { Publish(Snapshot with { Message = "还有后台任务正在运行，请等待任务结束后再重启安装。" }); return; }
            await VerifyHashAsync(_packagePath, _expectedHash, linked.Token).ConfigureAwait(false);
            await host.RestoreHiddenWindowsAsync(linked.Token).ConfigureAwait(false);
            await host.StopBossKeyAgentAsync(linked.Token).ConfigureAwait(false);
            if (host.HasRunningTasks) { Publish(Snapshot with { Message = "检测到新的后台任务，请等待任务结束后再重启安装。" }); return; }
            await host.LaunchUpdaterAsync(_packagePath, _workingDirectory, linked.Token).ConfigureAwait(false);
            host.ExitApplication();
        }
        catch (Exception error)
        {
            string message = Describe(error);
            try { CleanDownload(); } catch { message += " 临时缓存未能清除，请检查目录权限后重试。"; }
            AppLog.Error("Update", "安装更新失败：" + message, error);
            Publish(Snapshot with { State = UpdateState.Error, Message = message });
        }
        finally { _gate.Release(); }
    }
    public static string ParseChecksum(string text, string assetName)
    {
        if (text.Length > 1024 * 1024) throw new InvalidDataException("校验清单过大。");
        string? result = null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim().TrimStart('\uFEFF');
            var gnu = Regex.Match(line, @"^([0-9a-fA-F]{64})\s+\*?(.+)$", RegexOptions.CultureInvariant);
            var bsd = Regex.Match(line, @"^SHA256\s*\((.+)\)\s*=\s*([0-9a-fA-F]{64})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            string? name = gnu.Success ? gnu.Groups[2].Value.Trim() : bsd.Success ? bsd.Groups[1].Value.Trim() : null;
            string? hash = gnu.Success ? gnu.Groups[1].Value : bsd.Success ? bsd.Groups[2].Value : null;
            if (!string.Equals(name, assetName, StringComparison.Ordinal)) continue;
            if (result is not null) throw new InvalidDataException("校验清单包含重复产物，已拒绝安装。");
            result = hash;
        }
        return result ?? throw new InvalidDataException("校验清单没有此更新包的 SHA-256，已拒绝安装。");
    }
    public static async Task VerifyHashAsync(string file, string expected, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
        byte[] actual = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expected)))
            throw new InvalidDataException("SHA-256 校验失败，更新包已被删除，请重新检查并下载。");
    }
    private void CleanDownload()
    {
        _cacheLock?.Dispose(); _cacheLock = null;
        if (_workingDirectory is string directory)
        {
            string full = Path.GetFullPath(directory);
            if (!full.StartsWith(_cacheRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("缓存清理路径越界。");
            if (Directory.Exists(full)) Directory.Delete(full, true);
        }
        _workingDirectory = _packagePath = _expectedHash = null;
    }
    private string? TryCleanDownload()
    {
        try { CleanDownload(); return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return "临时缓存未能清除，请检查目录权限后重试；安装已禁止。"; }
    }
    private void RemoveOldCache()
    {
        if (!Directory.Exists(_cacheRoot)) return;
        foreach (string version in Directory.GetDirectories(_cacheRoot))
        {
            if (!SemVersion.TryParse(Path.GetFileName(version), out _) || (File.GetAttributes(version) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (string run in Directory.GetDirectories(version))
            {
                if (!Guid.TryParseExact(Path.GetFileName(run), "N", out _) || Directory.GetLastWriteTimeUtc(run) > DateTime.UtcNow.AddDays(-14)
                    || (File.GetAttributes(run) & FileAttributes.ReparsePoint) != 0) continue;
                try
                {
                    string full = Path.GetFullPath(run);
                    if (!full.StartsWith(_cacheRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                    // 其他实例仍持有锁时不清理；只处理服务自己命名的过期目录。
                    using (var lease = new FileStream(Path.Combine(full, ".active.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
                    Directory.Delete(full, true);
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
    private static string Describe(Exception error)
    {
        string detail = string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message.Trim();
        return error switch
        {
            InvalidDataException or InvalidOperationException or HttpRequestException => detail,
            OperationCanceledException => "更新已取消或等待超时，请重试。",
            UnauthorizedAccessException => "更新缓存无法写入，请检查本地目录权限：" + detail,
            IOException => "更新文件读写失败，请检查磁盘空间后重试：" + detail,
            _ => "更新失败：" + detail
        };
    }
    public void Dispose() { _lifetime.Cancel(); _cacheLock?.Dispose(); }
    private sealed class InlineProgress(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    { public void Report(DownloadProgress value) => report(value); }
}
