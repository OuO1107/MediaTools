#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Windows.BossKey;

internal static class BossKeyRetrySelfTest
{
    private static int _count, _failed;
    private static void Check(bool value, string label)
    {
        _count++; if (!value) _failed++;
        Console.WriteLine((value ? "PASS " : "FAIL ") + label);
    }
    private static BossKeyBinding Window => new() { Id = new string('1', 32), Handle = 101,
        ProcessId = 201, ProcessStartTicks = 10000, ProcessPath = @"C:\Apps\Editor.exe", ClassName = "Editor", Title = "原窗口" };
    private sealed record Ledger(bool RetryOnStartup, BossKeyOptions Options, BossKeyBinding[] Windows, bool Effects);
    private sealed class Actions : IBossKeyWindowActions
    {
        internal bool RetryOnStartup = true, FailWindow, FailEffects, ThrowRestore;
        internal int RestoreCalls;
        internal Action Persist = () => { };
        public bool HasEffects { get; internal set; }
        public BossKeyBinding[] Enumerate() => new[] { Window };
        public BossKeyBinding? GetOwnWindow() => null;
        public bool Capture(BossKeyBinding window, out BossKeyWindowSnapshot? saved, out int error)
        { saved = new(window, "原位置"); error = 0; return true; }
        public bool Hide(BossKeyWindowSnapshot saved, out int error) { error = 0; return true; }
        public bool Restore(BossKeyWindowSnapshot saved, out int error)
        {
            RestoreCalls++;
            if (ThrowRestore) throw new IOException("夹具：恢复边界异常");
            error = FailWindow ? 5 : 0; return !FailWindow;
        }
        public string Prepare(BossKeyBinding[] windows, bool hideTray) { HasEffects = true; return ""; }
        public bool RecoverEffects(out string warning)
        { if (!FailEffects) HasEffects = false; warning = FailEffects ? "效果待恢复" : ""; return !FailEffects; }
        public void SetRecoveryPolicy(bool retryOnStartup) => RetryOnStartup = retryOnStartup;
        public void Checkpoint() => Persist();
    }
    private sealed class Platform : IBossKeyTargetPlatform, IDisposable
    {
        internal readonly Actions Actions = new();
        internal readonly HashSet<int> Keys = new();
        private readonly BossKeyRecoveryStore _store;
        public BossKeyTargets Targets { get; }
        internal Platform(string directory)
        {
            Directory.CreateDirectory(directory); Targets = new(Actions); _store = new(directory);
            string? text = _store.Read();
            if (text is not null)
            {
                Ledger saved = JsonSerializer.Deserialize<Ledger>(text)!;
                Actions.RetryOnStartup = saved.RetryOnStartup; Actions.HasEffects = saved.Effects;
                Targets.LoadRecoveryOptions(saved.Options);
                Targets.LoadRecovery(saved.Windows.Select(w => new BossKeyWindowSnapshot(w, "原位置")).ToArray());
            }
            Actions.Persist = () => _store.Save(Targets.HasHidden
                ? JsonSerializer.Serialize(new Ledger(Actions.RetryOnStartup, Targets.Options,
                    Targets.RecoveryWindows.Select(w => w.Window).ToArray(), Actions.HasEffects)) : null);
        }
        public bool IsVisible => !Targets.HasHidden;
        public bool Register(int id, BossKeyChord chord, out int error) { error = 0; return Keys.Add(id); }
        public bool Unregister(int id, out int error) { error = 0; return Keys.Remove(id); }
        public bool Hide(out int error, out string detail) => Targets.Hide(out error, out detail);
        public bool Restore(out int error, out string detail) => Targets.Restore(out error, out detail);
        public BossKeyBinding[] Enumerate() => Actions.Enumerate();
        public BossKeyBinding? GetForeground() => null;
        public void Dispose() => _store.Dispose();
    }
    private static Ledger Read(string directory) => JsonSerializer.Deserialize<Ledger>(File.ReadAllText(Path.Combine(directory, "pending.json")))!;
    private static BossKeySession Hide(Platform platform, bool automatic = false)
    {
        var session = new BossKeySession(platform);
        session.Configure(new[] { Window }, new() { RestoreOnExit = automatic });
        session.Apply(BossKeyChord.Default); session.ToggleAll();
        return session;
    }
    private static void StopThenFinally(string root, bool effectsOnly)
    {
        string directory = Path.Combine(root, effectsOnly ? "stop-effects" : "stop-window");
        // 先模拟自动恢复关闭的正常退出，形成真实落盘的 false 策略；再由下一个 helper 实例处理显式 stop。
        using (var initial = new Platform(directory))
        {
            BossKeySession session = Hide(initial);
            session.Close(forceRestore: false);
            Check(!Read(directory).RetryOnStartup, "stop 前账本确为自动恢复关／不重试 " + effectsOnly);
        }
        using (var platform = new Platform(directory))
        {
            var session = new BossKeySession(platform);
            Check(!platform.Actions.RetryOnStartup && !platform.Targets.Options.RestoreOnExit && platform.Targets.HasHidden,
                "新 helper 实例重读关闭策略与待办 " + effectsOnly);
            session.AdoptExitPolicy(false); // helper 在已载入旧账时采纳本次 hello 设置。
            session.Apply(BossKeyChord.Default);
            platform.Actions.FailWindow = !effectsOnly; platform.Actions.FailEffects = effectsOnly;
            // 与 helper 完全相同的顺序：stop -> Close() -> finally Close(false)。
            try
            {
                session.Close();
                Ledger afterStop = Read(directory);
                Check(afterStop.RetryOnStartup && session.HasHidden, "stop 后策略为重试且有失败待办 " + effectsOnly);
            }
            finally { session.Close(forceRestore: false); }
            Ledger afterFinally = Read(directory);
            Check(afterFinally.RetryOnStartup, "finally 不降级落盘重试策略 " + effectsOnly);
            Check(!afterFinally.Options.RestoreOnExit, "finally 不擅自打开退出自动恢复 " + effectsOnly);
            Check(effectsOnly ? afterFinally.Windows.Length == 0 && afterFinally.Effects
                : afterFinally.Windows.Length == 1 && afterFinally.Windows[0] == Window,
                "finally 原失败待办仍在磁盘 " + effectsOnly);
            Check(session.HasHidden && !session.Status(1).Ok && platform.Keys.Count == 0,
                "finally 保留失败状态与待办并释放热键 " + effectsOnly);
        }
        using (var restarted = new Platform(directory))
        {
            Check(restarted.Actions.RetryOnStartup && restarted.Targets.HasHidden,
                "新实例真实重读失败待办及重试策略 " + effectsOnly);
            // 与 helper 启动分支相同；不是 Windows 命名管道端到端测试。
            var session = new BossKeySession(restarted);
            if (session.HasHidden && restarted.Actions.RetryOnStartup) session.Restore();
            Check(!session.HasHidden && !File.Exists(Path.Combine(directory, "pending.json")),
                "按重读策略重试成功后才清账 " + effectsOnly);
        }
    }
    internal static int Main(string[] args)
    {
        string root = args[0]; Directory.CreateDirectory(root);
        StopThenFinally(root, false); StopThenFinally(root, true);
        string normal = Path.Combine(root, "normal-no-stop");
        using (var platform = new Platform(normal))
        {
            BossKeySession session = Hide(platform);
            session.Close(forceRestore: false);
            Ledger saved = Read(normal);
            Check(!saved.RetryOnStartup && saved.Windows.Length == 1 && saved.Effects,
                "未走 stop 自动恢复关：落盘不重试且保留原待办");
            Check(platform.Actions.RestoreCalls == 0 && platform.Keys.Count == 0,
                "未走 stop 自动恢复关：未恢复且释放热键");
            session.Close(false);
            Check(!Read(normal).RetryOnStartup, "重复普通收尾不把有意跳过改成重试");
        }
        using (var restarted = new Platform(normal))
        {
            var session = new BossKeySession(restarted);
            if (session.HasHidden && restarted.Actions.RetryOnStartup) session.Restore();
            Check(!restarted.Actions.RetryOnStartup && session.HasHidden && restarted.Actions.RestoreCalls == 0,
                "未走 stop：重启仍跳过自动重试");
            session.Restore();
            Check(!session.HasHidden && !File.Exists(Path.Combine(normal, "pending.json")), "有意跳过后仍可显式恢复");
        }
        string successful = Path.Combine(root, "stop-success");
        using (var platform = new Platform(successful))
        {
            BossKeySession session = Hide(platform);
            try { session.Close(); } finally { session.Close(false); }
            Check(!session.HasHidden && !File.Exists(Path.Combine(successful, "pending.json")), "stop 成功后 finally 不重建账本");
        }
        string exceptional = Path.Combine(root, "stop-exception");
        using (var platform = new Platform(exceptional))
        {
            BossKeySession session = Hide(platform); platform.Actions.ThrowRestore = true;
            bool observed = false;
            try { try { session.Close(); } finally { session.Close(false); } }
            catch (IOException) { observed = true; }
            Check(observed && platform.Keys.Count == 0, "stop 恢复异常仍传播且释放热键");
            Check(Read(exceptional).RetryOnStartup && Read(exceptional).Windows.Length == 1,
                "stop 恢复异常后 finally 不降级重试、不删待办");
        }
        Console.WriteLine($"R5_RETRY assertions={_count} failed={_failed}; 生产 Session/Targets/RecoveryStore，OS 动作为替身。");
        return _failed == 0 ? 0 : 1;
    }
}
