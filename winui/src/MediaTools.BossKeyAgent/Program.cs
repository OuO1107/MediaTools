#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using MediaTools.Windows.BossKey;

namespace MediaTools.BossKeyAgent
{
    internal static class Program
    {
        // WinExe无界面、无控制台；不接拖放，不读旧绑定或业务设置。
        [STAThread]
        private static int Main(string[] args)
        {
            try { return BossKeyAgentLoop.Run(args); }
            catch (BossKeyIdentityException)
            {
                return BossKeyIdentityException.AgentExitCode;
            }
            catch (Exception error)
            {
                // 主程序从进程退出/管道断开得到失败；不吞成成功或写旧日志。
                Debug.WriteLine($"[BossKeyAgent] {error.GetType().Name}: 0x{error.HResult:X8}");
                // 无控制台守护也保留真实失败原因，便于核验退出代码 1；不影响原退出结果。
                ReportStartupFailure(error.ToString());
                return 1;
            }
        }

        internal static void ReportStartupFailure(string reason) => Write("bosskey", reason);

        // 非致命的过程记录（例如计划任务自注册结果）与失败分开落盘，避免把正常结论写成崩溃。
        internal static void ReportDiagnostic(string note) => Write("bosskey-task", note);

        private static void Write(string prefix, string reason)
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MediaTools.WinUI", "StartupDiagnostics");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, $"{prefix}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}-p{Environment.ProcessId}.log"),
                    $"{DateTimeOffset.Now:O}{Environment.NewLine}{reason}");
            }
            catch (Exception) { }
        }
    }
}
