#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using MediaTools.Windows.BossKey;

namespace MediaTools.BossKeyAgent
{
    internal static class BossKeyAgentLoop
    {
        // 守护进程等待 hello 的预算必须覆盖主程序"建管道→写交接文件→提权→JIT→ACL 目录→身份核验"整条链；
        // 原来只有 6 秒，跨过就直接 EndOfStreamException 冒到 catch-all 变成退出码 1。
        internal static readonly TimeSpan HelloBudget = TimeSpan.FromSeconds(30);
        // 已握手后的空闲读取：没有请求是正常状态，到点继续泵消息，不退出。
        internal static readonly TimeSpan IdleBudget = TimeSpan.FromSeconds(6);

        internal static int Run(string[] args)
        {
            if (!OperatingSystem.IsWindows() || !BossKeyNative.IsElevated())
            {
                Program.ReportStartupFailure("启动拒绝：需要 Windows 管理员令牌，未启动窗口控制或管道连接。");
                return BossKeyAgentExitException.ElevationRequiredExitCode;
            }
            if (!BossKeyLaunchParameters.TryParseArguments(args, out var parameters) || parameters is null)
            {
                Program.ReportStartupFailure($"启动拒绝：定位参数无效，参数数量={args.Length}，未启动窗口控制或管道连接。");
                return BossKeyAgentExitException.InvalidParametersExitCode;
            }
            // 计划任务自注册要用到交接文件所在目录；四个位置参数的旧入口没有目录，注册时跳过。
            string? handoffDirectory = args.Length == 2 && args[0] == "--params-file"
                ? Path.GetDirectoryName(Path.GetFullPath(args[1]))
                : null;
            int pid = parameters.MainPid;
            long ticks = parameters.MainStartTicksUtc;
            long hwnd = parameters.MainHwnd;
            using Process parent = Process.GetProcessById(pid);
            BossKeyNative.VerifyProcess(parent, ticks, BossKeyNative.CurrentSid());
            BossKeyNative.VerifyWindow((nint)hwnd, pid);
            using var native = new BossKeyNative((nint)hwnd, pid);
            var session = new BossKeySession(native);
            // Identification SQOS：普通权限服务端不能冒用高权限客户端令牌。
            using var pipe = new NamedPipeClientStream(".", parameters.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            pipe.Connect(15000);
            BossKeyNative.VerifyPipePeer(pipe, pid, false);
            if (session.HasHidden && native.RetryOnStartup) session.Restore(); // 已核验管道后重试失败旧账；有意跳过的不自动恢复。
            using var exitGuard = new BossKeyNative.ExitGuard(session.RestoreForExit);
            // PeekMessage先建立本线程消息队列；所有注册与释放始终留在这一线程。
            BossKeyNative.PeekMessage(out _, 0, 0, 0, 0);
            Task<BossKeyBinding[]>? refresh = null;
            bool greeted = false;
            int previousId = 0;
            try
            {
                while (!parent.HasExited && !exitGuard.Ending)
                {
                    BossKeyPacket request;
                    using (var deadline = new CancellationTokenSource(greeted ? IdleBudget : HelloBudget))
                    {
                        var pending = BossKeyWire.ReadAsync(pipe, deadline.Token);
                        while (!pending.IsCompleted)
                        {
                            if (parent.HasExited || exitGuard.Ending) return 0;
                            Pump(session);
                            if (refresh is { IsCompleted: true })
                            {
                                if (refresh.IsCompletedSuccessfully) native.Targets.Refresh(refresh.Result);
                                else _ = refresh.Exception;
                                refresh = null;
                            }
                            MsgWaitForMultipleObjectsEx(0, 0, 10, 0x04FF, 4);
                        }
                        try { request = pending.GetAwaiter().GetResult(); }
                        catch (OperationCanceledException)
                        {
                            if (parent.HasExited || exitGuard.Ending) return 0;
                            if (greeted) continue; // 空闲期没有请求：继续泵消息，绝不退出。
                            Program.ReportStartupFailure(
                                $"握手等待超时：{HelloBudget.TotalSeconds:0} 秒内没有收到 hello，主程序可能已被关闭或提权被拒；本次未注册热键。");
                            return BossKeyAgentExitException.HandshakeTimeoutExitCode;
                        }
                        catch (EndOfStreamException)
                        {
                            // 主程序先关管道：握手前是"没握上手"，握手后是"主程序正常退出"。
                            if (!greeted)
                            {
                                Program.ReportStartupFailure("握手前主程序已关闭管道，本次未注册热键。");
                                return BossKeyAgentExitException.HandshakeTimeoutExitCode;
                            }
                            return 0;
                        }
                    }
                    if (request.Id <= previousId || request.Kind == "status"
                        || (!greeted && request.Kind != "hello") || (greeted && request.Kind == "hello"))
                        throw new InvalidDataException("老板键握手或请求序号不符。");
                    previousId = request.Id;
                    BossKeyBinding[] candidates = Array.Empty<BossKeyBinding>();
                    if (!greeted)
                    {
                        if (session.HasHidden)
                        {
                            // 旧账阻止换绑定，但不能把 hello 明确关闭的退出保护默认为开启。
                            session.Apply(request.Chord);
                            session.DeferHello(request);
                        }
                        else
                        {
                            session.Configure(request.Bindings, request.Options, request.Presets, request.SelectedPresetId);
                            session.Apply(request.Chord);
                        }
                        greeted = true;
                        // 已拿到管理员令牌：顺手把计划任务按最高权限注册好，下次开机自启才能真正拉起。
                        RegisterScheduledTask(handoffDirectory);
                    }
                    else switch (request.Kind)
                    {
                        case "apply": session.Apply(request.Chord); break;
                        case "suspend": session.Suspend(); break;
                        case "resume": session.Resume(); break;
                        case "toggle": session.ToggleAll(); break;
                        case "restore": session.Restore(); break;
                        case "stop": session.Close(); break;
                        case "configure": refresh = null; session.Configure(request.Bindings, request.Options, request.Presets, request.SelectedPresetId); break;
                        case "enumerate": candidates = session.Enumerate(); break;
                        case "foreground": candidates = session.Foreground(); break;
                        case "ping":
                            if (refresh is null && !session.HasHidden) refresh = Task.Run(session.Enumerate);
                            break;
                        default: throw new InvalidDataException("老板键命令不允许。");
                    }
                    using var writing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    BossKeyPacket response = session.Status(request.Id);
                    response.Candidates = candidates;
                    if (request.Kind == "enumerate")
                    {
                        response.Ok = true;
                        response.Error = 0;
                        response.Detail = $"已取得 {candidates.Length} 个候选窗口。";
                    }
                    BossKeyWire.WriteStatusAsync(pipe, response, writing.Token).GetAwaiter().GetResult();
                    if (request.Kind == "stop") return 0;
                    Pump(session);
                }
                return 0;
            }
            catch (IOException) when (parent.HasExited || exitGuard.Ending)
            {
                // 主程序关闭管道导致的断管：这是正常收场，不该落成未预期异常。
                return 0;
            }
            finally { session.Close(forceRestore: false); }
        }

        // 后台线程执行，不占握手/消息循环时间；成功失败都落到诊断目录，峰值权限下注册才有意义。
        private static void RegisterScheduledTask(string? handoffDirectory)
        {
            string? executable = Environment.ProcessPath;
            if (string.IsNullOrEmpty(executable) || string.IsNullOrEmpty(handoffDirectory)) return;
            var worker = new Thread(() =>
            {
                if (BossKeyTaskRegistration.TryCreate(executable, handoffDirectory, out string detail))
                    Program.ReportDiagnostic("计划任务已按最高权限注册，下次开机自启可用。" + detail);
                else Program.ReportDiagnostic("计划任务自注册未成功；自动启动仍会回落到手动提权启动。" + detail);
            }) { IsBackground = true, Name = "bosskey-task-register" };
            worker.Start();
        }

        [DllImport("user32.dll")]
        private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint handles, uint timeout, uint mask, uint flags);

        private static void Pump(BossKeySession session)
        {
            session.ApplyPendingHello();
            while (BossKeyNative.PeekMessage(out BossKeyNative.Message message, 0, 0, 0, 1))
            {
                if (message.Id == 0x0312) session.Toggle((int)message.WParam);
                else BossKeyNative.DispatchMessage(ref message);
            }
        }
    }
}
