#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Logging;

namespace MediaTools.Services.PhotoLayout;

public sealed record PhotoLayoutRasterJob(PhotoLayoutGroup Group, string TemporaryPath,
    PhotoLayoutExportSettings Settings, PhotoLayoutWatermark? Watermark);

public interface IPhotoLayoutRasterExporter
{
    Task<PhotoLayoutExportResult> ExportAsync(PhotoLayoutGroup group, string destination,
        PhotoLayoutExportSettings settings, PhotoLayoutWatermark? watermark = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Native-capable exporters override this to send the whole batch in one
    /// request. Test doubles without a batch implementation fall back to the
    /// single-item contract while sharing the same staging/publish workflow.
    /// </summary>
    async Task<IReadOnlyList<PhotoLayoutExportResult>> ExportBatchAsync(
        IReadOnlyList<PhotoLayoutRasterJob> jobs, CancellationToken cancellationToken = default)
    {
        var results = new List<PhotoLayoutExportResult>(jobs.Count);
        foreach (PhotoLayoutRasterJob job in jobs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await ExportAsync(job.Group, job.TemporaryPath, job.Settings,
                job.Watermark, cancellationToken).ConfigureAwait(false));
        }
        return results;
    }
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
        string? stagingDirectory = null;

        try
        {
            Directory.CreateDirectory(outputDirectory);
            // All staged files live in one unique private directory on the same
            // volume as the final outputs, so publishing is an atomic rename.
            stagingDirectory = Path.Combine(outputDirectory, $".photolayout-stage-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingDirectory);
            while (true)
            {
                staged.Clear();
                PhotoLayoutExportSettings settings = copySettings();
                string extension = settings.Format == PhotoLayoutExportFormat.Png ? ".png" : ".jpg";
                string[] destinations = PlanOutputPaths(outputDirectory, jobs.Count, extension);
                try
                {
                    var batchJobs = new PhotoLayoutRasterJob[jobs.Count];
                    for (int index = 0; index < jobs.Count; index++)
                    {
                        string temporary = Path.Combine(stagingDirectory, $"{index:D5}-{Guid.NewGuid():N}.stage");
                        staged.Add((temporary, destinations[index]));
                        batchJobs[index] = new PhotoLayoutRasterJob(jobs[index], temporary, settings, watermark);
                    }
                    if (jobs.Count > 0)
                        ShowFeedback($"正在导出 0/{jobs.Count}…");
                    IReadOnlyList<PhotoLayoutExportResult> results = jobs.Count == 0
                        ? [] : await renderer.ExportBatchAsync(batchJobs, shutdown);
                    if (results.Count != jobs.Count)
                        throw new InvalidOperationException("拼版导出结果数量无效。");
                    for (int index = 0; index < results.Count; index++)
                    {
                        PhotoLayoutExportResult result = results[index];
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
            if (stagingDirectory is not null)
            {
                try
                {
                    if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, recursive: false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    string suffix = " 未能清理 " + Path.GetFileName(stagingDirectory);
                    feedback += suffix;
                    if (callbacks.AppendFeedback is { } append) append(suffix);
                    else callbacks.Feedback(feedback);
                    AppLog.Warn("照片拼版", "清理失败：" + stagingDirectory, error);
                }
            }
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
