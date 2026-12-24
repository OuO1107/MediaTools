#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using MediaTools.Services.Resolve;

namespace MediaTools.DecryptWorker;

/// <summary>
/// 短生命周期剪映草稿解密子进程：
/// 只通过当前用户命名管道接收密文与组件目录，调用 videoeditor.dll 解密并返回明文，
/// 批量解完或主进程退出即立刻退出，由操作系统一次性回收 ~400 MB 原生 DLL 映射与 C++ 堆内存。
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        string? pipeName = null;
        int parentPid = 0;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--pipe" && i + 1 < args.Length) pipeName = args[++i];
            else if (args[i] == "--parent-pid" && i + 1 < args.Length)
                int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out parentPid);
        }
        if (string.IsNullOrWhiteSpace(pipeName)) return 2;

        // 守护：若主进程异常崩退，子进程绝不孤儿驻留。
        if (parentPid > 0) StartParentMonitor(parentPid);

        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(10_000);
            while (JianyingDecryptProtocol.TryReadRequest(pipe, out int command, out string directory, out byte[] payload))
            {
                if (command == JianyingDecryptProtocol.CmdQuit) break;
                if (command != JianyingDecryptProtocol.CmdDecrypt) break;
                if (string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_DECRYPT_WORKER_HANG"), "1", StringComparison.Ordinal))
                    Thread.Sleep(Timeout.Infinite);
                try
                {
                    JianyingDecryptAttempt attempt = JianyingDecryptNative.InvokeDecryptDetailed(directory, payload);
                    byte status = attempt.Succeeded ? JianyingDecryptProtocol.StatusOk : JianyingDecryptProtocol.StatusFailed;
                    JianyingDecryptProtocol.WriteResponse(pipe, status, attempt.Detail, attempt.Plaintext);
                }
                catch (Exception error)
                {
                    JianyingDecryptProtocol.WriteResponse(pipe, JianyingDecryptProtocol.StatusException, error.Message, Array.Empty<byte>());
                }
            }
            return 0;
        }
        catch (EndOfStreamException)
        {
            return 0;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (TimeoutException)
        {
            return 3;
        }
        catch (Exception)
        {
            return 1;
        }
    }

    private static void StartParentMonitor(int parentPid)
    {
        var thread = new Thread(() =>
        {
            try
            {
                using Process parent = Process.GetProcessById(parentPid);
                parent.WaitForExit();
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "MediaTools.DecryptWorker.ParentWatch"
        };
        thread.Start();
    }
}
