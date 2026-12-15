#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
        bool IsRestoreConfirmed(BossKeyWindowSnapshot snapshot);
        string Prepare(BossKeyBinding[] windows, bool hideTray, bool pauseMedia = true);
        bool RecoverEffects(out string warning);
        bool HasEffects { get; }
        // 先落恢复意图，再执行窗口、音频和托盘动作。
        void Checkpoint() { }
        void SetRecoveryPolicy(bool retryOnStartup) { }
    }

    public sealed class BossKeyTargets
    {
        private readonly IBossKeyWindowActions _actions;
        private BossKeyBinding[] _bindings = Array.Empty<BossKeyBinding>();
        private BossKeyBinding[] _lastLocated = Array.Empty<BossKeyBinding>();
        private BossKeyPreset[] _presets = Array.Empty<BossKeyPreset>();
        public BossKeyPreset[] Presets => _presets.Select(p => p with { TargetWindows = p.TargetWindows.ToArray() }).ToArray();
        public string SelectedPresetId { get; private set; } = "";
        private volatile List<BossKeyWindowSnapshot> _hidden = new();
        private BossKeyBinding[] _hotkeyTargets = Array.Empty<BossKeyBinding>();
        private readonly object _transitionGate = new();
        private Task _effects = Task.CompletedTask;
        private long _transition;
        private bool _intentPending, _restorePosted;
        private volatile bool _retryRequired;
        internal sealed record TransitionResult(int Error, string Detail);
        internal volatile TransitionResult? LastTransition;
        public BossKeyBinding[] Bindings => _bindings.ToArray();
        public BossKeyOptions Options { get; private set; } = new();
        public bool HasHidden => _hidden.Count != 0 || (_effects.IsCompleted && _actions.HasEffects);
        public int HiddenCount => _hidden.Count;
        public BossKeyTargets(IBossKeyWindowActions actions) => _actions = actions;
        internal BossKeyWindowSnapshot[] RecoveryWindows => _hidden.ToArray();
        internal void LoadRecovery(BossKeyWindowSnapshot[] windows) => _hidden.AddRange(windows);
        internal bool EffectsCompleted => _effects.IsCompleted;
        internal void DrainEffects() => _effects.GetAwaiter().GetResult();
        internal void Checkpoint() { DrainEffects(); _actions.Checkpoint(); }

        // 只在短临界区内换批次及投递窗口操作。磁盘、确认等待、音频和托盘串行放在后台。
        internal void ToggleImmediate()
        {
            lock (_transitionGate)
            {
                int error = 0;
                bool hide = !HasHidden || _restorePosted;
                bool reuse = false;
                if (hide)
                {
                    if (_restorePosted && _hidden.Any(s => !_actions.IsRestoreConfirmed(s))) return;
                    var fresh = new List<BossKeyWindowSnapshot>();
                    foreach (var target in _hotkeyTargets)
                    {
                        if (_actions.CaptureImmediate(target, out var snapshot, out int failure) && snapshot is not null)
                            fresh.Add(snapshot);
                        else if (failure != 0) error = failure;
                    }
                    if (fresh.Count == 0)
                    {
                        LastTransition = new(error == 0 ? 1168 : error, "没有可隐藏的已定位窗口。");
                        return;
                    }
                    // 连按时仅当上笔账仍在且整批身份、位置、前台状态均未变，才直接复用。
                    reuse = _restorePosted && fresh.SequenceEqual(_hidden);
                    _restorePosted = false;
                    _intentPending = !reuse;
                    _hidden = fresh;
                    if (reuse) PostHide(ref error);
                    LastTransition = new(997, $"已请求隐藏 {fresh.Count} 个窗口，正在确认保护记录。");
                }
                else
                {
                    if (_intentPending)
                    {
                        // 写前阶段又按了一次，撤回尚未投递的隐藏，后续任务清理意图记录。
                        _intentPending = false;
                        _hidden = new();
                    }
                    _retryRequired = true;
                    foreach (var snapshot in _hidden)
                        if (!_actions.RestoreImmediate(snapshot, out int failure)) error = failure == 0 ? 1460 : failure;
                    _restorePosted = error == 0 && _hidden.Count > 0;
                    LastTransition = new(997, $"已请求恢复，正在确认 {_hidden.Count} 个窗口。");
                }
                long version = Interlocked.Increment(ref _transition);
                _effects = _effects.ContinueWith(_ => CompleteTransition(version, hide, reuse, error), TaskScheduler.Default);
            }
        }

        private void PostHide(ref int error)
        {
            var posted = new List<BossKeyWindowSnapshot>();
            foreach (var snapshot in _hidden)
                if (_actions.HideImmediate(snapshot, out int failure)) posted.Add(snapshot);
                else if (failure != 0) error = failure;
            _hidden = posted;
            _intentPending = false;
            if (posted.Count == 0 && error == 0) error = 1168;
        }

        private void CompleteTransition(long version, bool hide, bool reuse, int error)
        {
            if (Interlocked.Read(ref _transition) != version) return;
            try
            {
                _actions.SetRecoveryPolicy(true);
                string warning = "";
                if (hide)
                {
                    if (!reuse) _actions.Checkpoint();
                    BossKeyBinding[] targets;
                    lock (_transitionGate)
                    {
                        if (_transition != version) return;
                        if (!reuse) PostHide(ref error);
                        _retryRequired = false;
                        targets = _hidden.Select(s => s.Window).DistinctBy(w => (w.ProcessId, w.ProcessStartTicks)).ToArray();
                    }
                    if (!reuse && _actions.HasEffects) _actions.RecoverEffects(out warning);
                    if (targets.Length > 0 && !_actions.HasEffects && Interlocked.Read(ref _transition) == version)
                        warning += _actions.Prepare(targets, Options.HideTray, Options.PauseMedia);
                }
                else
                {
                    if (!_actions.RecoverEffects(out warning) && error == 0) error = 31;
                    if (!ConfirmRestored(version)) return;
                }
                if (Interlocked.Read(ref _transition) != version) return;
                _actions.Checkpoint();
                lock (_transitionGate)
                {
                    if (_transition != version) return;
                    if (!hide && _retryRequired && error == 0) error = 1460;
                    string result = hide ? $"已请求隐藏 {HiddenCount} 个窗口。"
                        : _retryRequired ? $"仍有 {HiddenCount} 个窗口或保护记录待恢复，请重试。" : "本次隐藏已恢复。";
                    LastTransition = new(error, result + warning);
                }
            }
            catch (Exception ex)
            {
                // 首笔写账失败时尚未隐藏，之后出错则尽量回滚，不能丢弃未确认记录。
                lock (_transitionGate)
                {
                    if (_transition != version) return;
                    if (_intentPending) { _hidden = new(); _intentPending = false; }
                    else if (hide)
                        foreach (var saved in _hidden)
                            try { _actions.RestoreImmediate(saved, out _); } catch { /* 交给可见性核对。 */ }
                    _retryRequired = true;
                }
                try { _actions.RecoverEffects(out _); } catch { /* 有副作用时保留恢复入口。 */ }
                try { if (ConfirmRestored(version)) _actions.Checkpoint(); } catch { /* 原账保留。 */ }
                lock (_transitionGate)
                    if (_transition == version)
                        LastTransition = new(31, $"后台保护操作失败（0x{ex.HResult:X8}）。" + (_retryRequired ? "仍有记录待恢复，请重试。" : "没有待恢复窗口。"));
            }
        }

        // 整批共用 500 毫秒确认预算，不为每个未响应窗口重复等待。
        private bool ConfirmRestored(long version)
        {
            var pending = new List<BossKeyWindowSnapshot>(_hidden);
            long deadline = Environment.TickCount64 + 500;
            while (true)
            {
                if (Interlocked.Read(ref _transition) != version) return false;
                pending.RemoveAll(_actions.IsRestoreConfirmed);
                if (pending.Count == 0 || Environment.TickCount64 >= deadline) break;
                Thread.Sleep(25);
            }
            lock (_transitionGate)
            {
                if (_transition != version) return false;
                _hidden = pending;
                _restorePosted = false;
                _retryRequired = pending.Count != 0 || _actions.HasEffects;
                return true;
            }
        }

        internal bool RetryRequired => _retryRequired;
        internal void SetRecoveryPolicy(bool retryOnStartup) => _actions.SetRecoveryPolicy(retryOnStartup || _retryRequired);
        internal void LoadRecoveryOptions(BossKeyOptions options, bool retryOnStartup = false)
        {
            Options = options;
            _retryRequired = retryOnStartup;
        }
        internal void AdoptExitPolicy(bool restoreOnExit)
        {
            Options = Options with { RestoreOnExit = restoreOnExit };
            SetRecoveryPolicy(restoreOnExit); _actions.Checkpoint();
        }

        public void Configure(BossKeyBinding[] bindings, BossKeyOptions options)
            => Configure(bindings, options, _presets, SelectedPresetId);

        public void Configure(BossKeyBinding[] bindings, BossKeyOptions options, BossKeyPreset[] presets, string selectedPresetId)
        {
            DrainEffects();
            ArgumentNullException.ThrowIfNull(options);
            BossKeyWire.ValidateConfiguration(bindings, options, presets, selectedPresetId, BossKeyChord.Default);
            if (HasHidden) throw new InvalidOperationException("请先恢复本次隐藏，再修改绑定或保护设置。");
            _lastLocated = bindings.ToArray();
            _presets = presets.Select(p => p with { TargetWindows = p.TargetWindows.ToArray() }).ToArray();
            SelectedPresetId = selectedPresetId;
            Options = options;
            Refresh();
        }

        public static BossKeyBinding? Resolve(BossKeyBinding saved, IEnumerable<BossKeyBinding> windows, bool matchByProcessName = true)
        {
            if (saved.NeedsReselection) return null;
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

        // 先全量认领精确身份，再尝试唯一回退。竞争同一窗口的旧绑定不能在取消勾选后接管它。
        public static BossKeyBinding[] ResolveAll(BossKeyBinding[] saved, BossKeyBinding[] windows, bool matchByProcessName)
        {
            var located = saved.Select(b => b with { Handle = 0 }).ToArray();
            var claimed = new HashSet<long>();
            var live = windows.Where(w => w.Handle != 0).DistinctBy(w => w.Handle).ToArray();
            for (int i = 0; i < saved.Length; i++)
            {
                var original = saved[i];
                var exact = live.FirstOrDefault(w => w.Handle == original.Handle && w.ProcessId == original.ProcessId
                    && w.ProcessStartTicks == original.ProcessStartTicks && w.ClassName == original.ClassName
                    && StringComparer.OrdinalIgnoreCase.Equals(w.ProcessPath, original.ProcessPath));
                if (exact is null || original.NeedsReselection) continue;
                located[i] = claimed.Add(exact.Handle) ? exact with { Id = original.Id } : located[i] with { NeedsReselection = true };
            }
            var remaining = live.Where(w => !claimed.Contains(w.Handle)).ToArray();
            var proposals = new Dictionary<long, int>();
            for (int i = 0; i < saved.Length; i++)
            {
                if (located[i].Handle != 0 || located[i].NeedsReselection) continue;
                var found = Resolve(saved[i], remaining, matchByProcessName);
                if (found is null)
                {
                    if (live.Any(w => w.ClassName == saved[i].ClassName && (matchByProcessName
                        ? StringComparer.OrdinalIgnoreCase.Equals(w.ProcessName, saved[i].ProcessName)
                        : StringComparer.OrdinalIgnoreCase.Equals(w.ProcessPath, saved[i].ProcessPath))))
                        located[i] = located[i] with { NeedsReselection = true };
                    continue;
                }
                if (proposals.TryAdd(found.Handle, i)) located[i] = found;
                else
                {
                    int other = proposals[found.Handle];
                    located[other] = saved[other] with { Handle = 0, NeedsReselection = true };
                    located[i] = located[i] with { NeedsReselection = true };
                }
            }
            return located;
        }

        public void Refresh()
        {
            if (HasHidden) return;
            Refresh(_actions.Enumerate());
        }

        internal void Refresh(BossKeyBinding[] windows)
        {
            if (!_effects.IsCompleted || HasHidden) return;
            // 暂时离线只改变显示状态，保留最后一次成功定位的身份供下一轮精确匹配。
            _bindings = ResolveAll(_lastLocated, windows, Options.MatchByProcessName);
            for (int i = 0; i < _bindings.Length; i++)
                if (_bindings[i].Handle != 0) _lastLocated[i] = _bindings[i];
            var located = _bindings.Where(w => w.Handle != 0).ToList();
            if (Options.HideSelf && _actions.GetOwnWindow() is BossKeyBinding own) located.Add(own);
            _hotkeyTargets = located.DistinctBy(w => w.Handle).ToArray();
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
            _actions.SetRecoveryPolicy(true);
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
            _retryRequired = true;
            _actions.SetRecoveryPolicy(true);
            bool effects = _actions.RecoverEffects(out string warning);
            foreach (BossKeyWindowSnapshot saved in _hidden.ToArray())
            {
                if (_actions.Restore(saved, out int restoreError)) _hidden.Remove(saved);
                else if (restoreError != 0) error = restoreError;
                _actions.Checkpoint();
            }
            _actions.Checkpoint();
            _retryRequired = HasHidden;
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
        private bool _lastWasHotkey;
        private BossKeyPacket? _pendingHello;
        public BossKeyChord Chord { get; private set; } = BossKeyChord.Default;
        public bool Registered { get; private set; }
        public bool Suspended { get; private set; }

        public BossKeySession(IBossKeyPlatform platform) => _platform = platform;

        private BossKeyTargets? Targets => (_platform as IBossKeyTargetPlatform)?.Targets;
        public bool HasHidden => Targets?.HasHidden ?? !_platform.IsVisible;
        public BossKeyPacket Status(int id)
        {
            var transition = _lastWasHotkey ? Targets?.LastTransition : null;
            string detail = transition?.Detail ?? _detail;
            return new BossKeyPacket {
                Id = id, Kind = "status", Modifiers = Chord.Modifiers, Key = Chord.Key,
                Registered = Registered, Suspended = Suspended, Hidden = HasHidden,
                HiddenCount = Targets?.HiddenCount ?? (HasHidden ? 1 : 0),
                Bindings = Targets?.Bindings ?? Array.Empty<BossKeyBinding>(), Options = Targets?.Options ?? new(),
                Ok = transition is null ? _ok : transition.Error == 0, Error = transition?.Error ?? _error,
                Detail = detail.Length <= 512 ? detail : detail[..512]
            };
        }

        // 只暂存握手配置。恢复旧账前不覆盖其选项，普通 configure 被拒绝后不延迟生效。
        internal void DeferHello(BossKeyPacket request)
        {
            _pendingHello = request;
            Targets?.AdoptExitPolicy(request.Options.RestoreOnExit);
            if (Registered) Result(false, 170, "有上次未恢复的记录，恢复后将应用绑定和保护设置。");
        }

        internal void ApplyPendingHello()
        {
            if (_pendingHello is not { } request || HasHidden || Targets is not { } targets || !targets.EffectsCompleted) return;
            targets.Configure(request.Bindings, request.Options, request.Presets, request.SelectedPresetId);
            _pendingHello = null;
        }

        public void Configure(BossKeyBinding[] bindings, BossKeyOptions options, BossKeyPreset[]? presets = null, string? selectedPresetId = null)
        {
            try
            {
                if (Targets is null) throw new InvalidOperationException("当前执行平台不支持绑定窗口。");
                Targets.Configure(bindings, options, presets ?? Array.Empty<BossKeyPreset>(), selectedPresetId ?? "");
                _pendingHello = null;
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
            _lastWasHotkey = false;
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
                targets.ToggleImmediate();
                _lastWasHotkey = true;
                return;
            }
            ToggleAll();
        }

        public void ToggleAll()
        {
            bool ok;
            int error;
            string detail;
            Targets?.DrainEffects();
            if (HasHidden) { Restore(); return; }
            ok = _platform.Hide(out error, out detail);
            Result(ok, error, detail);
        }

        public void Restore()
        {
            Targets?.DrainEffects();
            Targets?.SetRecoveryPolicy(true); // 显式恢复失败必须在重启后继续重试，独立于退出保护开关。
            bool ok = _platform.Restore(out int error, out string detail);
            if (ok) ApplyPendingHello();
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
                Targets?.DrainEffects();
                if (forceRestore || Targets?.Options.RestoreOnExit != false) Restore();
                else if (Targets?.RetryRequired != true)
                {
                    // 显式恢复或 stop 失败留有旧账时，finally 不能把失败降级为有意跳过。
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
