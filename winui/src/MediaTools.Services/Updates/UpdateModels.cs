#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using MediaTools.Services.Native;

namespace MediaTools.Services.Updates;

public enum UpdateState { Checking, UpToDate, Available, Downloading, ReadyToInstall, Error }
public enum UpdateChannel { Stable, Prerelease }
public sealed record ReleaseAsset(string Name, Uri DownloadUri, long Size);
public sealed record UpdateRelease(SemVersion Version, DateTimeOffset PublishedAt, string Notes, ReleaseAsset Package, ReleaseAsset? Checksums);
public sealed record DownloadProgress(long Bytes, long Total, double BytesPerSecond);
public sealed record UpdateSnapshot(UpdateState State, UpdateRelease? Release = null, string Message = "尚未检查更新",
    DateTimeOffset? CheckedAt = null, long Bytes = 0, long Total = 0, double BytesPerSecond = 0)
{
    public double? Percent => Total > 0 ? Math.Clamp(100.0 * Bytes / Total, 0, 100) : null;
}
public interface IReleaseSource
{
    Task<UpdateRelease?> GetLatestAsync(UpdateChannel channel, CancellationToken cancellationToken);
    Task DownloadAssetAsync(ReleaseAsset asset, string destination, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken);
}
public interface IUpdateInstallHost
{
    bool HasRunningTasks { get; }
    IDisposable? TryAcquireInstallLease();
    Task RestoreHiddenWindowsAsync(CancellationToken cancellationToken);
    Task StopBossKeyAgentAsync(CancellationToken cancellationToken);
    Task LaunchUpdaterAsync(string verifiedPackage, string workingDirectory, CancellationToken cancellationToken);
    void ExitApplication();
}

internal sealed record VersionParseResult(bool Valid, string? Value);
internal sealed record VersionCompareResult(int Result);
internal sealed record HoursResult(int Hours);
internal sealed record TicksResult(long Ticks);
internal sealed record HintResult(bool Show);
internal sealed record AtomCandidateResult(string Tag, string Version, long UpdatedAtTicks, string Notes);
internal sealed record AtomCandidatesResult(AtomCandidateResult[] Candidates);
internal sealed record PageInspectResult(bool Prerelease, bool Eligible);
internal sealed record SelectedAssetResult(string Name, string DownloadUri);
internal sealed record AssetsSelectResult(SelectedAssetResult Package, SelectedAssetResult Checksums);
internal sealed record ChecksumParseResult(string Hash);
internal sealed record PackageVerifyResult(string Status, string? Sha256, string? Message);
internal sealed record CheckDecisionResult(string State, string Message);
internal sealed record DecisionResult(string Action, string? Message);

internal sealed class UpdateBackendException(string message) : Exception(message);

/// <summary>更新业务规则统一由 Rust 后端执行，这里只负责参数编组和异常类型映射。</summary>
internal static class UpdatesNative
{
    private static T Execute<T>(string operation, object payload, Func<int>? getCancellationStatus = null) where T : class
    {
        var response = NativeBackendHost.Execute<object, T>(operation, payload, null, getCancellationStatus);
        if (response.Cancelled || response.TimedOut) throw new OperationCanceledException();
        if (!response.Success || response.Payload is null)
            throw new UpdateBackendException(response.Error ?? "更新原生后端返回了空响应。");
        return response.Payload;
    }

    private static InvalidOperationException Unexpected(Exception error) => new(error.Message, error);

    public static VersionParseResult ParseVersion(string? text) => Execute<VersionParseResult>("updates.version.parse", new { text });

    public static int CompareVersions(string left, string? right) => Execute<VersionCompareResult>("updates.version.compare", new { left, right }).Result;

    public static int NormalizeIntervalHours(int hours) => Execute<HoursResult>("updates.schedule.normalize", new { hours }).Hours;

    public static long DelayTicks(int hours) => Execute<TicksResult>("updates.schedule.delay", new { hours }).Ticks;

    public static bool ShouldShowHomeHint(string state) => Execute<HintResult>("updates.schedule.hint", new { state }).Show;

    public static AtomCandidateResult[] AtomCandidates(string xml, string currentVersion)
    {
        try { return Execute<AtomCandidatesResult>("updates.atom.candidates", new { xml, currentVersion }).Candidates; }
        catch (UpdateBackendException error) { throw new XmlException(error.Message, error); }
    }

    public static PageInspectResult InspectPage(string html, string channel)
    {
        try { return Execute<PageInspectResult>("updates.page.inspect", new { html, channel }); }
        catch (UpdateBackendException error) { throw Unexpected(error); }
    }

    public static AssetsSelectResult SelectAssets(string html, string tag, string version)
    {
        try { return Execute<AssetsSelectResult>("updates.assets.select", new { html, tag, version }); }
        catch (UpdateBackendException error) { throw new InvalidDataException(error.Message, error); }
    }

    public static string ParseChecksum(string text, string assetName)
    {
        try { return Execute<ChecksumParseResult>("updates.checksum.parse", new { text, assetName }).Hash; }
        catch (UpdateBackendException error) { throw new InvalidDataException(error.Message, error); }
    }

    public static async Task VerifyPackageAsync(string file, string expected, CancellationToken cancellationToken)
    {
        PackageVerifyResult result = await Task.Run(() =>
        {
            var response = NativeBackendHost.Execute<object, PackageVerifyResult>(
                "updates.package.verify", new { file, expected }, null,
                () => cancellationToken.IsCancellationRequested ? 1 : 0);
            if (response.Cancelled || response.TimedOut) throw new OperationCanceledException(cancellationToken);
            if (!response.Success || response.Payload is null)
                throw new UpdateBackendException(response.Error ?? "更新原生后端返回了空响应。");
            return response.Payload;
        }, CancellationToken.None).ConfigureAwait(false);
        switch (result.Status)
        {
            case "ok": return;
            case "mismatch": throw new InvalidDataException(result.Message ?? "SHA-256 校验失败，更新包已被删除，请重新检查并下载。");
            case "invalidExpected": throw new FormatException(result.Message);
            case "notFound": throw new FileNotFoundException(result.Message, file);
            case "accessDenied": throw new UnauthorizedAccessException(result.Message);
            case "io": throw new IOException(result.Message);
            default: throw new InvalidOperationException("更新原生后端返回了未知的校验状态：" + result.Status);
        }
    }

    public static CheckDecisionResult DecideCheck(string currentVersion, string? skippedVersion, bool hasRelease, string? releaseVersion)
    {
        try { return Execute<CheckDecisionResult>("updates.check.decide", new { currentVersion, skippedVersion, hasRelease, releaseVersion }); }
        catch (UpdateBackendException error) { throw Unexpected(error); }
    }

    public static DecisionResult DecideDownload(string phase, string state, bool hasRelease, bool hasChecksums)
    {
        try { return Execute<DecisionResult>("updates.download.decide", new { phase, state, hasRelease, hasChecksums }); }
        catch (UpdateBackendException error) { throw Unexpected(error); }
    }

    public static DecisionResult DecideInstall(string phase, string state, bool hasPackage, bool hasWorkingDirectory,
        bool hasExpectedHash, bool hasRunningTasks, bool leaseAvailable)
    {
        try
        {
            return Execute<DecisionResult>("updates.install.decide",
                new { phase, state, hasPackage, hasWorkingDirectory, hasExpectedHash, hasRunningTasks, leaseAvailable });
        }
        catch (UpdateBackendException error) { throw Unexpected(error); }
    }
}
