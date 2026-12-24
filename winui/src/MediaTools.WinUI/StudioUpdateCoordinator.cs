#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Updates;
using MediaTools.Core;
using Microsoft.UI.Xaml;

namespace MediaTools.WinUI;

/// <summary>窗口级服务接线；切页不取消下载，退出会取消。公开发布页匿名访问，不读取令牌。</summary>
internal sealed class StudioUpdateCoordinator : IDisposable, IUpdateInstallHost
{
    private readonly IStudioShellHost _shell;
    private readonly App _app;
    private readonly UpdateService _service;
    private readonly GitHubReleaseSource _source;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _scheduleWake = new(0, 1);
    private CancellationTokenSource? _download;
    private StudioTaskHandle? _task;
    private bool _installing;
    private int _rescheduleMode;
    private string _autoAttemptedVersion = string.Empty;
    internal static string CurrentVersion => typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    internal UpdateSnapshot Snapshot => _service.Snapshot;
    internal event Action<UpdateSnapshot>? Changed;
    internal StudioUpdateCoordinator(IStudioShellHost shell)
    {
        _shell = shell; _app = (App)Application.Current;
        string local = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled ? global::MediaTools.Core.AppPaths.TestRoot : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _source = new(CurrentVersion);
        _service = new(_source, CurrentVersion, Path.Combine(local, "MediaTools", "updates"));
        _service.Changed += OnChanged;
    }
    internal async Task StartAutomaticCheckAsync()
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            || string.Equals(Environment.GetEnvironmentVariable("MEDIA_TOOLS_DISABLE_UPDATES"), "1", StringComparison.Ordinal)) return;
        try
        {
            await Task.Delay(3000, _lifetime.Token);
            if (_app.Settings.Snapshot.Updates.AutoCheckUpdates) await CheckAsync();
            while (!_lifetime.IsCancellationRequested)
            {
                int mode = Interlocked.Exchange(ref _rescheduleMode, 0);
                if (mode == 2)
                {
                    if (_app.Settings.Snapshot.Updates.AutoCheckUpdates) await CheckAsync();
                    continue;
                }
                bool interrupted = await WaitForScheduledCheckAsync();
                if (interrupted) continue;
                if (_lifetime.IsCancellationRequested) break;
                if (_app.Settings.Snapshot.Updates.AutoCheckUpdates) await CheckAsync();
            }
        }
        catch (OperationCanceledException) { }
    }
    private async Task<bool> WaitForScheduledCheckAsync()
    {
        int hours = _app.Settings.Snapshot.Updates.CheckIntervalHours;
        try
        {
            return await _scheduleWake.WaitAsync(UpdateSchedulePolicy.Delay(hours), _lifetime.Token);
        }
        catch (OperationCanceledException) { return true; }
    }
    internal void NotifySettingsChanged(bool triggerCheck)
    {
        if (_lifetime.IsCancellationRequested) return;
        Volatile.Write(ref _rescheduleMode, triggerCheck ? 2 : 1);
        try { _scheduleWake.Release(); } catch (SemaphoreFullException) { }
    }
    internal Task CheckAsync()
    {
        var options = _app.Settings.Snapshot.Updates;
        return _service.CheckAsync(options.Channel == "Prerelease" ? UpdateChannel.Prerelease : UpdateChannel.Stable,
            options.SkippedVersion, _lifetime.Token);
    }
    internal async Task DownloadAsync()
    {
        if (_download is not null || Snapshot.State != UpdateState.Available) return;
        _download = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _task = _shell.Tasks.Begin("settings", "下载更新");
        try { await _service.DownloadAsync(_download.Token); }
        finally { _task?.Dispose(); _task = null; _download.Dispose(); _download = null; }
    }
    internal void CancelDownload() => _download?.Cancel();
    internal void MarkSkipped() => _service.MarkSkipped();
    internal async Task InstallAsync()
    {
        if (_installing) return;
        _installing = true;
        try
        {
            await _service.InstallAsync(this, _lifetime.Token);
            if (Snapshot.State == UpdateState.ReadyToInstall && HasRunningTasks) _shell.ShowToast(Snapshot.Message);
        }
        finally { _installing = false; }
    }
    private void OnChanged(UpdateSnapshot snapshot)
    {
        _task?.Report(snapshot.Percent, snapshot.Message);
        _shell.SetUpdateAvailable(snapshot.State is UpdateState.Available or UpdateState.Downloading or UpdateState.ReadyToInstall);
        TryStartAutomaticUpdate(snapshot);
        _shell.DispatcherQueue.TryEnqueue(() =>
        {
            if (_lifetime.IsCancellationRequested) return;
            Changed?.Invoke(snapshot);
            if (snapshot.State == UpdateState.Available && snapshot.Release is { } release)
            {
                if (_app.Settings.Snapshot.Updates.AutoInstallUpdates)
                    _shell.ShowToast("发现新版本 v" + release.Version + "，正在自动下载并安装");
                else
                    _shell.ShowToast("发现新版本 v" + release.Version + "，可在设置中下载");
            }
            else if (snapshot.State == UpdateState.Error && snapshot.Release is { } failed
                && string.Equals(_autoAttemptedVersion, failed.Version.Value, StringComparison.Ordinal))
                _shell.ShowToast("自动更新失败：" + snapshot.Message + "，可在设置中手动重试", ToastSeverity.Error);
        });
    }
    internal void ApplyAutomaticUpdateForCurrentSnapshot() => TryStartAutomaticUpdate(Snapshot);
    private void TryStartAutomaticUpdate(UpdateSnapshot snapshot)
    {
        if (!_app.Settings.Snapshot.Updates.AutoInstallUpdates || snapshot.Release is not UpdateRelease release) return;
        if (snapshot.State is not (UpdateState.Available or UpdateState.ReadyToInstall)) return;
        if (string.Equals(_autoAttemptedVersion, release.Version.Value, StringComparison.Ordinal)) return;
        _autoAttemptedVersion = release.Version.Value;
        _ = RunAutomaticUpdateAsync();
    }
    private async Task RunAutomaticUpdateAsync()
    {
        try
        {
            if (Snapshot.State == UpdateState.Available) await DownloadAsync();
            if (Snapshot.State == UpdateState.ReadyToInstall) await InstallAsync();
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Warn("Update", "自动更新流程异常：" + error.Message, error);
        }
    }
    public bool HasRunningTasks => _shell.Tasks.Snapshot.Length > 0;
    public IDisposable? TryAcquireInstallLease()
    {
        var reservation = _shell.Tasks.TryReserveInstallation();
        if (reservation is null) return null;
        _shell.SetUpdateInstalling(true);
        return new InstallationLease(_shell, reservation);
    }
    private sealed class InstallationLease(IStudioShellHost shell, IDisposable reservation) : IDisposable
    {
        public void Dispose() { reservation.Dispose(); shell.SetUpdateInstalling(false); }
    }
    public async Task RestoreHiddenWindowsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = _shell.BossKey.Snapshot;
        if (!state.Connected)
        {
            // 仍在启动/断联、或仍有恢复快照时，不把“未连接”当成恢复完成。
            if (state.Hidden || !state.CanStart) throw new InvalidOperationException("老板键状态尚未确认，请先恢复并停止守护后再更新。");
            return;
        }
        var restored = await _shell.BossKey.CommandAsync("restore");
        if (restored is null || !restored.Ok || restored.Hidden || restored.HiddenCount != 0)
            throw new InvalidOperationException("老板键未确认全部隐藏窗口恢复，已停止安装；请先在老板键页恢复。");
    }
    public async Task StopBossKeyAgentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_shell.BossKey.Snapshot.Connected) return;
        var stopped = await _shell.BossKey.CommandAsync("stop");
        if (stopped is null || !stopped.Ok || stopped.Hidden || stopped.HiddenCount != 0)
            throw new InvalidOperationException("老板键守护未确认安全停止，已停止安装。");
        // 手动启动持有真实进程句柄；沿控制器快照等待确认退出，绝不强杀。
        var until = DateTime.UtcNow.AddSeconds(8);
        while (!_shell.BossKey.Snapshot.CanStart && DateTime.UtcNow < until)
            await Task.Delay(100, cancellationToken);
        if (!_shell.BossKey.Snapshot.CanStart || _shell.BossKey.Snapshot.Connected)
            throw new InvalidOperationException("老板键守护尚未完全退出，已停止安装，请稍后重试。");
    }
    public async Task LaunchUpdaterAsync(string verifiedPackage, string workingDirectory, CancellationToken cancellationToken)
    {
        string stage = await UpdateInstaller.StageAsync(verifiedPackage, workingDirectory, cancellationToken);
        if (HasRunningTasks) throw new InvalidOperationException("还有后台任务正在运行，请等待任务结束后再更新。");
        UpdateInstaller.Launch(stage, workingDirectory, AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "updates", "Install-Update.ps1"));
    }
    public void ExitApplication() => _shell.DispatcherQueue.TryEnqueue(_shell.CloseForExit);
    public void Dispose()
    {
        _lifetime.Cancel(); _download?.Cancel(); _service.Changed -= OnChanged;
        _service.Dispose(); _source.Dispose(); _task?.Dispose();
    }
}
