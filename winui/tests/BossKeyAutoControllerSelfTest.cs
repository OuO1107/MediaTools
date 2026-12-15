#nullable enable

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Windows.BossKey;

// 仅本测试编译时替换Win32边界；生产平台类型检查另编真实BossKeyNative，绝不把本夹具当身份核验实测。
namespace MediaTools.Windows.BossKey
{
    internal static class BossKeyNative
    {
        internal static int RecoveryCalls, PeerIdCalls, PeerChecks, ProcessChecks;
        internal static bool RejectPeer;
        internal static void Reset() { RecoveryCalls = PeerIdCalls = PeerChecks = ProcessChecks = 0; RejectPeer = false; }
        public static NamedPipeServerStream CreateLocalPipe(string name) => new(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        public static int GetPipeClientProcessId(PipeStream pipe) { PeerIdCalls++; return Environment.ProcessId; }
        public static string CurrentSid() => "fixture-sid";
        public static void VerifyPipePeer(PipeStream pipe, int expectedPid, bool server)
        {
            PeerChecks++;
            if (RejectPeer || !server || expectedPid != Environment.ProcessId) throw new InvalidDataException("fixture peer rejected");
        }
        public static void VerifyProcess(Process process, long ticks, string sid)
        {
            ProcessChecks++;
            if (process.Id != Environment.ProcessId || ticks != process.StartTime.ToUniversalTime().Ticks || sid != "fixture-sid")
                throw new InvalidOperationException("fixture process rejected");
        }
        public static string RecoverOwnWindow(nint window, out bool? hidden) { RecoveryCalls++; hidden = false; return "fixture recovery"; }
    }
}

internal static class BossKeyAutoControllerSelfTest
{
    private static int _count;
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("断言失败：" + label);
        _count++; Console.WriteLine("PASS " + label);
    }
    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task Until(Func<bool> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!predicate()) await Task.Delay(20, deadline.Token);
    }
    private sealed class Endpoint : IDisposable
    {
        private readonly string _directory;
        private readonly CancellationTokenSource _shutdown = new();
        internal int Triggers;
        internal bool BlockHello, WrongHello, HoldStopEof, ExtraStopData;
        internal BossKeyLaunchParameters? Launch;
        internal Task Client { get; private set; } = Task.CompletedTask;
        internal TaskCompletionSource<bool> HelloSeen = Signal(), AllowHello = Signal(), StopReplied = Signal(), AllowStopEof = Signal();
        internal Endpoint(string directory) => _directory = directory;
        internal Task Trigger(CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Triggers++;
            Launch = BossKeyLaunchParameters.Read(Path.Combine(_directory, "bosskey-launch.json"));
            Client = Task.Run(Run);
            return Task.CompletedTask;
        }
        private async Task Run()
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", Launch!.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(_shutdown.Token);
                while (true)
                {
                    BossKeyPacket request = await BossKeyWire.ReadAsync(pipe, _shutdown.Token);
                    if (request.Kind == "hello")
                    {
                        HelloSeen.TrySetResult(true);
                        if (BlockHello) await AllowHello.Task.WaitAsync(_shutdown.Token);
                    }
                    await BossKeyWire.WriteAsync(pipe, new BossKeyPacket {
                        Id = request.Id + (WrongHello && request.Kind == "hello" ? 1 : 0), Kind = "status", Ok = true,
                        Modifiers = request.Modifiers, Key = request.Key, Registered = request.Kind != "stop", Detail = "fixture status"
                    }, _shutdown.Token);
                    if (request.Kind == "stop")
                    {
                        if (ExtraStopData) await pipe.WriteAsync(new byte[] { 42 }, _shutdown.Token);
                        StopReplied.TrySetResult(true);
                        if (HoldStopEof) await AllowStopEof.Task.WaitAsync(_shutdown.Token);
                        return;
                    }
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                // GUI关闭、身份拒绝或注入断管会终止夹具客户端，这是预期退出；其他异常继续传播使测试失败。
            }
        }
        public void Dispose() => _shutdown.Cancel();
    }

    private static async Task Failures(string root)
    {
        foreach (bool notRegistered in new[] { true, false })
        {
            BossKeyNative.Reset(); int calls = 0;
            using var controller = new BossKeyController((nint)987, Path.Combine(root, notRegistered ? "missing-task" : "trigger-failed"), _ => {
                calls++;
                if (notRegistered) throw new Win32Exception(2);
                throw new InvalidOperationException("fixture task exit 1");
            }, TimeSpan.FromSeconds(2));
            await controller.AutomaticStart;
            Check(controller.Snapshot.Lifecycle == "未启动" && !controller.Snapshot.Connected && controller.Snapshot.CanStart,
                "未注册/触发失败静默回未启动，手动按钮可用");
            Check(BossKeyNative.RecoveryCalls == 0, "启动失败不显示最小化主窗");
            await Task.Delay(1150);
            Check(calls == 1 && controller.Snapshot.Lifecycle == "未启动", "看护tick不自动重试计划任务");
            await controller.StartAsync(); // 本测试输出没有agent exe，只验证手动入口确实可再次进入。
            Check(controller.Snapshot.Detail.Contains("缺少bosskey-agent"), "自动失败后手动runas入口仍可进入原文件检查");
            Check(calls == 1, "手动兜底不再次触发计划任务");
        }
        BossKeyNative.Reset(); int timeoutCalls = 0;
        using (var timeout = new BossKeyController((nint)987, Path.Combine(root, "timeout"), _ => {
            timeoutCalls++; return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(100)))
        {
            await timeout.AutomaticStart;
            Check(timeout.Snapshot.Lifecycle == "未启动" && timeout.Snapshot.CanStart && timeoutCalls == 1, "连接超时静默回落");
            Check(BossKeyNative.RecoveryCalls == 0 && BossKeyNative.PeerChecks == 0, "连接前失败不恢复窗口、不伪造身份核验");
        }
        using (var triggerTimeout = new BossKeyController((nint)987, Path.Combine(root, "trigger-timeout"),
            token => Task.Delay(Timeout.Infinite, token), TimeSpan.FromMilliseconds(100)))
        {
            await triggerTimeout.AutomaticStart;
            Check(triggerTimeout.Snapshot.Lifecycle == "未启动" && triggerTimeout.Snapshot.CanStart, "任务触发等待也受超时控制");
        }
        int skipped = 0;
        using (var unavailable = new BossKeyController((nint)987, null, _ => { skipped++; return Task.CompletedTask; }, TimeSpan.FromSeconds(1)))
        {
            await unavailable.AutomaticStart;
            Check(unavailable.Snapshot.Lifecycle == "未启动" && unavailable.Snapshot.CanStart && skipped == 0, "目录不可用时不触发任务不回退其他目录");
        }
        string corrupt = Path.Combine(root, "corrupt-preferences"); Directory.CreateDirectory(corrupt);
        File.WriteAllText(Path.Combine(corrupt, "bosskey.json"), "preserve-bad-file");
        using (var preferences = new BossKeyController((nint)987, corrupt, _ => { skipped++; return Task.CompletedTask; }, TimeSpan.FromSeconds(1)))
        {
            await preferences.AutomaticStart;
            Check(preferences.Snapshot.Lifecycle == "未启动" && skipped == 0, "既有偏好读取错误阻止自动启动且不触发UAC");
            Check(File.ReadAllText(Path.Combine(corrupt, "bosskey.json")) == "preserve-bad-file", "坏偏好保留原字节");
        }
    }

    private static void StartNotices()
    {
        var chord = BossKeyChord.Default;
        var target = new BossKeyBinding { Handle = 123 };
        var expected = new[] { target };
        var ready = new BossKeyViewState("运行中", "热键已注册", true, false, chord, true, false, false, true, 0)
            { Bindings = expected };
        Check(ready.StartWarning(chord, expected) is null, "注册成功且目标已定位时允许报告成功");
        Check((ready with { Registered = false, Ok = false, Error = 1409, Detail = "热键被占用" }).StartWarning(chord, expected) == "热键被占用",
            "已连接但注册失败保留守护原因");
        Check((ready with { Registered = false }).StartWarning(chord, expected) is not null
            && (ready with { Suspended = true }).StartWarning(chord, expected) is not null
            && (ready with { Ok = false }).StartWarning(chord, expected) is not null
            && (ready with { Error = 170 }).StartWarning(chord, expected) is not null
            && ready.StartWarning(new BossKeyChord(3, 0x4A), expected) is not null, "热键未注册、暂停、应用异常或实际热键不符均不报成功");
        Check((ready with { Bindings = [] }).StartWarning(chord, expected) is not null
            && ready.StartWarning(chord, [new BossKeyBinding { Handle = 123 }]) is not null, "绑定缺失或标识不符不能报成功");
        Check((ready with { Bindings = [target with { Handle = 0 }] }).StartWarning(chord, expected) is not null
            && (ready with { Bindings = [target with { NeedsReselection = true }] }).StartWarning(chord, expected) is not null,
            "窗口未定位或匹配冲突不能报成功");
    }

    private static async Task ManualDuringHello(string root)
    {
        BossKeyNative.Reset();
        string directory = Path.Combine(root, "manual-during-hello");
        using var endpoint = new Endpoint(directory) { BlockHello = true };
        using var controller = new BossKeyController((nint)987, directory, endpoint.Trigger, TimeSpan.FromSeconds(20));
        await endpoint.HelloSeen.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await controller.StartAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await controller.AutomaticStart.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!controller.Snapshot.Connected && !controller.Snapshot.CanStart && controller.Snapshot.Detail.Contains("已取消自动握手"),
            "手动启动在 3 秒内打断 20 秒自动握手，旧连接未断开时禁止重拉");
        Check(endpoint.Triggers == 1 && BossKeyNative.RecoveryCalls == 0, "取消已核验握手不重复触发任务、不恢复窗口");
        endpoint.Dispose();
        await endpoint.Client.WaitAsync(TimeSpan.FromSeconds(3));
        await Until(() => controller.Snapshot.CanStart);
        Check(!controller.Snapshot.Connected, "原连接真实断开后才恢复手动启动");
    }

    private static async Task Connected(string root)
    {
        BossKeyNative.Reset(); string directory = Path.Combine(root, "connected");
        using var endpoint = new Endpoint(directory) { BlockHello = true, HoldStopEof = true };
        using var controller = new BossKeyController((nint)987, directory, endpoint.Trigger, TimeSpan.FromSeconds(3));
        await endpoint.HelloSeen.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(controller.Snapshot.Lifecycle == "启动中" && !controller.Snapshot.Connected && !controller.Snapshot.CanStart,
            "触发返回及管道连接都不冒称运行中，等待hello回执");
        Check(endpoint.Launch!.MainPid == Environment.ProcessId && endpoint.Launch.MainHwnd == 987
            && endpoint.Launch.MainStartTicksUtc == Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks, "先落盘本次PID/ticks/HWND再触发任务");
        Check(BossKeyNative.PeerIdCalls == 1 && BossKeyNative.PeerChecks == 1 && BossKeyNative.ProcessChecks == 1,
            "计划任务路径从管道取PID，再进入既有PID与进程校验边界");
        endpoint.AllowHello.TrySetResult(true); await controller.AutomaticStart;
        Check(controller.Snapshot.Connected && controller.Snapshot.Lifecycle == "运行中" && controller.Snapshot.Registered, "仅hello匹配回执后上线");
        await controller.StartAsync();
        Check(endpoint.Triggers == 1 && controller.Snapshot.Connected, "在线手动启动不生成第二个agent");
        Task<BossKeyPacket?> stop = controller.CommandAsync("stop");
        await endpoint.StopReplied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!stop.IsCompleted && !controller.Snapshot.CanStart, "stop回执未等于退出，EOF前不放开重拉");
        endpoint.AllowStopEof.TrySetResult(true); await stop; await endpoint.Client;
        Check(!controller.Snapshot.Connected && controller.Snapshot.CanStart && controller.Snapshot.Lifecycle == "已退出", "任务agent以管道EOF确认停止并开放手动兜底");
        await Task.Delay(1150);
        Check(endpoint.Triggers == 1 && controller.Snapshot.Lifecycle == "已退出", "停止后不自动重拉");
    }

    private static async Task UnconfirmedDisconnect(string root)
    {
        foreach (bool extraData in new[] { true, false })
        {
            BossKeyNative.Reset(); string directory = Path.Combine(root, extraData ? "stop-extra-data" : "stop-no-eof");
            using var endpoint = new Endpoint(directory) { HoldStopEof = true, ExtraStopData = extraData };
            using var controller = new BossKeyController((nint)987, directory, endpoint.Trigger, TimeSpan.FromSeconds(2));
            await controller.AutomaticStart;
            BossKeyPacket? response = await controller.CommandAsync("stop");
            Check(response is null && controller.Snapshot.Lifecycle == "连接中断" && !controller.Snapshot.CanStart,
                "stop后多余数据或EOF超时不假称退出、不允许重拉");
            await controller.StartAsync();
            Check(controller.Snapshot.Lifecycle == "连接中断" && endpoint.Triggers == 1,
                "未确认管道断开时手动入口也不拉第二个agent");
            endpoint.AllowStopEof.TrySetResult(true); await endpoint.Client;
            await Until(() => controller.Snapshot.CanStart);
            Check(controller.Snapshot.Lifecycle == "已退出" && !controller.Snapshot.Connected,
                "迟到的真实EOF确认退出后才恢复手动启动");
        }
        string closingDirectory = Path.Combine(root, "exit-while-waiting-eof");
        using var closingEndpoint = new Endpoint(closingDirectory) { HoldStopEof = true, ExtraStopData = true };
        using var closing = new BossKeyController((nint)987, closingDirectory, closingEndpoint.Trigger, TimeSpan.FromSeconds(2));
        await closing.AutomaticStart; await closing.CommandAsync("stop");
        closing.Dispose();
        Check(!closing.Snapshot.Connected && !closing.Snapshot.CanStart, "GUI在断管确认中退出不重新开放启动");
        closingEndpoint.Dispose(); await closingEndpoint.Client.WaitAsync(TimeSpan.FromSeconds(3));
        Check(closingEndpoint.Triggers == 1, "退出取消断管等待且不重拉小进程");
    }

    private static async Task Disconnects(string root)
    {
        foreach (bool wrongHello in new[] { false, true })
        {
            BossKeyNative.Reset(); BossKeyNative.RejectPeer = !wrongHello;
            string directory = Path.Combine(root, wrongHello ? "wrong-hello" : "wrong-peer");
            using var endpoint = new Endpoint(directory) { WrongHello = wrongHello };
            using var controller = new BossKeyController((nint)987, directory, endpoint.Trigger, TimeSpan.FromSeconds(2));
            await controller.AutomaticStart;
            Check(!controller.Snapshot.Connected && (wrongHello
                ? controller.Snapshot.Lifecycle == "连接中断" && !controller.Snapshot.CanStart
                : controller.Snapshot.Lifecycle == "未启动" && controller.Snapshot.CanStart),
                "身份拒绝不冒称上线，已核验对端的hello失败在EOF前禁止重拉");
            Check(BossKeyNative.RecoveryCalls == 0 && endpoint.Triggers == 1, "握手失败无恢复窗口或runas回退");
            endpoint.Dispose(); await endpoint.Client;
            if (wrongHello) await Until(() => controller.Snapshot.CanStart);
        }
        BossKeyNative.Reset(); string connected = Path.Combine(root, "disconnected");
        using (var endpoint = new Endpoint(connected))
        using (var controller = new BossKeyController((nint)987, connected, endpoint.Trigger, TimeSpan.FromSeconds(2)))
        {
            await controller.AutomaticStart;
            endpoint.Dispose(); await endpoint.Client;
            await Until(() => !controller.Snapshot.Connected && controller.Snapshot.CanStart);
            Check(controller.Snapshot.CanStart && BossKeyNative.RecoveryCalls > 0, "在线管道EOF触发离线及普通权限窗口自救");
            Check(endpoint.Triggers == 1, "异常断联不自动循环拉起");
        }
        BossKeyNative.Reset(); string exiting = Path.Combine(root, "gui-exit");
        using (var endpoint = new Endpoint(exiting))
        {
            var controller = new BossKeyController((nint)987, exiting, endpoint.Trigger, TimeSpan.FromSeconds(2));
            await controller.AutomaticStart; controller.Dispose();
            await endpoint.Client.WaitAsync(TimeSpan.FromSeconds(3));
            Check(endpoint.Triggers == 1, "GUI退出关闭管道，客户端读取EOF不常驻");
        }
        var triggered = Signal();
        var closing = new BossKeyController((nint)987, Path.Combine(root, "exit-during-trigger"), async token => {
            triggered.TrySetResult(true); await Task.Delay(Timeout.Infinite, token);
        }, TimeSpan.FromSeconds(3));
        await triggered.Task; closing.Dispose(); await closing.AutomaticStart;
        Check(!closing.Snapshot.Connected && !closing.Snapshot.CanStart, "GUI在触发中退出会取消该次尝试，不留下在线状态");
    }

    public static async Task<int> Main(string[] args)
    {
        ProcessStartInfo start = BossKeyController.ScheduledTaskStartInfo();
        Check(!start.UseShellExecute && start.CreateNoWindow && string.IsNullOrEmpty(start.Verb), "计划任务触发不提权、不弹控制台");
        Check(start.ArgumentList.SequenceEqual(new[] { "/Run", "/TN", "MediaTools-BossKeyAgent" }), "固定任务名与无凭据本机触发参数");
        Check(Path.GetFileName(start.FileName) == "schtasks.exe", "使用系统任务触发器，不把GUI当agent启动器");
        Check(BossKeyController.HandshakeBudget >= TimeSpan.FromSeconds(30),
            "控制器握手预算必须覆盖守护进程 30s 的 hello 预算");
        ProcessStartInfo register = BossKeyTaskRegistration.Create(@"C:\Program Files\MediaTools\bosskey-agent\MediaTools.BossKeyAgent.exe", @"C:\Users\x\settings");
        Check(!register.UseShellExecute && register.CreateNoWindow, "计划任务注册同样静默执行");
        Check(register.ArgumentList.Contains("/RL") && register.ArgumentList.Contains("HIGHEST"),
            "计划任务注册带 /RL HIGHEST，从根上消灭「实际注册为无」");
        Check(register.ArgumentList.Contains("/F") && register.ArgumentList.Contains("/TN")
            && register.ArgumentList.Contains(BossKeyTaskRegistration.TaskName), "注册固定任务名并可覆盖旧定义");
        string trigger = register.ArgumentList[register.ArgumentList.IndexOf("/TR") + 1];
        Check(trigger.Contains("--params-file", StringComparison.Ordinal)
            && trigger.Contains("bosskey-launch.json", StringComparison.Ordinal)
            && trigger.Contains("MediaTools.BossKeyAgent.exe", StringComparison.Ordinal),
            "任务动作直接带交接文件，守护进程无需交互参数");
        bool missingAgentNamed = false;
        try { BossKeyController.ResolveAgentPath(); }
        catch (FileNotFoundException error) { missingAgentNamed = error.Message.Contains("缺少bosskey-agent", StringComparison.Ordinal); }
        catch (Exception) { }
        Check(missingAgentNamed || File.Exists(BossKeyController.ResolveAgentPath()),
            "守护进程定位失败时文案仍可诊断（或真实存在可直接启动）");
        StartNotices();
        if (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            Check(MediaTools.Core.AppPaths.IsPathWithinTestRoot(args[0]), "夹具目录在隔离根内");
            BossKeyController.TestIsolationProbe = () => MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            int triggered = 0;
            using var controller = new BossKeyController(0, args[0], _ => { triggered++; return Task.CompletedTask; }, TimeSpan.FromSeconds(1));
            await controller.AutomaticStart;
            await Task.Delay(1150);
            Check(triggered == 0 && !controller.Snapshot.Connected && controller.Preferences.IsIsolatedReadOnly,
                "隔离模式启动和看护均不触发任务");
            Check(!Directory.Exists(args[0]), "隔离模式不创建交接文件或设置目录");
            var state = new BossKeyViewState("运行中", "占用", true, false, BossKeyChord.Default, false, false, false, false, 1409);
            Check(state.Summary == "未注册" && !state.IsArmed, "连接成功但注册失败不能显示守护中");
            Check((state with { Suspended = true }).Summary == "已暂停", "录制暂停状态独立显示");
            Check((state with { Connected = false, Lifecycle = "连接中断" }).Summary == "连接中断", "断连不能显示守护中");
            Check((state with { Registered = true }).Summary == "守护中" && (state with { Hidden = true }).Summary == "已隐藏", "注册和隐藏状态分别显示");
            Console.WriteLine($"隔离控制器夹具：{_count} assertions PASS，未创建管道或启动进程。");
            return 0;
        }
        Directory.CreateDirectory(args[0]);
        await Failures(args[0]); await ManualDuringHello(args[0]); await Connected(args[0]); await UnconfirmedDisconnect(args[0]); await Disconnects(args[0]);
        Console.WriteLine($"自动启动controller夹具：{_count} assertions PASS；真实管道仅用于本机夹具，不是Windows身份/计划任务验证。");
        return 0;
    }
}
