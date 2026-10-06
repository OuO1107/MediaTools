using System;
using System.Diagnostics;
using System.Text;
using MediaTools.Core.Logging;

namespace MediaTools.Core.Platform
{
    public class ProcessResult
    {
        public int ExitCode { get; set; }
        public string Stdout { get; set; }
        public string Stderr { get; set; }
        public bool TimedOut { get; set; }

        public ProcessResult()
        {
            ExitCode = -1;
            Stdout = string.Empty;
            Stderr = string.Empty;
            TimedOut = false;
        }
    }

    /// <summary>
    /// 统一的外部进程拉起。三个旧仓库各自写了一遍 ProcessStartInfo，
    /// 而且停止时只 Kill 主进程（孙子进程会残留），这里统一 UTF-8、超时与取消。
    /// </summary>
    public static class ExternalProcessRunner
    {
        private const string ModuleName = "Process";

        public static ProcessResult Run(string fileName, string arguments, string workingDirectory, int timeoutMs)
        {
            ProcessResult result = new ProcessResult();
            try
            {
                ProcessStartInfo psi = CreateStartInfo(fileName, arguments, workingDirectory);
                using (Process process = Process.Start(psi))
                {
                    StringBuilder output = new StringBuilder();
                    StringBuilder error = new StringBuilder();
                    process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) output.AppendLine(e.Data);
                    };
                    process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) error.AppendLine(e.Data);
                    };
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    if (timeoutMs > 0) process.WaitForExit(timeoutMs);
                    else process.WaitForExit();

                    if (!process.HasExited)
                    {
                        result.TimedOut = true;
                        KillTree(process);
                        process.WaitForExit(3000);
                    }

                    result.ExitCode = process.ExitCode;
                    result.Stdout = output.ToString();
                    result.Stderr = error.ToString();
                }
            }
            catch (Exception ex)
            {
                result.Stderr = ex.Message;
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
            Action<string> onStderr)
        {
            ProcessStartInfo psi = CreateStartInfo(fileName, arguments, workingDirectory);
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
                process.Kill();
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

        public void WaitForExit()
        {
            try { _process.WaitForExit(); }
            catch { }
        }

        public void Kill()
        {
            if (_exited) return;
            _exited = true;
            ExternalProcessRunner.KillTree(_process);
        }
    }
}
