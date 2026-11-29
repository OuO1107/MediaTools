#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using MediaTools.Windows.BossKey;

internal static class BossKeyExitSelfTest
{
    private static int _count, _failed;
    private static void Check(bool value, string label)
    {
        Console.WriteLine((value ? "PASS " : "FAIL ") + label);
        _count++; if (!value) _failed++;
    }
    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); Check(false, label); } catch (T) { Check(true, label); }
    }
    private static BossKeyBinding Window(int n) => new() { Id = n.ToString("x32"), Handle = n,
        ProcessId = n + 100, ProcessStartTicks = 10000, ProcessPath = @"C:\Apps\Editor.exe", Title = "工程", ClassName = "Editor" };
    private sealed class Actions : IBossKeyWindowActions
    {
        internal readonly List<BossKeyBinding> Windows = new();
        internal readonly HashSet<long> Hidden = new();
        internal bool FailRestore = false, FailWrite = false, FailEffects = false;
        internal int Mutations, Checkpoints;
        internal bool RetryOnStartup = true;
        public void SetRecoveryPolicy(bool retryOnStartup) => RetryOnStartup = retryOnStartup;
        internal Action Persist = () => { };
        public bool HasEffects { get; private set; }
        public BossKeyBinding[] Enumerate() => Windows.ToArray();
        public BossKeyBinding? GetOwnWindow() => null;
        public bool Capture(BossKeyBinding window, out BossKeyWindowSnapshot? snapshot, out int error)
        { snapshot = new(window, "normal:10,20,800,600"); error = 0; return true; }
        public bool Hide(BossKeyWindowSnapshot snapshot, out int error)
        { Hidden.Add(snapshot.Window.Handle); Mutations++; error = 0; return true; }
        public bool Restore(BossKeyWindowSnapshot snapshot, out int error)
        { error = FailRestore ? 5 : 0; if (error != 0) return false; Hidden.Remove(snapshot.Window.Handle); return true; }
        public string Prepare(BossKeyBinding[] windows, bool hideTray) { Mutations++; HasEffects = true; return ""; }
        public bool RecoverEffects(out string warning)
        { warning = FailEffects ? "待恢复" : ""; if (!FailEffects) HasEffects = false; return !FailEffects; }
        public void Checkpoint()
        { Checkpoints++; if (FailWrite) throw new IOException("夹具：写前落盘失败"); Persist(); }
    }
    private sealed class Platform : IBossKeyTargetPlatform, IDisposable
    {
        internal readonly Actions Actions = new();
        internal readonly HashSet<int> Keys = new();
        public BossKeyTargets Targets { get; }
#if !BASELINE
        private readonly BossKeyRecoveryStore _store;
#endif
        internal Platform(string directory)
        {
            Directory.CreateDirectory(directory); Targets = new(Actions);
#if !BASELINE
            _store = new(directory);
            string? json = _store.Read();
            if (json is not null)
            {
                BossKeyBinding[] loaded = JsonSerializer.Deserialize<BossKeyBinding[]>(json)!;
                Targets.LoadRecovery(loaded.Select(w => new BossKeyWindowSnapshot(w, "normal:10,20,800,600")).ToArray());
                Actions.Windows.AddRange(loaded); foreach (BossKeyBinding window in loaded) Actions.Hidden.Add(window.Handle);
            }
#endif
            Actions.Persist = () => {
                // 同一夹具可对改前 Session 编译；缺少检查点调用时，实际不会写文件。
                var property = typeof(BossKeyTargets).GetProperty("RecoveryWindows", BindingFlags.NonPublic | BindingFlags.Instance);
                var windows = property?.GetValue(Targets) as BossKeyWindowSnapshot[] ?? Array.Empty<BossKeyWindowSnapshot>();
                string? document = windows.Length == 0 ? null : JsonSerializer.Serialize(windows.Select(w => w.Window).ToArray());
#if BASELINE
                if (document is not null) File.WriteAllText(Path.Combine(directory, "pending.json"), document);
#else
                _store.Save(document);
#endif
            };
        }
        public bool IsVisible => true;
        public bool Register(int id, BossKeyChord chord, out int error) { error = 0; return Keys.Add(id); }
        public bool Unregister(int id, out int error) { error = 0; return Keys.Remove(id); }
        public bool Hide(out int error, out string detail) => Targets.Hide(out error, out detail);
        public bool Restore(out int error, out string detail) => Targets.Restore(out error, out detail);
        public BossKeyBinding[] Enumerate() => Actions.Enumerate();
        public BossKeyBinding? GetForeground() => null;
        public void Dispose()
        {
#if !BASELINE
            _store.Dispose();
#endif
        }
    }
    private static void ExitFailures(string root)
    {
        foreach (string trigger in new[] { "stop", "EOF", "heartbeat-timeout", "parent-exit", "end-session" })
        {
            string directory = Path.Combine(root, trigger);
            using (var platform = new Platform(directory))
            {
                platform.Actions.Windows.Add(Window(1)); platform.Targets.Configure(new[] { Window(1) }, new());
                var session = new BossKeySession(platform); session.Apply(BossKeyChord.Default); session.ToggleAll();
                Check(platform.Actions.Hidden.Contains(1), trigger + " 前已由生产状态机执行隐藏");
                platform.Actions.FailRestore = true;
                if (trigger == "stop") session.Close();
                else if (trigger == "end-session") { session.RestoreForExit(); session.Close(false); }
                else session.Close(false);
                Check(session.HasHidden && platform.Keys.Count == 0, trigger + " 失败仍留内存记录且释放热键");
                Check(File.Exists(Path.Combine(directory, "pending.json")), trigger + " 失败后仍有磁盘账本");
            }
#if !BASELINE
            using (var restarted = new Platform(directory))
            {
                Check(restarted.Targets.HasHidden && restarted.Targets.HiddenCount == 1, trigger + " 新平台载入原窗口账本");
                var session = new BossKeySession(restarted); session.Restore();
                Check(!session.HasHidden && !File.Exists(Path.Combine(directory, "pending.json")), trigger + " 重试成功才清磁盘账本");
            }
#endif
        }
    }
#if !BASELINE
    private static void PersistenceErrors(string root)
    {
        using (var platform = new Platform(Path.Combine(root, "write-fails")))
        {
            platform.Actions.Windows.Add(Window(1)); platform.Targets.Configure(new[] { Window(1) }, new());
            platform.Actions.FailWrite = true;
            Reject<IOException>(() => platform.Targets.Hide(out _, out _), "写前落盘失败向上传播");
            Check(platform.Actions.Mutations == 0, "写前失败不执行暂停、静音、隐藏");
            Check(!platform.Targets.HasHidden, "写前失败撤销未操作窗口快照");
            var failedSession = new BossKeySession(platform); platform.Actions.FailWrite = false; failedSession.Close(false);
            Check(platform.Actions.Mutations == 0, "写前失败后的退出清理不操作未隐藏窗口");
        }
        using (var platform = new Platform(Path.Combine(root, "close-write-fails")))
        {
            platform.Actions.Windows.Add(Window(1)); platform.Targets.Configure(new[] { Window(1) }, new());
            var session = new BossKeySession(platform); session.Apply(BossKeyChord.Default); session.ToggleAll();
            platform.Actions.FailWrite = true; platform.Actions.FailRestore = true;
            Reject<IOException>(() => session.Close(), "退出落盘失败不可静默吞掉");
            Check(platform.Keys.Count == 0, "退出落盘异常仍进入热键清理 finally");
            Check(File.Exists(Path.Combine(root, "close-write-fails", "pending.json")), "退出落盘异常保留写前旧账");
        }
        string directory = Path.Combine(root, "options-off");
        using (var platform = new Platform(directory))
        {
            platform.Actions.Windows.Add(Window(1)); platform.Targets.Configure(new[] { Window(1) }, new() { RestoreOnExit = false });
            var session = new BossKeySession(platform); session.Apply(BossKeyChord.Default); session.ToggleAll(); session.Close(false);
            Check(session.HasHidden && platform.Actions.Hidden.Contains(1), "关闭自动恢复仍不在退出时恢复");
            Check(!platform.Actions.RetryOnStartup, "有意关闭恢复单独标记，禁止下次启动隐式恢复");
            platform.Actions.FailRestore = true; session.Close();
            Check(platform.Actions.RetryOnStartup, "关闭保护但显式 stop 恢复失败时仍标记下次重试");
            Check(File.Exists(Path.Combine(directory, "pending.json")), "保护关闭不代表丢弃恢复账本");
        }
        using (var store = new BossKeyRecoveryStore(Path.Combine(root, "store")))
        {
            Check(store.Read() is null, "新账本为空"); store.Save("first"); Check(store.Read() == "first", "真实文件写入后读取");
            Reject<IOException>(() => { using var duplicate = new BossKeyRecoveryStore(Path.Combine(root, "store")); }, "活跃恢复账本拒绝第二写入者");
            Reject<InvalidDataException>(() => store.Save(new string('x', 4 * 1024 * 1024 + 1)), "超限写入拒绝");
            Check(store.Read() == "first", "失败写入不覆盖旧账");
            store.Save("second"); Check(store.Read() == "second", "原子替换旧账");
            Check(Directory.GetFiles(Path.Combine(root, "store"), "*.tmp").Length == 0, "原子写后无临时文件残留");
            store.Save(null); Check(store.Read() is null, "清账只删数据文件");
        }
        string unreadable = Path.Combine(root, "unreadable");
        using (var store = new BossKeyRecoveryStore(unreadable))
        {
            Directory.CreateDirectory(Path.Combine(unreadable, "pending.json"));
            bool rejected = false;
            try { store.Read(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { rejected = true; }
            Check(rejected, "真实路径读取错误不得伪装成无账本");
        }
    }
    private static JsonObject Document() => JsonNode.Parse(JsonSerializer.Serialize(new {
        Version = 1, Sid = "fixture-sid", Session = 7, RetryOnStartup = true, Options = new BossKeyOptions(),
        Windows = new[] { new { Window = Window(1), State = new { Placement = new {
            Length = 44, Flags = 0, ShowCommand = 3, MinPosition = new { X = -1, Y = -1 },
            MaxPosition = new { X = 0, Y = 0 }, NormalPosition = new { Left = 10, Top = 20, Right = 800, Bottom = 600 }
        }, Foreground = true } } },
        Tray = new[] { new { Button = new { Toolbar = 123L, ExplorerPid = 321, Command = 4, Owner = 456L, OwnerPid = 101,
            Hidden = false, ExplorerStartTicks = 20000L, ExplorerPath = @"C:\Windows\explorer.exe" }, Target = Window(1), ExplorerStartTicks = 20000L } },
        Audio = new[] { new { Process = Window(1), DeviceId = "device-original", InstanceId = "instance-original", WasMuted = false } }
    }))!.AsObject();
    private static void NativeCodec(string root)
    {
        string directory = Path.Combine(root, "native-codec"); Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "pending.json");
        File.WriteAllText(file, Document().ToJsonString());
        using (var native = new BossKeyNative(0, 0, "fixture-sid", 7, directory))
        {
            Check(native.Targets.HiddenCount == 1 && native.HasEffects, "生产 Native 编解码载入窗口、托盘、音频三种账本");
            native.Checkpoint();
        }
        JsonObject saved = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Check(saved["Windows"]![0]!["State"]!["Placement"]!["NormalPosition"]!["Left"]!.GetValue<int>() == 10, "WINDOWPLACEMENT 位置原样回写");
        Check(saved["Windows"]![0]!["State"]!["Placement"]!["ShowCommand"]!.GetValue<int>() == 3, "最大化 ShowCommand 回写");
        Check(saved["Windows"]![0]!["State"]!["Foreground"]!.GetValue<bool>(), "原前台状态回写");
        Check(saved["Tray"]![0]!["Button"]!["Toolbar"]!.GetValue<long>() == 123, "原生 HWND 数字编解码");
        Check(saved["Tray"]![0]!["Button"]!["ExplorerStartTicks"]!.GetValue<long>() == 20000, "扫描时 Explorer 启动身份回写");
        Check(saved["Audio"]![0]!["DeviceId"]!.GetValue<string>() == "device-original"
            && saved["Audio"]![0]!["InstanceId"]!.GetValue<string>() == "instance-original", "音频按原设备和会话实例持久化而非只按 PID");
        using (var restarted = new BossKeyNative(0, 0, "fixture-sid", 7, directory))
            Check(restarted.Targets.HiddenCount == 1 && restarted.HasEffects, "第二个 Native 实例真正重读文件，未假装恢复已成功");
        using (var preserved = new BossKeyNative(0, 0, "fixture-sid", 7, directory))
        {
            preserved.Targets.LoadRecoveryOptions(new() { RestoreOnExit = false });
            preserved.SetRecoveryPolicy(false); preserved.Checkpoint();
        }
        using (var skipped = new BossKeyNative(0, 0, "fixture-sid", 7, directory))
        {
            Check(!skipped.RetryOnStartup && !skipped.Targets.Options.RestoreOnExit && skipped.Targets.HasHidden,
                "Native 重读明确跳过策略，不把关闭的退出保护默认为开启");
            var session = new BossKeySession(skipped); session.AdoptExitPolicy(false);
            Check(!skipped.RetryOnStartup && !skipped.Targets.Options.RestoreOnExit, "hello 关闭策略可采纳，不改旧账绑定");
            session.AdoptExitPolicy(true);
            Check(skipped.RetryOnStartup && skipped.Targets.Options.RestoreOnExit && skipped.Targets.HiddenCount == 1,
                "hello 只更新退出策略，仍完整保留待恢复账本");
        }
        foreach (string kind in new[] { "sid", "session", "version", "null-options", "null-windows", "bad-window", "bad-placement", "bad-tray", "bad-audio", "unknown" })
        {
            JsonObject invalid = Document();
            switch (kind)
            {
                case "null-options": invalid["Options"] = null; break;
                case "sid": invalid["Sid"] = "another-sid"; break;
                case "session": invalid["Session"] = 8; break;
                case "version": invalid["Version"] = 99; break;
                case "null-windows": invalid["Windows"] = null; break;
                case "bad-window": invalid["Windows"]![0]!["Window"]!["ProcessStartTicks"] = 0; break;
                case "bad-placement": invalid["Windows"]![0]!["State"]!["Placement"]!["Length"] = 1; break;
                case "bad-tray": invalid["Tray"]![0]!["Button"]!["ExplorerStartTicks"] = 30000; break;
                case "bad-audio": invalid["Audio"]![0]!["InstanceId"] = ""; break;
                case "unknown": invalid["Run"] = "forbidden"; break;
            }
            string text = invalid.ToJsonString(); File.WriteAllText(file, text);
            try { using var native = new BossKeyNative(0, 0, "fixture-sid", 7, directory); Check(false, kind + " 坏账拒绝"); }
            catch (Exception e) when (e is InvalidDataException or JsonException) { Check(true, kind + " 坏账拒绝"); }
            Check(File.ReadAllText(file) == text, kind + " 原文件字节保留");
        }
        File.WriteAllText(file, "not-json");
        Reject<JsonException>(() => { using var native = new BossKeyNative(0, 0, "fixture-sid", 7, directory); }, "损坏 JSON 拒绝且可释放锁");
        File.WriteAllText(file, new string('x', 4 * 1024 * 1024 + 1));
        Reject<InvalidDataException>(() => { using var native = new BossKeyNative(0, 0, "fixture-sid", 7, directory); }, "超限文件先拒绝再解析");
    }
    private static async Task RestartLedger(string root)
    {
        string directory = Path.Combine(root, "cross-process-ledger");
        foreach (string mode in new[] { "--ledger-write", "--ledger-read" })
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(typeof(BossKeyExitSelfTest).Assembly.Location); start.ArgumentList.Add(mode); start.ArgumentList.Add(directory);
            using Process child = Process.Start(start)!;
            string output = await child.StandardOutput.ReadToEndAsync(), error = await child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync(); Check(child.ExitCode == 0, mode + " 独立进程真实账本：" + output.Trim() + error.Trim());
        }
    }
#endif
    public static async Task<int> Main(string[] args)
    {
#if !BASELINE
        if (args[0] is "--ledger-write" or "--ledger-read")
        {
            string directory = args[1]; Directory.CreateDirectory(directory);
            if (args[0] == "--ledger-write") File.WriteAllText(Path.Combine(directory, "pending.json"), Document().ToJsonString());
            using var native = new BossKeyNative(0, 0, "fixture-sid", 7, directory);
            if (native.Targets.HiddenCount != 1 || !native.HasEffects || !native.RetryOnStartup) return 1;
            native.Checkpoint(); Console.WriteLine(args[0] + " OK"); return 0;
        }
#endif
        string root = args[0]; Directory.CreateDirectory(root);
        ExitFailures(root);
#if !BASELINE
        PersistenceErrors(root); NativeCodec(root); await RestartLedger(root);
#endif
        await Task.CompletedTask;
        Console.WriteLine($"新增退出/账本断言 {_count}，失败 {_failed}；仅服务、真实文件和生产 Native 编解码，不调用 Win32。");
        return _failed == 0 ? 0 : 1;
    }
}
