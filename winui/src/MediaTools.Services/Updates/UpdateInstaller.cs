#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Updates;

/// <summary>解包限制与独立替换交接；传给脚本的只有本地路径、准确 PID 和启动时间。</summary>
public static class UpdateInstaller
{
    public static async Task<string> StageAsync(string package, string workingDirectory, CancellationToken cancellationToken)
    {
        string stage = Path.Combine(Path.GetFullPath(workingDirectory), "staged");
        if (Directory.Exists(stage)) Directory.Delete(stage, true);
        Directory.CreateDirectory(stage);
        try
        {
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(package);
                if (archive.Entries.Count > 20000) throw new InvalidDataException("更新包文件数量超出限制。");
                long expanded = 0;
                var names = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                    string target = Path.GetFullPath(Path.Combine(stage, relative));
                    bool link = ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;
                    if (link || Path.IsPathRooted(relative) || relative.Contains(':')
                        || !target.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        || !names.Add(target)) throw new InvalidDataException("更新包包含越界、链接或重复路径，已拒绝安装。");
                    expanded = checked(expanded + entry.Length);
                    if (expanded > 8L * 1024 * 1024 * 1024) throw new InvalidDataException("更新包解压大小超出限制。");
                    if (entry.Name.Length == 0) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, false);
                }
                foreach (string required in new[] { "MediaTools.WinUI.exe", "MediaTools.WinUI.dll", "MediaTools.WinUI.deps.json", "MediaTools.WinUI.runtimeconfig.json" })
                    if (!File.Exists(Path.Combine(stage, required))) throw new InvalidDataException("更新包缺少完整的 WinUI 运行文件，已拒绝安装。");
            }, cancellationToken).ConfigureAwait(false);
            return stage;
        }
        catch { if (Directory.Exists(stage)) Directory.Delete(stage, true); throw; }
    }

    public static void Launch(string stage, string workingDirectory, string applicationDirectory, string script)
    {
        string install = Path.GetFullPath(applicationDirectory).TrimEnd(Path.DirectorySeparatorChar);
        string work = Path.GetFullPath(workingDirectory).TrimEnd(Path.DirectorySeparatorChar);
        if (!File.Exists(script) || !Directory.Exists(stage) || install.Equals(work, StringComparison.OrdinalIgnoreCase)
            || work.StartsWith(install + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新辅助文件缺失或缓存路径无效。");
        // 脚本先复制到缓存，替换应用目录时不锁住旧脚本。
        string helper = Path.Combine(work, "Install-Update.ps1"); File.Copy(script, helper, true);
        using var current = Process.GetCurrentProcess();
        string plan = Path.Combine(work, "install-plan.json");
        File.WriteAllText(plan, JsonSerializer.Serialize(new { ProcessId = Environment.ProcessId,
            ProcessStartUtcTicks = current.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            InstallDirectory = install, WorkingDirectory = work, StageDirectory = stage, Executable = "MediaTools.WinUI.exe" }));
        string pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        if (!File.Exists(pwsh)) pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var info = new ProcessStartInfo(pwsh) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = work };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-ExecutionPolicy", "Bypass", "-File", helper, "-Plan", plan }) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动隐藏更新辅助进程。");
    }
}
