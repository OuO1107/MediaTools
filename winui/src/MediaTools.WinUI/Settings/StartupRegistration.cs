#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;

namespace MediaTools.WinUI.Settings
{
    /// <summary>当前用户登录任务；不存密码、不提权，复用指向当前 exe 的既有登录任务。</summary>
    internal sealed class StartupRegistration
    {
        private static readonly XNamespace TaskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        private readonly string _executable;
        private readonly string _userId;
        private readonly string? _userSid;
        private readonly string _taskName;

        internal string TaskName => _taskName;
        internal string Executable => _executable;

        internal StartupRegistration()
        {
            _executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定应用路径，不能配置自启。");
            using var identity = WindowsIdentity.GetCurrent();
            _userId = identity.Name ?? throw new InvalidOperationException("无法确定当前用户，不能配置自启。");
            _userSid = identity.User?.Value;
            _taskName = BuildTaskName(_userId, _userSid);
        }

        /// <summary>生成合法的任务计划程序根任务名，避免 DOMAIN\User 中的反斜杠被解析为子目录导致 0x80070003。</summary>
        internal static string BuildTaskName(string userId, string? userSid = null)
        {
            string source = string.IsNullOrWhiteSpace(userId) ? (userSid ?? "current-user") : userId.Trim();
            char[] buffer = source.ToCharArray();
            for (int i = 0; i < buffer.Length; i++)
            {
                char ch = buffer[i];
                if (ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsWhiteSpace(ch) || char.IsControl(ch))
                    buffer[i] = '-';
            }
            string sanitized = new string(buffer).Trim('-', '.');
            if (sanitized.Length == 0) sanitized = "current-user";
            if (sanitized.Length > 64) sanitized = sanitized[..64];
            return "MediaTools.WinUI." + sanitized;
        }

        internal static string CreateTaskXml(string executable, string userId)
        {
            if (!Path.IsPathFullyQualified(executable)) throw new ArgumentException("自启路径必须是绝对路径。");
            var xml = new XDocument(new XElement(TaskNs + "Task", new XAttribute("version", "1.2"),
                new XElement(TaskNs + "RegistrationInfo", new XElement(TaskNs + "Description", "MediaTools · 当前用户登录后启动（普通权限）")),
                new XElement(TaskNs + "Triggers", new XElement(TaskNs + "LogonTrigger",
                    new XElement(TaskNs + "Enabled", true), new XElement(TaskNs + "UserId", userId))),
                new XElement(TaskNs + "Principals", new XElement(TaskNs + "Principal", new XAttribute("id", "Author"),
                    new XElement(TaskNs + "UserId", userId), new XElement(TaskNs + "LogonType", "InteractiveToken"),
                    new XElement(TaskNs + "RunLevel", "LeastPrivilege"))),
                new XElement(TaskNs + "Settings",
                    new XElement(TaskNs + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(TaskNs + "DisallowStartIfOnBatteries", false),
                    new XElement(TaskNs + "StopIfGoingOnBatteries", false),
                    new XElement(TaskNs + "StartWhenAvailable", true),
                    new XElement(TaskNs + "ExecutionTimeLimit", "PT0S"),
                    new XElement(TaskNs + "Enabled", true)),
                new XElement(TaskNs + "Actions", new XAttribute("Context", "Author"), new XElement(TaskNs + "Exec",
                    new XElement(TaskNs + "Command", executable),
                    new XElement(TaskNs + "Arguments", ShellBehavior.AutoStartArgument),
                    new XElement(TaskNs + "WorkingDirectory", Path.GetDirectoryName(executable))))));
            return xml.ToString(SaveOptions.DisableFormatting);
        }

        internal static bool MatchesTask(string xml, string executable, string userId, string? userSid = null)
        {
            var task = XDocument.Parse(xml);
            var principal = task.Root?.Element(TaskNs + "Principals")?.Element(TaskNs + "Principal");
            string taskUserId = ((string?)principal?.Element(TaskNs + "UserId") ?? string.Empty).Trim();
            bool sameAccount = string.Equals(taskUserId, userId, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(userSid)
                    && string.Equals(taskUserId, userSid, StringComparison.OrdinalIgnoreCase));
            if (!sameAccount) return false;
            if (task.Root?.Element(TaskNs + "Triggers")?.Element(TaskNs + "LogonTrigger") is null) return false;
            foreach (var action in task.Root!.Element(TaskNs + "Actions")?.Elements(TaskNs + "Exec") ?? Array.Empty<XElement>())
            {
                string command = ((string?)action.Element(TaskNs + "Command") ?? string.Empty).Trim().Trim('"');
                string expanded = Environment.ExpandEnvironmentVariables(command);
                if (string.Equals(expanded, executable, StringComparison.OrdinalIgnoreCase)) return true;
                // 同用户下指向本应用其他旧路径（例如已删除的 dist\...）的登录任务一并识别为待自愈目标。
                string fileName = Path.GetFileName(expanded);
                string expectedName = Path.GetFileName(executable);
                if (string.Equals(fileName, expectedName, StringComparison.OrdinalIgnoreCase)
                    && expanded.Contains("MediaTools", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>返回回滚动作；只有设置保存成功后调用方才丢弃它。</summary>
        internal Action SetEnabled(bool enabled)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                throw new InvalidOperationException("自动化隔离期间禁止修改系统开机启动。");
            object? scheduler = null;
            object? root = null;
            var changes = new List<(string Path, string Xml)>();
            bool created = false;
            try
            {
                var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
                scheduler = Activator.CreateInstance(type)!;
                ((dynamic)scheduler).Connect();
                root = ((dynamic)scheduler).GetFolder("\\");
                var matches = new List<(string Path, string Xml)>();
                FindMatches(root, matches);
                if (matches.Count == 0 && enabled)
                {
                    object task = ((dynamic)root).RegisterTask(_taskName, CreateTaskXml(_executable, _userId),
                        6, _userId, null, 3, null); // CREATE_OR_UPDATE / INTERACTIVE_TOKEN（普通权限）。
                    Release(task);
                    created = true;
                }
                else
                {
                    foreach (var existing in matches)
                    {
                        // 重新注册同一任务为普通权限并对齐当前 exe 路径；旧 XML 保留用于失败回滚。
                        changes.Add(existing);
                        if (enabled)
                        {
                            try
                            {
                                object task = ((dynamic)root).RegisterTask(existing.Path,
                                    CreateTaskXml(_executable, _userId), 6, _userId, null, 3, null);
                                Release(task);
                            }
                            catch (COMException)
                            {
                                // 旧任务路径异常/损坏时，用净化后的根任务名重建普通权限任务。
                                object task = ((dynamic)root).RegisterTask(_taskName,
                                    CreateTaskXml(_executable, _userId), 6, _userId, null, 3, null);
                                Release(task);
                                created = true;
                            }
                        }
                        else
                        {
                            object task = ((dynamic)root).GetTask(existing.Path);
                            try { ((dynamic)task).Enabled = false; }
                            finally { Release(task); }
                        }
                    }
                }
            }
            catch
            {
                Rollback(changes, created);
                throw;
            }
            finally
            {
                Release(root);
                Release(scheduler);
            }
            return () => Rollback(changes, created);
        }

        private void FindMatches(dynamic folder, List<(string Path, string Xml)> matches)
        {
            object? tasks = null;
            try
            {
                tasks = folder.GetTasks(1);
                int count = ((dynamic)tasks).Count;
                for (int index = 1; index <= count; index++)
                {
                    object? task = null;
                    try
                    {
                        task = ((dynamic)tasks)[index];
                        string xml = ((dynamic)task).Xml;
                        if (MatchesTask(xml, _executable, _userId, _userSid)) matches.Add((((dynamic)task).Path, xml));
                    }
                    catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or System.Xml.XmlException)
                    {
                        // 跳过单个损坏或无权读取的计划任务，避免无关任务导致本应用自启失败。
                    }
                    finally { Release(task); }
                }
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException)
            {
                // 系统或受限子目录不可枚举时跳过。
            }
            finally { Release(tasks); }

            // 只在根目录下浅层枚举；受限/失效路径子目录直接跳过，防止 0x80070003 / 0x80070005 中断自启配置。
            object? folders = null;
            try
            {
                folders = folder.GetFolders(0);
                int count = ((dynamic)folders).Count;
                for (int index = 1; index <= count; index++)
                {
                    object? child = null;
                    try
                    {
                        child = ((dynamic)folders)[index];
                        FindMatches(child, matches);
                    }
                    catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException) { }
                    finally { Release(child); }
                }
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException) { }
            finally { Release(folders); }
        }

        private void Rollback(List<(string Path, string Xml)> changes, bool created)
        {
            if (changes.Count == 0 && !created) return;
            object? scheduler = null;
            object? root = null;
            try
            {
                scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
                ((dynamic)scheduler).Connect();
                root = ((dynamic)scheduler).GetFolder("\\");
                if (created)
                {
                    try { ((dynamic)root).DeleteTask(_taskName, 0); }
                    catch (COMException) { }
                }
                foreach (var previous in changes)
                {
                    try
                    {
                        object restored = ((dynamic)root).RegisterTask(previous.Path, previous.Xml, 6, _userId, null, 3, null);
                        Release(restored);
                    }
                    catch (COMException) { }
                }
            }
            catch (Exception) { /* 不以回滚异常盖掉原始自启配置错误 */ }
            finally { Release(root); Release(scheduler); }
        }

        private static void Release(object? value)
        {
            if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
        }
    }
}
