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
            try { File.Move(temp, candidate, overwrite: false); return candidate; }
            catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate)) { }
        }
    }

    public static async Task<Dictionary<string, string>> ExportAsync(IReadOnlyList<WatermarkQueueItem> items,
        WatermarkOptions options, Func<WatermarkQueueItem, string, string, CancellationToken, Task> render,
        Action<int, string> progress, Func<Task> beginPublish, CancellationToken token)
    {
        var pending = new List<(WatermarkQueueItem Item, string Temp, string Target)>();
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var preset = options.ActivePreset ?? throw new InvalidOperationException("请先导入水印。");
        if (preset.Opacity <= 0) throw new InvalidOperationException("请提高水印不透明度。");
        if (items.Any(item => !item.Skipped && !WatermarkPresetStore.IsReady(preset, item.Portrait)))
            throw new InvalidOperationException("缺少对应方向的水印，请先补齐或跳过。");
        try
        {
            int count = 0;
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (item.Skipped) continue;
                string target = Destination(item, options);
                string folder = Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(folder);
                string temp = Path.Combine(folder, $".{Guid.NewGuid():N}.part");
                pending.Add((item, temp, target));
                await render(item, temp, Path.GetExtension(target).ToLowerInvariant(), token).ConfigureAwait(false);
                progress(++count, item.SourcePath);
            }
            token.ThrowIfCancellationRequested();
            await beginPublish().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            foreach (var entry in pending)
                outputs[entry.Item.SourcePath] = Publish(entry.Temp, entry.Target);
            return outputs;
        }
        finally
        {
            List<Exception>? failures = null;
            foreach (var entry in pending)
            {
                try { File.Delete(entry.Temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { (failures ??= []).Add(error); }
            }
            if (failures is not null) throw new AggregateException("部分临时文件清理失败。", failures);
        }
    }
}
