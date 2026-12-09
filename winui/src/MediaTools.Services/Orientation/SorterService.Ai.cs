#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Services.Orientation;

namespace MediaTools.Modules.Sorter;

public partial class SorterService
{
    public SortResult Run(SortRequest request, Action<string>? log = null,
        Action<SortProgress>? progress = null, Func<bool>? isCancelled = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = request.ToOptions();
        var probe = new ToolStatus { Path = request.FfprobePath };
        if (request.Mode == SortMode.Fast && request.DryRun)
            return Preview(request.Root, options, null, probe, progress, log, isCancelled);
        return Run(request.Root, options, null, probe, progress, log, isCancelled, request.OnlyFiles);
    }

    private SortResult RunAccurate(string root, SorterOptions options, ToolStatus? ffprobe,
        Action<SortProgress>? progress, Action<string>? log, Func<bool>? isCancelled,
        IReadOnlyCollection<string>? onlyFiles, bool dryRun)
    {
        LastManifestPath = LastReportPath = options.LastManifestPath = string.Empty;
        LastPythonLaunchAttempts = LastCacheInvalidations = 0;
        root = SortManifestStore.CanonicalRoot(root);
        var errors = new List<string>();
        // 只在实际整理（非预览）时把旧版内部夹搬出素材盘，预览/扫描绝不移动任何文件。
        if (!dryRun)
        {
            string migration = SorterStateMigration.TryMigrate(root, log);
            if (migration.Length > 0) SortManifestStore.SafeLog(log, migration);
        }
        var allowed = onlyFiles is null ? null : new HashSet<string>(onlyFiles.Select(Path.GetFullPath), PathComparer);
        List<MediaFile> files = Enumerate(root, options.GroupMode, allowed, log, progress, isCancelled, errors);
        using var engine = new AiOrientationSorterEngine(options.OnnxModelPath, options.FfmpegPath,
            ffprobe?.Path, options.EnableDirectMl, log);
        SortResult result = engine.Run(root, files, dryRun, options.FixWrongRotation, progress, isCancelled);
        if (errors.Count > 0)
        {
            result.Success = false;
            result.Message += " 枚举失败：" + string.Join("；", errors);
        }
        LastManifestPath = options.LastManifestPath = result.ManifestPath;
        LastReportPath = result.ReportPath;
        return result;
    }

    private ScanSummary ScanAccurate(string root, SorterOptions options, ToolStatus? ffprobe,
        Action<string>? log, Action<SortProgress>? progress, Func<bool>? isCancelled)
    {
        SortResult result = RunAccurate(root, options, ffprobe, progress, log, isCancelled, null, true);
        return new ScanSummary
        {
            Files = result.Files, TotalFiles = result.Files.Count, ReviewCount = result.ReviewCount,
            FfprobeAvailable = true, Message = result.Success ? string.Empty : result.Message,
            Groups = result.Files.GroupBy(file => file.Group).Select(group => new GroupSummary
            {
                Name = group.Key, Folder = group.First().GroupFolder, Status = "AI 准确模式",
                VideoCount = group.Count(file => file.IsVideo), ImageCount = group.Count(file => !file.IsVideo),
                Horizontal = group.Count(file => file.Category == MediaOrientation.Horizontal),
                Vertical = group.Count(file => file.Category == MediaOrientation.Vertical),
                Square = group.Count(file => file.Category == MediaOrientation.Square),
                Review = group.Count(file => file.Category == MediaOrientation.Review)
            }).ToList()
        };
    }
}
