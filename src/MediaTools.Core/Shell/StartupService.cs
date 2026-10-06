using System;
using System.Diagnostics;
using System.IO;
using MediaTools.Core.Logging;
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
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");
            psi.Arguments = arguments;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process process = Process.Start(psi))
            {
                process.WaitForExit(10000);
                AppLog.Info(ModuleName, "schtasks " + arguments + " -> " + process.ExitCode);
            }
        }
    }
}
