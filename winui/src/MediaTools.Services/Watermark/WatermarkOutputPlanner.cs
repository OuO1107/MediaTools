#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;

namespace MediaTools.Services.Watermark;

public static class WatermarkOutputPlanner
{
    public const string OutputFolder = "水印";
    private static bool IsOutputFolder(string name) => name is OutputFolder or "已加水印";
    public static readonly IReadOnlyList<string> Extensions = [".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif"];

    public static IEnumerable<(string Path, string? Root)> Expand(IEnumerable<string> inputs, CancellationToken token)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string input in inputs)
        {
            if (string.IsNullOrWhiteSpace(input)) continue;
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
            if (root.Split(Path.DirectorySeparatorChar).Any(IsOutputFolder)) continue;
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out string? path))
            {
                token.ThrowIfCancellationRequested();
                if (!seen.Add(path)) continue;
                if (Directory.Exists(path))
                {
                    if (IsOutputFolder(Path.GetFileName(path))) continue;
                    foreach (string child in Directory.EnumerateFileSystemEntries(path, "*", options))
                    {
                        token.ThrowIfCancellationRequested();
                        pending.Push(child);
                    }
                }
                else if (Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) && File.Exists(path))
                    yield return (path, path == root ? null : root);
            }
        }
    }

    public static string Destination(WatermarkQueueItem item, WatermarkOptions options)
    {
        string parent = Path.GetDirectoryName(item.SourcePath)!;
        string directory = Path.Combine(parent, OutputFolder);
        if (options.UseCustomOutputDirectory)
        {
            if (!Path.IsPathFullyQualified(options.CustomOutputDirectory)) throw new IOException("请先选择输出文件夹。");
            string relative = item.SourceRoot is null ? "" : Path.GetRelativePath(item.SourceRoot, parent);
            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Contains(".."))
                throw new IOException("文件不在所选目录内。");
            directory = Path.GetFullPath(Path.Combine(options.CustomOutputDirectory, relative));
        }
        if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(directory))
            throw new IOException("测试模式只允许写入测试目录。");
        string extension = options.OutputFormat switch
        {
            OutputFormat.Jpeg => ".jpg",
            OutputFormat.Png => ".png",
            _ when Path.GetExtension(item.SourcePath).ToLowerInvariant() is ".webp" or ".heic" or ".heif" => ".png",
            _ => Path.GetExtension(item.SourcePath)
        };
        return Path.Combine(directory, Path.GetFileNameWithoutExtension(item.SourcePath) + extension);
    }

    private static string Publish(string temp, string target)
    {
        string stem = Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target));
        for (int index = 0; ; index++)
        {
            string candidate = index == 0 ? target : $"{stem}_{index}{Path.GetExtension(target)}";
            if (File.Exists(candidate)) continue;
            try { File.Move(temp, candidate, overwrite: false); return candidate; }
            catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate)) { }
        }
    }

    public static async Task<Dictionary<string, string>> ExportAsync(IReadOnlyList<WatermarkQueueItem> items,
        WatermarkOptions options, Func<WatermarkQueueItem, string, string, CancellationToken, Task> render,
        Action<int, string> progress, Func<Task> beginPublish, CancellationToken token, int maxDegreeOfParallelism = 1)
    {
        var pending = new List<(WatermarkQueueItem Item, string Temp, string Target)>(items.Count);
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var preset = options.ActivePreset ?? throw new InvalidOperationException("请先导入水印。");
        if (preset.Opacity <= 0) throw new InvalidOperationException("请提高水印不透明度。");
        bool landscape = false, portrait = false;
        int parallelism = Math.Clamp(maxDegreeOfParallelism, 1, 2);
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (item.Skipped) continue;
            if (item.Portrait) portrait = true;
            else landscape = true;
            if ((long)item.DisplayWidth * item.DisplayHeight > 12_000_000) parallelism = 1;
        }
        if (landscape && !WatermarkPresetStore.IsReady(preset, false) || portrait && !WatermarkPresetStore.IsReady(preset, true))
            throw new InvalidOperationException("缺少对应方向的水印，请先补齐或跳过。");
        int published = 0;
        try
        {
            string? previousDirectory = null;
            int completed = 0;
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (item.Skipped) continue;
                string target = Destination(item, options);
                string folder = Path.GetDirectoryName(target)!;
                if (folder != previousDirectory) Directory.CreateDirectory(folder);
                previousDirectory = folder;
                string temp = Path.Combine(folder, $".{Guid.NewGuid():N}.part");
                pending.Add((item, temp, target));
                if (parallelism == 1 || items.Count == 1)
                {
                    await render(item, temp, Path.GetExtension(target).ToLowerInvariant(), token).ConfigureAwait(false);
                    progress(++completed, item.SourcePath);
                }
            }
            if (completed == 0 && pending.Count > 0)
            {
                var gate = new object();
                await Parallel.ForEachAsync(pending, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = parallelism },
                    async (entry, cancellationToken) =>
                    {
                        await render(entry.Item, entry.Temp, Path.GetExtension(entry.Target).ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
                        lock (gate)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            progress(++completed, entry.Item.SourcePath);
                        }
                    }).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            await beginPublish().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            foreach (var entry in pending)
            {
                outputs[entry.Item.SourcePath] = Publish(entry.Temp, entry.Target);
                published++;
            }
            return outputs;
        }
        finally
        {
            List<Exception>? failures = null;
            for (int index = published; index < pending.Count; index++)
            {
                try { File.Delete(pending[index].Temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { (failures ??= []).Add(error); }
            }
            if (failures is not null) throw new AggregateException("部分临时文件清理失败。", failures);
        }
    }

    /// <summary>
    /// Production batch entry: all pending watermark items are staged in their
    /// destination folders and sent to the native backend in one batch request.
    /// Successful items publish atomically with same-name suffix preservation;
    /// failed or cancelled items leave no temporary files behind.
    /// </summary>
    public static async Task<WatermarkBatchExportResult> ExportBatchAsync(IReadOnlyList<WatermarkQueueItem> items,
        WatermarkOptions options,
        Func<IReadOnlyList<WatermarkRenderItem>, CancellationToken, Task<IReadOnlyList<WatermarkRenderOutcome>>> renderBatch,
        Action<int, string> progress, Func<Task> beginPublish, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(renderBatch);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(beginPublish);
        var pending = new List<(WatermarkQueueItem Item, string Temp, string Target)>(items.Count);
        var stagingDirectories = new List<string>();
        var stagingByFolder = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var preset = options.ActivePreset ?? throw new InvalidOperationException("请先导入水印。");
        if (preset.Opacity <= 0) throw new InvalidOperationException("请提高水印不透明度。");
        bool landscape = false, portrait = false;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (item.Skipped) continue;
            if (item.Portrait) portrait = true;
            else landscape = true;
        }
        if (landscape && !WatermarkPresetStore.IsReady(preset, false) || portrait && !WatermarkPresetStore.IsReady(preset, true))
            throw new InvalidOperationException("缺少对应方向的水印，请先补齐或跳过。");
        try
        {
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (item.Skipped) continue;
                string target = Destination(item, options);
                string folder = Path.GetDirectoryName(target)!;
                if (!stagingByFolder.TryGetValue(folder, out string? stageDirectory))
                {
                    Directory.CreateDirectory(folder);
                    stageDirectory = Path.Combine(folder, $".mts-watermark-{Guid.NewGuid():N}");
                    Directory.CreateDirectory(stageDirectory);
                    stagingByFolder[folder] = stageDirectory;
                    stagingDirectories.Add(stageDirectory);
                }
                string extension = Path.GetExtension(target).ToLowerInvariant();
                string temp = Path.Combine(stageDirectory, $"{pending.Count:D5}-{Guid.NewGuid():N}{extension}");
                pending.Add((item, temp, target));
            }
            if (pending.Count > 0)
            {
                var request = new WatermarkRenderItem[pending.Count];
                for (int index = 0; index < pending.Count; index++)
                {
                    var (item, temp, target) = pending[index];
                    var rect = WatermarkLayoutCalculator.Calculate(item, preset);
                    request[index] = new WatermarkRenderItem(index, item.SourcePath,
                        WatermarkPresetStore.FilePath(preset, item.Portrait), temp,
                        Path.GetExtension(target).ToLowerInvariant(), options.JpegQuality,
                        options.KeepMetadata, preset.Opacity, rect.X, rect.Y, rect.Width, rect.Height);
                }
                IReadOnlyList<WatermarkRenderOutcome> outcomes = await renderBatch(request, token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("水印后端没有返回结果。");
                token.ThrowIfCancellationRequested();
                var byIndex = new Dictionary<int, WatermarkRenderOutcome>();
                foreach (var outcome in outcomes)
                {
                    if (outcome is null || outcome.Index < 0 || outcome.Index >= pending.Count || byIndex.ContainsKey(outcome.Index))
                        throw new InvalidOperationException("水印后端返回的结果无效。");
                    byIndex[outcome.Index] = outcome;
                }
                if (byIndex.Count != pending.Count)
                    throw new InvalidOperationException("水印后端返回的结果不完整。");
                if (byIndex.Values.Any(outcome => outcome.Cancelled))
                    throw new OperationCanceledException(token);
                int completed = 0;
                var successful = new List<int>(pending.Count);
                for (int index = 0; index < pending.Count; index++)
                {
                    var (item, temp, _) = pending[index];
                    var outcome = byIndex[index];
                    if (!outcome.Ok || outcome.Data is null)
                    {
                        failures[item.SourcePath] = outcome.Error ?? "水印处理失败。";
                        TryDelete(temp);
                        continue;
                    }
                    successful.Add(index);
                    progress(++completed, item.SourcePath);
                }
                token.ThrowIfCancellationRequested();
                await beginPublish().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                foreach (int index in successful)
                {
                    var (item, temp, target) = pending[index];
                    try
                    {
                        outputs[item.SourcePath] = Publish(temp, target);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        failures[item.SourcePath] = error.Message;
                        TryDelete(temp);
                    }
                }
            }
            else
            {
                token.ThrowIfCancellationRequested();
                await beginPublish().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            return new WatermarkBatchExportResult(outputs, failures);
        }
        finally
        {
            List<Exception>? cleanupFailures = null;
            foreach (var entry in pending)
            {
                try
                {
                    if (File.Exists(entry.Temp)) File.Delete(entry.Temp);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    (cleanupFailures ??= []).Add(error);
                }
            }
            foreach (string stageDirectory in stagingDirectories)
            {
                try
                {
                    if (Directory.Exists(stageDirectory)) Directory.Delete(stageDirectory, recursive: false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    (cleanupFailures ??= []).Add(error);
                }
            }
            if (cleanupFailures is not null) throw new AggregateException("部分临时文件清理失败。", cleanupFailures);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
