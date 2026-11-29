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
        public int HiddenCount { get; init; }
    }

    // 普通权限窗口拥有它；不依赖WinUI、不传业务数据。页面只读取不可变快照。
    public sealed class BossKeyController : IDisposable
    {
        private readonly nint _window;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly object _stateLock = new();
        private NamedPipeServerStream? _pipe;
        private Process? _process;
        private int _sequence;
        private int _closed;
        private BossKeyViewState _state = new("未启动", "只在点击启动后请求UAC；主界面不提权。", false, true,
            BossKeyChord.Default, false, false, false, true, 0);
        public BossKeyPreferences Preferences { get; }
        public BossKeyViewState Snapshot { get { lock (_stateLock) return _state; } }

        public BossKeyController(nint window, string? settingsDirectory)
        {
            _window = window;
            Preferences = new BossKeyPreferences(settingsDirectory);
            _ = WatchAsync();
        }

        private void State(string lifecycle, string detail, bool connected, bool canStart, BossKeyPacket? status = null, bool? hidden = null)
        {
            lock (_stateLock)
            {
                _state = new(lifecycle, detail, connected, canStart,
                    status?.Chord ?? _state.ActualChord, connected && (status?.Registered ?? false),
                    connected && (status?.Suspended ?? false), status?.Hidden ?? hidden ?? _state.Hidden,
                    status?.Ok ?? false, status?.Error ?? 0) {
                        Bindings = status?.Bindings.ToArray() ?? _state.Bindings,
                        HiddenCount = status?.HiddenCount ?? _state.HiddenCount
                    };
            }
        }

        public async Task StartAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed != 0 || Snapshot.Connected || !Snapshot.CanStart) return;
                ReapExited();
                if (_process is not null) return;
                if (Preferences.LoadError is not null) throw new InvalidOperationException(Preferences.LoadError);
                State("启动中", "等待用户授权；尚未连接或注册热键。", false, false);
                string executable = Path.Combine(AppContext.BaseDirectory, "bosskey-agent", "MediaTools.BossKeyAgent.exe");
                if (!File.Exists(executable)) throw new FileNotFoundException("缺少bosskey-agent完整输出，请重新部署本应用。", executable);
                string name = "mediatools.bosskey." + Guid.NewGuid().ToString("N");
                _pipe = BossKeyNative.CreateLocalPipe(name);
                using Process self = Process.GetCurrentProcess();
                var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(executable)! };
                start.ArgumentList.Add(name);
                start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add(self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add(_window.ToInt64().ToString(CultureInfo.InvariantCulture));
                _process = await Task.Run(() => Process.Start(start)).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("系统未返回小进程句柄，不能确认启动。");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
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
                    ClosePipe();
                    State("已退出", status.Detail + " 正在确认小进程退出。", false, false, status);
                    ReapExited();
                }
                return status;
            }
            catch (Exception error) { Disconnect("通信失败：" + Describe(error)); return null; }
            finally { _gate.Release(); }
        }

        public async Task SaveConfigurationAsync(BossKeyBinding[] bindings, BossKeyOptions options)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed != 0) throw new ObjectDisposedException(nameof(BossKeyController));
                if (Snapshot.Hidden) throw new InvalidOperationException("请先恢复本次隐藏，再修改绑定或保护设置。");
                Preferences.SaveConfiguration(bindings, options);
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
            if (previous.Any(b => b.ProcessId == binding.ProcessId && b.ProcessStartTicks == binding.ProcessStartTicks
                && b.Handle == binding.Handle))
                throw new InvalidOperationException("该窗口已经绑定。");
            return SaveConfigurationAsync(previous.Append(binding with { Id = Guid.NewGuid().ToString("N") }).ToArray(), Preferences.Options);
        }

        public Task RemoveBindingAsync(string id) => SaveConfigurationAsync(
            Preferences.Bindings.Where(b => b.Id != id).ToArray(), Preferences.Options);

        private async Task<BossKeyPacket> ExchangeAsync(string kind, BossKeyChord? chord = null)
        {
            NamedPipeServerStream pipe = _pipe ?? throw new IOException("管道未连接。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60)); // 多窗口异步确认仍有界，UI 不阻塞。
            int id = checked(++_sequence);
            BossKeyChord value = chord ?? Preferences.Saved;
            await BossKeyWire.WriteAsync(pipe, new BossKeyPacket {
                Id = id, Kind = kind, Modifiers = value.Modifiers, Key = value.Key,
                Bindings = kind is "hello" or "configure" ? Preferences.Bindings : Array.Empty<BossKeyBinding>(),
                Options = Preferences.Options
            }, deadline.Token).ConfigureAwait(false);
            BossKeyPacket status = await BossKeyWire.ReadAsync(pipe, deadline.Token).ConfigureAwait(false);
            if (status.Kind != "status" || status.Id != id || (status.Registered && status.Suspended))
                throw new InvalidDataException("老板键回复类型、序号或状态不匹配。");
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
                        ReapExited();
                        if (Snapshot.Connected)
                        {
                            BossKeyPacket status = await ExchangeAsync("ping").ConfigureAwait(false);
                            State("运行中", status.Detail, true, false, status);
                        }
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

        private void ReapExited()
        {
            if (_process is null || !_process.HasExited) return;
            int exitCode = _process.ExitCode;
            _process.Dispose(); _process = null;
            ClosePipe();
            string recovery = BossKeyNative.RecoverOwnWindow(_window, out bool? hidden);
            State("已退出", $"小进程已退出（代码{exitCode}）。{recovery} 可手动重新启动。", false, true, hidden: hidden);
        }

        private void Disconnect(string reason)
        {
            ClosePipe();
            ReapExited();
            bool alive = _process is not null;
            string recovery = BossKeyNative.RecoverOwnWindow(_window, out bool? hidden);
            State(alive ? "连接中断" : "已退出", reason + " " + recovery
                + (alive ? " 小进程仍在，待其退出后才能重拉。" : " 可手动重试。"), false, !alive, hidden: hidden);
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
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _lifetime.Cancel();
            ClosePipe(); // EOF使helper恢复并释放；不使用强杀伪造正常退出。
        }
    }
}
