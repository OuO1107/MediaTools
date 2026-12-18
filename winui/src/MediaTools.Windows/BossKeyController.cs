#nullable enable

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Windows.BossKey
{
    public sealed record BossKeyViewState(string Lifecycle, string Detail, bool Connected, bool CanStart,
        BossKeyChord ActualChord, bool Registered, bool Suspended, bool Hidden, bool Ok, int Error)
    {
        public BossKeyBinding[] Bindings { get; init; } = Array.Empty<BossKeyBinding>();
        public BossKeyPreset[] Presets { get; init; } = Array.Empty<BossKeyPreset>();
        public string SelectedPresetId { get; init; } = "";
        public int HiddenCount { get; init; }
        public bool IsArmed => Connected && Registered && !Suspended;
        public string? StartWarning(BossKeyChord expectedChord, BossKeyBinding[] expectedBindings)
        {
            if (!Ok || Error != 0)
                return string.IsNullOrWhiteSpace(Detail) ? "热键或窗口设置未能应用。" : Detail;
            if (!IsArmed) return Suspended ? "热键已暂停。" : "热键未注册。";
            if (ActualChord != expectedChord) return $"实际热键为 {ActualChord}，与已保存的热键不一致。";
            if (!Bindings.Select(b => b.Id).SequenceEqual(expectedBindings.Select(b => b.Id)))
                return "守护返回的目标窗口与已保存的绑定不一致。";
            if (Bindings.Any(b => b.NeedsReselection)) return "窗口匹配冲突，请重新选择目标窗口。";
            if (Bindings.Any(b => b.Handle == 0)) return "部分目标窗口尚未定位。";
            return null;
        }
        public string Summary => !Connected ? Lifecycle : Error == 997 ? "处理中" : Hidden ? "已隐藏"
            : Suspended ? "已暂停" : Registered ? "守护中" : "未注册";
        public string SummaryBrush => Hidden || (Connected && !IsArmed) || Lifecycle == "连接中断" ? "StudioWarningBrush"
            : IsArmed ? "StudioSuccessBrush" : "StudioTextSecondaryBrush";
    }

    // 普通权限窗口拥有它；不依赖WinUI、不传业务数据。页面只读取不可变快照。
    public sealed class BossKeyController : IDisposable
    {
        // 手动/自动启动共用的握手预算：守护进程自己的 hello 预算是 30s，这里必须更大才轮得到它报告原因。
        internal static readonly TimeSpan HandshakeBudget = TimeSpan.FromSeconds(45);
        private readonly nint _window;
        private readonly string? _settingsDirectory;
        private readonly Func<CancellationToken, Task> _triggerScheduledTask;
        private readonly TimeSpan _automaticStartTimeout;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CancellationTokenSource _autoStartCancel = new();
        private readonly object _stateLock = new();
        private readonly object _startupLock = new();
        private NamedPipeServerStream? _pipe;
        private NamedPipeServerStream? _disconnectingPipe;
        private Func<bool>? _scheduledExited;
        private readonly TimeSpan _disconnectBudget = TimeSpan.FromSeconds(8);
        private Process? _process;
        private int _sequence;
        private int _closed;
        private BossKeyViewState _state = new("未启动", "将静默尝试计划任务；只有手动启动才请求UAC，主界面不提权。", false, true,
            BossKeyChord.Default, false, false, false, true, 0);
        public BossKeyPreferences Preferences { get; }
        public BossKeyViewState Snapshot { get { lock (_stateLock) return _state; } }
        internal Task AutomaticStart { get; }
        public static Func<bool>? TestIsolationProbe { get; set; }
        private static bool TestIsolationEnabled => TestIsolationProbe?.Invoke() == true;

        public BossKeyController(nint window, string? settingsDirectory)
            : this(window, settingsDirectory, null, TimeSpan.FromSeconds(20)) { }

        // 仅供夹具替换任务触发及等待时限；生产仍只走固定的本机计划任务。
        internal BossKeyController(nint window, string? settingsDirectory,
            Func<CancellationToken, Task>? triggerScheduledTask, TimeSpan automaticStartTimeout)
        {
            _window = window;
            _settingsDirectory = settingsDirectory;
            _triggerScheduledTask = triggerScheduledTask ?? TriggerScheduledTaskAsync;
            _automaticStartTimeout = automaticStartTimeout;
            Preferences = new BossKeyPreferences(settingsDirectory);
            if (TestIsolationEnabled) State("隔离模式", "隔离测试期间已禁用真实老板键。", false, false);
            _ = WatchAsync();
            // 测试根内绝不触发用户计划任务、提权守护或管理员恢复账本。
            AutomaticStart = TestIsolationEnabled
                ? Task.CompletedTask : Task.Run(TryAutomaticStartAsync);
        }

        internal static ProcessStartInfo ScheduledTaskStartInfo()
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe")) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("/Run");
            start.ArgumentList.Add("/TN");
            start.ArgumentList.Add("MediaTools-BossKeyAgent");
            return start;
        }

        private async Task TriggerScheduledTaskAsync(CancellationToken token)
        {
            string? staleHint = null;
            if (TryInspectScheduledTask(out string? existingCommand, out bool valid) && !valid)
            {
                string repaired = TryRegisterScheduledTask();
                staleHint = existingCommand is null
                    ? $"老板键计划任务缺失，{repaired}"
                    : $"检测到旧任务路径失效（{existingCommand}），{repaired}";
            }

            int code = await RunScheduledTaskAsync(token).ConfigureAwait(false);
            if (code == 0) return;
            // 任务不存在 / 路径失效 / 不是最高权限：先补一次自注册，再重试触发。
            string registration = staleHint ?? TryRegisterScheduledTask();
            token.ThrowIfCancellationRequested();
            code = await RunScheduledTaskAsync(token).ConfigureAwait(false);
            if (code != 0) throw new InvalidOperationException(
                $"{registration}请点一次“启动守护”并允许授权，程序会自动重建计划任务到当前路径，无需手动操作任务计划程序。（代码{code}）");
        }

        private bool TryInspectScheduledTask(out string? existingCommand, out bool valid)
        {
            existingCommand = null;
            valid = false;
            string executable;
            try { executable = ResolveAgentPath(); }
            catch (FileNotFoundException) { return false; }
            if (!BossKeyTaskRegistration.TryQueryTaskXml(BossKeyTaskRegistration.TaskName, out string? xml, out _))
                return true;
            valid = BossKeyTaskRegistration.IsTaskPathValid(xml, executable, out existingCommand);
            return true;
        }

        private async Task<int> RunScheduledTaskAsync(CancellationToken token)
        {
            Process task;
            lock (_startupLock)
            {
                token.ThrowIfCancellationRequested();
                if (_closed != 0) throw new OperationCanceledException(_lifetime.Token);
                task = Process.Start(ScheduledTaskStartInfo())
                    ?? throw new InvalidOperationException("系统未能触发老板键计划任务。");
            }
            using (task)
            {
                // 静默消耗两个输出流，避免缓冲阻塞；不解析本地化输出，不显示控制台。
                await Task.WhenAll(task.WaitForExitAsync(token), task.StandardOutput.ReadToEndAsync(token),
                    task.StandardError.ReadToEndAsync(token)).ConfigureAwait(false);
                return task.ExitCode;
            }
        }

        private string TryRegisterScheduledTask()
        {
            if (_settingsDirectory is null) return "隔离设置目录不可用，跳过注册。";
            string executable;
            try { executable = ResolveAgentPath(); }
            catch (FileNotFoundException error) { return error.Message; }
            return BossKeyTaskRegistration.TryCreate(executable, _settingsDirectory, out string detail)
                ? "已按最高权限注册计划任务；"
                : $"计划任务注册失败（{detail}）；";
        }

        // 部署形态不止一种：默认子目录、平铺同目录、以及上一级 bosskey-agent；
        // 优先选择同目录依赖完整（存在 MediaTools.Windows.dll 或自包含 coreclr.dll）的副本，防止不完整垫片遮蔽主目录。
        internal static string ResolveAgentPath()
        {
            string baseDirectory = AppContext.BaseDirectory;
            string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(baseDirectory));
            string[] candidates =
            {
                Path.Combine(baseDirectory, "bosskey-agent", "MediaTools.BossKeyAgent.exe"),
                Path.Combine(baseDirectory, "MediaTools.BossKeyAgent.exe"),
                Path.Combine(parent ?? baseDirectory, "bosskey-agent", "MediaTools.BossKeyAgent.exe")
            };
            string? firstExisting = null;
            foreach (string candidate in candidates)
            {
                if (!File.Exists(candidate)) continue;
                firstExisting ??= candidate;
                string? dir = Path.GetDirectoryName(candidate);
                if (!string.IsNullOrEmpty(dir)
                    && (File.Exists(Path.Combine(dir, "MediaTools.Windows.dll"))
                        || File.Exists(Path.Combine(dir, "coreclr.dll"))))
                    return candidate;
            }
            if (firstExisting is not null) return firstExisting;
            throw new FileNotFoundException("缺少bosskey-agent完整输出，请重新部署本应用。", candidates[0]);
        }

        private async Task TryAutomaticStartAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            bool verifiedPeer = false;
            try
            {
                if (_closed != 0 || Snapshot.Connected || !Snapshot.CanStart || _process is not null) return;
                if (Preferences.LoadError is not null) throw new InvalidOperationException(Preferences.LoadError);
                using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _autoStartCancel.Token);
                connectDeadline.CancelAfter(_automaticStartTimeout);
                // 同隔离目录的并发GUI不能覆盖尚未完成交接的参数；不等待、不重试。
                using var handoff = BossKeyLaunchParameters.AcquireHandoff(_settingsDirectory);
                State("启动中", "正在静默触发老板键计划任务；尚未握手或注册热键。", false, false);
                string name = "mediatools.bosskey." + Guid.NewGuid().ToString("N");
                _pipe = BossKeyNative.CreateLocalPipe(name);
                connectDeadline.Token.ThrowIfCancellationRequested();
                using Process self = Process.GetCurrentProcess();
                new BossKeyLaunchParameters(name, Environment.ProcessId, self.StartTime.ToUniversalTime().Ticks,
                    _window.ToInt64()).WriteAtomic(_settingsDirectory);
                connectDeadline.Token.ThrowIfCancellationRequested();
                await _triggerScheduledTask(connectDeadline.Token).ConfigureAwait(false);
                await _pipe.WaitForConnectionAsync(connectDeadline.Token).ConfigureAwait(false);
                // PID只取本次真实管道对端，再沿用原SID/会话/start-time校验；不按任务名找进程。
                using Process peer = Process.GetProcessById(BossKeyNative.GetPipeClientProcessId(_pipe));
                BossKeyNative.VerifyPipePeer(_pipe, peer.Id, true);
                int peerId = peer.Id;
                long peerStarted = peer.StartTime.ToUniversalTime().Ticks;
                BossKeyNative.VerifyProcess(peer, peerStarted, BossKeyNative.CurrentSid());
                _scheduledExited = () => ScheduledPeerExited(peerId, peerStarted);
                verifiedPeer = true;
                using var helloDeadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _autoStartCancel.Token);
                helloDeadline.CancelAfter(_automaticStartTimeout);
                BossKeyPacket status = await ExchangeAsync("hello", Preferences.Saved, helloDeadline.Token).ConfigureAwait(false);
                helloDeadline.Token.ThrowIfCancellationRequested();
                State("运行中", status.Detail, true, false, status);
            }
            catch (Exception error)
            {
                if (verifiedPeer)
                {
                    string reason = error is OperationCanceledException && _autoStartCancel.IsCancellationRequested && _closed == 0
                        ? "已取消自动握手，请在原守护退出后重试手动启动。"
                        : "自动握手未完成：" + Describe(error);
                    Disconnect(reason, verifiedScheduledPeer: true);
                }
                else
                {
                    ClosePipe();
                    // 未就位不能执行窗口自救，尤其不能把--minimized的主窗意外显示出来。
                    State("未启动", "自动启动未就位：" + Describe(error) + " 可手动启动；本次不再自动重试。", false, _closed == 0);
                }
            }
            finally { _gate.Release(); }
        }

        private BossKeyPreset[] _activePresets = Array.Empty<BossKeyPreset>();
        private string _activePresetId = "";
        private void State(string lifecycle, string detail, bool connected, bool canStart, BossKeyPacket? status = null, bool? hidden = null)
        {
            lock (_stateLock)
            {
                _state = new(lifecycle, detail, connected, canStart,
                    status?.Chord ?? _state.ActualChord, connected && (status?.Registered ?? false),
                    connected && (status?.Suspended ?? false), status?.Hidden ?? hidden ?? _state.Hidden,
                    status?.Ok ?? false, status?.Error ?? 0) {
                        Bindings = status?.Bindings.ToArray() ?? _state.Bindings,
                        Presets = status is null ? _state.Presets : _activePresets,
                        SelectedPresetId = status is null ? _state.SelectedPresetId : _activePresetId,
                        HiddenCount = status?.HiddenCount ?? _state.HiddenCount
                    };
            }
        }

        public async Task StartAsync()
        {
            if (TestIsolationEnabled)
                throw new InvalidOperationException("自动化隔离模式下已禁用老板键提权守护。");
            // 若冷启动静默计划任务仍在等待失效任务超时，立即打断并交出锁，确保手动启动零卡顿响应。
            if (!Snapshot.Connected && _disconnectingPipe is null)
            {
                try { _autoStartCancel.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed != 0 || Snapshot.Connected || !Snapshot.CanStart) return;
                ReapExited();
                if (_process is not null) return;
                if (Preferences.LoadError is not null) throw new InvalidOperationException(Preferences.LoadError);
                State("启动中", "等待用户授权；尚未连接或注册热键。", false, false);
                string executable = ResolveAgentPath();
                string name = "mediatools.bosskey." + Guid.NewGuid().ToString("N");
                _pipe = BossKeyNative.CreateLocalPipe(name);
                using Process self = Process.GetCurrentProcess();
                var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(executable)! };
                // 手动 UAC 提权同样经由 --params-file 交接，使守护进程顺带按当前路径自注册/修复最高权限计划任务。
                using FileStream? handoff = _settingsDirectory is not null ? BossKeyLaunchParameters.AcquireHandoff(_settingsDirectory) : null;
                if (_settingsDirectory is not null)
                {
                    string paramsFile = new BossKeyLaunchParameters(name, Environment.ProcessId,
                        self.StartTime.ToUniversalTime().Ticks, _window.ToInt64()).WriteAtomic(_settingsDirectory);
                    start.ArgumentList.Add("--params-file");
                    start.ArgumentList.Add(paramsFile);
                }
                else
                {
                    start.ArgumentList.Add(name);
                    start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                    start.ArgumentList.Add(self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
                    start.ArgumentList.Add(_window.ToInt64().ToString(CultureInfo.InvariantCulture));
                }
                _process = await Task.Run(() => Process.Start(start)).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("系统未返回小进程句柄，不能确认启动。");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                // 与守护进程 30s 的 hello 预算对齐并留出提权/JIT/Defender 首次扫描的余量：
                // 原来这里 20s、守护进程 6s 各写一个魔数，跨过 6s 就变成"握手前已退出（代码1）"。
                deadline.CancelAfter(HandshakeBudget);
                try
                {
                    await BossKeyStartup.AwaitConnectionAsync(
                        _pipe.WaitForConnectionAsync(deadline.Token),
                        WaitForExitCodeAsync(_process, deadline.Token)).ConfigureAwait(false);
                }
                finally { deadline.Cancel(); }
                BossKeyNative.VerifyPipePeer(_pipe, _process.Id, true);
                BossKeyNative.VerifyProcess(_process, _process.StartTime.ToUniversalTime().Ticks, BossKeyNative.CurrentSid());
                BossKeyPacket status = await ExchangeAsync("hello", Preferences.Saved).ConfigureAwait(false);
                State("运行中", status.Detail, true, false, status);
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 1223)
            {
                ClosePipe();
                State("提权被拒", "UAC授权已取消，热键未启用；可手动重试。", false, true);
            }
            catch (Exception error)
            {
                Disconnect("启动失败：" + Describe(error));
            }
            finally { _gate.Release(); }
        }

        private static async Task<int> WaitForExitCodeAsync(Process process, CancellationToken token)
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            return process.ExitCode;
        }

        public async Task<BossKeyPacket?> CommandAsync(string kind, BossKeyChord? chord = null)
        {
            if (kind is not ("apply" or "suspend" or "resume" or "toggle" or "restore" or "stop" or "enumerate" or "foreground"))
                throw new ArgumentException("不允许的老板键命令。", nameof(kind));
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed != 0 || !Snapshot.Connected) return null;
                BossKeyPacket status = await ExchangeAsync(kind, chord).ConfigureAwait(false);
                State("运行中", status.Detail, true, false, status);
                if (kind == "stop")
                {
                    if (_process is null)
                    {
                        // 任务拉起没有ShellExecute句柄；stop回复后以真实EOF确认对端离线。
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(6));
                        byte[] unexpected = new byte[1];
                        if (await _pipe!.ReadAsync(unexpected, deadline.Token).ConfigureAwait(false) != 0)
                            throw new InvalidDataException("老板键停止后收到多余数据。");
                        deadline.Token.ThrowIfCancellationRequested();
                        ClosePipe();
                        _scheduledExited = null;
                        State("已退出", status.Detail + " 小进程管道已断开，可手动重新启动。", false, true, status);
                    }
                    else
                    {
                        ClosePipe();
                        State("已退出", status.Detail + " 正在确认小进程退出。", false, false, status);
                        ReapExited();
                    }
                }
                return status;
            }
            catch (Exception error) { Disconnect("通信失败：" + Describe(error)); return null; }
            finally { _gate.Release(); }
        }

        public Task SaveConfigurationAsync(BossKeyBinding[] bindings, BossKeyOptions options) =>
            SaveSceneConfigurationAsync(bindings, options, Preferences.Presets, Preferences.SelectedPresetId);

        public async Task SaveSceneConfigurationAsync(BossKeyBinding[] bindings, BossKeyOptions options,
            BossKeyPreset[] presets, string selectedPresetId)
        {
            if (TestIsolationEnabled)
                throw new InvalidOperationException("自动化隔离模式下已禁用老板键配置保存。");
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed != 0) throw new ObjectDisposedException(nameof(BossKeyController));
                if (Snapshot.Hidden) throw new InvalidOperationException("请先恢复本次隐藏，再修改绑定或保护设置。");
                Preferences.SaveSceneConfiguration(bindings, options, presets, selectedPresetId);
                if (!Snapshot.Connected) return;
                try
                {
                    BossKeyPacket status = await ExchangeAsync("configure").ConfigureAwait(false);
                    State("运行中", status.Detail, true, false, status);
                    if (!status.Ok) throw new InvalidOperationException("已保存，但本次未应用：" + status.Detail);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or InvalidDataException)
                {
                    Disconnect("设置已保存，但小进程未确认应用：" + Describe(error));
                    throw new IOException("设置已保存；连接中断，重新启动小进程后应用。", error);
                }
            }
            finally { _gate.Release(); }
        }

        public Task AddBindingAsync(BossKeyBinding binding)
        {
            BossKeyBinding[] previous = Preferences.Bindings;
            if (previous.Any(b => b.ProcessId == binding.ProcessId && b.ProcessStartTicks == binding.ProcessStartTicks && b.Handle == binding.Handle))
                throw new InvalidOperationException("该窗口已经绑定。");
            return SaveConfigurationAsync(previous.Append(binding with { Id = Guid.NewGuid().ToString("N") }).ToArray(), Preferences.Options);
        }

        public Task SetBindingsAsync(BossKeyBinding[] bindings) => SaveConfigurationAsync(bindings, Preferences.Options);

        public Task RemoveBindingAsync(string id) => SaveConfigurationAsync(
            Preferences.Bindings.Where(b => b.Id != id).ToArray(), Preferences.Options);

        private async Task<BossKeyPacket> ExchangeAsync(string kind, BossKeyChord? chord = null, CancellationToken startupToken = default)
        {
            NamedPipeServerStream pipe = _pipe ?? throw new IOException("管道未连接。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, startupToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(60)); // 多窗口异步确认仍有界，UI 不阻塞。
            int id = checked(++_sequence);
            BossKeyChord value = chord ?? Preferences.Saved;
            var request = new BossKeyPacket {
                Id = id, Kind = kind, Modifiers = value.Modifiers, Key = value.Key,
                Bindings = kind is "hello" or "configure" ? Preferences.Bindings : Array.Empty<BossKeyBinding>(),
                Presets = kind is "hello" or "configure" ? Preferences.Presets : Array.Empty<BossKeyPreset>(),
                SelectedPresetId = kind is "hello" or "configure" ? Preferences.SelectedPresetId : "",
                Options = Preferences.Options
            };
            await BossKeyWire.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
            BossKeyPacket status = await BossKeyWire.ReadStatusAsync(pipe, id, kind == "enumerate", deadline.Token).ConfigureAwait(false);
            // 场景仅由本控制器提交，心跳和窗口枚举不来回复制同一份场景列表。
            if (kind == "hello" || (kind == "configure" && status.Ok))
            {
                _activePresets = request.Presets;
                _activePresetId = request.SelectedPresetId;
            }
            return status;
        }

        private async Task WatchAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
                {
                    if (!await _gate.WaitAsync(0, _lifetime.Token).ConfigureAwait(false)) continue;
                    try
                    {
                        if (Snapshot.Connected)
                        {
                            // 在线看护以管道心跳/EOF为准；计划任务没有可持续依赖的进程句柄。
                            BossKeyPacket status = await ExchangeAsync("ping").ConfigureAwait(false);
                            State("运行中", status.Detail, true, false, status);
                        }
                        else if (!TestIsolationEnabled)
                            ReapExited(); // 仅保留手动runas断联后的旧进程防重拉守卫。
                    }
                    catch (Exception error) { Disconnect("看护检测断联：" + Describe(error)); }
                    finally { _gate.Release(); }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                // 关闭可能发生在UAC或握手中；等该次操作交还门闩后再释放进程句柄。
                await _gate.WaitAsync().ConfigureAwait(false);
                try { ClosePipe(); _process?.Dispose(); }
                finally { _gate.Release(); }
            }
        }

        private static bool ScheduledPeerExited(int pid, long started)
        {
            try
            {
                using Process peer = Process.GetProcessById(pid);
                return peer.StartTime.ToUniversalTime().Ticks != started;
            }
            catch (ArgumentException) { return true; } // PID 已消失。
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { return false; }
        }

        private void ReapExited()
        {
            if (!Snapshot.Connected && _disconnectingPipe is null && _scheduledExited?.Invoke() == true)
            {
                _scheduledExited = null;
                State("已退出", "已确认原小进程退出，可手动重新启动。", false, _closed == 0);
            }
            if (_process is null || !_process.HasExited) return;
            int exitCode = _process.ExitCode;
            _process.Dispose(); _process = null;
            ClosePipe();
            string recovery = BossKeyNative.RecoverOwnWindow(_window, out bool? hidden);
            State("已退出", $"小进程已退出（代码{exitCode}）。{recovery} 可手动重新启动。", false, true, hidden: hidden);
        }

        private void Disconnect(string reason, bool verifiedScheduledPeer = false)
        {
            if (_process is null && (Snapshot.Connected || verifiedScheduledPeer) && _pipe is not null)
            {
                // 暂停命令，限时等待真实 EOF。超时后关闭本端，改为看护原进程身份。
                NamedPipeServerStream? pipe = Interlocked.Exchange(ref _pipe, null);
                if (pipe is null) return; // Dispose可能已并发取走管道；不能把空引用交给确认任务。
                _disconnectingPipe = pipe;
                bool? hidden = null;
                string recovery = verifiedScheduledPeer ? "" : BossKeyNative.RecoverOwnWindow(_window, out hidden);
                State("连接中断", reason + " " + recovery + " 等待管道断开确认小进程退出。", false, false, hidden: hidden);
                _ = ConfirmScheduledDisconnectAsync(pipe);
                return;
            }
            ClosePipe();
            ReapExited();
            bool alive = _process is not null;
            string manualRecovery = BossKeyNative.RecoverOwnWindow(_window, out bool? manualHidden);
            State(alive ? "连接中断" : "已退出", reason + " " + manualRecovery
                + (alive ? " 小进程仍在，待其退出后才能重拉。" : " 可手动重试。"), false, !alive, hidden: manualHidden);
        }

        private async Task ConfirmScheduledDisconnectAsync(NamedPipeServerStream pipe)
        {
            bool disconnected = false;
            string detail = "管道断开未确认，正在核对原小进程是否退出。";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(_disconnectBudget);
            try
            {
                byte[] buffer = new byte[4096];
                while (await pipe.ReadAsync(buffer, deadline.Token).ConfigureAwait(false) != 0) deadline.Token.ThrowIfCancellationRequested();
                deadline.Token.ThrowIfCancellationRequested();
                disconnected = true;
            }
            catch (IOException) when (!deadline.IsCancellationRequested && !pipe.IsConnected) { disconnected = true; } // 真实断管错误与EOF等价。
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { } // GUI退出取消清理等待。
            catch (OperationCanceledException) { detail = "断连确认超时，已关闭旧管道。正在核对小进程退出，确认后才允许重启。"; }
            catch (Exception error) { detail += " " + Describe(error); }
            finally
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (ReferenceEquals(_disconnectingPipe, pipe))
                    {
                        _disconnectingPipe = null;
                        pipe.Dispose();
                        if (disconnected) _scheduledExited = null;
                        if (_closed == 0) State(disconnected ? "已退出" : "连接中断",
                            disconnected ? "已确认小进程管道断开，可手动重新启动。" : detail, false, disconnected);
                    }
                }
                finally { _gate.Release(); }
            }
        }

        private void ClosePipe()
        {
            Interlocked.Exchange(ref _pipe, null)?.Dispose();
        }
        private static string Describe(Exception error) => error switch {
            OperationCanceledException => "握手或心跳超时/会话已关闭。",
            Win32Exception win32 => $"Windows错误{win32.NativeErrorCode}。",
            _ => error.Message.Length <= 300 ? error.Message : error.Message[..300]
        };
        public void Dispose()
        {
            lock (_startupLock)
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            }
            _autoStartCancel.Cancel();
            _lifetime.Cancel();
            ClosePipe(); // EOF使helper恢复并释放；不使用强杀伪造正常退出。
            Interlocked.Exchange(ref _disconnectingPipe, null)?.Dispose();
        }
    }
}
