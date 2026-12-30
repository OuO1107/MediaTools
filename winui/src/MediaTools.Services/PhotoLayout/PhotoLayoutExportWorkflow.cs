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
    private sealed class BeginRequest { public string OutputDirectory { get; set; } = string.Empty; }
    private sealed class BeginResponse { public string StagingDirectory { get; set; } = string.Empty; }
    private sealed class PlanPathsRequest { public string Directory { get; set; } = string.Empty; public int Count { get; set; } public string Extension { get; set; } = string.Empty; }
    private sealed class PathsResponse { public string[] Paths { get; set; } = []; }
    private sealed class StagedEntry { public string Temporary { get; set; } = string.Empty; public string Destination { get; set; } = string.Empty; }
    private sealed class PublishRequest { public StagedEntry[] Staged { get; set; } = []; }
    private sealed class GeneratedResponse { public string[] Generated { get; set; } = []; }
    private sealed class CleanupRequest
    {
        public string[] Generated { get; set; } = [];
        public string[] Staged { get; set; } = [];
        public string? StagingDirectory { get; set; }
    }
    private sealed class CleanupFailure { public string Path { get; set; } = string.Empty; public string Message { get; set; } = string.Empty; public bool IsDirectory { get; set; } }
    private sealed class CleanupResponse { public CleanupFailure[] Failures { get; set; } = []; }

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
            stagingDirectory = PhotoNativeBridge.Execute<BeginRequest, BeginResponse>(
                "photo.layout.workflow.begin", new BeginRequest { OutputDirectory = outputDirectory }).StagingDirectory;
            while (true)
            {
                staged.Clear();
                PhotoLayoutExportSettings settings = copySettings();
                string extension = settings.Format == PhotoLayoutExportFormat.Png ? ".png" : ".jpg";
                string[] destinations = PhotoNativeBridge.Execute<PlanPathsRequest, PathsResponse>(
                    "photo.layout.workflow.plan-paths", new PlanPathsRequest
                    {
                        Directory = outputDirectory,
                        Count = jobs.Count,
                        Extension = extension
                    }).Paths;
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

            var publishRequest = new PublishRequest
            {
                Staged = staged.Select(entry => new StagedEntry
                {
                    Temporary = entry.TemporaryPath,
                    Destination = entry.Destination
                }).ToArray()
            };
            GeneratedResponse published = PhotoNativeBridge.Execute<PublishRequest, GeneratedResponse>(
                "photo.layout.workflow.publish", publishRequest, shutdown);
            generated.AddRange(published.Generated);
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
            var cleanupRequest = new CleanupRequest
            {
                Generated = committed.Count == 0 ? generated.ToArray() : [],
                Staged = staged.Select(entry => entry.TemporaryPath).ToArray(),
                StagingDirectory = stagingDirectory
            };
            CleanupResponse cleanup = PhotoNativeBridge.Execute<CleanupRequest, CleanupResponse>(
                "photo.layout.workflow.cleanup", cleanupRequest);
            foreach (CleanupFailure failure in cleanup.Failures)
            {
                string suffix = " 未能清理 " + Path.GetFileName(failure.Path);
                feedback += suffix;
                if (callbacks.AppendFeedback is { } append) append(suffix);
                else callbacks.Feedback(feedback);
                AppLog.Warn("照片拼版", "清理失败：" + failure.Path, new IOException(failure.Message));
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
}
