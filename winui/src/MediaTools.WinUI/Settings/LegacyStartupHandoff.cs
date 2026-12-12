#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Win32;

namespace MediaTools.WinUI.Settings
{
    /// <summary>只有用户显式交接时才访问旧注册项；每一步都保留可回滚快照。</summary>
    public static class LegacyStartupHandoff
    {
        public static async Task CommitAsync(SettingsService settings, Func<Task<Action>> disableLegacy, Func<Task<Action>> enableCurrent)
        {
            if (!settings.CanSave || settings.Snapshot.LegacyMigration is not { StartupHandoffPending: true })
                throw new InvalidOperationException("没有待交接的旧自启设置，或当前设置只读。");
            Action? restoreLegacy = null;
            Action? restoreCurrent = null;
            try
            {
                restoreLegacy = await disableLegacy();
                restoreCurrent = await enableCurrent();
                // 注册动作在后台，设置提交回到调用方UI线程并取最新快照，不覆盖切页期间的编辑。
                var candidate = settings.Snapshot;
                if (candidate.LegacyMigration is not { StartupHandoffPending: true })
                    throw new InvalidOperationException("迁移交接状态已改变，注册项将回滚。");
                candidate.Startup.StartWithWindows = true;
                candidate.LegacyMigration.StartupHandoffPending = false;
                settings.Save(candidate);
            }
            catch (Exception original)
            {
                var failures = new List<Exception> { original };
                try { if (restoreCurrent is not null) await Task.Run(restoreCurrent); } catch (Exception error) { failures.Add(error); }
                try { if (restoreLegacy is not null) await Task.Run(restoreLegacy); } catch (Exception error) { failures.Add(error); }
                if (failures.Count > 1)
                    throw new AggregateException("自启交接失败且回滚未全部完成。请检查旧 MediaTools 任务／Run 项及新任务，勿重复启用。", failures);
                throw;
            }
        }

        internal static Task CompleteAsync(SettingsService settings) => CommitAsync(settings,
            () => Task.Run(DisableLegacy), () => Task.Run(() => new StartupRegistration().SetEnabled(true)));

        private static Action DisableLegacy()
        {
            const string runPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
            object? scheduler = null;
            object? folder = null;
            object? task = null;
            bool taskChanged = false;
            bool runChanged = false;
            string? runValue = null;
            RegistryValueKind runKind = RegistryValueKind.String;
            Action rollback = () => {
                var failures = new List<Exception>();
                if (runChanged)
                {
                    try
                    {
                        using var key = Registry.CurrentUser.CreateSubKey(runPath, true);
                        key.SetValue("MediaTools", runValue!, runKind);
                    }
                    catch (Exception error) { failures.Add(error); }
                }
                if (taskChanged)
                {
                    object? service = null;
                    object? root = null;
                    object? previous = null;
                    try
                    {
                        service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
                        ((dynamic)service).Connect(); root = ((dynamic)service).GetFolder("\\");
                        previous = ((dynamic)root).GetTask("MediaTools");
                        ((dynamic)previous).Enabled = true;
                    }
                    catch (Exception error) { failures.Add(error); }
                    finally { Release(previous); Release(root); Release(service); }
                }
                if (failures.Count > 0) throw new AggregateException("恢复旧自启注册项失败。", failures);
            };
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
                ((dynamic)scheduler).Connect(); folder = ((dynamic)scheduler).GetFolder("\\");
                try { task = ((dynamic)folder).GetTask("MediaTools"); }
                catch (COMException error) when (error.HResult == unchecked((int)0x80070002)) { }
                if (task is not null)
                {
                    ValidateLegacyTask((string)((dynamic)task).Xml, identity.Name, identity.User?.Value);
                    if ((bool)((dynamic)task).Enabled) { ((dynamic)task).Enabled = false; taskChanged = true; }
                }
                using (var run = Registry.CurrentUser.OpenSubKey(runPath, writable: true))
                {
                    object? value = run?.GetValue("MediaTools", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (value is not null)
                    {
                        if (value is not string command || !IsLegacyCommand(command))
                            throw new InvalidDataException("旧 MediaTools Run 项不属于已知旧宿主，未自动接管；请先手动检查。");
                        runValue = command; runKind = run!.GetValueKind("MediaTools");
                        run.DeleteValue("MediaTools", throwOnMissingValue: true); runChanged = true;
                    }
                }
                return rollback;
            }
            catch (Exception original)
            {
                try { rollback(); }
                catch (Exception recovery) { throw new AggregateException("停用旧自启失败，且恢复注册项失败。", original, recovery); }
                throw;
            }
            finally { Release(task); Release(folder); Release(scheduler); }
        }

        internal static bool IsLegacyCommand(string command)
        {
            string text = Environment.ExpandEnvironmentVariables(command.Trim());
            string executable;
            string arguments;
            if (text.StartsWith('"'))
            {
                int closing = text.IndexOf('"', 1);
                if (closing < 0) return false;
                executable = text.Substring(1, closing - 1); arguments = text.Substring(closing + 1).Trim();
            }
            else
            {
                int separator = text.IndexOf(' ');
                executable = separator < 0 ? text : text.Substring(0, separator);
                arguments = separator < 0 ? "" : text.Substring(separator + 1).Trim();
            }
            return Path.IsPathFullyQualified(executable)
                && Path.GetFileName(executable).Equals("素材工作台.exe", StringComparison.OrdinalIgnoreCase)
                && arguments is "" or "--minimized";
        }

        internal static void ValidateLegacyTask(string xml, string? user, string? sid)
        {
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var root = XDocument.Parse(xml).Root ?? throw new InvalidDataException("旧任务XML为空。");
            var principal = root.Element(ns + "Principals")?.Element(ns + "Principal");
            string taskUser = (string?)principal?.Element(ns + "UserId") ?? "";
            if (!(string.Equals(taskUser, user, StringComparison.OrdinalIgnoreCase)
                    || sid is not null && string.Equals(taskUser, sid, StringComparison.OrdinalIgnoreCase))
                || root.Element(ns + "Triggers")?.Element(ns + "LogonTrigger") is null)
                throw new InvalidDataException("旧任务不是当前用户登录任务，拒绝交接。");
            var actions = root.Element(ns + "Actions");
            if (actions is null || actions.Elements().Count() != 1)
                throw new InvalidDataException("旧任务含额外动作，拒绝自动交接。");
            var action = actions.Element(ns + "Exec");
            string command = (string?)action?.Element(ns + "Command") ?? "";
            string arguments = (string?)action?.Element(ns + "Arguments") ?? "";
            if (!IsLegacyCommand("\"" + command.Trim('"') + "\" " + arguments))
                throw new InvalidDataException("旧任务目标不是已知旧宿主，未改动注册项。");
        }

        private static void Release(object? value)
        {
            if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
        }
    }
}
