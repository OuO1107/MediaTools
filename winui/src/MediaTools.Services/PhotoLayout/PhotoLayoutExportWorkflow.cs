#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Logging;

namespace MediaTools.Services.PhotoLayout;

public interface IPhotoLayoutRasterExporter
{
    Task<PhotoLayoutExportResult> ExportAsync(PhotoLayoutGroup group, string destination,
        PhotoLayoutExportSettings settings, PhotoLayoutWatermark? watermark = null,
        CancellationToken cancellationToken = default);
}

public readonly record struct PhotoLayoutExportResult(int Width, int Height, long Bytes, int Quality);

public sealed class PhotoLayoutExportLimitException(PhotoLayoutExportFormat format, long bytes, long maximumBytes)
    : IOException($"PNG 成品为 {bytes / 1024d / 1024d:0.##}MB，超过 {maximumBytes / 1024d / 1024d:0.##}MB 上限；未写出成品。")
{
    public PhotoLayoutExportFormat Format { get; } = format;
    public long Bytes { get; } = bytes;
    public long MaximumBytes { get; } = maximumBytes;
}

public enum PhotoLayoutPngChoice { UseJpeg, ReduceWidth, Cancel }

public sealed record PhotoLayoutExportCallbacks(Action<string> Feedback, Action<int, string> Progress,
    Func<PhotoLayoutExportLimitException, Task<PhotoLayoutPngChoice>> ChoosePngLimit, Action UseJpeg)
{
    public Action<IReadOnlyList<string>>? Committed { get; init; }
    public Action<string>? AppendFeedback { get; init; }
}

internal sealed class PhotoLayoutExportWorkflow(IPhotoLayoutRasterExporter renderer)
{
    internal async Task<IReadOnlyList<string>> RunAsync(string outputDirectory, IReadOnlyList<PhotoLayoutGroup> jobs,
        PhotoLayoutWatermark? watermark, Func<PhotoLayoutExportSettings> copySettings,
        PhotoLayoutExportCallbacks callbacks, CancellationToken shutdown)
    {
        var staged = new List<(string TemporaryPath, string Destination)>();
        var generated = new List<string>();
        IReadOnlyList<string> committed = [];
        string feedback = string.Empty;

        try
        {
            Directory.CreateDirectory(outputDirectory);
            while (true)
            {
                staged.Clear();
                PhotoLayoutExportSettings settings = copySettings();
                string extension = settings.Format == PhotoLayoutExportFormat.Png ? ".png" : ".jpg";
                string[] destinations = PlanOutputPaths(outputDirectory, jobs.Count, extension);
                try
                {
                    for (int index = 0; index < jobs.Count; index++)
                    {
                        string temporary = Path.Combine(outputDirectory, $".photolayout-{Guid.NewGuid():N}.stage");
                        staged.Add((temporary, destinations[index]));
                        ShowFeedback($"正在导出 {index + 1}/{jobs.Count}…");
                        var result = await renderer.ExportAsync(jobs[index], temporary, settings, watermark, shutdown);
                        callbacks.Progress(100 * (index + 1) / jobs.Count,
                            $"{Path.GetFileName(destinations[index])} · {result.Width}×{result.Height}px");
                    }
                    break;
                }
                catch (PhotoLayoutExportLimitException error)
                {
                    foreach ((string temporary, _) in staged) TryDeleteOutput(temporary);
                    staged.Clear();
                    PhotoLayoutPngChoice choice = await callbacks.ChoosePngLimit(error);
                    if (choice != PhotoLayoutPngChoice.UseJpeg)
                    {
                        ShowFeedback(choice == PhotoLayoutPngChoice.ReduceWidth
                            ? "已取消导出；可调低成品宽度后重新导出。"
                            : "已取消超限 PNG 导出，未生成文件。");
                        return [];
                    }
                    callbacks.UseJpeg();
                }
            }

            foreach ((string temporary, string destination) in staged)
            {
                shutdown.ThrowIfCancellationRequested();
                File.Move(temporary, destination, false);
                generated.Add(destination);
            }
            committed = generated.AsReadOnly();
            ShowFeedback("已导出 " + string.Join("、", generated.Select(path => Path.GetFileName(path))));
            callbacks.Committed?.Invoke(committed);
        }
        catch (OperationCanceledException) { ShowFeedback("导出已取消。"); }
        catch (Exception error)
        {
            ShowFeedback("导出失败：" + error.Message);
            AppLog.Warn("照片拼版", feedback, error);
        }
        finally
        {
            if (committed.Count == 0)
                foreach (string path in generated) TryDeleteOutput(path);
            foreach ((string temporary, _) in staged) TryDeleteOutput(temporary);
        }

        return committed;

        void ShowFeedback(string message)
        {
            feedback = message;
            callbacks.Feedback(message);
        }

        void TryDeleteOutput(string path)
        {
            try { File.Delete(path); }
            catch (Exception error)
            {
                string suffix = " 未能清理 " + Path.GetFileName(path);
                feedback += suffix;
                if (callbacks.AppendFeedback is { } append) append(suffix);
                else callbacks.Feedback(feedback);
                AppLog.Warn("照片拼版", "清理失败：" + path, error);
            }
        }
    }

    private static string[] PlanOutputPaths(string directory, int count, string extension)
    {
        var paths = new List<string>(count);
        int index = 1;
        while (paths.Count < count)
        {
            string name = $"拼版{index:00}";
            if (File.Exists(Path.Combine(directory, name + ".jpg"))
                || File.Exists(Path.Combine(directory, name + ".png")))
            {
                index++;
                continue;
            }
            paths.Add(Path.Combine(directory, name + extension));
            index++;
        }
        return paths.ToArray();
    }
}
