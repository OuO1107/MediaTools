#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MediaTools.Windows.BossKey
{
    // 保留热键事务注入点；多窗口能力经下方窄接口提供。
    public interface IBossKeyPlatform
    {
        bool IsVisible { get; }
        bool Register(int id, BossKeyChord chord, out int error);
        bool Unregister(int id, out int error);
        bool Hide(out int error, out string detail);
        bool Restore(out int error, out string detail);
    }

    public interface IBossKeyTargetPlatform : IBossKeyPlatform
    {
        BossKeyTargets Targets { get; }
        BossKeyBinding[] Enumerate();
        BossKeyBinding? GetForeground();
    }

    // 快照不通过 IPC 接收；仅由执行平台采集，恢复不重新匹配到新进程。
    public sealed record BossKeyWindowSnapshot(BossKeyBinding Window, object State);
    public interface IBossKeyWindowActions
    {
        BossKeyBinding[] Enumerate();
        BossKeyBinding? GetOwnWindow();
        bool Capture(BossKeyBinding window, out BossKeyWindowSnapshot? snapshot, out int error);
        bool Hide(BossKeyWindowSnapshot snapshot, out int error);
        bool Restore(BossKeyWindowSnapshot snapshot, out int error);
        bool CaptureImmediate(BossKeyBinding window, out BossKeyWindowSnapshot? snapshot, out int error) => Capture(window, out snapshot, out error);
        bool HideImmediate(BossKeyWindowSnapshot snapshot, out int error) => Hide(snapshot, out error);
        bool RestoreImmediate(BossKeyWindowSnapshot snapshot, out int error) => Restore(snapshot, out error);
        string Prepare(BossKeyBinding[] windows, bool hideTray, bool pauseMedia = true);
        bool RecoverEffects(out string warning);
        bool HasEffects { get; }
        // 窗口热切换后串行落盘，再处理音频与托盘。
        void Checkpoint() { }
        void SetRecoveryPolicy(bool retryOnStartup) { }
    }

    public sealed class BossKeyTargets
    {
        private readonly IBossKeyWindowActions _actions;
        private BossKeyBinding[] _bindings = Array.Empty<BossKeyBinding>();
        private BossKeyPreset[] _presets = Array.Empty<BossKeyPreset>();
        public BossKeyPreset[] Presets => _presets.Select(p => p with { TargetWindows = p.TargetWindows.ToArray() }).ToArray();
        public string SelectedPresetId { get; private set; } = "";
        private volatile List<BossKeyWindowSnapshot> _hidden = new();
        private BossKeyWindowSnapshot[] _hotkeyTargets = Array.Empty<BossKeyWindowSnapshot>();
        private Task _effects = Task.CompletedTask;
        private long _transition;
        private volatile string _effectsWarning = string.Empty;
        internal string EffectsWarning => _effectsWarning;
        public BossKeyBinding[] Bindings => _bindings.ToArray();
        public BossKeyOptions Options { get; private set; } = new();
        public bool HasHidden => _hidden.Count != 0 || (_effects.IsCompleted && _actions.HasEffects);
        public int HiddenCount => _hidden.Count;
        public BossKeyTargets(IBossKeyWindowActions actions) => _actions = actions;
        internal BossKeyWindowSnapshot[] RecoveryWindows => _hidden.ToArray();
        internal void LoadRecovery(BossKeyWindowSnapshot[] windows) => _hidden.AddRange(windows);
        internal void DrainEffects() => _effects.GetAwaiter().GetResult();
        internal void Checkpoint() { DrainEffects(); _actions.Checkpoint(); }

        // 仅消息泵更换快照集合。后台串行写账和静音，不在热键之间等待磁盘、COM 或托盘。
        internal bool ToggleImmediate(out int error, out string detail)
        {
            bool hide = !HasHidden;
            var pending = new List<BossKeyWindowSnapshot>();
            error = 0;
            if (hide)
            {
                foreach (BossKeyWindowSnapshot snapshot in _hotkeyTargets)
                {
                    if (_actions.HideImmediate(snapshot, out int failure)) pending.Add(snapshot);
                    else if (failure != 0) error = failure;
                }
                if (pending.Count == 0)
                {
                    if (error == 0) error = 1168;
                    detail = "没有可隐藏的已定位窗口。";
                    return false;
                }
            }
            else
            {
                foreach (var snapshot in _hidden)
                    if (!_actions.RestoreImmediate(snapshot, out int failure))
                    { pending.Add(snapshot); error = failure == 0 ? 1460 : failure; }
            }
            _hidden = pending;
            long version = System.Threading.Interlocked.Increment(ref _transition);
            BossKeyOptions options = Options;
            _effectsWarning = string.Empty;
            _effects = _effects.ContinueWith(_ =>
            {
                try
                {
                    string warning = string.Empty;
                    if (hide)
                    {
                        if (System.Threading.Interlocked.Read(ref _transition) != version) return;
                        _actions.Checkpoint();
                        if (System.Threading.Interlocked.Read(ref _transition) != version) return;
                        warning = _actions.Prepare(pending.Select(w => w.Window).DistinctBy(w => (w.ProcessId, w.ProcessStartTicks)).ToArray(), options.HideTray, options.PauseMedia);
                    }
                    else _actions.RecoverEffects(out warning);
                    _actions.Checkpoint();
                    if (System.Threading.Interlocked.Read(ref _transition) == version) _effectsWarning = warning;
                }
                catch (Exception ex) { _effectsWarning = $"后台保护操作未完成，请重试恢复（0x{ex.HResult:X8}）。"; }
            }, TaskScheduler.Default);
            detail = hide ? $"已请求隐藏 {pending.Count} 个窗口。" : pending.Count == 0 ? "已请求恢复窗口。" : $"仍有 {pending.Count} 个窗口待恢复。";
            return error == 0;
        }
        internal void SetRecoveryPolicy(bool retryOnStartup) => _actions.SetRecoveryPolicy(retryOnStartup);
        internal void LoadRecoveryOptions(BossKeyOptions options) => Options = options;
        internal void AdoptExitPolicy(bool restoreOnExit)
        {
            Options = Options with { RestoreOnExit = restoreOnExit };
            _actions.SetRecoveryPolicy(restoreOnExit); _actions.Checkpoint();
        }

        public void Configure(BossKeyBinding[] bindings, BossKeyOptions options)
            => Configure(bindings, options, _presets, SelectedPresetId);

        public void Configure(BossKeyBinding[] bindings, BossKeyOptions options, BossKeyPreset[] presets, string selectedPresetId)
        {
            DrainEffects();
            BossKeyPacket.ValidateBindings(bindings);
            ArgumentNullException.ThrowIfNull(options);
            new BossKeyPacket { Kind = "configure", Presets = presets, SelectedPresetId = selectedPresetId }.Validate();
            if (HasHidden) throw new InvalidOperationException("请先恢复本次隐藏，再修改绑定或保护设置。");
            _bindings = bindings.ToArray();
            _presets = presets.Select(p => p with { TargetWindows = p.TargetWindows.ToArray() }).ToArray();
            SelectedPresetId = selectedPresetId;
            Options = options;
            Refresh();
        }

        public static BossKeyBinding? Resolve(BossKeyBinding saved, IEnumerable<BossKeyBinding> windows, bool matchByProcessName = true)
        {
            BossKeyBinding[] candidates = windows.Where(w => string.Equals(w.ClassName, saved.ClassName, StringComparison.Ordinal)
                && (matchByProcessName
                    ? StringComparer.OrdinalIgnoreCase.Equals(w.ProcessName, saved.ProcessName)
                    : StringComparer.OrdinalIgnoreCase.Equals(w.ProcessPath, saved.ProcessPath))).ToArray();
            if (saved.ProcessPath.Length != 0 && candidates.Length != 0)
            {
                BossKeyBinding[] samePath = candidates.Where(w => StringComparer.OrdinalIgnoreCase.Equals(w.ProcessPath, saved.ProcessPath)).ToArray();
                if (samePath.Length != 0) candidates = samePath;
            }
            BossKeyBinding? exact = candidates.FirstOrDefault(w => w.Handle == saved.Handle
                && w.ProcessId == saved.ProcessId && w.ProcessStartTicks == saved.ProcessStartTicks);
            if (exact is not null) return exact with { Id = saved.Id };
            BossKeyBinding[] instance = candidates.Where(w => w.ProcessStartTicks == saved.ProcessStartTicks).ToArray();
            if (instance.Length != 0) candidates = instance;
            BossKeyBinding[] titled = candidates.Where(w => string.Equals(w.Title, saved.Title, StringComparison.Ordinal)).ToArray();
            if (titled.Length == 1) return titled[0] with { Id = saved.Id };
            return candidates.Length == 1 ? candidates[0] with { Id = saved.Id } : null;
        }

        public void Refresh()
        {
            if (HasHidden) return;
            Refresh(_actions.Enumerate());
        }

        internal void Refresh(BossKeyBinding[] windows)
        {
            if (!_effects.IsCompleted || HasHidden) return;
            var claimed = new HashSet<long>();
            _bindings = _bindings.Select(saved => {
                BossKeyBinding? found = Resolve(saved, windows.Where(w => !claimed.Contains(w.Handle)), Options.MatchByProcessName);
                if (found is null) return saved with { Handle = 0 };
                claimed.Add(found.Handle);
                return found;
            }).ToArray();
            var located = _bindings.Where(w => w.Handle != 0).ToList();
            if (Options.HideSelf && _actions.GetOwnWindow() is BossKeyBinding own) located.Add(own);
            var snapshots = new List<BossKeyWindowSnapshot>();
            foreach (BossKeyBinding window in located.DistinctBy(w => w.Handle))
                if (_actions.CaptureImmediate(window, out BossKeyWindowSnapshot? snapshot, out _) && snapshot is not null)
                    snapshots.Add(snapshot);
            _hotkeyTargets = snapshots.ToArray();
        }

        public bool Hide(out int error, out string detail)
        {
            error = 0;
            DrainEffects();
            if (HasHidden) { detail = "本次隐藏尚未恢复。"; return false; }
            Refresh();
            var windows = _bindings.Where(w => w.Handle != 0).ToList();
            BossKeyBinding? own = Options.HideSelf ? _actions.GetOwnWindow() : null;
            if (own is not null && windows.All(w => w.Handle != own.Handle)) windows.Add(own);
            if (windows.Count == 0) { error = 1168; detail = "没有已定位的绑定窗口，请先绑定或启动目标程序。"; return false; }
            int missing = _bindings.Count(w => w.Handle == 0);
            foreach (BossKeyBinding window in windows)
            {
                if (_actions.Capture(window, out BossKeyWindowSnapshot? saved, out int captureError) && saved is not null)
                    _hidden.Add(saved);
                else if (captureError != 0) error = captureError;
            }
            if (_hidden.Count == 0) { detail = "未能取得窗口原状态，没有隐藏任何窗口。"; return false; }
            // 写前记账失败会中止本轮，尚未暂停、静音或隐藏任何目标。
            try { _actions.Checkpoint(); }
            catch { _hidden.Clear(); throw; } // 尚未发出任何副作用，不让退出 finally 操作这批未隐藏窗口。
            // 同进程只暂停/采样静音一次，防止第二扇窗把本次静音误记成原静音。
            string warning = _actions.Prepare(_hidden.Select(s => s.Window).DistinctBy(w => (w.ProcessId, w.ProcessStartTicks)).ToArray(), Options.HideTray, Options.PauseMedia);
            int confirmed = 0;
            foreach (BossKeyWindowSnapshot saved in _hidden)
            {
                if (_actions.Hide(saved, out int hideError)) confirmed++;
                else if (hideError != 0) error = hideError;
            }
            // 请求超时也保留快照：窗口可能稍后才响应，不能据此丢掉恢复入口。
            detail = $"已确认隐藏 {confirmed}/{windows.Count} 个窗口；本次待恢复 {_hidden.Count} 个。"
                + (missing == 0 ? "" : $"另有 {missing} 个绑定未定位。") + warning;
            return error == 0 && missing == 0 && confirmed == windows.Count;
        }

        public bool Restore(out int error, out string detail)
        {
            error = 0;
            DrainEffects();
            _effectsWarning = string.Empty;
            bool effects = _actions.RecoverEffects(out string warning);
            foreach (BossKeyWindowSnapshot saved in _hidden.ToArray())
            {
                if (_actions.Restore(saved, out int restoreError)) _hidden.Remove(saved);
                else if (restoreError != 0) error = restoreError;
                _actions.Checkpoint();
            }
            _actions.Checkpoint();
            detail = HasHidden ? $"仍有 {_hidden.Count} 个窗口或媒体/托盘记录待恢复，可重试。" : "本次隐藏已恢复。";
            detail += warning;
            return effects && !HasHidden && error == 0;
        }
    }

    // 迟到录制回执必须仍属于同一次导航；离开再返回也不能继承旧录制。
    public sealed class BossKeyRecordingGuard
    {
        public long Generation { get; private set; }
        public bool Visible { get; private set; }
        public void Navigate(bool visible) { Generation = unchecked(Generation + 1); Visible = visible; }
        public bool CanComplete(long generation) => Visible && Generation == generation;
    }

    public static class BossKeyStartup
    {
        // 同时等连接与进程退出，不把早退、身份拒绝拖到握手超时后才报。
        public static async Task AwaitConnectionAsync(Task connection, Task<int> exited)
        {
            Task first = await Task.WhenAny(connection, exited).ConfigureAwait(false);
            if (first == exited) throw new BossKeyAgentExitException(await exited.ConfigureAwait(false));
            await connection.ConfigureAwait(false);
        }
    }

    public sealed class BossKeySession
    {
        private readonly IBossKeyPlatform _platform;
        private int _registration = 1;
        private int _error;
        private string _detail = "尚未注册热键。";
        private bool _ok = true;
        private bool _resumeRegistered;
        private bool _closeRestoreAttempted;
        public BossKeyChord Chord { get; private set; } = BossKeyChord.Default;
        public bool Registered { get; private set; }
        public bool Suspended { get; private set; }

        public BossKeySession(IBossKeyPlatform platform) => _platform = platform;

        private BossKeyTargets? Targets => (_platform as IBossKeyTargetPlatform)?.Targets;
        public bool HasHidden => Targets?.HasHidden ?? !_platform.IsVisible;
        public BossKeyPacket Status(int id) => new() {
            Id = id, Kind = "status", Modifiers = Chord.Modifiers, Key = Chord.Key,
            Registered = Registered, Suspended = Suspended, Hidden = HasHidden,
            HiddenCount = Targets?.HiddenCount ?? (HasHidden ? 1 : 0),
            Bindings = Targets?.Bindings ?? Array.Empty<BossKeyBinding>(), Options = Targets?.Options ?? new(),
            Presets = Targets?.Presets ?? Array.Empty<BossKeyPreset>(), SelectedPresetId = Targets?.SelectedPresetId ?? "",
            Ok = _ok, Error = _error, Detail = Targets?.EffectsWarning is { Length: > 0 } warning ? warning : _detail.Length <= 512 ? _detail : _detail[..512]
        };

        public void Configure(BossKeyBinding[] bindings, BossKeyOptions options, BossKeyPreset[]? presets = null, string? selectedPresetId = null)
        {
            try
            {
                if (Targets is null) throw new InvalidOperationException("当前执行平台不支持绑定窗口。");
                Targets.Configure(bindings, options, presets ?? Array.Empty<BossKeyPreset>(), selectedPresetId ?? "");
                Result(true, 0, $"已应用 {bindings.Length} 个绑定窗口及保护设置。");
            }
            catch (InvalidOperationException error) { Result(false, 170, error.Message); }
        }
        public void Refresh() => Targets?.Refresh();
        public BossKeyBinding[] Enumerate() => (_platform as IBossKeyTargetPlatform)?.Enumerate() ?? Array.Empty<BossKeyBinding>();
        public BossKeyBinding[] Foreground()
        {
            BossKeyBinding? window = (_platform as IBossKeyTargetPlatform)?.GetForeground();
            Result(window is not null, window is null ? 1168 : 0,
                window is null ? "当前前台窗口不可绑定，请切换到其他程序后重试。" : "已取得当前前台窗口。");
            return window is null ? Array.Empty<BossKeyBinding>() : new[] { window };
        }

        private void Result(bool ok, int error, string detail)
        {
            _ok = ok; _error = error; _detail = detail;
        }

        public void Apply(BossKeyChord chord)
        {
            if (!chord.IsValid) { Result(false, 87, "热键无效。F12为系统保留键；单键只允许功能键。"); return; }
            if (Registered && chord == Chord) { Result(true, 0, "热键已注册。 "); return; }
            int next = _registration == 1 ? 2 : 1;
            if (!_platform.Register(next, chord, out int error))
            {
                Result(false, error, "热键注册失败，可能被占用；原热键未改变。");
                return;
            }
            // 先拿到新键，再放旧键；失败回滚新键，绝不把断开的注册报成成功。
            if (Registered && !_platform.Unregister(_registration, out error))
            {
                if (!_platform.Unregister(next, out int rollbackError))
                    throw new InvalidOperationException($"释放热键失败（{error}），回滚也失败（{rollbackError}），退出清理。");
                Result(false, error, "释放旧热键失败，已撤回新注册。");
                return;
            }
            _registration = next; Chord = chord; Registered = true; Suspended = false;
            Result(true, 0, "热键已注册；按一次藏好，再按一次回来。");
        }

        public void Suspend()
        {
            if (Suspended) { Result(true, 0, "热键已经暂停。"); return; }
            bool wasRegistered = Registered;
            if (Registered && !_platform.Unregister(_registration, out int error))
            { Result(false, error, "无法暂停热键，未进入录制。"); return; }
            _resumeRegistered = wasRegistered;
            Registered = false; Suspended = true;
            Result(true, 0, "录制期间热键已暂停；取消或离页时恢复。");
        }

        public void Resume()
        {
            if (!Suspended) { Result(true, 0, Registered ? "热键保持注册。" : "此前未注册，仍未布防。"); return; }
            if (!_resumeRegistered)
            {
                Suspended = false;
                Result(true, 0, "录制已结束；此前未注册，仍未布防。");
                return;
            }
            Apply(Chord);
        }

        public void Toggle(int id)
        {
            if (!Registered || Suspended || id != _registration) return;
            if (Targets is { } targets)
            {
                bool ok = targets.ToggleImmediate(out int error, out string detail);
                Result(ok, error, detail);
                return;
            }
            ToggleAll();
        }

        public void ToggleAll()
        {
            bool ok;
            int error;
            string detail;
            if (HasHidden) ok = _platform.Restore(out error, out detail);
            else ok = _platform.Hide(out error, out detail);
            Result(ok, error, detail);
        }

        internal void AdoptExitPolicy(bool restoreOnExit) => Targets?.AdoptExitPolicy(restoreOnExit);
        public void Restore()
        {
            Targets?.SetRecoveryPolicy(true); // 显式恢复失败必须在重启后继续重试，独立于退出保护开关。
            bool ok = _platform.Restore(out int error, out string detail);
            Result(ok, error, detail);
        }

        public void RestoreForExit()
        {
            if (Targets?.Options.RestoreOnExit != false) Restore();
        }

        public void Close(bool forceRestore = true)
        {
            try
            {
                if (forceRestore || Targets?.Options.RestoreOnExit != false)
                {
                    _closeRestoreAttempted = true;
                    Restore();
                }
                else if (!_closeRestoreAttempted)
                {
                    // stop 已尝试恢复时，后续 finally 不能把失败重试降级为有意跳过。
                    Targets?.SetRecoveryPolicy(false); // 有意跳过恢复与恢复失败分开落盘。
                    Result(true, 0, "退出自动恢复已关闭；显式恢复仍可用。");
                }
            }
            finally
            {
                try { Targets?.Checkpoint(); }
                finally
                {
                    if (Registered && !_platform.Unregister(_registration, out int error))
                        Result(false, error, "窗口已请求恢复，但热键释放失败，进程将退出。");
                    else { Registered = false; Suspended = false; }
                }
            }
        }
    }
}
