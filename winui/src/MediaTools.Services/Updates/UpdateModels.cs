#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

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
