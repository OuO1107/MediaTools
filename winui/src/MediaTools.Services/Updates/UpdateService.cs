#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Logging;
using MediaTools.Services.Native;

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
        if (!SemVersion.TryParse(currentVersion, out var version))
        {
            UpdateIoVersionError error = UpdateIoNative.VersionError(null);
            throw new ArgumentException(error.Message, error.ParamName);
        }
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
            UpdateIoCheckStart started = UpdateIoNative.CheckStart();
            Publish(new(UpdateState.Checking, Message: started.Message));
            var release = await _source.GetLatestAsync(channel, linked.Token).ConfigureAwait(false);
            var at = DateTimeOffset.Now;
            CheckDecisionResult decision = UpdatesNative.DecideCheck(_current.Value, skippedVersion, release is not null, release?.Version.Value);
            UpdateIoCheckFinish finished = UpdateIoNative.CheckFinish(channel.ToString(), decision.State, decision.Message,
                release is not null, release?.Version.Value, release?.Package.Name);
            AppLog.Info("Update", finished.LogMessage);
            UpdateState state = UpdateIoNative.ParseState(finished.State);
            if (state == UpdateState.Available && release is not null) Publish(new(state, release, finished.Message, at));
            else Publish(new(state, Message: finished.Message, CheckedAt: at));
        }
        catch (OperationCanceledException error)
        {
            UpdateIoCheckCancel cancelled = UpdateIoNative.CheckCancel(linked.IsCancellationRequested);
            AppLog.Warn("Update", cancelled.LogMessage, error);
            Publish(new(UpdateIoNative.ParseState(cancelled.State), Message: cancelled.Message));
        }
        catch (Exception error)
        {
            UpdateIoError described = UpdateIoNative.DescribeError(error, "check", false);
            AppLog.Error("Update", described.LogMessage, error);
            Publish(new(UpdateIoNative.ParseState(described.State), Message: described.Message));
        }
        finally { _gate.Release(); }
    }
    public void MarkSkipped()
    {
        UpdateSnapshot current = Snapshot;
        UpdateIoMarkSkipped skipped = UpdateIoNative.MarkSkipped(current.State.ToString());
        if (!skipped.Apply) return;
        Publish(new(UpdateIoNative.ParseState(skipped.State), Message: skipped.Message, CheckedAt: current.CheckedAt));
    }
    public async Task DownloadAsync(CancellationToken cancellationToken = default)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var previous = Snapshot;
        try
        {
            if (UpdatesNative.DecideDownload("start", previous.State.ToString(), previous.Release is not null, false).Action == "skip") return;
            UpdateRelease release = previous.Release!;
            CleanDownload();
            UpdateIoRunLayout layout = UpdateIoNative.CacheRunLayout(_cacheRoot, release.Version.Value, Guid.NewGuid().ToString("N"));
            _workingDirectory = layout.WorkingDirectory;
            Directory.CreateDirectory(_workingDirectory);
            _cacheLock = new FileStream(layout.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            UpdateIoDownloadStart started = UpdateIoNative.DownloadStart(release.Package.Size);
            Publish(previous with { State = UpdateIoNative.ParseState(started.State), Message = started.Message, Total = started.Total });
            DecisionResult checksumDecision = UpdatesNative.DecideDownload("checksums", started.State, true, release.Checksums is not null);
            if (checksumDecision.Action == "fail") throw new InvalidDataException(checksumDecision.Message);
            string checksumPath = layout.ChecksumPath;
            await _source.DownloadAssetAsync(release.Checksums!, checksumPath, null, linked.Token).ConfigureAwait(false);
            _expectedHash = ParseChecksum(await File.ReadAllTextAsync(checksumPath, linked.Token).ConfigureAwait(false), release.Package.Name);
            _packagePath = layout.PackagePath;
            await _source.DownloadAssetAsync(release.Package, _packagePath, new InlineProgress(progress =>
            {
                UpdateIoDownloadProgress display = UpdateIoNative.DownloadProgress(release.Version.Value, progress.Total, release.Package.Size);
                Publish(previous with
                {
                    State = UpdateIoNative.ParseState(display.State), Message = display.Message, Bytes = progress.Bytes,
                    Total = display.Total, BytesPerSecond = progress.BytesPerSecond
                });
            }), linked.Token).ConfigureAwait(false);
            UpdateIoDownloadVerifying verifying = UpdateIoNative.DownloadVerifying();
            Publish(Snapshot with { Message = verifying.Message, BytesPerSecond = verifying.BytesPerSecond });
            await VerifyHashAsync(_packagePath, _expectedHash, linked.Token).ConfigureAwait(false);
            UpdateIoDownloadReady ready = UpdateIoNative.DownloadReady(release.Version.Value, release.Package.Name, _expectedHash);
            AppLog.Info("Update", ready.LogMessage);
            Publish(previous with { State = UpdateIoNative.ParseState(ready.State), Message = ready.Message });
        }
        catch (OperationCanceledException)
        {
            string? failure = TryCleanDownload();
            UpdateIoDownloadCancel cancelled = UpdateIoNative.DownloadCancel(failure is not null);
            AppLog.Warn("Update", cancelled.LogMessage);
            Publish(previous with { State = UpdateIoNative.ParseState(cancelled.State), Message = cancelled.Message });
        }
        catch (Exception error)
        {
            string? failure = TryCleanDownload();
            UpdateIoError described = UpdateIoNative.DescribeError(error, "download", failure is not null);
            AppLog.Error("Update", described.LogMessage, error);
            Publish(previous with { State = UpdateIoNative.ParseState(described.State), Message = described.Message });
        }
        finally { _gate.Release(); }
    }
    public async Task InstallAsync(IUpdateInstallHost host, CancellationToken cancellationToken = default)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            DecisionResult stateDecision = UpdatesNative.DecideInstall("state", Snapshot.State.ToString(),
                _packagePath is not null, _workingDirectory is not null, _expectedHash is not null,
                false, false);
            if (stateDecision.Action == "skip") return;
            string packagePath = _packagePath!, workingDirectory = _workingDirectory!, expectedHash = _expectedHash!;
            DecisionResult precheck = UpdatesNative.DecideInstall("precheck", Snapshot.State.ToString(), true, true, true,
                host.HasRunningTasks, false);
            if (precheck.Action == "wait") { Publish(Snapshot with { Message = precheck.Message! }); return; }
            using var reservation = host.TryAcquireInstallLease();
            DecisionResult lease = UpdatesNative.DecideInstall("lease", Snapshot.State.ToString(), true, true, true,
                false, reservation is not null);
            if (lease.Action == "wait") { Publish(Snapshot with { Message = lease.Message! }); return; }
            await VerifyHashAsync(packagePath, expectedHash, linked.Token).ConfigureAwait(false);
            await host.RestoreHiddenWindowsAsync(linked.Token).ConfigureAwait(false);
            await host.StopBossKeyAgentAsync(linked.Token).ConfigureAwait(false);
            DecisionResult postStop = UpdatesNative.DecideInstall("postStop", Snapshot.State.ToString(), true, true, true,
                host.HasRunningTasks, true);
            if (postStop.Action == "wait") { Publish(Snapshot with { Message = postStop.Message! }); return; }
            await host.LaunchUpdaterAsync(packagePath, workingDirectory, linked.Token).ConfigureAwait(false);
            host.ExitApplication();
        }
        catch (Exception error)
        {
            bool cleanupFailed = false;
            try { CleanDownload(); } catch { cleanupFailed = true; }
            UpdateIoError described = UpdateIoNative.DescribeError(error, "install", cleanupFailed);
            AppLog.Error("Update", described.LogMessage, error);
            Publish(Snapshot with { State = UpdateIoNative.ParseState(described.State), Message = described.Message });
        }
        finally { _gate.Release(); }
    }
    public static string ParseChecksum(string text, string assetName) => UpdatesNative.ParseChecksum(text, assetName);
    public static Task VerifyHashAsync(string file, string expected, CancellationToken cancellationToken = default)
        => UpdatesNative.VerifyPackageAsync(file, expected, cancellationToken);
    private void CleanDownload()
    {
        _cacheLock?.Dispose(); _cacheLock = null;
        if (_workingDirectory is string directory)
        {
            string full = Path.GetFullPath(directory);
            UpdateIoCleanCheck check = UpdateIoNative.CacheCleanCheck(_cacheRoot, full);
            if (!check.Valid) throw new InvalidOperationException(check.Message);
            if (Directory.Exists(full)) Directory.Delete(full, true);
        }
        _workingDirectory = _packagePath = _expectedHash = null;
    }
    private string? TryCleanDownload()
    {
        try { CleanDownload(); return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return UpdateIoNative.CacheCleanFailure().Message; }
    }
    private void RemoveOldCache()
    {
        if (!Directory.Exists(_cacheRoot)) return;
        string[] versionDirectories = Directory.GetDirectories(_cacheRoot);
        var versions = new object[versionDirectories.Length];
        for (int index = 0; index < versionDirectories.Length; index++)
        {
            string version = versionDirectories[index];
            versions[index] = new
            {
                name = Path.GetFileName(version),
                reparsePoint = (File.GetAttributes(version) & FileAttributes.ReparsePoint) != 0
            };
        }
        int[] eligible = UpdateIoNative.CacheCleanupVersions(versions).EligibleIndexes;
        foreach (int index in eligible)
        {
            string version = versionDirectories[index];
            string[] runDirectories = Directory.GetDirectories(version);
            var runs = new object[runDirectories.Length];
            for (int runIndex = 0; runIndex < runDirectories.Length; runIndex++)
            {
                string run = runDirectories[runIndex];
                runs[runIndex] = new
                {
                    name = Path.GetFileName(run),
                    lastWriteUtcTicks = Directory.GetLastWriteTimeUtc(run).Ticks,
                    reparsePoint = (File.GetAttributes(run) & FileAttributes.ReparsePoint) != 0,
                    fullPath = Path.GetFullPath(run)
                };
            }
            UpdateIoCleanupTarget[] targets = UpdateIoNative.CacheCleanupRuns(
                _cacheRoot, DateTime.UtcNow.Ticks, Path.GetFileName(version), runs).Targets;
            foreach (UpdateIoCleanupTarget target in targets)
            {
                try
                {
                    // 其他实例仍持有锁时不清理；只处理服务自己命名的过期目录。
                    using (var lease = new FileStream(target.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
                    Directory.Delete(target.Directory, true);
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
    public void Dispose() { _lifetime.Cancel(); _cacheLock?.Dispose(); }
    private sealed class InlineProgress(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    { public void Report(DownloadProgress value) => report(value); }
}

internal sealed record UpdateIoVersionError(string Message, string? ParamName);
internal sealed record UpdateIoEligibleIndexes(int[] EligibleIndexes);
internal sealed record UpdateIoCleanupTarget(string Directory, string LockPath);
internal sealed record UpdateIoCleanupTargets(UpdateIoCleanupTarget[] Targets);
internal sealed record UpdateIoCleanCheck(bool Valid, string Message);
internal sealed record UpdateIoFailureMessage(string Message);
internal sealed record UpdateIoRunLayout(string WorkingDirectory, string LockPath, string ChecksumPath, string PackagePath);
internal sealed record UpdateIoStageDirectory(string StageDirectory);
internal sealed record UpdateIoStageCount(string Error);
internal sealed record UpdateIoStageItem(string TargetPath, bool CreateDirectory);
internal sealed record UpdateIoStagePlan(UpdateIoStageItem[] Items, string Error, bool ErrorBeforeLoop);
internal sealed record UpdateIoStageVerify(bool Ok, string Message);
internal sealed record UpdateIoLaunchPlan(bool Ok, string Error, string HelperPath, string PlanPath, string PlanJson,
    string PowerShellPath, string[] Arguments, string WorkingDirectory, string StartFailureMessage);
internal sealed record UpdateIoCheckStart(string Message);
internal sealed record UpdateIoCheckFinish(string State, string Message, string LogMessage);
internal sealed record UpdateIoCheckCancel(string State, string Message, string LogMessage);
internal sealed record UpdateIoMarkSkipped(bool Apply, string State, string Message);
internal sealed record UpdateIoDownloadStart(string State, string Message, long Total);
internal sealed record UpdateIoDownloadProgress(string State, string Message, long Total);
internal sealed record UpdateIoDownloadVerifying(string Message, double BytesPerSecond);
internal sealed record UpdateIoDownloadReady(string State, string Message, string LogMessage);
internal sealed record UpdateIoDownloadCancel(string State, string Message, string LogMessage);
internal sealed record UpdateIoError(string State, string Message, string LogMessage);
internal sealed record UpdateIoSourcePolicy(long DeadlineMs, string TooLargeMessage);
internal sealed record UpdateIoSourceRequestPlan(string Url, string Accept, long Limit, string UserAgent,
    long? RangeFrom, bool IfRange);
internal sealed record UpdateIoSourceUriCheck(bool Valid, string Message);
internal sealed record UpdateIoSourceStatus(string Action, string Message);
internal sealed record UpdateIoDownloadLimits(long Limit, long Maximum, string TooLargeMessage);
internal sealed record UpdateIoDownloadResume(bool Valid, bool Reset, string Message);
internal sealed record UpdateIoDownloadTransfer(bool Invalid, string Message, long? Expected, long Total);
internal sealed record UpdateIoDownloadAnnounced(bool Exceeded, string Message);
internal sealed record UpdateIoDownloadComplete(bool Ok, string Message);
internal sealed record UpdateIoDownloadRetry(bool Retry, long? DelayMs);

/// <summary>私有 updateio 模块的参数编组；业务判定、状态与文案由 Rust 后端返回。</summary>
internal static class UpdateIoNative
{
    private static T Execute<T>(string operation, object payload) where T : class
    {
        var response = NativeBackendHost.Execute<object, T>(operation, payload);
        if (response.Cancelled || response.TimedOut) throw new OperationCanceledException();
        if (!response.Success || response.Payload is null)
            throw new InvalidOperationException(response.Error ?? "更新原生后端返回了空响应。");
        return response.Payload;
    }

    public static UpdateState ParseState(string state) => Enum.Parse<UpdateState>(state, false);

    public static UpdateIoVersionError VersionError(string? paramName)
        => Execute<UpdateIoVersionError>("updates.io.version.error", new { paramName });

    public static UpdateIoEligibleIndexes CacheCleanupVersions(object[] versions)
        => Execute<UpdateIoEligibleIndexes>("updates.io.cache.cleanup.versions", new { versions });

    public static UpdateIoCleanupTargets CacheCleanupRuns(string cacheRoot, long nowUtcTicks, string versionName, object[] runs)
        => Execute<UpdateIoCleanupTargets>("updates.io.cache.cleanup.runs", new { cacheRoot, nowUtcTicks, versionName, runs });

    public static UpdateIoCleanCheck CacheCleanCheck(string root, string directory)
        => Execute<UpdateIoCleanCheck>("updates.io.cache.clean.check", new { root, directory });

    public static UpdateIoFailureMessage CacheCleanFailure()
        => Execute<UpdateIoFailureMessage>("updates.io.cache.clean.failure", new { });

    public static UpdateIoRunLayout CacheRunLayout(string cacheRoot, string version, string runId)
        => Execute<UpdateIoRunLayout>("updates.io.cache.run.layout", new { cacheRoot, version, runId });

    public static UpdateIoStageDirectory StageDirectory(string workingDirectory)
        => Execute<UpdateIoStageDirectory>("updates.io.stage.directory", new { workingDirectory });

    public static UpdateIoStageCount StageCount(int count)
        => Execute<UpdateIoStageCount>("updates.io.stage.count", new { count });

    public static UpdateIoStagePlan StagePlan(string stageDirectory, object[] entries)
        => Execute<UpdateIoStagePlan>("updates.io.stage.plan", new { stageDirectory, entries });

    public static UpdateIoStageVerify StageVerify(string stageDirectory)
        => Execute<UpdateIoStageVerify>("updates.io.stage.verify", new { stageDirectory });

    public static UpdateIoLaunchPlan LaunchPlan(string stageDirectory, string workingDirectory, string applicationDirectory,
        string scriptPath, string programFilesDirectory, string windowsDirectory, uint processId, string processStartUtcTicks)
        => Execute<UpdateIoLaunchPlan>("updates.io.launch.plan", new
        {
            stageDirectory, workingDirectory, applicationDirectory, scriptPath, programFilesDirectory,
            windowsDirectory, processId, processStartUtcTicks
        });

    public static UpdateIoCheckStart CheckStart()
        => Execute<UpdateIoCheckStart>("updates.io.service.check.start", new { });

    public static UpdateIoCheckFinish CheckFinish(string channel, string decisionState, string decisionMessage,
        bool hasRelease, string? releaseVersion, string? packageName)
        => Execute<UpdateIoCheckFinish>("updates.io.service.check.finish", new
        {
            channel, decisionState, decisionMessage, hasRelease, releaseVersion, packageName
        });

    public static UpdateIoCheckCancel CheckCancel(bool cancelRequested)
        => Execute<UpdateIoCheckCancel>("updates.io.service.check.cancel", new { cancelRequested });

    public static UpdateIoMarkSkipped MarkSkipped(string state)
        => Execute<UpdateIoMarkSkipped>("updates.io.service.mark_skipped", new { state });

    public static UpdateIoDownloadStart DownloadStart(long packageSize)
        => Execute<UpdateIoDownloadStart>("updates.io.service.download.start", new { packageSize });

    public static UpdateIoDownloadProgress DownloadProgress(string version, long total, long packageSize)
        => Execute<UpdateIoDownloadProgress>("updates.io.service.download.progress", new { version, total, packageSize });

    public static UpdateIoDownloadVerifying DownloadVerifying()
        => Execute<UpdateIoDownloadVerifying>("updates.io.service.download.verifying", new { });

    public static UpdateIoDownloadReady DownloadReady(string version, string packageName, string expectedHash)
        => Execute<UpdateIoDownloadReady>("updates.io.service.download.ready", new { version, packageName, expectedHash });

    public static UpdateIoDownloadCancel DownloadCancel(bool cleanupFailed)
        => Execute<UpdateIoDownloadCancel>("updates.io.service.download.cancel", new { cleanupFailed });

    public static UpdateIoError DescribeError(Exception error, string context, bool cleanupFailed)
    {
        var types = new List<string>();
        for (Type? type = error.GetType(); type is not null; type = type.BaseType) types.Add(type.Name);
        return Execute<UpdateIoError>("updates.io.service.error.describe", new
        {
            types = types.ToArray(), message = error.Message, context, cleanupFailed
        });
    }

    public static UpdateIoSourcePolicy SourcePolicy()
        => Execute<UpdateIoSourcePolicy>("updates.io.source.policy", new { });

    public static UpdateIoFailureMessage CandidateError(string version)
        => Execute<UpdateIoFailureMessage>("updates.io.source.candidate_error", new { version });

    public static UpdateIoSourceRequestPlan SourceRequestPlan(string kind, string? tag, string version,
        long offset, string? etag, bool etagWeak)
        => Execute<UpdateIoSourceRequestPlan>("updates.io.source.request.plan", new
        {
            kind, tag, version, offset, etag, etagWeak
        });

    public static UpdateIoSourceUriCheck SourceUriCheck(string kind, string scheme, string host, string path)
        => Execute<UpdateIoSourceUriCheck>("updates.io.source.uri.check", new { kind, scheme, host, path });

    public static UpdateIoSourceStatus SourceStatus(int statusCode, bool hasLocation, int redirectIndex)
        => Execute<UpdateIoSourceStatus>("updates.io.source.response.status", new { statusCode, hasLocation, redirectIndex });

    public static UpdateIoDownloadLimits DownloadLimits(string assetName, long assetSize)
        => Execute<UpdateIoDownloadLimits>("updates.io.download.limits", new { assetName, assetSize });

    public static UpdateIoDownloadResume DownloadResume(long offset, int statusCode, long? contentRangeFrom,
        long? contentRangeLength, long assetSize)
        => Execute<UpdateIoDownloadResume>("updates.io.download.resume", new
        {
            offset, statusCode, contentRangeFrom, contentRangeLength, assetSize
        });

    public static UpdateIoDownloadTransfer DownloadTransfer(long offset, long? contentRangeLength, long? contentLength,
        long maximum, long assetSize)
        => Execute<UpdateIoDownloadTransfer>("updates.io.download.transfer", new
        {
            offset, contentRangeLength, contentLength, maximum, assetSize
        });

    public static UpdateIoDownloadAnnounced DownloadAnnounced(long contentLength, long maximum, long offset)
        => Execute<UpdateIoDownloadAnnounced>("updates.io.download.announced", new { contentLength, maximum, offset });

    public static UpdateIoDownloadComplete DownloadComplete(long fileLength, long assetSize, long? expectedLength)
        => Execute<UpdateIoDownloadComplete>("updates.io.download.complete", new { fileLength, assetSize, expectedLength });

    public static UpdateIoDownloadRetry DownloadRetry(int attempt, bool cancelled, string kind)
        => Execute<UpdateIoDownloadRetry>("updates.io.download.retry", new { attempt, cancelled, kind });
}
