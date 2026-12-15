#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Windows.BossKey;

internal static class Stage5BossKeyMultiTargetSelfTest
{
    private static int _assertions;
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("断言失败：" + label);
        _assertions++;
        Console.WriteLine("PASS " + label);
    }

    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, label); return; }
        throw new InvalidOperationException("未拒绝：" + label);
    }

    private static BossKeyBinding Window(int id, string process, int pid) => new()
    {
        Id = id.ToString("x32"), ProcessPath = @"C:\Apps\" + process, ProcessStartTicks = 638900000000000000 + pid,
        ProcessId = pid, Handle = 1000 + id, Title = "窗口 " + id, ClassName = "MainWindow"
    };

    private sealed class WindowActions : IBossKeyWindowActions
    {
        internal BossKeyBinding[] Windows = Array.Empty<BossKeyBinding>();
        internal readonly Dictionary<long, bool> Visible = new();
        internal readonly List<string> Calls = new();
        internal readonly List<int> MutedProcessIds = new();
        internal long FailRestoreHandle;
        internal int CaptureCount, EnumerationCount, EnumerationDelayMs;
        internal ManualResetEventSlim? PrepareEntered;
        internal ManualResetEventSlim? ReleasePrepare;
        public bool HasEffects { get; private set; }
        public bool RetryOnStartup, FailCheckpoint, DeferredShow;
        public void SetRecoveryPolicy(bool retryOnStartup) => RetryOnStartup = retryOnStartup;
        public void Checkpoint() { if (FailCheckpoint) throw new IOException("模拟写账失败"); }
        public bool RestoreImmediate(BossKeyWindowSnapshot snapshot, out int error)
        {
            error = 0;
            return DeferredShow || Restore(snapshot, out error);
        }
        public bool IsRestoreConfirmed(BossKeyWindowSnapshot snapshot) => Visible[snapshot.Window.Handle];
        public BossKeyBinding[] Enumerate()
        {
            EnumerationCount++;
            if (EnumerationDelayMs > 0) Thread.Sleep(EnumerationDelayMs);
            return Windows.ToArray();
        }
        public BossKeyBinding? GetOwnWindow() => null;
        public bool Capture(BossKeyBinding window, out BossKeyWindowSnapshot? snapshot, out int error)
        {
            CaptureCount++;
            snapshot = new BossKeyWindowSnapshot(window, Visible[window.Handle]); error = 0; return Visible[window.Handle];
        }
        public bool Hide(BossKeyWindowSnapshot snapshot, out int error)
        {
            Calls.Add("hide:" + snapshot.Window.ProcessId); Visible[snapshot.Window.Handle] = false; error = 0; return true;
        }
        public bool Restore(BossKeyWindowSnapshot snapshot, out int error)
        {
            if (snapshot.Window.Handle == FailRestoreHandle) { error = 5; return false; }
            Calls.Add("restore:" + snapshot.Window.ProcessId); Visible[snapshot.Window.Handle] = (bool)snapshot.State; error = 0; return true;
        }
        public string Prepare(BossKeyBinding[] windows, bool hideTray, bool pauseMedia = true)
        {
            Calls.Add("prepare");
            if (pauseMedia)
            {
                MutedProcessIds.AddRange(windows.Select(window => window.ProcessId).Distinct());
                HasEffects = true;
                PrepareEntered?.Set();
                ReleasePrepare?.Wait(TimeSpan.FromSeconds(2));
            }
            return "";
        }
        public bool RecoverEffects(out string warning)
        {
            Calls.Add("restore-audio"); MutedProcessIds.Clear(); HasEffects = false; warning = ""; return true;
        }
    }

    private sealed class Platform(WindowActions actions) : IBossKeyTargetPlatform
    {
        private readonly Dictionary<int, BossKeyChord> _registered = new();
        public BossKeyTargets Targets { get; } = new(actions);
        public bool IsVisible => true;
        public int RegisteredId => _registered.Keys.Single();
        public bool FailNextRegistration { get; set; }
        public bool Register(int id, BossKeyChord chord, out int error)
        {
            if (FailNextRegistration) { FailNextRegistration = false; error = 1409; return false; }
            _registered[id] = chord; error = 0; return true;
        }
        public bool Unregister(int id, out int error) { error = 0; return _registered.Remove(id); }
        public bool Hide(out int error, out string detail) { error = 0; detail = ""; return Targets.Hide(out error, out detail); }
        public bool Restore(out int error, out string detail) { error = 0; detail = ""; return Targets.Restore(out error, out detail); }
        public BossKeyBinding[] Enumerate() => actions.Enumerate();
        public BossKeyBinding? GetForeground() => null;
    }

    private static void Preferences(string root)
    {
        string directory = Path.Combine(root, "legacy"); Directory.CreateDirectory(directory);
        BossKeyBinding legacy = Window(1, "editor.exe", 1101);
        string file = Path.Combine(directory, "bosskey.json");
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new
        {
            Version = 1, Modifiers = 3u, Key = 0x48u, Binding = legacy,
            Options = new BossKeyOptions { RestoreOnExit = false, MatchByProcessName = true }
        }));
        var migrated = new BossKeyPreferences(directory);
        if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            Check(migrated.IsIsolatedReadOnly && !migrated.CanSave && migrated.Bindings.Length == 0, "隔离不加载单目标配置");
            Reject<InvalidOperationException>(() => migrated.Save(BossKeyChord.Default), "隔离禁止迁移写回");
            Check(System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("Version").GetInt32() == 1,
                "隔离保留旧版夹具原文件");
            return;
        }
        Check(migrated.LoadError is null && migrated.Bindings.Length == 1 && migrated.Bindings[0].ProcessId == legacy.ProcessId,
            "历史单目标字段自动迁移为一项目标集合");
        Check(migrated.Saved == BossKeyChord.Default && !migrated.Options.RestoreOnExit, "迁移保留旧热键和保护偏好");
        Check(System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("Version").GetInt32() == 4,
            "迁移原子写入当前集合格式");

        BossKeyBinding first = Window(2, "editor.exe", 1102), second = Window(3, "audio.exe", 1103);
        BossKeyPreset chill = new() { Name = "摸鱼组", TargetWindows = new[] { first } };
        BossKeyPreset edit = new() { Name = "剪辑组", TargetWindows = new[] { first, second } };
        migrated.SaveSceneConfiguration(new[] { first, second }, migrated.Options, new[] { chill, edit }, edit.Id);
        var reloaded = new BossKeyPreferences(directory);
        Check(reloaded.Bindings.Length == 2, "多目标签表保存并重载");
        Check(reloaded.Presets.Length == 2 && reloaded.SelectedPresetId == edit.Id, "新增预设和当前预设持久化");
        BossKeyPreset renamed = edit with { Name = "剪辑组正式版" };
        reloaded.SaveSceneConfiguration(reloaded.Bindings, reloaded.Options, new[] { chill, renamed }, renamed.Id);
        var renamedLoad = new BossKeyPreferences(directory);
        Check(renamedLoad.Presets.Single(p => p.Id == edit.Id).Name == "剪辑组正式版", "重命名预设持久化");
        renamedLoad.SaveSceneConfiguration(renamedLoad.Presets[0].TargetWindows, renamedLoad.Options,
            new[] { renamed }, renamed.Id);
        var deletedLoad = new BossKeyPreferences(directory);
        BossKeyPreset remaining = renamed with { Id = Guid.NewGuid().ToString("N"), Name = "常用组合" };
        deletedLoad.SaveSceneConfiguration(remaining.TargetWindows, deletedLoad.Options, new[] { remaining }, remaining.Id);
        var afterDelete = new BossKeyPreferences(directory);
        Check(afterDelete.Presets.Length == 1 && afterDelete.SelectedPresetId == remaining.Id
            && afterDelete.Bindings.SequenceEqual(remaining.TargetWindows), "删除预设并切换到剩余预设");
        afterDelete.Save(new BossKeyChord(3, 0x4A));
        var changedKey = new BossKeyPreferences(directory);
        Check(changedKey.Saved.Key == 0x4A && changedKey.Presets.Length == 1 && changedKey.SelectedPresetId == remaining.Id, "改热键仍保留全部场景和选择");
        changedKey.Presets[0].TargetWindows[0] = legacy;
        Check(changedKey.Presets[0].TargetWindows[0] != legacy, "预设读取返回深拷贝避免外部改写设置");
        changedKey.SaveSceneConfiguration(Array.Empty<BossKeyBinding>(), changedKey.Options, Array.Empty<BossKeyPreset>(), "");
        var cleared = new BossKeyPreferences(directory);
        Check(cleared.Bindings.Length == 0 && cleared.Presets.Length == 0 && cleared.SelectedPresetId == "", "删除最后场景和清空绑定后仍可重载");
        foreach (int version in new[] { 1, 2 })
        {
            string migrationDirectory = Path.Combine(root, "v" + version);
            Directory.CreateDirectory(migrationDirectory);
            File.WriteAllText(Path.Combine(migrationDirectory, "bosskey.json"), System.Text.Json.JsonSerializer.Serialize(new { Version = version, Modifiers = 3u, Key = 0x48u, Bindings = new[] { first, second }, Options = new BossKeyOptions() }));
            var migratedCollection = new BossKeyPreferences(migrationDirectory);
            Check(migratedCollection.LoadError is null && migratedCollection.Bindings.Length == 2, $"版本{version}旧集合无损迁移");
        }
    }

    private static void Targets()
    {
        BossKeyBinding[] saved = { Window(1, "editor.exe", 1001), Window(2, "audio.exe", 1002), Window(3, "chat.exe", 1003) };
        BossKeyBinding[] restarted = { Window(11, "editor.exe", 2001) with { Title = saved[0].Title }, Window(12, "audio.exe", 2002), Window(13, "chat.exe", 2003) };
        BossKeyBinding? matched = BossKeyTargets.Resolve(saved[0], restarted);
        Check(matched is not null && matched.ProcessId == 2001 && matched.Handle != saved[0].Handle,
            "进程重启后依进程名与标题找回新PID窗口");
        Check(matched?.Id == saved[0].Id, "候选窗口匹配沿用已保存ID使弹窗正确回显");
        Check(BossKeyTargets.Resolve(saved[0], restarted.TakeLast(1)) is null, "不同进程名不会被错误匹配");
        BossKeyBinding moved = restarted[0] with { ProcessPath = @"D:\Updated\editor.exe" };
        Check(BossKeyTargets.Resolve(saved[0], new[] { moved }, true)?.Handle == moved.Handle, "启用进程名匹配可识别软件路径变更");
        Check(BossKeyTargets.Resolve(saved[0], new[] { moved }, false) is null, "关闭进程名匹配后严格要求原路径");
        Check(BossKeyTargets.Resolve(saved[0], new[] { restarted[0], restarted[0] with { Handle = 9099, ProcessId = 9099 } }) is null, "多实例同标题歧义不抢绑其他窗口");

        var later = saved[0] with { Id = Guid.NewGuid().ToString("N"), Handle = 7001, Title = "在线目标" };
        var resolved = BossKeyTargets.ResolveAll([saved[0], later], [later], true);
        Check(resolved[0].NeedsReselection && resolved[1] == later, "精确匹配优先，冲突项需重选");
        Check(BossKeyTargets.ResolveAll([resolved[0]], [later], true)[0].Handle == 0, "取消勾选后离线项不能认领兄弟窗口");
        var actions = new WindowActions { Windows = saved };
        foreach (BossKeyBinding window in saved) actions.Visible[window.Handle] = true;
        var platform = new Platform(actions); var session = new BossKeySession(platform);
        platform.Targets.Configure(saved, new BossKeyOptions { MatchByProcessName = true, PauseMedia = true }, Array.Empty<BossKeyPreset>(), "");
        session.Apply(BossKeyChord.Default);
        platform.FailNextRegistration = true;
        session.Apply(new BossKeyChord(3, 0x4A));
        Check(session.Chord == BossKeyChord.Default && session.Registered && session.Status(1).Error == 1409,
            "系统占用候选热键失败后原热键继续注册");
        bool hidden = platform.Targets.Hide(out _, out _);
        Check(hidden && platform.Targets.HiddenCount == 3 && actions.Visible.Values.All(value => !value),
            "三窗口批量隐藏并保存完整恢复快照");
        Check(session.Status(2).Presets.Length == 0 && session.Status(2).HiddenCount == 3, "会话回执包含完整集合及待恢复数");
        Reject<InvalidOperationException>(() => platform.Targets.Configure(Array.Empty<BossKeyBinding>(), new BossKeyOptions()), "隐藏期间禁止修改目标或保护配置");
        Check(actions.MutedProcessIds.Order().SequenceEqual(new[] { 1001, 1002, 1003 }), "三目标程序分别静音且目标列表去重");
        actions.FailRestoreHandle = saved[1].Handle;
        Check(!platform.Targets.Restore(out int restoreError, out _) && restoreError == 5 && platform.Targets.HiddenCount == 1, "局部恢复失败保留待恢复快照");
        actions.FailRestoreHandle = 0;
        Check(platform.Targets.Restore(out _, out _) && platform.Targets.HiddenCount == 0
            && actions.Visible.Values.All(value => value), "批量恢复全部窗口并解除静音");
        Check(actions.Calls.IndexOf("restore-audio") < actions.Calls.FindLastIndex(call => call.StartsWith("restore:", StringComparison.Ordinal)),
            "恢复流程先解除静音再逐窗恢复");
        session.Close();
        Check(!session.Registered && actions.Calls.IndexOf("restore-audio") < actions.Calls.LastIndexOf("restore-audio"),
            "关闭会话时保留恢复优先于释放热键");
        platform.Targets.Configure(saved, new BossKeyOptions { PauseMedia = false });
        Check(platform.Targets.Hide(out _, out _) && actions.MutedProcessIds.Count == 0 && !actions.HasEffects, "关闭声音保护后只隐藏窗口不静音");
        Check(platform.Targets.Restore(out _, out _) && actions.Visible.Values.All(value => value), "未静音模式仍可恢复全部窗口");
        BossKeyBinding sibling = saved[0] with { Id = Guid.NewGuid().ToString("N"), Handle = 8888 };
        actions.Windows = saved.Append(sibling).ToArray(); actions.Visible[sibling.Handle] = true;
        platform.Targets.Configure(actions.Windows, new BossKeyOptions());
        Check(platform.Targets.Hide(out _, out _) && platform.Targets.HiddenCount == 4 && actions.MutedProcessIds.Count == 3, "同进程多窗口全部隐藏但仅采样静音一次");
        Check(platform.Targets.Restore(out _, out _) && actions.Visible.Values.All(value => value), "同进程多窗口恢复全部原始可见性");
        actions.Visible[saved[0].Handle] = false;
        platform.Targets.Configure(saved.Take(1).ToArray(), new BossKeyOptions());
        platform.Targets.Hide(out _, out _);
        Check(platform.Targets.Restore(out _, out _) && !actions.Visible[saved[0].Handle], "原本不可见的目标恢复后保持不可见");
    }

    private static void ImmediateHotkeyTransition()
    {
        BossKeyBinding[] windows = { Window(21, "editor.exe", 2021), Window(22, "audio.exe", 2022) };
        var actions = new WindowActions { Windows = windows, PrepareEntered = new ManualResetEventSlim(), ReleasePrepare = new ManualResetEventSlim() };
        foreach (BossKeyBinding window in windows) actions.Visible[window.Handle] = true;
        var platform = new Platform(actions);
        var session = new BossKeySession(platform);
        actions.EnumerationDelayMs = 250;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        platform.Targets.Configure(windows, new BossKeyOptions { PauseMedia = true });
        double configureMs = watch.Elapsed.TotalMilliseconds;
        session.Apply(BossKeyChord.Default);
        int captures = actions.CaptureCount, enumerations = actions.EnumerationCount, id = platform.RegisteredId;
        session.Toggle(id + 1);
        Check(actions.Visible.Values.All(value => value), "过期热键编号不触发隐藏");
        watch.Restart();
        session.Toggle(id);
        double hideMs = watch.Elapsed.TotalMilliseconds;
        Check(actions.PrepareEntered!.Wait(TimeSpan.FromSeconds(2)), "静音保护在窗口隐藏后由后台任务启动");
        Check(hideMs < 500 && actions.CaptureCount == captures + windows.Length && actions.EnumerationCount == enumerations
            && actions.Visible.Values.All(value => !value),
            "热键只复核定位缓存并采集最新窗口状态，不全量枚举");
        try
        {
            watch.Restart();
            session.Toggle(id);
            double restoreMs = watch.Elapsed.TotalMilliseconds;
            Check(restoreMs < 500 && actions.Visible.Values.All(value => value) && actions.HasEffects,
                "后台保护仍阻塞时第二次热键立即恢复全部缓存窗口");
            bool matched = true;
            watch.Restart();
            for (int i = 0; i < 100; i++)
            {
                session.Toggle(id);
                matched &= actions.Visible.Values.All(value => value == (i % 2 == 1));
            }
            double burstMs = watch.Elapsed.TotalMilliseconds;
            Console.WriteLine($"模拟双窗 枚举延迟={actions.EnumerationDelayMs}ms 配置={configureMs:F3}ms 隐藏={hideMs:F3}ms 阻塞中恢复={restoreMs:F3}ms 连按100次={burstMs:F3}ms 新增枚举={actions.EnumerationCount - enumerations} 新增捕获={actions.CaptureCount - captures}");
            Check(matched && burstMs < 500 && actions.EnumerationCount == enumerations && actions.CaptureCount == captures + windows.Length * 51,
                "阻塞中连按100次每次可见性正确，仅隐藏时补采快照");
        }
        finally { actions.ReleasePrepare!.Set(); platform.Targets.DrainEffects(); }
        Check(!platform.Targets.HasHidden && !actions.HasEffects && actions.MutedProcessIds.Count == 0
            && actions.Visible.Values.All(value => value) && actions.Calls.Count(call => call == "prepare") == 1,
            "静音任务解除后仍保留最终恢复状态且不补做过期静音");
        platform.Targets.Configure(windows, new BossKeyOptions { RestoreOnExit = false, PauseMedia = false });
        actions.FailCheckpoint = true;
        session.Toggle(id); platform.Targets.DrainEffects();
        Check(!session.Status(5).Ok && actions.Visible.Values.All(v => v) && !platform.Targets.HasHidden, "意图写失败不隐藏且回执失败");
        actions.FailCheckpoint = false;
        session.Toggle(id); platform.Targets.DrainEffects();
        actions.DeferredShow = true;
        session.Toggle(id); platform.Targets.DrainEffects();
        Check(!session.Status(6).Ok && platform.Targets.HiddenCount == 2, "已投递但不可见不删恢复记录");
        actions.FailRestoreHandle = windows[1].Handle;
        session.Restore(); session.Close(false);
        Check(platform.Targets.HiddenCount == 1 && actions.RetryOnStartup, "显式恢复失败后退出保留重启重试策略");
        actions.FailRestoreHandle = 0;
        session.Restore();
        Check(!session.HasHidden && actions.Visible.Values.All(v => v), "恢复重试成功清账");
        session.Close();
    }

    private static void Protocol()
    {
        var preset = new BossKeyPreset { Name = "常用组合", TargetWindows = new[] { Window(1, "editor.exe", 1001) } };
        var packet = new BossKeyPacket { Kind = "configure", Bindings = preset.TargetWindows, Presets = new[] { preset }, SelectedPresetId = preset.Id };
        packet.Validate();
        var decoded = System.Text.Json.JsonSerializer.Deserialize<BossKeyPacket>(System.Text.Json.JsonSerializer.Serialize(packet))!;
        decoded.Validate();
        Check(decoded.Presets[0].TargetWindows.SequenceEqual(preset.TargetWindows) && decoded.SelectedPresetId == preset.Id, "协议往返保留多窗口场景与选中项");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "configure", SelectedPresetId = null! }.Validate(), "拒绝空引用场景ID且不会空引用崩溃");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "configure", SelectedPresetId = Guid.NewGuid().ToString("N") }.Validate(), "拒绝不存在的选中场景");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "configure", Presets = new[] { preset, preset } }.Validate(), "拒绝重复场景ID");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "configure", Presets = new[] { preset, preset with { Id = Guid.NewGuid().ToString("N"), Name = " 常用组合 " } } }.Validate(), "拒绝去掉首尾空白后重复场景名");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "ping", Presets = new[] { preset } }.Validate(), "心跳不得夹带场景修改");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "configure", Presets = new[] { preset with { Name = new string('长', 41) } } }.Validate(), "拒绝超过40字场景名");
        Reject<InvalidDataException>(() => new BossKeyPacket { Kind = "configure", Presets = new[] { preset with { TargetWindows = new[] { preset.TargetWindows[0], preset.TargetWindows[0] } } } }.Validate(), "拒绝场景内重复窗口ID");
    }

    public static int Main(string[] args)
    {
        if (MediaTools.Core.AppPaths.IsTestIsolationEnabled && !MediaTools.Core.AppPaths.IsPathWithinTestRoot(args[0]))
            throw new IOException("夹具需在隔离测试目录内");
        Preferences(args[0]);
        Targets();
        ImmediateHotkeyTransition();
        Protocol();
        Wire();
        Console.WriteLine($"阶段5老板键多目标自测：{_assertions} assertions PASS。");
        return 0;
    }

    /// <summary>
    /// 握手通道语义：#3 的退出码 1 就是"取消被 ReadExactlyAsync 伪装成 EOF"造成的，
    /// 这里把取消、真 EOF、半帧超时、完整帧四条路径分别钉住。
    /// </summary>
    private static void Wire()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var empty = new MemoryStream();
        bool cancelIsCancel = false;
        try { BossKeyWire.ReadAsync(empty, cancelled.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { cancelIsCancel = true; }
        catch (EndOfStreamException) { }
        Check(cancelIsCancel, "读取已被取消时抛取消，而不是伪装成对端 EOF（退出码1 的根因）");

        bool closedIsEof = false;
        try { BossKeyWire.ReadAsync(empty, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (EndOfStreamException) { closedIsEof = true; }
        Check(closedIsEof, "对端真的关闭时才报 EOF");

        var stalled = new StallStream(BitConverter.GetBytes(64));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        bool halfFrameIsCancel = false;
        try { BossKeyWire.ReadAsync(stalled, timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { halfFrameIsCancel = true; }
        catch (EndOfStreamException) { }
        Check(halfFrameIsCancel, "正文只到一半时超时同样抛取消，不会跨过 6 秒预算直接退出");

        using var buffer = new MemoryStream();
        BossKeyWire.WriteAsync(buffer, new BossKeyPacket { Id = 7, Kind = "hello", Modifiers = 3, Key = 0x48 },
            CancellationToken.None).GetAwaiter().GetResult();
        buffer.Position = 0;
        BossKeyPacket round = BossKeyWire.ReadAsync(buffer, CancellationToken.None).GetAwaiter().GetResult();
        Check(round.Id == 7 && round.Kind == "hello" && round.Chord == BossKeyChord.Default,
            "正常帧仍能一次读满，握手主路径没有回退");

        Check(BossKeyAgentExitException.HandshakeTimeoutExitCode == 3, "握手超时使用独立退出码 3");
        Check(new BossKeyAgentExitException(3).Message.Contains("握手等待超时", StringComparison.Ordinal),
            "退出码 3 直接说人话，不再甩「代码1」");
        Check(new BossKeyAgentExitException(1).Message.Contains("不是握手超时", StringComparison.Ordinal),
            "未预期异常仍保留代码 1 语义");
        Check(new BossKeyAgentExitException(BossKeyIdentityException.AgentExitCode).Message.Contains("身份核验", StringComparison.Ordinal),
            "身份拒绝仍是退出码 10 且文案可诊断");
    }

    /// <summary>只喂 4 字节长度头就卡住的流，用来模拟"主程序迟迟不发 hello"。</summary>
    private sealed class StallStream(byte[] prefix) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_offset < prefix.Length)
            {
                int take = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsSpan(_offset, take).CopyTo(buffer.Span);
                _offset += take;
                return take;
            }
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
