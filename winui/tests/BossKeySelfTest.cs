#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Windows.BossKey;

internal static class BossKeySelfTest
{
    private static int _count;
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("断言失败：" + label);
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
    private sealed class Platform : IBossKeyPlatform
    {
        internal readonly Dictionary<int, BossKeyChord> Registrations = new();
        internal readonly List<string> Calls = new();
        internal bool FailRegister, FailUnregister, FailHide, FailRestore;
        public bool IsVisible { get; private set; } = true;
        public bool Register(int id, BossKeyChord chord, out int error)
        {
            Calls.Add("register" + id); error = FailRegister ? 1409 : 0;
            if (FailRegister) return false;
            Registrations.Add(id, chord); return true;
        }
        public bool Unregister(int id, out int error)
        {
            Calls.Add("unregister" + id); error = FailUnregister ? 5 : 0;
            return !FailUnregister && Registrations.Remove(id);
        }
        public bool Hide(out int error, out string detail)
        {
            error = FailHide ? 1460 : 0; detail = FailHide ? "未确认隐藏" : "已确认隐藏";
            if (!FailHide) IsVisible = false;
            return !FailHide;
        }
        public bool Restore(out int error, out string detail)
        {
            error = FailRestore ? 1460 : 0; detail = FailRestore ? "未确认恢复" : "已确认恢复";
            if (!FailRestore) IsVisible = true;
            return !FailRestore;
        }
    }

    private static void Sessions()
    {
        Check(BossKeyChord.Default == new BossKeyChord(3, 0x48), "默认CtrlAltH");
        Check(BossKeyChord.Default.ToString() == "Ctrl + Alt + H", "显示顺序与旧页一致");
        Check(new BossKeyChord(15, 0x41).ToString() == "Ctrl + Alt + Shift + Win + A", "四修饰显示");
        Check(!new BossKeyChord(0, 0x41).IsValid, "裸字母拒绝");
        Check(new BossKeyChord(0, 0x70).IsValid && new BossKeyChord(0, 0x87).IsValid, "F1至F24无修饰允许");
        Check(!new BossKeyChord(2, 0x7B).IsValid && !new BossKeyChord(0, 0x7B).IsValid, "保留F12拒绝");
        Check(!new BossKeyChord(2, 0x11).IsValid && !new BossKeyChord(2, 0x1B).IsValid, "纯修饰与Esc拒绝");
        Check(!new BossKeyChord(16, 0x41).IsValid && !new BossKeyChord(3, 0xFFFF).IsValid, "越界字段拒绝");
        Check(new BossKeyChord(2, 0x0D).IsValid && new BossKeyChord(2, 0x08).IsValid, "CtrlEnter与CtrlBackspace兼容");
        var platform = new Platform(); var session = new BossKeySession(platform);
        Check(!session.Status(1).Registered && !session.Status(1).Hidden, "初始状态不谎报注册");
        session.Apply(BossKeyChord.Default);
        Check(session.Registered && platform.Registrations.Count == 1, "应用注册一次");
        int id = platform.Registrations.Keys.Single();
        session.Apply(BossKeyChord.Default);
        Check(platform.Registrations.Count == 1 && session.Status(2).Ok, "同键幂等");
        platform.FailRegister = true; session.Apply(new BossKeyChord(3, 0x4A));
        Check(!session.Status(3).Ok && session.Status(3).Error == 1409, "冲突代码可见");
        Check(session.Chord == BossKeyChord.Default && platform.Registrations[id] == BossKeyChord.Default, "冲突保留旧键");
        platform.FailRegister = false; platform.Calls.Clear(); session.Apply(new BossKeyChord(3, 0x4A));
        Check(platform.Calls[0].StartsWith("register") && platform.Calls[1].StartsWith("unregister"), "先注册新键再卸旧键");
        Check(platform.Registrations.Count == 1 && session.Chord.Key == 0x4A, "切键后只有一个注册");
        id = platform.Registrations.Keys.Single();
        session.Toggle(id + 10); Check(platform.IsVisible, "拒绝过期或外来热键ID");
        platform.FailHide = true; session.Toggle(id);
        Check(!session.Status(4).Hidden && !session.Status(4).Ok, "隐藏失败不虚增计数");
        platform.FailHide = false; session.Toggle(id);
        Check(session.Status(5).Hidden && session.Status(5).Ok, "确认后隐藏计数一");
        platform.FailRestore = true; session.Toggle(id);
        Check(session.Status(6).Hidden && !session.Status(6).Ok, "恢复失败保留隐藏状态");
        platform.FailRestore = false; session.Toggle(id); Check(!session.Status(7).Hidden, "第二次恢复计数零");
        session.Suspend(); Check(session.Suspended && !session.Registered && platform.Registrations.Count == 0, "录制暂停释放注册");
        session.Suspend(); Check(session.Suspended && platform.Registrations.Count == 0, "重复暂停幂等且不重写原布防状态");
        session.Toggle(id); Check(platform.IsVisible, "录制暂停不响应原热键");
        platform.FailRegister = true; session.Resume(); Check(!session.Registered && !session.Status(8).Ok, "恢复注册冲突不谎报");
        platform.FailRegister = false; session.Resume(); Check(session.Registered && !session.Suspended, "取消录制重新布防");
        platform.FailUnregister = true; session.Suspend(); Check(session.Registered && !session.Suspended, "暂停失败不得声称已暂停");
        platform.FailUnregister = false; session.Toggle(platform.Registrations.Keys.Single()); session.Close();
        Check(platform.IsVisible && !session.Registered && platform.Registrations.Count == 0, "停止恢复并释放");
        session.Close(); Check(platform.Registrations.Count == 0, "重复关闭无残留");
        session.Apply(new BossKeyChord(0, 0x41)); Check(!session.Registered && session.Status(9).Error == 87, "非法候选不触平台注册");
        var occupied = new Platform { FailRegister = true };
        var initiallyUnarmed = new BossKeySession(occupied);
        initiallyUnarmed.Apply(new BossKeyChord(3, 0x4A));
        initiallyUnarmed.Suspend(); occupied.FailRegister = false; initiallyUnarmed.Resume();
        Check(!initiallyUnarmed.Registered && occupied.Registrations.Count == 0,
            "原键启动冲突后取消录制不得意外注册默认键");
        Check(!initiallyUnarmed.Suspended, "原先未布防的录制取消回到未布防而非停留暂停");
        initiallyUnarmed.Resume();
        Check(occupied.Registrations.Count == 0, "非录制恢复命令不隐式注册默认键");
    }

    private static async Task StartupAndRecording()
    {
        var connecting = new TaskCompletionSource<bool>();
        var running = new TaskCompletionSource<int>();
        await BossKeyStartup.AwaitConnectionAsync(Task.CompletedTask, running.Task);
        Check(true, "连接先完成不误报小进程退出");
        await RejectAsync<BossKeyAgentExitException>(
            () => BossKeyStartup.AwaitConnectionAsync(connecting.Task, Task.FromResult(10)), "身份拒绝早退立即结束等待");
        var identity = new BossKeyAgentExitException(10);
        Check(identity.ExitCode == 10 && identity.Message.Contains("同一账号"), "身份拒绝有专用退出码与可操作说明");
        await RejectAsync<BossKeyAgentExitException>(
            () => BossKeyStartup.AwaitConnectionAsync(connecting.Task, Task.FromResult(1)), "普通早退不拖成超时");
        Check(new BossKeyAgentExitException(1).Message.Contains("不是握手超时"), "普通早退说明区别于超时");
        await RejectAsync<OperationCanceledException>(
            () => BossKeyStartup.AwaitConnectionAsync(Task.FromCanceled(new CancellationToken(true)), running.Task), "连接取消向调用方传播");
        var guard = new BossKeyRecordingGuard();
        Check(!guard.CanComplete(guard.Generation), "未导航到页不能进入录制");
        guard.Navigate(true); long original = guard.Generation;
        Check(guard.CanComplete(original), "当前导航可以完成录制准备");
        guard.Navigate(false);
        Check(!guard.CanComplete(original), "离页后旧暂停回执失效");
        guard.Navigate(true);
        Check(!guard.CanComplete(original) && guard.CanComplete(guard.Generation), "返回页面不能继承上一次暂停回执");
    }

    private static MemoryStream Raw(string value)
    {
        byte[] text = Encoding.UTF8.GetBytes(value); var stream = new MemoryStream();
        byte[] size = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(size, text.Length);
        stream.Write(size); stream.Write(text); stream.Position = 0; return stream;
    }
    private static async Task Protocol()
    {
        using var stream = new MemoryStream();
        await BossKeyWire.WriteAsync(stream, new BossKeyPacket { Id=1, Kind="hello", Modifiers=3, Key=0x48 }, CancellationToken.None);
        stream.Position = 0; var packet = await BossKeyWire.ReadAsync(stream, CancellationToken.None);
        Check(packet.Id == 1 && packet.Kind == "hello" && packet.Chord == BossKeyChord.Default, "协议往返真实生产编解码");
        using var missingVersion = Raw("{\"Kind\":\"hello\",\"Modifiers\":3,\"Key\":72}");
        await RejectAsync<System.Text.Json.JsonException>(async () => { await BossKeyWire.ReadAsync(missingVersion, CancellationToken.None); }, "缺失显式协议版本的握手拒绝");
        Check(packet.Version == 2, "多窗口协议显式使用版本2");
        using var unknown = Raw("{\"Version\":2,\"Kind\":\"ping\",\"BusinessPath\":\"not-allowed\"}");
        await RejectAsync<System.Text.Json.JsonException>(async () => { await BossKeyWire.ReadAsync(unknown, CancellationToken.None); }, "未知业务字段拒绝");
        using var version = Raw("{\"Version\":3,\"Kind\":\"ping\"}");
        await RejectAsync<InvalidDataException>(async () => { await BossKeyWire.ReadAsync(version, CancellationToken.None); }, "未知版本拒绝");
        using var previousVersion = Raw("{\"Version\":1,\"Kind\":\"ping\"}");
        await RejectAsync<InvalidDataException>(async () => { await BossKeyWire.ReadAsync(previousVersion, CancellationToken.None); }, "旧线协议版本不能绕过当前协议校验");
        using var command = Raw("{\"Version\":2,\"Kind\":\"execute\"}");
        await RejectAsync<InvalidDataException>(async () => { await BossKeyWire.ReadAsync(command, CancellationToken.None); }, "任意命令拒绝");
        Check(BossKeyWire.MaximumFrame == 1024 * 1024, "多窗口消息长度上限固定为1MiB");
        byte[] overLimit = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(overLimit, 1024 * 1024 + 1);
        using var longFrame = new MemoryStream(overLimit);
        await RejectAsync<InvalidDataException>(async () => { await BossKeyWire.ReadAsync(longFrame, CancellationToken.None); }, "长度上限拒绝");
        using var negative = new MemoryStream(new byte[] { 255, 255, 255, 255 });
        await RejectAsync<InvalidDataException>(async () => { await BossKeyWire.ReadAsync(negative, CancellationToken.None); }, "负长度拒绝");
        using var truncated = new MemoryStream(new byte[] { 5, 0, 0, 0, 123 });
        await RejectAsync<EndOfStreamException>(async () => { await BossKeyWire.ReadAsync(truncated, CancellationToken.None); }, "截断消息拒绝");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        using var cancelledStream = new MemoryStream();
        await RejectAsync<OperationCanceledException>(async () => { await BossKeyWire.ReadAsync(cancelledStream, cancelled.Token); }, "取消令牌生效");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind="apply", Key=0x41 }.Validate(), "包内非法热键拒绝");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind="ping", Id=-1 }.Validate(), "负请求ID拒绝");
        string[] packetFields = { "Version", "Id", "Kind", "Modifiers", "Key", "Registered", "Suspended", "Hidden", "Ok",
            "Error", "Detail", "Bindings", "Presets", "SelectedPresetId", "Candidates", "MoreCandidates", "Options", "HiddenCount", "Chord" };
        Check(typeof(BossKeyPacket).GetProperties().Select(p => p.Name).OrderBy(p => p, StringComparer.Ordinal)
            .SequenceEqual(packetFields.OrderBy(p => p, StringComparer.Ordinal)), "载荷仅含明确的多窗口协议字段，无业务文件或执行请求");
        var binding = new BossKeyBinding { Id = 1.ToString("x32"), ProcessPath = @"C:\Apps\Editor.exe",
            ProcessStartTicks = 10000, ProcessId = 101, Handle = 1, Title = "剪辑", ClassName = "EditorWindow" };
        using var configured = new MemoryStream();
        await BossKeyWire.WriteAsync(configured, new BossKeyPacket { Kind = "configure", Bindings = new[] { binding } }, CancellationToken.None);
        configured.Position = 0;
        Check((await BossKeyWire.ReadAsync(configured, CancellationToken.None)).Bindings.Single() == binding,
            "版本2允许合法多窗口绑定往返，不把已授权窗口字段当业务注入");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "ping", Bindings = new[] { binding } }.Validate(),
            "非配置请求不能夹带绑定修改");

        var candidates = Enumerable.Range(1, BossKeyPacket.MaximumCandidates).Select(i => binding with {
            Id = i.ToString("x32"), Handle = i, ProcessPath = new string('路', 1024),
            ClassName = new string('类', 256), Title = new string('窗', 512)
        }).ToArray();
        var targets = candidates.Take(BossKeyPacket.MaximumBindings).ToArray();
        var oversized = new BossKeyPacket { Kind = "configure", Bindings = targets,
            Presets = [new BossKeyPreset { Name = "测试", TargetWindows = targets }] };
        Reject<InvalidDataException>(oversized.Validate, "配置编码总字节数超限在保存前拒绝");
        using var pages = new MemoryStream();
        var status = new BossKeyPacket { Id = 42, Kind = "status", Key = 0x48, Modifiers = 3,
            Bindings = targets, Candidates = candidates, Detail = new string('项', 512) };
        await BossKeyWire.WriteStatusAsync(pages, status, default);
        pages.Position = 0;
        var response = await BossKeyWire.ReadStatusAsync(pages, 42, true, default);
        Check(response.Candidates.SequenceEqual(candidates) && !response.MoreCandidates && pages.Position == pages.Length,
            "最长合法字段下 128 个候选分帧往返不丢失顺序");
        pages.Position = 0;
        await RejectAsync<InvalidDataException>(() => BossKeyWire.ReadStatusAsync(pages, 42, false, default), "非枚举回复拒绝多页数据");
        pages.Position = 0;
        pages.SetLength(pages.Length - 1);
        await RejectAsync<EndOfStreamException>(() => BossKeyWire.ReadStatusAsync(pages, 42, true, default), "最后一页截断不提交前几页");
    }

    private static void Preferences(string root)
    {
        string good = Path.Combine(root,"good");
        if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            Check(MediaTools.Core.AppPaths.IsPathWithinTestRoot(good), "夹具位于专用隔离目录");
            var isolated = new BossKeyPreferences(good);
            Check(isolated.IsIsolatedReadOnly && !isolated.CanSave && !isolated.HasSaved, "隔离模式不读取正式偏好");
            Reject<InvalidOperationException>(() => isolated.Save(BossKeyChord.Default), "隔离模式拒绝落盘");
            Check(!Directory.Exists(good), "拒绝写入不创建目录");
            return;
        }
        Directory.CreateDirectory(root);
        var preferences = new BossKeyPreferences(good);
        Check(preferences.CanSave && preferences.Saved == BossKeyChord.Default, "独立热键缺省且可保存");
        Check(!Directory.Exists(good), "加载缺省不创建目录");
        Check(!preferences.HasSaved, "缺文件默认值不冒称已保存");
        var chord = new BossKeyChord(2, 0x0D); preferences.Save(chord);
        Check(File.Exists(Path.Combine(good,"bosskey.json")), "仅写bosskey独立文件");
        Check(new BossKeyPreferences(good).Saved == chord, "落盘重读一致");
        Check(preferences.HasSaved && new BossKeyPreferences(good).HasSaved, "保存成功与重读均确认已保存");
        Check(Directory.GetFiles(good).Length == 1, "原子保存无临时文件残留");
        byte[] original = File.ReadAllBytes(Path.Combine(good,"bosskey.json"));
        Reject<ArgumentException>(() => preferences.Save(new BossKeyChord(0,0x41)), "不保存非法键");
        Check(original.SequenceEqual(File.ReadAllBytes(Path.Combine(good,"bosskey.json"))), "非法键不改已有文件");
        var missing = new BossKeyPreferences(null); Check(!missing.CanSave && missing.LoadError is not null, "目录不可用明确只读");
        Reject<InvalidOperationException>(() => missing.Save(chord), "只读拒绝覆盖");
        string broken=Path.Combine(root,"broken"); Directory.CreateDirectory(broken);
        string file=Path.Combine(broken,"bosskey.json"); File.WriteAllText(file,"not-json");
        var corrupt=new BossKeyPreferences(broken); Check(!corrupt.CanSave && corrupt.LoadError is not null,"坏JSON不静默可写");
        Reject<InvalidOperationException>(()=>corrupt.Save(chord),"坏文件不得覆盖");
        Check(File.ReadAllText(file)=="not-json","坏文件原字节保留");
        const string noVersion = "{\"Modifiers\":3,\"Key\":72}";
        File.WriteAllText(file, noVersion);
        var missingVersion = new BossKeyPreferences(broken);
        Check(missingVersion.LoadError is not null && !missingVersion.CanSave && !missingVersion.HasSaved, "配置缺显式版本只读且不冒称已保存");
        Reject<InvalidOperationException>(() => missingVersion.Save(chord), "配置缺版本拒绝覆盖");
        Check(File.ReadAllText(file) == noVersion, "配置缺版本原字节保留");
        File.WriteAllText(file,"{\"Version\":1,\"Modifiers\":0,\"Key\":65}");
        Check(new BossKeyPreferences(broken).LoadError is not null,"非法持久化组合明确拒绝");
        const string futureVersion = "{\"Version\":3,\"Modifiers\":3,\"Key\":72}";
        File.WriteAllText(file, futureVersion);
        var unsupported = new BossKeyPreferences(broken);
        Check(unsupported.LoadError is not null && !unsupported.CanSave && !unsupported.HasSaved, "未知持久化版本明确拒绝");
        Reject<InvalidOperationException>(() => unsupported.Save(chord), "未知持久化版本禁止覆盖");
        Check(File.ReadAllText(file) == futureVersion, "未知持久化版本原字节保留");
        string blocked=Path.Combine(root,"blocked"); File.WriteAllText(blocked,"file-not-directory");
        var cannotSave=new BossKeyPreferences(blocked);
        Reject<IOException>(()=>cannotSave.Save(chord),"真实落盘失败可见");
        Check(cannotSave.Saved==BossKeyChord.Default,"保存失败不推进已保存快照");
        Check(!cannotSave.HasSaved, "首次保存失败不冒称已有落盘文件");
        File.Delete(Path.Combine(good, "bosskey.json"));
        Directory.CreateDirectory(Path.Combine(good, "bosskey.json"));
        Reject<IOException>(() => preferences.Save(new BossKeyChord(3, 0x4A)), "已有保存后的覆盖失败可见");
        Check(preferences.HasSaved && preferences.Saved == chord, "再次保存失败保留上次成功快照");
    }
    public static async Task<int> Main(string[] args)
    {
        Sessions(); await StartupAndRecording(); await Protocol(); Preferences(args[0]);
        Console.WriteLine($"老板键生产纯逻辑：{_count} assertions PASS；没有调用Win32、UAC、真实管道或热键。");
        return 0;
    }
}
