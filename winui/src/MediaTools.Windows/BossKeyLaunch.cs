#nullable enable

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace MediaTools.Windows.BossKey
{
    // 当次启动的定位参数，不是设置，也不是IPC包；两种入口共用原四位置参数的校验。
    internal sealed record BossKeyLaunchParameters(
        [property: JsonPropertyName("pipeName"), JsonRequired] string PipeName,
        [property: JsonPropertyName("mainPid"), JsonRequired] int MainPid,
        [property: JsonPropertyName("mainStartTicksUtc"), JsonRequired] long MainStartTicksUtc,
        [property: JsonPropertyName("mainHwnd"), JsonRequired] long MainHwnd)
    {
        private const int MaximumFileBytes = 16 * 1024;
        private static readonly JsonSerializerOptions JsonOptions = new() {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

        internal static bool TryParseArguments(string[] args, out BossKeyLaunchParameters? parameters)
        {
            parameters = null;
            if (args.Length == 2 && args[0] == "--params-file")
            {
                // 打开或读取异常流也不能让agent在尚未知道父PID时永久驻留。
                try { parameters = Task.Run(() => Read(args[1])).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); return true; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException or TimeoutException)
                { return false; }
            }
            return TryParseLegacy(args, out parameters);
        }

        private static bool TryParseLegacy(string[] args, out BossKeyLaunchParameters? parameters)
        {
            parameters = null;
            if (args.Length != 4) return false;
            const string prefix = "mediatools.bosskey.";
            if (args[0] is null || !args[0].StartsWith(prefix, StringComparison.Ordinal)
                || !Guid.TryParseExact(args[0][prefix.Length..], "N", out _)
                || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0
                || !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
                || !long.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out long hwnd) || hwnd <= 0)
                return false;
            parameters = new(args[0], pid, ticks, hwnd);
            return true;
        }

        private string[] LegacyArguments() => new[] { PipeName,
            MainPid.ToString(CultureInfo.InvariantCulture), MainStartTicksUtc.ToString(CultureInfo.InvariantCulture),
            MainHwnd.ToString(CultureInfo.InvariantCulture) };

        internal static BossKeyLaunchParameters Read(string path)
        {
            string fullPath = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
            {
                string root = Path.GetPathRoot(fullPath)!;
                if (root.Length != 3 || root[1] != ':' || !char.IsAsciiLetter(root[0]))
                    throw new InvalidDataException("老板键参数必须是本地磁盘文件，不能是UNC或设备路径。");
            }
            if ((File.GetAttributes(fullPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("老板键参数必须是普通文件。");
            // 允许原子替换时已有读者读完旧快照；读取有界，不让可写文件持续增长绕过大小检查。
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!stream.CanSeek) throw new InvalidDataException("老板键参数不能是管道或设备流。");
            byte[] bytes = new byte[MaximumFileBytes + 1];
            int size = 0;
            while (size < bytes.Length)
            {
                int read = stream.Read(bytes, size, bytes.Length - size);
                if (read == 0) break;
                size += read;
            }
            if (size > MaximumFileBytes) throw new InvalidDataException("老板键启动参数文件超限。");
            var document = JsonSerializer.Deserialize<BossKeyLaunchParameters>(bytes.AsSpan(0, size), JsonOptions);
            if (document is null || !TryParseLegacy(document.LegacyArguments(), out var parsed) || parsed is null)
                throw new InvalidDataException("老板键启动参数无效。");
            return parsed;
        }

        // 运行态交接锁，不含设置或参数；句柄释放即解锁，避免并发GUI覆盖未消费的JSON。
        internal static FileStream AcquireHandoff(string? settingsDirectory)
        {
            if (settingsDirectory is null) throw new InvalidOperationException("隔离设置目录不可用；跳过老板键自动启动。");
            Directory.CreateDirectory(settingsDirectory);
            return new FileStream(Path.Combine(settingsDirectory, "bosskey-launch.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }

        internal string WriteAtomic(string? settingsDirectory)
        {
            if (settingsDirectory is null) throw new InvalidOperationException("隔离设置目录不可用；跳过老板键自动启动。");
            if (!TryParseLegacy(LegacyArguments(), out _)) throw new InvalidDataException("老板键启动参数无效。");
            // 使用controller收到的原目录，口径与BossKeyPreferences的bosskey.json完全相同。
            Directory.CreateDirectory(settingsDirectory);
            string file = Path.Combine(settingsDirectory, "bosskey-launch.json");
            string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, this, JsonOptions);
                    stream.Flush(true);
                }
                File.Move(temporary, file, true);
                return file;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    // 计划任务自注册：仓库里原来只有 /Run，没有 /RL HIGHEST 的注册代码，任务权限级别不可控，
    // 自动启动必然在 BossKeyAgentLoop 的环境门被判 2。这里补上注册，且只由已提权的守护进程调用。
    internal static class BossKeyTaskRegistration
    {
        internal const string TaskName = "MediaTools-BossKeyAgent";
        private const string HandoffFileName = "bosskey-launch.json";

        internal static string? ExtractTaskCommand(string? xml)
        {
            if (string.IsNullOrWhiteSpace(xml)) return null;
            try
            {
                var doc = System.Xml.Linq.XDocument.Parse(xml);
                System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
                var exec = doc.Root?.Element(ns + "Actions")?.Element(ns + "Exec")
                    ?? doc.Root?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Exec");
                string? command = exec?.Elements().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value;
                return string.IsNullOrWhiteSpace(command) ? null : command.Trim().Trim('"');
            }
            catch (System.Xml.XmlException)
            {
                return null;
            }
        }

        internal static bool IsTaskPathValid(string? xml, string expectedExecutable, out string? existingCommand)
        {
            existingCommand = ExtractTaskCommand(xml);
            if (string.IsNullOrWhiteSpace(existingCommand)) return false;
            string expanded = Environment.ExpandEnvironmentVariables(existingCommand);
            try
            {
                string actualFull = Path.GetFullPath(expanded);
                string expectedFull = Path.GetFullPath(expectedExecutable);
                return string.Equals(actualFull, expectedFull, StringComparison.OrdinalIgnoreCase) && File.Exists(actualFull);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        internal static bool TryQueryTaskXml(string taskName, out string? xml, out string detail)
        {
            xml = null;
            try
            {
                string task = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");
                var start = new ProcessStartInfo(task)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                start.ArgumentList.Add("/Query");
                start.ArgumentList.Add("/TN");
                start.ArgumentList.Add(taskName);
                start.ArgumentList.Add("/XML");
                using Process? process = Process.Start(start);
                if (process is null) { detail = "系统未返回 schtasks 句柄。"; return false; }
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();
                if (!process.WaitForExit(10000))
                {
                    try { process.Kill(true); } catch { }
                    detail = "查询计划任务超时。";
                    return false;
                }
                if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                {
                    detail = $"未找到或无法读取计划任务（代码 {process.ExitCode}）。";
                    return false;
                }
                xml = output;
                detail = "已读取计划任务配置。";
                return true;
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                detail = "查询计划任务失败：" + error.Message;
                return false;
            }
        }

        internal static ProcessStartInfo Create(string executable, string handoffDirectory)
        {
            string task = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");
            var start = new ProcessStartInfo(task) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("/Create");
            start.ArgumentList.Add("/TN"); start.ArgumentList.Add(TaskName);
            start.ArgumentList.Add("/TR"); start.ArgumentList.Add($"\"{executable}\" --params-file \"{Path.Combine(handoffDirectory, HandoffFileName)}\"");
            start.ArgumentList.Add("/SC"); start.ArgumentList.Add("ONCE");
            start.ArgumentList.Add("/ST"); start.ArgumentList.Add("00:00");
            start.ArgumentList.Add("/RL"); start.ArgumentList.Add("HIGHEST");
            start.ArgumentList.Add("/F");
            return start;
        }

        internal static bool TryCreate(string executable, string handoffDirectory, out string detail)
        {
            try
            {
                using Process? process = Process.Start(Create(executable, handoffDirectory));
                if (process is null) { detail = "系统未返回 schtasks 句柄。"; return false; }
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();
                if (!process.WaitForExit(15000))
                {
                    try { process.Kill(true); } catch (Exception killError) when (killError is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                    detail = "schtasks 注册超时。"; return false;
                }
                string trace = (output + error).Replace("\r\n", " ").Trim();
                if (trace.Length > 400) trace = trace[..400];
                detail = process.ExitCode == 0
                    ? $"已更新计划任务（{executable}）。"
                    : $"退出码{process.ExitCode}（可能需要管理员授权后自动修复路径：{executable}）";
                return process.ExitCode == 0;
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
            { detail = "注册失败：" + error.Message; return false; }
        }
    }
}
