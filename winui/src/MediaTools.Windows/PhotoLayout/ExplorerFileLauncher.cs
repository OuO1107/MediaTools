#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using MediaTools.Services.PhotoLayout;

namespace MediaTools.Windows.PhotoLayout;

public sealed class ExplorerFileLauncher : IFileExplorerLauncher
{
    public int? Reveal(string targetFile)
    {
        if (string.IsNullOrWhiteSpace(targetFile)) throw new ArgumentException("缺少要定位的文件。", nameof(targetFile));
        var start = new ProcessStartInfo("explorer.exe", $"/select,\"{targetFile}\"") { UseShellExecute = false };
        using var explorer = Process.Start(start) ?? throw new IOException("资源管理器未启动。");
        return explorer.Id;
    }
}
