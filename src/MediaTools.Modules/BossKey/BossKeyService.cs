using System;
using System.Collections.Generic;
using System.Globalization;
using MediaTools.Core.Logging;
using MediaTools.Core.Settings;

namespace MediaTools.Modules.BossKey
{
    /// <summary>
    /// 老板键的服务层。从旧仓库的 UI\MainWindow.Session.cs 里抽出来，
    /// 不再持有任何控件引用：宿主只要把窗口句柄交给它，并在
    /// SourceInitialized / Closing / SessionEnding 三个时机回调即可。
    /// </summary>
    public class BossKeyService
    {
        private const string ModuleName = "BossKey";
        public const int HotkeyId = 0xB055;

        private readonly object _sync = new object();
        private BossKeyState _state;
        private IntPtr _ownHandle;
        private bool _registered;

        /// <summary>状态变化（绑定列表、隐藏数量）时通知 UI 刷新。</summary>
        public event Action Changed;
        /// <summary>需要提示用户的一句话（如快捷键被占用）。</summary>
        public event Action<string> Notify;

        public BossKeyService()
        {
            _state = new BossKeyState();
        }

        public BossKeyState State
        {
            get { return _state; }
        }

        public int HiddenCount
        {
            get { return _state.LastHiddenWindows == null ? 0 : _state.LastHiddenWindows.Count; }
        }

        public int BoundCount
        {
            get { return _state.BoundWindows == null ? 0 : _state.BoundWindows.Count; }
        }

        #region 持久化

        public void Load(AppSettings settings)
        {
            lock (_sync)
            {
                BossKeyState loaded = SettingsStore.FromJson<BossKeyState>(settings.BossKeyRaw);
                _state = loaded ?? new BossKeyState();
                if (_state.Hotkey == null) _state.Hotkey = new HotkeySettings();
                if (_state.BoundWindows == null) _state.BoundWindows = new List<WindowRecord>();
                if (_state.LastHiddenWindows == null) _state.LastHiddenWindows = new List<WindowRecord>();
            }
        }

        public void Save(AppSettings settings)
        {
            lock (_sync)
            {
                settings.BossKeyRaw = SettingsStore.ToJson(_state);
            }
        }

        #endregion

        #region 快捷键

        public bool RegisterHotkey(IntPtr hwnd)
        {
            _ownHandle = hwnd;
            UnregisterHotkey();
            try
            {
                uint modifiers = _state.Hotkey.Modifiers | Win32.MOD_NOREPEAT;
                _registered = Win32.RegisterHotKey(hwnd, HotkeyId, modifiers, _state.Hotkey.Key);
                if (!_registered)
                {
                    // 某些系统不接受 MOD_NOREPEAT，去掉再试一次
                    _registered = Win32.RegisterHotKey(hwnd, HotkeyId, _state.Hotkey.Modifiers, _state.Hotkey.Key);
                }
                if (!_registered)
                {
                    AppLog.Warn(ModuleName, "全局快捷键注册失败，可能已被其他程序占用。");
                    if (Notify != null) Notify("快捷键注册失败，可能已被其他程序占用。");
                }
                return _registered;
            }
            catch (Exception ex)
            {
                AppLog.Error(ModuleName, "注册快捷键异常。", ex);
                return false;
            }
        }

        public void UnregisterHotkey()
        {
            try
            {
                if (_registered && _ownHandle != IntPtr.Zero)
                {
                    Win32.UnregisterHotKey(_ownHandle, HotkeyId);
                }
            }
            catch
            {
            }
            _registered = false;
        }

        public void SetHotkey(uint modifiers, uint key, string display, IntPtr hwnd)
        {
            lock (_sync)
            {
                _state.Hotkey.Modifiers = modifiers;
                _state.Hotkey.Key = key;
                _state.Hotkey.Display = display;
            }
            RegisterHotkey(hwnd);
            RaiseChanged();
        }

        /// <summary>宿主在 WndProc 里收到 WM_HOTKEY 时调用。</summary>
        public void HandleHotkey()
        {
            lock (_sync)
            {
                if (HiddenCount > 0) RestoreLastHidden();
                else HideBoundWindows();
            }
        }

        #endregion

        #region 绑定

        public List<WindowSnapshot> GetTopLevelWindows()
        {
            try
            {
                return Win32.GetTopLevelWindows(_ownHandle);
            }
            catch (Exception ex)
            {
                AppLog.Error(ModuleName, "枚举窗口失败。", ex);
                return new List<WindowSnapshot>();
            }
        }

        public bool BindSnapshot(WindowSnapshot snapshot)
        {
            if (snapshot == null || snapshot.Hwnd == IntPtr.Zero) return false;
            lock (_sync)
            {
                foreach (WindowRecord existing in _state.BoundWindows)
                {
                    if (existing.ProcessId == snapshot.ProcessId &&
                        existing.Title == snapshot.Title &&
                        existing.ClassName == snapshot.ClassName)
                    {
                        return false;
                    }
                }

                WindowRecord record = new WindowRecord();
                record.Hwnd = snapshot.Hwnd.ToInt64();
                record.Title = snapshot.Title;
                record.ProcessName = snapshot.ProcessName;
                record.ProcessId = snapshot.ProcessId;
                record.ClassName = snapshot.ClassName;
                record.ProcessPath = snapshot.ProcessPath;
                record.BoundAtLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                // 刚绑定的窗口此刻一定存在，直接记为「已匹配」，
                // 免得僵尸判定拿不到时间基准
                record.LastMatchedLocal = record.BoundAtLocal;
                try
                {
                    record.ProcessStartTimeUtcTicks =
                        System.Diagnostics.Process.GetProcessById(snapshot.ProcessId).StartTime.ToUniversalTime().Ticks;
                }
                catch
                {
                    record.ProcessStartTimeUtcTicks = 0;
                }
                _state.BoundWindows.Add(record);
            }
            RaiseChanged();
            return true;
        }

        public bool BindForegroundWindow()
        {
            IntPtr foreground = Win32.GetForegroundWindow();
            if (foreground == IntPtr.Zero || foreground == _ownHandle) return false;
            return BindSnapshot(Win32.GetWindowSnapshot(foreground));
        }

        /// <summary>连续这么久都没能按规则认领回来的绑定，视为僵尸并移除。</summary>
        public const int RuleZombieDays = 30;

        /// <summary>
        /// 按进程规则重新认领所有绑定窗口。
        ///
        /// 背景：Hwnd 是「本次会话的快捷方式」，进程一重启就变，所以配置里存的
        /// Hwnd 隔天基本全部失效。真正的身份是「进程名 + 类名 + 进程路径」三元组，
        /// 它跨重启稳定。这里把每条记录按三元组认回来，拿到新 Hwnd 写回。
        /// 认不回来的（进程还没启动）保留等下一轮，
        /// 连续 RuleZombieDays 天认不回来的按僵尸清理。
        ///
        /// 返回是否有变化，调用方据此决定是否落盘 + 刷新界面。
        /// </summary>
        public void RebindByRule(string reason, out int rebound, out int dropped)
        {
            rebound = 0;
            dropped = 0;

            lock (_sync)
            {
                if (_state.BoundWindows == null || _state.BoundWindows.Count == 0)
                {
                    return;
                }

                int already = 0;
                int pending = 0;
                List<WindowRecord> zombies = new List<WindowRecord>();
                string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                foreach (WindowRecord record in _state.BoundWindows)
                {
                    if (record == null)
                    {
                        continue;
                    }

                    // 1) 存的 Hwnd 还活着，且确实是同一个窗口 —— 不用动
                    if (record.Hwnd != 0 && Win32.IsWindow(new IntPtr(record.Hwnd)))
                    {
                        WindowSnapshot current = Win32.GetWindowSnapshot(new IntPtr(record.Hwnd), false);
                        if (Win32.IsLikelySameWindow(record, current))
                        {
                            record.LastMatchedLocal = stamp;
                            record.RuleMissCount = 0;
                            already++;
                            continue;
                        }
                    }

                    // 2) 按三元组重新认领
                    if (record.HasUsableRule)
                    {
                        WindowSnapshot match = Win32.FindWindowByRule(record, _ownHandle);
                        if (match != null)
                        {
                            long oldHwnd = record.Hwnd;
                            Win32.UpdateRecordFromSnapshot(record, match);
                            record.LastMatchedLocal = stamp;
                            record.RuleMissCount = 0;
                            rebound++;
                            AppLog.Info(ModuleName, "按规则重新绑定窗口。OldHwnd=" + WindowRecord.FormatHandle(oldHwnd)
                                + ", NewHwnd=" + record.HandleText
                                + ", Rule=" + record.RuleKey
                                + ", Title=" + record.Title);
                            continue;
                        }
                    }

                    // 3) 认不回来：进程多半还没启动，先留着
                    record.RuleMissCount++;
                    pending++;
                    if (IsZombieRecord(record))
                    {
                        zombies.Add(record);
                    }
                }

                foreach (WindowRecord zombie in zombies)
                {
                    _state.BoundWindows.Remove(zombie);
                    dropped++;
                    AppLog.Warn(ModuleName, "移除僵尸绑定。Rule=" + zombie.RuleKey
                        + ", Title=" + zombie.Title
                        + ", MissCount=" + zombie.RuleMissCount);
                }

                if (rebound > 0 || dropped > 0 || pending > 0)
                {
                    AppLog.Info(ModuleName, "规则重绑完成。Reason=" + reason
                        + ", Valid=" + already
                        + ", Rebound=" + rebound
                        + ", Pending=" + pending
                        + ", Dropped=" + dropped);
                }
            }

            if (rebound > 0 || dropped > 0)
            {
                RaiseChanged();
            }
        }

        public static bool IsZombieRecord(WindowRecord record)
        {
            // 以「上次成功匹配」为准；从没匹配成功过的退回「绑定时间」
            string anchor = string.IsNullOrEmpty(record.LastMatchedLocal)
                ? record.BoundAtLocal
                : record.LastMatchedLocal;
            if (string.IsNullOrEmpty(anchor))
            {
                return false;
            }

            DateTime parsed;
            if (!DateTime.TryParse(anchor, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                return false;
            }

            return (DateTime.Now - parsed).TotalDays >= RuleZombieDays;
        }

        /// <summary>是否还有没认领回来的绑定记录（决定定时器要不要真跑）。</summary>
        public bool HasPendingBoundRecord()
        {
            lock (_sync)
            {
                if (_state.BoundWindows == null)
                {
                    return false;
                }
                foreach (WindowRecord record in _state.BoundWindows)
                {
                    if (record == null)
                    {
                        continue;
                    }
                    if (record.Hwnd == 0 || !Win32.IsWindow(new IntPtr(record.Hwnd)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public void RemoveBound(WindowRecord record)
        {
            if (record == null) return;
            lock (_sync)
            {
                _state.BoundWindows.RemoveAll(delegate(WindowRecord item)
                {
                    return item.ProcessId == record.ProcessId && item.Title == record.Title;
                });
            }
            RaiseChanged();
        }

        #endregion

        #region 隐藏 / 恢复

        private void HideBoundWindows()
        {
            List<WindowRecord> hidden = new List<WindowRecord>();
            foreach (WindowRecord record in _state.BoundWindows)
            {
                IntPtr hwnd = ResolveHandle(record);
                if (hwnd == IntPtr.Zero)
                {
                    AppLog.Warn(ModuleName, "绑定窗口未找到，跳过：" + record.Title);
                    continue;
                }

                record.HasPreHideState = true;
                record.WasVisibleBeforeHide = Win32.IsWindowVisible(hwnd);
                record.WasMinimizedBeforeHide = Win32.IsIconic(hwnd);
                record.WasForegroundBeforeHide = Win32.GetForegroundWindow() == hwnd;
                record.WasTrayOnlyBeforeHide = !record.WasVisibleBeforeHide && !record.WasMinimizedBeforeHide;
                record.HiddenAtLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                record.LastAction = "hidden";

                PauseMedia(record, hwnd);
                Win32.HideWindowBestEffort(hwnd);
                hidden.Add(record.Clone());
            }

            _state.LastHiddenWindows = hidden;
            _state.HiddenSession = hidden.Count > 0;
            AppLog.Info(ModuleName, "已隐藏 " + hidden.Count + " 个窗口。");
            RaiseChanged();
        }

        private void RestoreLastHidden()
        {
            int restored = 0;
            foreach (WindowRecord record in _state.LastHiddenWindows)
            {
                IntPtr hwnd = ResolveHandle(record);
                if (hwnd == IntPtr.Zero) continue;
                Win32.RestoreWindowAsyncBestEffort(
                    hwnd,
                    record.HasPreHideState,
                    record.WasVisibleBeforeHide,
                    record.WasMinimizedBeforeHide,
                    record.WasForegroundBeforeHide,
                    record.WasTrayOnlyBeforeHide);
                RestoreAudio(record);
                record.LastAction = "restored";
                restored++;
            }
            ClearHidden();
            AppLog.Info(ModuleName, "已恢复 " + restored + " 个窗口。");
            RaiseChanged();
        }

        /// <summary>
        /// 启动清理 / 退出清理。旧实现只在启动与关闭时做了这件事，
        /// 进程被杀时没有兜底——宿主应额外挂 AppDomain.ProcessExit。
        /// </summary>
        public void ReleaseAll(string reason)
        {
            lock (_sync)
            {
                if (_state.LastHiddenWindows != null && _state.LastHiddenWindows.Count > 0)
                {
                    AppLog.Info(ModuleName, reason + "：释放 " + _state.LastHiddenWindows.Count + " 个隐藏窗口。");
                    foreach (WindowRecord record in _state.LastHiddenWindows)
                    {
                        IntPtr hwnd = ResolveHandle(record);
                        if (hwnd != IntPtr.Zero)
                        {
                            Win32.RestoreWindowAsyncBestEffort(
                                hwnd,
                                record.HasPreHideState,
                                record.WasVisibleBeforeHide,
                                record.WasMinimizedBeforeHide,
                                record.WasForegroundBeforeHide,
                                record.WasTrayOnlyBeforeHide);
                            RestoreAudio(record);
                        }
                    }
                }
                ClearHidden();
            }
            RaiseChanged();
        }

        private void ClearHidden()
        {
            _state.LastHiddenWindows = new List<WindowRecord>();
            _state.HiddenSession = false;
        }

        private IntPtr ResolveHandle(WindowRecord record)
        {
            IntPtr hwnd = new IntPtr(record.Hwnd);
            try
            {
                if (hwnd != IntPtr.Zero && Win32.IsWindow(hwnd) && Win32.GetProcessId(hwnd) == record.ProcessId)
                {
                    return hwnd;
                }
            }
            catch
            {
            }

            try
            {
                WindowSnapshot match = Win32.FindBestWindowMatchByProcess(record, _ownHandle, true);
                if (match == null) match = Win32.FindBestWindowMatch(record, _ownHandle);
                if (match != null)
                {
                    record.Hwnd = match.Hwnd.ToInt64();
                    Win32.UpdateRecordFromSnapshot(record, match);
                    return match.Hwnd;
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "重新定位窗口失败：" + record.Title + " -> " + ex.Message);
            }
            return IntPtr.Zero;
        }

        private void PauseMedia(WindowRecord record, IntPtr hwnd)
        {
            try
            {
                Win32.SendMediaPauseToWindowTree(hwnd);
                Win32.SendMediaPauseToProcessWindows(record.ProcessId, _ownHandle);
                record.HiddenAudioSessions = AudioSessionManager.MuteProcess(record.ProcessId);
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "暂停媒体失败。", ex);
            }
        }

        private void RestoreAudio(WindowRecord record)
        {
            try
            {
                if (record.HiddenAudioSessions != null && record.HiddenAudioSessions.Count > 0)
                {
                    AudioSessionManager.RestoreMute(record.HiddenAudioSessions);
                    record.HiddenAudioSessions = new List<AudioMuteRecord>();
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "恢复静音失败。", ex);
            }
        }

        #endregion

        public bool IsElevated
        {
            get { return DiagnosticsHelper.IsRunningElevated(); }
        }

        private void RaiseChanged()
        {
            if (Changed != null) Changed();
        }
    }
}
