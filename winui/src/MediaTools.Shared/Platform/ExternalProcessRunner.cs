using System;
using System.Diagnostics;
using System.Text;
using MediaTools.Core.Logging;

namespace MediaTools.Core.Platform
{
    /// <summary>
    /// 失败原因分类。
    ///
    /// 为什么需要它：改造前调用方只能靠 <see cref="ProcessResult.TimedOut"/> 与
    /// <see cref="ProcessResult.ExitCode"/> 猜发生了什么 —— 而「启动进程失败」被写进
    /// Stderr 冒充「进程自己的 stderr」，于是「超时」和「根本起不来」在调用方眼里
    /// 长得一模一样，无法区分。这里把三种失败显式建模出来。
    /// </summary>
    public enum ProcessFailureReason
    {
        /// <summary>正常退出且 ExitCode == 0。</summary>
        None,
        /// <summary>调用方取消，已请求结束进程树。</summary>
        Cancelled,
        /// <summary>进程根本没起来（文件不存在、权限不足等），异常信息在 LaunchError。</summary>
        LaunchFailed,
        /// <summary>超时，已被 KillTree 终止。</summary>
        TimedOut,
        /// <summary>进程正常退出但退出码非 0。</summary>
        NonZeroExit
    }

    public class ProcessResult
    {
        public int ExitCode { get; set; }
        public string Stdout { get; set; }
        public string Stderr { get; set; }
        public bool TimedOut { get; set; }
        public bool Cancelled { get; set; }

        /// <summary>失败原因分类，正常结束为 None。</summary>
        public ProcessFailureReason Failure { get; set; }

        /// <summary>
        /// 拉起进程本身的异常信息（与进程的 stderr 无关）。
        ///
        /// 改造前异常信息被塞进 Stderr，而 SorterService / ToolLocator 会把
        /// Stdout + Stderr 拼起来当工具输出解析 —— 于是「进程没起来」被当成
        /// 「工具输出了这段文字」。拆成独立属性后，Stderr 只承载进程真实输出。
        /// </summary>
        public string LaunchError { get; set; }

        public ProcessResult()
        {
            ExitCode = -1;
            Stdout = string.Empty;
            Stderr = string.Empty;
            TimedOut = false;
            Cancelled = false;
            Failure = ProcessFailureReason.None;
            LaunchError = string.Empty;
        }
    }

    /// <summary>
    /// 统一的外部进程拉起。三个旧仓库各自写了一遍 ProcessStartInfo，
    /// 而且停止时只 Kill 主进程（孙子进程会残留），这里统一 UTF-8、超时与取消。
    ///
    /// 说明：上面那句「只 Kill 主进程」是旧实现的病根，本轮已修 —— <see cref="KillTree"/>
    /// 现在用 Kill(entireProcessTree: true) 真正结束整棵进程树。
    /// </summary>
    public static class ExternalProcessRunner
    {
        private const string ModuleName = "Process";

        public static ProcessResult Run(string fileName, string arguments, string workingDirectory, int timeoutMs)
        {
            return Run(fileName, arguments, workingDirectory, timeoutMs, null);
        }

        public static ProcessResult Run(
            string fileName,
            string arguments,
            string workingDirectory,
            int timeoutMs,
            Func<bool> isCancelled)
        {
            ProcessResult result = new ProcessResult();
            try
            {
                ProcessStartInfo psi = CreateStartInfo(fileName, arguments, workingDirectory);
                using (Process process = Process.Start(psi))
                {
                    StringBuilder output = new StringBuilder();
                    StringBuilder error = new StringBuilder();
                    object outputLock = new object();
                    object errorLock = new object();
                    process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) { lock (outputLock) output.AppendLine(e.Data); }
                    };
                    process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) { lock (errorLock) error.AppendLine(e.Data); }
                    };
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    Stopwatch timer = Stopwatch.StartNew();
                    while (!process.WaitForExit(100))
                    {
                        bool cancelled = isCancelled != null && isCancelled();
                        bool timedOut = timeoutMs > 0 && timer.ElapsedMilliseconds >= timeoutMs;
                        if (!cancelled && !timedOut) continue;
                        result.Cancelled = cancelled;
                        result.TimedOut = timedOut && !cancelled;
                        result.Failure = cancelled ? ProcessFailureReason.Cancelled : ProcessFailureReason.TimedOut;
                        KillTree(process);
                        bool exitedAfterStop = process.WaitForExit(3000);

                        lock (outputLock) result.Stdout = output.ToString();
                        lock (errorLock) result.Stderr = error.ToString();
                        if (!exitedAfterStop && !process.HasExited)
                        {
                            result.Stderr = result.Stderr + Environment.NewLine
                                + (cancelled ? "已取消并结束进程（未能确认进程是否完全退出）" : "已超时并终止（未能确认进程是否完全退出）");
                            return result;
                        }

                        process.WaitForExit();
                        result.ExitCode = process.ExitCode;
                        result.Stdout = output.ToString();
                        result.Stderr = error.ToString();
                        return result;
                    }

                    // WaitForExit(timeout) 只等待进程状态；异步 stdout/stderr 回调仍可能排队。
                    // 无参重载把管道排空后再读取结果，避免尾部 JSON/错误原因丢失。
                    process.WaitForExit();
                    result.ExitCode = process.ExitCode;
                    result.Stdout = output.ToString();
                    result.Stderr = error.ToString();
                    if (result.ExitCode != 0)
                    {
                        result.Failure = ProcessFailureReason.NonZeroExit;
                    }
                }
            }
            catch (Exception ex)
            {
                // 拉起失败：异常信息进 LaunchError 而不是 Stderr（见 ProcessResult.LaunchError 注释）。
                result.Failure = ProcessFailureReason.LaunchFailed;
                result.LaunchError = ex.Message;
                AppLog.Error(ModuleName, "启动进程失败：" + fileName + " " + arguments, ex);
            }
            return result;
        }

        /// <summary>流式运行：每收到一行就回调，用于进度条与日志。</summary>
        public static RunningProcess RunStreaming(
            string fileName,
            string arguments,
            string workingDirectory,
            Action<string> onStdout,
            Action<string> onStderr,
            string standardInput = null)
        {
            ProcessStartInfo psi = CreateStartInfo(fileName, arguments, workingDirectory);
            if (standardInput != null)
            {
                psi.RedirectStandardInput = true;
                psi.StandardInputEncoding = new UTF8Encoding(false);
            }
            Process process = Process.Start(psi);
            RunningProcess wrapper = new RunningProcess(process);

            process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data != null && onStdout != null) onStdout(e.Data);
            };
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data != null && onStderr != null) onStderr(e.Data);
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            if (standardInput != null)
            {
                try
                {
                    process.StandardInput.Write(standardInput);
                    process.StandardInput.Close();
                }
                catch
                {
                    KillTree(process);
                    process.WaitForExit();
                    throw;
                }
            }
            return wrapper;
        }

        private static ProcessStartInfo CreateStartInfo(string fileName, string arguments, string workingDirectory)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = fileName;
            psi.Arguments = arguments;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            if (!string.IsNullOrEmpty(workingDirectory)) psi.WorkingDirectory = workingDirectory;
            return psi;
        }

        public static void KillTree(Process process)
        {
            try
            {
                if (process == null || process.HasExited) return;
                // 改造前：process.Kill() 只结束主进程，孙子进程（ffmpeg 派生的编码器、
                // python 拉起的子进程等）会残留 —— 类注释声称「杀进程树」，实现却从没做到。
                // .NET 5+ 提供 Kill(entireProcessTree: true) 真正结束整棵树。
                process.Kill(entireProcessTree: true);
            }
            catch (PlatformNotSupportedException)
            {
                // 极老平台不支持整树结束，降级为只杀主进程（聊胜于无，至少不留主进程）。
                try
                {
                    if (!process.HasExited) process.Kill();
                }
                catch (Exception ex)
                {
                    AppLog.Warn(ModuleName, "结束进程失败。", ex);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "结束进程失败。", ex);
            }
        }
    }

    /// <summary>流式运行的句柄，供 UI 取消。</summary>
    public class RunningProcess
    {
        private readonly Process _process;
        private bool _exited;

        public RunningProcess(Process process)
        {
            _process = process;
        }

        public bool HasExited
        {
            get
            {
                try { return _process.HasExited; }
                catch { return true; }
            }
        }

        public int ExitCode
        {
            get
            {
                try { return _process.ExitCode; }
                catch { return -1; }
            }
        }

        /// <summary>
        /// 等进程真正结束，并确保 stdout/stderr 的异步回调已全部派发完。
        ///
        /// 背景（实测踩到）：`Process.HasExited` 变true 时，OutputDataReceived
        /// 的最后若干行仍排在 .NET 的异步读取队列里没派发。
        /// 调用方典型写法是「while (!HasExited) Sleep(200);」然后立刻读 ExitCode，
        /// 于是尾部几行 PROGRESS 永远收不到 ——
        /// 表现为素材整理进度条卡在 60% 不动、最后一步没有完成提示，
        /// 但日志与报告其实都正常生成，极难定位。
        ///
        /// 实测：Python 脚本输出 34 行，HasExited 后立刻读只有 31行，
        /// 等 500ms 才是 34 行。
        ///
        /// Process.WaitForExit() 的无参重载在 .NET Framework 4.0+ / .NET Core 上
        /// 都会等异步流读完，所以直接用它即可，不需要手工sleep。
        /// </summary>
        public void WaitForExit()
        {
            try
            {
                // 无参重载：等进程退出 + 等异步输出流排空（带超时重载反而会提前放弃）
                _process.WaitForExit();
            }
            catch
            {
            }
        }

        public void Kill()
        {
            if (_exited) return;
            _exited = true;
            ExternalProcessRunner.KillTree(_process);
        }
    }
}
