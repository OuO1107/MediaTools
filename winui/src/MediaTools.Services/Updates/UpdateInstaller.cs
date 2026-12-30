#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Updates;

/// <summary>解包限制与独立替换交接；传给脚本的只有本地路径、准确 PID 和启动时间。</summary>
public static class UpdateInstaller
{
    public static async Task<string> StageAsync(string package, string workingDirectory, CancellationToken cancellationToken)
    {
        string stage = UpdateIoNative.StageDirectory(Path.GetFullPath(workingDirectory)).StageDirectory;
        if (Directory.Exists(stage)) Directory.Delete(stage, true);
        Directory.CreateDirectory(stage);
        try
        {
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(package);
                UpdateIoStageCount count = UpdateIoNative.StageCount(archive.Entries.Count);
                if (count.Error.Length != 0) throw new InvalidDataException(count.Error);
                var entries = new List<object>(archive.Entries.Count);
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                    string target = Path.GetFullPath(Path.Combine(stage, relative));
                    entries.Add(new
                    {
                        relative,
                        length = entry.Length,
                        externalAttributes = entry.ExternalAttributes,
                        targetPath = target,
                        directoryEntry = entry.Name.Length == 0
                    });
                }
                UpdateIoStagePlan plan = UpdateIoNative.StagePlan(stage, entries.ToArray());
                if (plan.ErrorBeforeLoop) throw new InvalidDataException(plan.Error);
                for (int index = 0; index < plan.Items.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    UpdateIoStageItem item = plan.Items[index];
                    if (item.CreateDirectory) { Directory.CreateDirectory(item.TargetPath); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(item.TargetPath)!);
                    archive.Entries[index].ExtractToFile(item.TargetPath, false);
                }
                if (plan.Error.Length != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new InvalidDataException(plan.Error);
                }
                UpdateIoStageVerify verify = UpdateIoNative.StageVerify(stage);
                if (!verify.Ok) throw new InvalidDataException(verify.Message);
            }, cancellationToken).ConfigureAwait(false);
            return stage;
        }
        catch { if (Directory.Exists(stage)) Directory.Delete(stage, true); throw; }
    }

    public static void Launch(string stage, string workingDirectory, string applicationDirectory, string script)
    {
        using var current = Process.GetCurrentProcess();
        UpdateIoLaunchPlan plan = UpdateIoNative.LaunchPlan(stage,
            Path.GetFullPath(workingDirectory), Path.GetFullPath(applicationDirectory), script,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            (uint)Environment.ProcessId,
            current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        if (!plan.Ok) throw new InvalidOperationException(plan.Error);
        // 脚本先复制到缓存，替换应用目录时不锁住旧脚本。
        File.Copy(script, plan.HelperPath, true);
        File.WriteAllText(plan.PlanPath, plan.PlanJson);
        var info = new ProcessStartInfo(plan.PowerShellPath)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = plan.WorkingDirectory
        };
        foreach (string argument in plan.Arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException(plan.StartFailureMessage);
    }
}
