#nullable enable

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using MediaTools.Windows.BossKey;

namespace MediaTools.BossKeyAgent
{
    internal static class BossKeyAgentLoop
    {
        internal static int Run(string[] args)
        {
            if (!OperatingSystem.IsWindows() || !BossKeyNative.IsElevated() || args.Length != 4) return 2;
            const string prefix = "mediatools.bosskey.";
            if (!args[0].StartsWith(prefix, StringComparison.Ordinal)
                || !Guid.TryParseExact(args[0][prefix.Length..], "N", out _)
                || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0
                || !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
                || !long.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out long hwnd) || hwnd <= 0)
                return 2;
            using Process parent = Process.GetProcessById(pid);
            BossKeyNative.VerifyProcess(parent, ticks, BossKeyNative.CurrentSid());
            BossKeyNative.VerifyWindow((nint)hwnd, pid);
            using var native = new BossKeyNative((nint)hwnd, pid);
            var session = new BossKeySession(native);
            // Identification SQOS：普通权限服务端不能冒用高权限客户端令牌。
            using var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            pipe.Connect(15000);
            BossKeyNative.VerifyPipePeer(pipe, pid, false);
            if (session.HasHidden && native.RetryOnStartup) session.Restore(); // 已核验管道后重试失败旧账；有意跳过的不自动恢复。
            using var exitGuard = new BossKeyNative.ExitGuard(session.RestoreForExit);
            // PeekMessage先建立本线程消息队列；所有注册与释放始终留在这一线程。
            BossKeyNative.PeekMessage(out _, 0, 0, 0, 0);
            bool greeted = false;
            int previousId = 0;
            try
            {
                while (!parent.HasExited && !exitGuard.Ending)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    var pending = BossKeyWire.ReadAsync(pipe, deadline.Token);
                    while (!pending.IsCompleted)
                    {
                        if (parent.HasExited || exitGuard.Ending) return 0;
                        Pump(session);
                        Thread.Sleep(10);
                    }
                    BossKeyPacket request = pending.GetAwaiter().GetResult();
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
                            session.AdoptExitPolicy(request.Options.RestoreOnExit);
                            session.Apply(request.Chord);
                            session.Configure(request.Bindings, request.Options);
                        }
                        else
                        {
                            session.Configure(request.Bindings, request.Options);
                            session.Apply(request.Chord);
                        }
                        greeted = true;
                    }
                    else switch (request.Kind)
                    {
                        case "apply": session.Apply(request.Chord); break;
                        case "suspend": session.Suspend(); break;
                        case "resume": session.Resume(); break;
                        case "toggle": session.ToggleAll(); break;
                        case "restore": session.Restore(); break;
                        case "stop": session.Close(); break;
                        case "configure": session.Configure(request.Bindings, request.Options); break;
                        case "enumerate": candidates = session.Enumerate(); break;
                        case "foreground": candidates = session.Foreground(); break;
                        case "ping": session.Refresh(); break;
                        default: throw new InvalidDataException("老板键命令不允许。");
                    }
                    using var writing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    BossKeyPacket response = session.Status(request.Id);
                    response.Candidates = candidates;
                    BossKeyWire.WriteAsync(pipe, response, writing.Token).GetAwaiter().GetResult();
                    if (request.Kind == "stop") return 0;
                    Pump(session);
                }
                return 0;
            }
            finally { session.Close(forceRestore: false); }
        }

        private static void Pump(BossKeySession session)
        {
            while (BossKeyNative.PeekMessage(out BossKeyNative.Message message, 0, 0, 0, 1))
            {
                if (message.Id == 0x0312) session.Toggle((int)message.WParam); // WM_HOTKEY
                else BossKeyNative.DispatchMessage(ref message);
            }
        }
    }
}
