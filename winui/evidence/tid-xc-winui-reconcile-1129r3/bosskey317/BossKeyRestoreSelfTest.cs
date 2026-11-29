#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Windows.BossKey;

internal static class BossKeyRestoreSelfTest
{
    private static int _count;
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException("断言失败：" + label);
        _count++; Console.WriteLine("PASS " + label);
    }
    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); } catch (T) { Check(true, label); return; }
        throw new InvalidOperationException("未拒绝：" + label);
    }
    private static async Task RejectAsync<T>(Func<Task> action, string label) where T : Exception
    {
        try { await action(); } catch (T) { Check(true, label); return; }
        throw new InvalidOperationException("未拒绝：" + label);
    }
    private static BossKeyBinding Window(int n, string title = "剪辑", long birth = 10000, string path = @"C:\Apps\Editor.exe") => new() {
        Id = n.ToString("x32"), Handle = n, ProcessId = n + 100, ProcessStartTicks = birth,
        ProcessPath = path, Title = title, ClassName = "EditorWindow"
    };
    private sealed record Saved(int ShowCommand, string Geometry);
    private sealed class Actions : IBossKeyWindowActions
    {
        internal readonly List<BossKeyBinding> Windows = new();
        internal readonly HashSet<long> Invisible = new();
        internal readonly Dictionary<long, Saved> States = new();
        internal readonly List<string> Calls = new();
        internal readonly HashSet<long> FailHide = new(), FailRestore = new();
        internal bool FailEffects;
        internal BossKeyBinding? Own;
        public bool HasEffects { get; private set; }
        internal BossKeyBinding[] Prepared = Array.Empty<BossKeyBinding>();
        public BossKeyBinding[] Enumerate() => Windows.Where(w => !Invisible.Contains(w.Handle) && w != Own).ToArray();
        public BossKeyBinding? GetOwnWindow() => Own;
        public bool Capture(BossKeyBinding window, out BossKeyWindowSnapshot? snapshot, out int error)
        {
            Calls.Add("capture:" + window.Handle); error = 0;
            if (Invisible.Contains(window.Handle)) { snapshot = null; return false; }
            snapshot = new(window, States.GetValueOrDefault(window.Handle, new Saved(1, "original")));
            return true;
        }
        public bool Hide(BossKeyWindowSnapshot snapshot, out int error)
        {
            Calls.Add("hide:" + snapshot.Window.Handle);
            Invisible.Add(snapshot.Window.Handle);
            error = FailHide.Contains(snapshot.Window.Handle) ? 1460 : 0;
            return error == 0;
        }
        public bool Restore(BossKeyWindowSnapshot snapshot, out int error)
        {
            Calls.Add("restore:" + snapshot.Window.Handle);
            BossKeyBinding? current = Windows.FirstOrDefault(w => w.Handle == snapshot.Window.Handle);
            if (current is null || current.ProcessId != snapshot.Window.ProcessId
                || current.ProcessStartTicks != snapshot.Window.ProcessStartTicks || current.ProcessPath != snapshot.Window.ProcessPath)
            { error = 0; return true; }
            error = FailRestore.Contains(snapshot.Window.Handle) ? 5 : 0;
            if (error != 0) return false;
            Invisible.Remove(snapshot.Window.Handle);
            States[snapshot.Window.Handle] = (Saved)snapshot.State;
            return true;
        }
        public string Prepare(BossKeyBinding[] windows, bool hideTray)
        {
            Calls.Add("pause-and-mute:" + hideTray); Prepared = windows; HasEffects = true; return "";
        }
        public bool RecoverEffects(out string warning)
        {
            Calls.Add("recover-effects");
            warning = FailEffects ? "音频/托盘恢复失败" : "";
            if (!FailEffects) HasEffects = false;
            return !FailEffects;
        }
    }
    private sealed class Platform : IBossKeyTargetPlatform
    {
        internal readonly Actions Actions = new();
        internal readonly Dictionary<int, BossKeyChord> Keys = new();
        public BossKeyTargets Targets { get; }
        internal Platform() => Targets = new(Actions);
        public bool IsVisible => true; // 自身始终可见时，外部隐藏仍必须按目标账本切换。
        public bool Register(int id, BossKeyChord chord, out int error) { error = 0; Keys.Add(id, chord); return true; }
        public bool Unregister(int id, out int error) { error = 0; return Keys.Remove(id); }
        public bool Hide(out int error, out string detail) => Targets.Hide(out error, out detail);
        public bool Restore(out int error, out string detail) => Targets.Restore(out error, out detail);
        public BossKeyBinding[] Enumerate() => Actions.Enumerate();
        public BossKeyBinding? GetForeground() => Actions.Windows.FirstOrDefault();
    }
    private static void Matching()
    {
        BossKeyBinding old = Window(1);
        Check(BossKeyTargets.Resolve(old, new[] { old })?.Id == old.Id, "原 HWND/PID/路径/启动实例精确定位");
        BossKeyBinding recycled = old with { ProcessStartTicks = 20000, ProcessPath = @"C:\Other\Editor.exe" };
        Check(BossKeyTargets.Resolve(old, new[] { recycled }) is null, "PID/HWND 重用但路径不同不串绑");
        BossKeyBinding sameInstance = old with { Handle = 22, Title = "文件名已变化" };
        Check(BossKeyTargets.Resolve(old, new[] { sameInstance })?.Handle == 22, "原启动实例换句柄/标题后重新定位");
        BossKeyBinding restarted = old with { Handle = 31, ProcessId = 231, ProcessStartTicks = 30000 };
        BossKeyBinding? found = BossKeyTargets.Resolve(old, new[] { restarted });
        Check(found?.Handle == 31 && found.ProcessStartTicks == 30000 && found.Id == old.Id, "应用重启后同路径新启动时间重定位并保留绑定 ID");
        Check(BossKeyTargets.Resolve(old, new[] { restarted with { ProcessPath = @"c:\apps\EDITOR.exe" } }) is not null, "Windows 进程路径忽略大小写");
        Check(BossKeyTargets.Resolve(old, new[] { restarted with { ClassName = "OtherClass" } }) is null, "窗口类不匹配不误绑");
        BossKeyBinding another = restarted with { Handle = 32, ProcessId = 232 };
        Check(BossKeyTargets.Resolve(old, new[] { restarted, another }) is null, "多个同路径同标题实例歧义不任意认领");
        Check(BossKeyTargets.Resolve(old, new[] { restarted, another with { Title = "另一工程" } })?.Handle == 31, "同路径多窗可按唯一精确标题消歧");
        var actions = new Actions(); var targets = new BossKeyTargets(actions);
        targets.Configure(new[] { old }, new());
        Check(targets.Bindings[0].Handle == 0, "目标未启动保留绑定规则并标未定位");
        actions.Windows.Add(restarted); targets.Refresh();
        Check(targets.Bindings[0].Handle == 31, "无需重绑，周期刷新自动重新定位");
        targets.Configure(new[] { old, old with { Id = 99.ToString("x32") } }, new());
        Check(targets.Bindings.Count(w => w.Handle != 0) == 1, "两条规则不重复认领同一 HWND");
        BossKeyBinding[] snapshot = targets.Bindings; snapshot[0] = Window(999);
        Check(targets.Bindings[0].Handle != 999, "对外绑定数组是隔离快照");
    }
    private static void StateMachine()
    {
        var platform = new Platform(); Actions actions = platform.Actions;
        BossKeyBinding one = Window(1), two = Window(2, "资料"), own = Window(3, "素材工作台", path: @"C:\MediaTools\MediaTools.exe");
        actions.Windows.AddRange(new[] { one, two, own }); actions.Own = own;
        actions.States[1] = new(3, "maximized:10,20,900,700"); actions.States[2] = new(2, "minimized:30,40,800,600");
        platform.Targets.Configure(new[] { one, two }, new());
        var session = new BossKeySession(platform); session.Apply(BossKeyChord.Default);
        int key = platform.Keys.Keys.Single();
        session.Toggle(key);
        Check(session.Status(1).Hidden && session.Status(1).HiddenCount == 2, "热键隐藏全部绑定，非只藏本窗口");
        Check(actions.Invisible.SetEquals(new long[] { 1, 2 }), "HideSelf 默认关，不隐藏本程序");
        Check(actions.Calls.FindIndex(c => c.StartsWith("pause")) < actions.Calls.FindIndex(c => c.StartsWith("hide")), "隐藏前先暂停/静音");
        Check(actions.Prepared.Length == 2, "每个目标进程执行媒体准备");
        Reject<InvalidOperationException>(() => platform.Targets.Configure(Array.Empty<BossKeyBinding>(), new()), "隐藏期间不能修改绑定而丢掉恢复凭据");
        session.Toggle(key);
        Check(!session.HasHidden && actions.Invisible.Count == 0, "自身一直可见仍能二次热键恢复外窗");
        Check(actions.States[1].ShowCommand == 3 && actions.States[2].ShowCommand == 2, "恢复使用原最大化/最小化状态快照");
        Check(actions.States[1].Geometry == "maximized:10,20,900,700", "恢复原几何快照");
        session.ToggleAll(); session.Restore();
        Check(!session.HasHidden && actions.Invisible.Count == 0, "页面切换与独立恢复走同一状态机");
        platform.Targets.Configure(new[] { one, two }, new() { HideSelf = true, HideTray = true });
        session.ToggleAll();
        Check(session.Status(2).HiddenCount == 3 && actions.Invisible.Contains(3), "HideSelf 打开同时隐藏本程序并纳入恢复账本");
        Check(actions.Calls.Contains("pause-and-mute:True"), "HideTray 开关传入原生准备链");
        session.Restore(); Check(!session.HasHidden, "本程序与全部目标一起恢复");
        // 同进程多窗只采样一次媒体状态。
        BossKeyBinding child = two with { ProcessId = one.ProcessId, ProcessStartTicks = one.ProcessStartTicks };
        actions.Windows[1] = child;
        platform.Targets.Configure(new[] { one, child }, new()); session.ToggleAll();
        Check(actions.Prepared.Length == 1, "同进程多绑定窗口只暂停/采样静音一次"); session.Restore();
        actions.Windows[1] = two;
        platform.Targets.Configure(new[] { one, two }, new());
        actions.FailHide.Add(2); session.ToggleAll();
        Check(!session.Status(3).Ok && session.HasHidden && session.Status(3).HiddenCount == 2, "部分隐藏超时保留所有原状态供恢复");
        actions.FailHide.Clear(); actions.FailRestore.Add(2); session.Restore();
        Check(!session.Status(4).Ok && session.Status(4).HiddenCount == 1, "部分恢复失败仅保留失败窗口供重试");
        actions.FailRestore.Clear(); session.Restore(); Check(!session.HasHidden, "再次恢复清掉最后失败快照");
        session.ToggleAll(); actions.FailEffects = true; session.Restore();
        Check(session.HasHidden && session.Status(5).HiddenCount == 0 && !session.Status(5).Ok, "窗口已恢复但音频/托盘失败不虚报恢复完毕");
        actions.FailEffects = false; session.Restore(); Check(!session.HasHidden, "独立重试恢复媒体/托盘账本");
        session.ToggleAll();
        actions.Windows.RemoveAll(w => w.Handle == 1);
        actions.Windows.Add(one with { ProcessStartTicks = one.ProcessStartTicks + 1 });
        session.Restore();
        Check(actions.Invisible.Contains(1), "恢复不会操作同 HWND/PID 的新启动进程");
        Check(!session.HasHidden, "已消失原进程安全释放旧快照");
        actions.Invisible.Clear();
        platform.Targets.Configure(Array.Empty<BossKeyBinding>(), new()); session.ToggleAll();
        Check(!session.Status(6).Ok && !session.HasHidden && session.Status(6).Detail.Contains("没有"), "无目标给明确提示且不藏本程序");
        session.Close();
    }
    private static void ExitRecovery()
    {
        foreach (string entry in new[] { "关窗口/Dispose 导致 EOF", "主进程被杀后 helper 存活", "断链/心跳超时", "协议拒绝 finally" })
        {
            var platform = new Platform(); platform.Actions.Windows.Add(Window(1));
            platform.Targets.Configure(new[] { Window(1) }, new());
            var session = new BossKeySession(platform); session.Apply(BossKeyChord.Default); session.ToggleAll();
            session.Close(forceRestore: false);
            Check(!session.HasHidden && platform.Keys.Count == 0, entry + "：共享退出清理入口纯逻辑恢复/释放");
        }
        var off = new Platform(); off.Actions.Windows.Add(Window(1));
        off.Targets.Configure(new[] { Window(1) }, new() { RestoreOnExit = false });
        var disabled = new BossKeySession(off); disabled.Apply(BossKeyChord.Default); disabled.ToggleAll();
        disabled.RestoreForExit(); Check(disabled.HasHidden, "注销恢复触发尊重自动恢复关闭");
        disabled.Close(forceRestore: false); Check(disabled.HasHidden && off.Keys.Count == 0, "关闭自动恢复有真实业务效果且释放热键");
        disabled.Restore(); Check(!disabled.HasHidden, "关闭自动恢复不影响显式恢复");
        disabled.ToggleAll(); disabled.Close(); Check(!disabled.HasHidden, "停止并恢复无条件恢复，不受退出选项影响");
        off.Targets.Configure(new[] { Window(1) }, new());
        disabled.ToggleAll(); disabled.RestoreForExit(); Check(!disabled.HasHidden, "注销预处理入口恢复（不冒充真实 Windows 广播）");
    }
    private static void Preferences(string root)
    {
        string dir = Path.Combine(root, "preferences"); var preferences = new BossKeyPreferences(dir);
        Check(!Directory.Exists(dir) && !preferences.HasSaved, "缺省加载不创建文件或冒称已保存");
        Check(preferences.Options.RestoreOnExit && !preferences.Options.HideSelf && !preferences.Options.HideTray, "三项初值与老版 DTO 相同");
        preferences.SaveConfiguration(new[] { Window(1), Window(2, "播放器") }, new() { HideSelf = true, HideTray = true });
        preferences.Save(new(2, 0x0D));
        var loaded = new BossKeyPreferences(dir);
        Check(loaded.Bindings.Length == 2 && loaded.Bindings[0].ProcessPath == Window(1).ProcessPath, "绑定列表及进程路径持久化");
        Check(loaded.Bindings[0].ProcessStartTicks == 10000 && loaded.Bindings[0].ProcessId == 101, "启动时间/PID/窗口信息持久化");
        Check(loaded.Options.HideSelf && loaded.Options.HideTray && loaded.Options.RestoreOnExit, "三开关写入后重读一致");
        Check(loaded.Saved == new BossKeyChord(2, 0x0D), "保存热键不覆盖绑定与开关");
        loaded.SaveConfiguration(loaded.Bindings.Where(w => w.Id != Window(1).Id).ToArray(), new() { RestoreOnExit = false });
        loaded = new BossKeyPreferences(dir);
        Check(loaded.Bindings.Length == 1 && loaded.Bindings[0].Title == "播放器", "移除指定绑定并持久化");
        Check(!loaded.Options.RestoreOnExit && loaded.Saved.Key == 0x0D, "保存保护项不覆盖已保存热键");
        byte[] before = File.ReadAllBytes(Path.Combine(dir, "bosskey.json"));
        Reject<InvalidDataException>(() => loaded.SaveConfiguration(new[] { Window(1), Window(1) }, new()), "重复绑定 ID 拒绝");
        Reject<InvalidDataException>(() => loaded.SaveConfiguration(new[] { Window(1) with { ProcessStartTicks = 0 } }, new()), "缺启动时间拒绝");
        Reject<InvalidDataException>(() => loaded.SaveConfiguration(Enumerable.Range(1, 65).Select(n => Window(n)).ToArray(), new()), "绑定数量上限拒绝");
        Reject<ArgumentException>(() => loaded.Save(new(0, 65)), "非法热键拒绝保存");
        Check(before.SequenceEqual(File.ReadAllBytes(Path.Combine(dir, "bosskey.json"))), "非法输入不覆盖原设置字节");
        Check(Directory.GetFiles(dir).Length == 1, "原子保存无临时文件残留");
        string old = Path.Combine(root, "legacy"); Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "bosskey.json"), "{\"Version\":1,\"Modifiers\":3,\"Key\":72}");
        var legacy = new BossKeyPreferences(old);
        Check(legacy.CanSave && legacy.HasSaved && legacy.Bindings.Length == 0 && legacy.Options.RestoreOnExit, "兼容原版仅含热键的 v1 文件");
        legacy.SaveConfiguration(new[] { Window(7) }, new());
        Check(JsonDocument.Parse(File.ReadAllText(Path.Combine(old, "bosskey.json"))).RootElement.GetProperty("Version").GetInt32() == 2, "成功写入才原子升级至新版文件");
        foreach (string invalid in new[] { "not-json", "{\"Modifiers\":3,\"Key\":72}", "{\"Version\":99,\"Modifiers\":3,\"Key\":72}", "{\"Version\":2,\"Modifiers\":3,\"Key\":72,\"Bindings\":null}" })
        {
            File.WriteAllText(Path.Combine(old, "bosskey.json"), invalid);
            var broken = new BossKeyPreferences(old);
            Check(!broken.CanSave && broken.LoadError is not null, "坏文件/缺版本/未知版本/空清单只读");
            Reject<InvalidOperationException>(() => broken.SaveConfiguration(Array.Empty<BossKeyBinding>(), new()), "坏设置不得静默覆盖");
            Check(File.ReadAllText(Path.Combine(old, "bosskey.json")) == invalid, "错误设置保留原字节");
        }
        var unavailable = new BossKeyPreferences(null);
        Check(!unavailable.CanSave, "无隔离目录明确不可保存");
        string blocked = Path.Combine(root, "file-not-directory"); File.WriteAllText(blocked, "blocked");
        var failed = new BossKeyPreferences(blocked);
        Reject<IOException>(() => failed.SaveConfiguration(new[] { Window(1) }, new()), "真实写入失败可见");
        Check(!failed.HasSaved && failed.Bindings.Length == 0, "写入失败不推进内存已保存快照");
    }
    private static MemoryStream Raw(string text)
    {
        byte[] body = Encoding.UTF8.GetBytes(text); var stream = new MemoryStream();
        byte[] length = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(length, body.Length);
        stream.Write(length); stream.Write(body); stream.Position = 0; return stream;
    }
    private static async Task Protocol()
    {
        using var stream = new MemoryStream();
        await BossKeyWire.WriteAsync(stream, new() { Kind = "hello", Id = 1, Modifiers = 3, Key = 72, Bindings = new[] { Window(1) }, Options = new() { HideTray = true } }, CancellationToken.None);
        stream.Position = 0; BossKeyPacket response = await BossKeyWire.ReadAsync(stream, CancellationToken.None);
        Check(response.Version == 2 && response.Bindings.Length == 1 && response.Options.HideTray, "新版协议目标/开关生产编解码往返");
        foreach (string kind in new[] { "toggle", "restore", "configure", "enumerate", "foreground", "stop", "suspend", "resume", "ping" })
        { new BossKeyPacket { Kind = kind }.Validate(); Check(true, "明确允许的老板键命令：" + kind); }
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "execute" }.Validate(), "任意执行命令拒绝");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "ping", Version = 1 }.Validate(), "旧协议显式拒绝，不能混搭新旧小进程");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "ping", Id = -1 }.Validate(), "负序号拒绝");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "ping", Bindings = new[] { Window(1) } }.Validate(), "心跳不能夹带目标修改");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "configure", Candidates = new[] { Window(1) } }.Validate(), "请求不能伪造枚举结果");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "configure", Bindings = new[] { Window(1) with { Handle = -1 } } }.Validate(), "非法目标字段拒绝");
        using var unknown = Raw("{\"Version\":2,\"Kind\":\"ping\",\"Execute\":\"not-allowed\"}");
        await RejectAsync<JsonException>(async () => { await BossKeyWire.ReadAsync(unknown, CancellationToken.None); }, "未知 JSON 载荷拒绝");
        using var missing = Raw("{\"Kind\":\"ping\"}");
        await RejectAsync<JsonException>(async () => { await BossKeyWire.ReadAsync(missing, CancellationToken.None); }, "缺显式协议版本拒绝");
        using var oversize = new MemoryStream(); byte[] bytes = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, BossKeyWire.MaximumFrame + 1); oversize.Write(bytes); oversize.Position = 0;
        await RejectAsync<InvalidDataException>(async () => { await BossKeyWire.ReadAsync(oversize, CancellationToken.None); }, "超帧长先拒绝再分配");
        using var negative = new MemoryStream(new byte[] { 255, 255, 255, 255 });
        await RejectAsync<InvalidDataException>(async () => { await BossKeyWire.ReadAsync(negative, CancellationToken.None); }, "负帧长拒绝");
        using var truncated = new MemoryStream(new byte[] { 5, 0, 0, 0, 123 });
        await RejectAsync<EndOfStreamException>(async () => { await BossKeyWire.ReadAsync(truncated, CancellationToken.None); }, "截断消息拒绝");
    }
    private static async Task Restart(string root)
    {
        string directory = Path.Combine(root, "cross-process");
        foreach (string mode in new[] { "--write", "--read" })
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(typeof(BossKeyRestoreSelfTest).Assembly.Location);
            start.ArgumentList.Add(mode); start.ArgumentList.Add(directory);
            using Process child = Process.Start(start)!;
            string output = await child.StandardOutput.ReadToEndAsync();
            string error = await child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync();
            Check(child.ExitCode == 0, "独立进程 " + mode + " 保存/重启读取：" + output.Trim() + error.Trim());
        }
    }
    public static async Task<int> Main(string[] args)
    {
        if (args[0] is "--write" or "--read")
        {
            var preferences = new BossKeyPreferences(args[1]);
            if (args[0] == "--write") preferences.SaveConfiguration(new[] { Window(9) }, new() { HideSelf = true, HideTray = true });
            else
            {
                Check(preferences.Bindings.Length == 1 && preferences.Options.HideSelf && preferences.Options.HideTray, "跨进程持久绑定/开关一致");
                var restarted = Window(90, birth: 90000);
                Check(BossKeyTargets.Resolve(preferences.Bindings[0], new[] { restarted })?.ProcessStartTicks == 90000, "重启进程读取后按路径与新启动时间定位");
            }
            Console.WriteLine(args[0] + " OK"); return 0;
        }
        Directory.CreateDirectory(args[0]);
        // 原有注册/录制测试原文件直接编译、原样调用；旧协议/设置版本改由本单新版用例覆盖。
        typeof(BossKeySelfTest).GetMethod("Sessions", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
        await (Task)typeof(BossKeySelfTest).GetMethod("StartupAndRecording", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
        int legacy = (int)typeof(BossKeySelfTest).GetField("_count", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Matching(); StateMachine(); ExitRecovery(); Preferences(args[0]); await Protocol(); await Restart(args[0]);
        Console.WriteLine($"新版 {_count} + 原样热键/录制 {legacy} = {_count + legacy} assertions PASS；仅服务夹具/真实文件/独立进程，未调用 Win32 或真实窗口。");
        return 0;
    }
}
