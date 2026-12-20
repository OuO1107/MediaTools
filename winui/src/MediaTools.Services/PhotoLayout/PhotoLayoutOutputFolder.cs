#nullable enable
using System;
using MediaTools.Core.Logging;

namespace MediaTools.Services.PhotoLayout;

public interface IFileExplorerLauncher
{
    int? Reveal(string targetFile);
}

public interface IPhotoLayoutOutputFolderOpener
{
    string? Reveal(string targetFile);
}

public sealed class PhotoLayoutOutputFolderOpener(IFileExplorerLauncher launcher) : IPhotoLayoutOutputFolderOpener
{
    public string? Reveal(string targetFile)
    {
        try
        {
            int? processId = launcher.Reveal(targetFile);
            if (processId is int id)
                AppLog.Info("照片拼版", $"导出完成，自动打开资源管理器并定位：{targetFile}，PID={id}");
            return null;
        }
        catch (Exception error)
        {
            AppLog.Warn("照片拼版", $"输出文件夹未能打开：{error.Message}", error);
            return error.Message;
        }
    }
}
