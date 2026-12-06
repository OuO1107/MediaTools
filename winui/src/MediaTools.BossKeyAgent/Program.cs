#nullable enable

using System;
using System.Diagnostics;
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
                return 1;
            }
        }
    }
}
