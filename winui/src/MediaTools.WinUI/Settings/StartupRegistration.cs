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

        internal StartupRegistration()
        {
            _executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定应用路径，不能配置自启。");
            using var identity = WindowsIdentity.GetCurrent();
            _userId = identity.Name ?? throw new InvalidOperationException("无法确定当前用户，不能配置自启。");
            _userSid = identity.User?.Value;
            _taskName = "MediaTools.WinUI." + _userId;
        }

        internal static string CreateTaskXml(string executable, string userId)
        {
            if (!Path.IsPathFullyQualified(executable)) throw new ArgumentException("自启路径必须是绝对路径。");
            var xml = new XDocument(new XElement(TaskNs + "Task", new XAttribute("version", "1.2"),
                new XElement(TaskNs + "RegistrationInfo", new XElement(TaskNs + "Description", "素材工作台 · 当前用户登录后启动（普通权限）")),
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
                    new XElement(TaskNs + "Arguments", "--startup"),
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
                if (string.Equals(Environment.ExpandEnvironmentVariables(command), executable, StringComparison.OrdinalIgnoreCase)) return true;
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
                        2, _userId, null, 3, null); // CREATE / INTERACTIVE_TOKEN；同名冲突不覆盖。
                    Release(task);
                    created = true;
                }
                else
                {
                    foreach (var existing in matches)
                    {
                        // 重新注册同一任务为普通权限；旧 XML 保留用于失败回滚。
                        changes.Add(existing);
                        if (enabled)
                        {
                            object task = ((dynamic)root).RegisterTask(existing.Path,
                                CreateTaskXml(_executable, _userId), 6, _userId, null, 3, null);
                            Release(task);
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
            object tasks = folder.GetTasks(1);
            try
            {
                int count = ((dynamic)tasks).Count;
                for (int index = 1; index <= count; index++)
                {
                    object task = ((dynamic)tasks)[index];
                    try
                    {
                        string xml = ((dynamic)task).Xml;
                        if (MatchesTask(xml, _executable, _userId, _userSid)) matches.Add((((dynamic)task).Path, xml));
                    }
                    finally { Release(task); }
                }
            }
            finally { Release(tasks); }
            // 自建/办公机任务一般在根目录；子目录只读枚举，拒绝访问就明确报错而非另建重复任务。
            object folders = folder.GetFolders(0);
            try
            {
                int count = ((dynamic)folders).Count;
                for (int index = 1; index <= count; index++)
                {
                    object child = ((dynamic)folders)[index];
                    try { FindMatches(child, matches); }
                    finally { Release(child); }
                }
            }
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
                if (created) ((dynamic)root).DeleteTask(_taskName, 0);
                foreach (var previous in changes)
                {
                    object restored = ((dynamic)root).RegisterTask(previous.Path, previous.Xml, 6, _userId, null, 3, null);
                    Release(restored);
                }
            }
            finally { Release(root); Release(scheduler); }
        }

        private static void Release(object? value)
        {
            if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
        }
    }
}
