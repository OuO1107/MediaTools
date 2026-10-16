using System;
using System.Diagnostics;
using System.IO;
using MediaTools.Core.Logging;
using MediaTools.Core.Platform;
using Microsoft.Win32;

namespace MediaTools.Core.Shell
{
    /// <summary>
    /// 开机自启。因为合并后整体提权（manifest requireAdministrator），
    /// 直接写注册表 Run 会导致每次登录都弹 UAC，所以提权时改用计划任务 /RL HIGHEST。
    /// </summary>
    public static class StartupService
    {
        private const string ModuleName = "Startup";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "MediaTools";
        private const string TaskName = "MediaTools";

        public static bool IsRegistryStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    object value = key.GetValue(RunValueName);
                    return value != null;
                }
            }
            catch
            {
                return false;
            }
        }

        public static void Apply(bool enabled, bool elevated)
        {
            if (elevated)
            {
                // 提权场景：计划任务静默启动，不弹 UAC
                DeleteRegistryValue();
                ApplyScheduledTask(enabled);
            }
            else
            {
                DeleteScheduledTask();
                ApplyRegistryValue(enabled);
            }
        }

        private static void ApplyRegistryValue(bool enabled)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null) return;
                    if (enabled)
                    {
                        string exe = Process.GetCurrentProcess().MainModule.FileName;
                        key.SetValue(RunValueName, "\"" + exe + "\" --minimized");
                    }
                    else
                    {
                        key.DeleteValue(RunValueName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error(ModuleName, "写入开机自启失败。", ex);
            }
        }

        private static void DeleteRegistryValue()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key != null) key.DeleteValue(RunValueName, false);
                }
            }
            catch
            {
            }
        }

        private static void ApplyScheduledTask(bool enabled)
        {
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                if (enabled)
                {
                    RunSchtasks("/Create /TN \"" + TaskName + "\" /SC ONLOGON /RL HIGHEST /F /TR \"\\\"" + exe + "\\\" --minimized\"");
                }
                else
                {
                    DeleteScheduledTask();
                }
            }
            catch (Exception ex)
            {
                AppLog.Error(ModuleName, "创建计划任务失败。", ex);
            }
        }

        private static void DeleteScheduledTask()
        {
            try
            {
                // 找不到任务也视为成功
                RunSchtasks("/Delete /TN \"" + TaskName + "\" /F");
            }
            catch
            {
            }
        }

        private static void RunSchtasks(string arguments)
        {
            // 改造前：这里手写 ProcessStartInfo，设了 RedirectStandardOutput/Error = true
            // 却从不读取 —— schtasks 输出一旦超过管道缓冲（约 4KB）写方就阻塞，
            // WaitForExit(10000) 必然干等满超时；而超时后无条件读 process.ExitCode 又会抛
            // InvalidOperationException，被外层 catch 吞掉，日志里只剩一句「创建计划任务失败」，
            // 真正原因（权限不足 / 参数错 / 任务不存在）全部丢失，问题无法定位。
            //
            // 改造后：统一走 ExternalProcessRunner.Run —— 它已处理 UTF-8、异步读取（不会死锁）、
            // 超时与进程树，并把失败原因放在 result.Failure 上；日志带上真实输出与失败分类。
            string schtasksPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");
            ProcessResult result = ExternalProcessRunner.Run(schtasksPath, arguments, null, 10000);
            AppLog.Info(ModuleName,
                "schtasks " + arguments + " -> " + result.ExitCode
                + "（" + result.Failure + "）"
                + "；stdout=" + result.Stdout.Trim()
                + "；stderr=" + result.Stderr.Trim()
                + (string.IsNullOrEmpty(result.LaunchError) ? string.Empty : "；launchError=" + result.LaunchError));
        }
    }
}
