// 进程信息读取与判定：进程路径 / 进程启动时间 / 同实例判定 / 进程名归一化 /
// 按绑定记录收敛候选进程集合；读取失败一律返回空串或 false，不上抛。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace MediaTools.Modules.BossKey
{
    internal static class ProcessInfoReader
    {
        internal static uint GetProcessId(IntPtr hWnd)
        {
            uint pid;
            NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
            return pid;
        }

        internal static long GetProcessStartTimeUtcTicks(int processId)
        {
            if (processId <= 0)
            {
                return 0;
            }
            try
            {
                using (Process process = Process.GetProcessById(processId))
                {
                    if (process.HasExited)
                    {
                        return 0;
                    }
                    return process.StartTime.ToUniversalTime().Ticks;
                }
            }
            catch
            {
                return 0;
            }
        }

        internal static bool IsSameProcessInstance(WindowRecord record)
        {
            if (record == null || record.ProcessId <= 0)
            {
                return false;
            }

            try
            {
                using (Process process = Process.GetProcessById(record.ProcessId))
                {
                    if (process.HasExited)
                    {
                        return false;
                    }

                    string expectedName = NormalizeProcessName(record.ProcessName);
                    string currentName = NormalizeProcessName(process.ProcessName);
                    if (!string.IsNullOrEmpty(expectedName) &&
                        !string.Equals(expectedName, currentName, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    if (record.ProcessStartTimeUtcTicks > 0)
                    {
                        long currentStart = GetProcessStartTimeUtcTicks(record.ProcessId);
                        if (currentStart == 0 || currentStart != record.ProcessStartTimeUtcTicks)
                        {
                            return false;
                        }
                    }

                    if (!string.IsNullOrEmpty(record.ProcessPath))
                    {
                        string currentPath = ReadProcessPath(record.ProcessId);
                        if (string.IsNullOrEmpty(currentPath) ||
                            !string.Equals(record.ProcessPath, currentPath, StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        internal static HashSet<int> GetCandidateProcessIds(WindowRecord record)
        {
            HashSet<int> ids = new HashSet<int>();
            if (record == null)
            {
                return ids;
            }

            if (record.ProcessId > 0)
            {
                try
                {
                    using (Process process = Process.GetProcessById(record.ProcessId))
                    {
                        if (!process.HasExited)
                        {
                            ids.Add(record.ProcessId);
                        }
                    }
                }
                catch
                {
                }
            }

            string processName = NormalizeProcessName(record.ProcessName);
            if (!string.IsNullOrEmpty(processName))
            {
                try
                {
                    foreach (Process process in Process.GetProcessesByName(processName))
                    {
                        using (process)
                        {
                            try
                            {
                                if (!process.HasExited)
                                {
                                    ids.Add(process.Id);
                                }
                            }
                            catch
                            {
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            return ids;
        }

        internal static string NormalizeProcessName(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
            {
                return "";
            }

            string name = processName.Trim();
            try
            {
                name = Path.GetFileNameWithoutExtension(name);
            }
            catch
            {
            }
            return name;
        }

        // 进程路径读取。用 QueryFullProcessImageName 而不是 Process.MainModule：
        // MainModule 在跨位数（32 位读 64 位）或权限不足时会抛 Win32Exception，
        // 以前被 catch 吞掉返回空串，导致绑定记录的 ProcessPath 一直是 ""、
        // 三元组里权重最高的判据缺失。QueryFullProcessImageName 只需要
        // PROCESS_QUERY_LIMITED_INFORMATION，对提权进程基本不会失败。
        internal static string ReadProcessPath(int processId)
        {
            if (processId <= 0)
            {
                return "";
            }

            IntPtr handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
                false, processId);
            if (handle != IntPtr.Zero)
            {
                try
                {
                    uint size = 1024;
                    StringBuilder buffer = new StringBuilder((int)size);
                    if (NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size))
                    {
                        string path = buffer.ToString();
                        if (!string.IsNullOrEmpty(path))
                        {
                            return path;
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    NativeMethods.CloseHandle(handle);
                }
            }

            // 回退：QueryFullProcessImageName 在受保护进程上不可用
            try
            {
                using (Process process = Process.GetProcessById(processId))
                {
                    return process.MainModule.FileName;
                }
            }
            catch
            {
                return "";
            }
        }
    }
}
