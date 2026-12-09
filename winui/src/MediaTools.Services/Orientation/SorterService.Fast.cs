#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter.Probing;
using MediaTools.Services.Orientation;

namespace MediaTools.Modules.Sorter;

/// <summary>
/// 快速模式：**不跑 AI，但也不再“按后缀搬家”**。
///
/// <para><b>改造前的问题</b>：快速模式把 <c>Category</c> 写死成 Unknown、把 <c>ProbeSource</c>
/// 写死成 <c>extension-only</c>，于是 89 个 mp4 全落进 <c>&lt;批次名&gt;mp4</c>，
/// 用户看到“只分了图片”。它同时把原件 rename 走、且明写“本批不提供撤销”。</para>
///
/// <para><b>现在的口径</b>：</para>
/// <list type="bullet">
/// <item>视频：优先 <see cref="ContainerHeaderProbe"/>（纯托管读容器头），不行再
/// <see cref="InProcessMediaProbe"/>（进程内 avformat）；<b>全程不需要 ffprobe.exe</b>。
/// 按显示宽高判横/竖/方。</item>
/// <item>图片：<b>只按小写后缀</b>归类，一个后缀一个夹，不读元数据、不分方向、不建“图片RAW”。</item>
/// <item>文件夹名：<c>批次名 + 归类名</c> 直接相连（<c>261207横版素材</c>、<c>261207arw</c>），
/// 绝不带 <c> - 副本</c>、绝不加空格。</item>
/// <item>原件：<b>原位不动</b>，只写入分类副本；同名冲突绝不覆盖。</item>
/// <item>记录：清单/报告/位置记录全部落
/// <c>%LOCALAPPDATA%\MediaTools\sorter-state\&lt;rootKey&gt;</c>，素材盘里 0 个下划线内部夹。</item>
/// <item>撤销：走同一条 <see cref="SortManifestSession"/> + <see cref="SortUndoService"/> 通路，
/// 字节与 SHA-256 全量校验，与准确模式一致。</item>
/// </list>
/// </summary>
public partial class SorterService
{
    /// <summary>快速模式主流程。dryRun 只统计与写报告，不动任何文件。</summary>
    private ExtensionSortResult RunFast(string root, SorterOptions options, Action<SortProgress>? progress,
        Action<string>? log, Func<bool>? isCancelled, IReadOnlyCollection<string>? onlyFiles, bool dryRun)
    {
        LastManifestPath = LastReportPath = options.LastManifestPath = string.Empty;
        LastPythonLaunchAttempts = LastCacheInvalidations = 0;
        root = SortManifestStore.CanonicalRoot(root);
        var result = new ExtensionSortResult();
        // 旧版遗留的三个下划线夹一次性搬走；**只在实际整理时**搬，预览/扫描绝不移动任何文件。
        // 迁移失败只提示，不影响本次整理（旧位置仍被 ResolveLocation 支持）。

        // null 表示全量；空集合表示本轮没有文件，绝不能退化为全量整理。
        HashSet<string>? allowed = onlyFiles is null
            ? null : new HashSet<string>(onlyFiles.Select(Path.GetFullPath), PathComparer);
        List<MediaFile> files;
        try { files = Enumerate(root, options.GroupMode, allowed, log, progress, isCancelled, result.EnumerationErrors); }
        catch (OperationCanceledException) { result.Message = "整理已取消；未开始写副本。"; return result; }
        files.Sort((left, right) => string.CompareOrdinal(left.Path, right.Path));
        result.Files.AddRange(files);

        ClassifyByMetadata(files, progress, log, isCancelled);
        // 分类完成后再算目标：目标名依赖分类结果与批次基名。
        foreach (MediaFile file in files) file.TargetPath = FastTarget(file) ?? string.Empty;

        if (dryRun)
        {
            foreach (MediaFile file in files)
            {
                if (file.TargetPath.Length == 0 || file.Error.Length > 0) continue;
                if (File.Exists(file.TargetPath) || Directory.Exists(file.TargetPath))
                    file.Error = "分类目标已存在，执行时将报冲突，不覆盖。";
                result.Outcomes.Add(new ExtensionSortOutcome(file.Path, file.TargetPath)
                {
                    // 快速模式只写副本：记录成 Copy（Source=原件仍在原处，Target=分类副本），
                    // 绝不能记成 Archive（那表示原件被移走，收卡台投影会把最终位置算错）。
                    Error = file.Error, RetainedCopy = true
                });
            }
            result.ReportPath = LastReportPath = WriteFastReport(root, result);
            FillFastCounts(result, files);
            CompleteFastResult(result, false);
            result.Message = FastSummary(result, files) + (result.Success
                ? " 预览完成：未写入任何副本。" : " 预览发现冲突/待确认项，正式执行会被拒绝或留待确认。");
            SortManifestStore.SafeLog(log, result.Message);
            return result;
        }

        // 正式执行：先把旧版内部夹搬出素材盘（预览不动文件），再逐个复制并同步落清单；
        // 任何一条失败就中断，绝不“接着做完再说”。
        string migration = SorterStateMigration.TryMigrate(root, log);
        if (migration.Length > 0) SortManifestStore.SafeLog(log, migration);
        using var session = SortManifestSession.Create(root);
        result.ManifestPath = session.ManifestPath;
        string manifestError = string.Empty;
        int completed = 0;
        long lastTick = Stopwatch.GetTimestamp();
        try
        {
            foreach (MediaFile file in files)
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException("整理已取消；已写入的副本可按清单撤销。");
                if (file.TargetPath.Length == 0 || file.Error.Length > 0 || file.Review) continue;
                session.CopyFile(file.Path, file.TargetPath);
                result.Outcomes.Add(new ExtensionSortOutcome(file.Path, file.TargetPath)
                {
                    Copied = true, MoveMethod = "Copy", RetainedCopy = true
                });
                result.Copied++;
                completed++;
                if (completed == 1 || Stopwatch.GetElapsedTime(lastTick).TotalMilliseconds >= 120 || completed == files.Count)
                {
                    lastTick = Stopwatch.GetTimestamp();
                    ReportFastProgress(result, files, completed, "复制分类 ", progress);
                }
            }
            session.Finish(true);
        }
        catch (Exception error)
        {
            result.Success = false;
            manifestError = error.Message;
            try { session.Finish(false); }
            catch (Exception finishError) { manifestError += " 清单停止状态：" + finishError.Message; }
        }
        finally
        {
            LastManifestPath = options.LastManifestPath = result.ManifestPath;
        }

        FillFastCounts(result, files);
        bool broken = manifestError.Length > 0;
        // 位置记录（收卡台投影要读它）改存 sorter-state\<rootKey>\locations，素材盘不留内部夹。
        try { result.LocationRecordPath = ExtensionSortRecord.Save(root, result); }
        catch (Exception error)
        {
            broken = true;
            manifestError += (manifestError.Length > 0 ? " " : string.Empty) + "位置记录保存失败：" + error.Message;
        }
        try { result.ReportPath = LastReportPath = WriteFastReport(root, result); }
        catch (Exception error)
        {
            broken = true;
            manifestError += (manifestError.Length > 0 ? " " : string.Empty) + "报告保存失败：" + error.Message;
        }
        CompleteFastResult(result, broken);
        if (broken)
        {
            result.Message = "快速模式中断：" + manifestError + "；" + FastSummary(result, files)
                + " 已写入的副本可按清单撤销，原件未被删除。";
        }
        else
        {
            result.Message = FastSummary(result, files) + (result.Review == 0 && result.EnumerationErrors.Count == 0
                ? " 快速模式完成：原件原位不动，只写入分类副本。"
                : " 快速模式完成：待确认项留在批次根目录原地不动。");
        }
        SortManifestStore.SafeLog(log, result.Message);
        return result;
    }

    /// <summary>视频按容器元数据判方向；图片只按后缀归属。逐个上报实时计数。</summary>
    private static void ClassifyByMetadata(List<MediaFile> files, Action<SortProgress>? progress,
        Action<string>? log, Func<bool>? isCancelled)
    {
        int index = 0;
        long lastTick = Stopwatch.GetTimestamp();
        foreach (MediaFile file in files)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            index++;
            if (file.Error.Length == 0)
            {
                if (file.IsVideo) ProbeVideoByMetadata(file, log);
                else { file.Category = MediaOrientation.Image; file.ProbeSource = "extension"; }
            }
            file.Review = file.Category is MediaOrientation.Review or MediaOrientation.Unknown;
            if (index == files.Count || index % 16 == 0
                || Stopwatch.GetElapsedTime(lastTick).TotalMilliseconds >= 120)
            {
                lastTick = Stopwatch.GetTimestamp();
                var counts = new int[5];
                foreach (MediaFile counted in files) counts[FastCategoryIndex(counted)]++;
                progress?.Invoke(new SortProgress
                {
                    Percent = files.Count == 0 ? 0 : index * 40 / files.Count,
                    Message = $"识别方向 {index}/{files.Count}",
                    Counts = counts
                });
            }
        }
    }

    private static void ProbeVideoByMetadata(MediaFile file, Action<string>? log)
    {
        // 1) 纯托管容器头：mp4/mov/m4v/3gp/mkv/webm/avi，几百字节到几 KB 就能出结果。
        if (ContainerHeaderProbe.TryProbe(file.Path, out MediaProbeResult header)
            && header.Ok && header.Width > 0 && header.Height > 0)
        {
            ApplyProbe(file, header.Width, header.Height, (360 - header.Rotation % 360) % 360, "container-header");
            return;
        }
        // 2) 进程内 avformat：ts/m2ts/mts/mpg/wmv/flv/vob/rm 等没有托管解析器的容器。
        if (InProcessMediaProbe.TryProbe(file.Path, out MediaProbeResult inproc)
            && inproc.Ok && inproc.Width > 0 && inproc.Height > 0)
        {
            ApplyProbe(file, inproc.Width, inproc.Height, (360 - inproc.Rotation % 360) % 360, "avformat");
            return;
        }
        // 3) 都判不出：留在原地待确认，绝不用扩展名或文件名猜方向。
        file.Category = MediaOrientation.Review;
        file.ProbeSource = "unprobed";
        SortManifestStore.SafeLog(log, "快速模式无法在进程内读取画面尺寸，留在原地待确认：" + file.Path);
    }

    private static void ApplyProbe(MediaFile file, int width, int height, int rotation, string source)
    {
        file.Width = width;
        file.Height = height;
        file.Rotation = rotation;
        file.DisplayWidth = rotation % 180 == 0 ? width : height;
        file.DisplayHeight = rotation % 180 == 0 ? height : width;
        file.ProbeSource = source;
        double ratio = file.DisplayHeight <= 0 ? 0 : file.DisplayWidth / (double)file.DisplayHeight;
        file.Category = ratio is >= 0.92 and <= 1.08 ? MediaOrientation.Square
            : file.DisplayWidth > file.DisplayHeight ? MediaOrientation.Horizontal : MediaOrientation.Vertical;
    }

    /// <summary>
    /// 定版目标路径：视频 → <c>批次名 + 横/竖/方版素材</c>；图片 → <c>批次名 + 小写后缀</c>。
    /// 待确认返回 null（原地不动）。
    /// </summary>
    private static string? FastTarget(MediaFile file)
    {
        if (file.Review || file.Category is MediaOrientation.Unknown or MediaOrientation.Review) return null;
        if (string.IsNullOrWhiteSpace(file.GroupFolder)) return null;
        string folder = file.IsVideo
            ? SortBatchNaming.CategoryFolderName(file.GroupFolder, file.Category)
            : SortBatchNaming.ExtensionFolderName(file.GroupFolder, file.Path);
        string relative = string.IsNullOrWhiteSpace(file.RelativePath)
            ? Path.GetFileName(file.Path) : file.RelativePath;
        return Path.Combine(file.GroupFolder, folder, relative);
    }

    private static int FastCategoryIndex(MediaFile file) => file.Category switch
    {
        MediaOrientation.Image => 3,
        MediaOrientation.Horizontal => 0,
        MediaOrientation.Vertical => 1,
        MediaOrientation.Square => 2,
        MediaOrientation.Review => 4,
        _ => file.IsVideo ? 4 : 3
    };

    private static void FillFastCounts(ExtensionSortResult result, List<MediaFile> files)
    {
        result.HorizontalCount = files.Count(file => file.Category == MediaOrientation.Horizontal);
        result.VerticalCount = files.Count(file => file.Category == MediaOrientation.Vertical);
        result.SquareCount = files.Count(file => file.Category == MediaOrientation.Square);
        result.ImageRawCount = files.Count(file => !file.IsVideo && file.Error.Length == 0);
        result.Review = result.ReviewCount = files.Count(file => file.Review || file.Error.Length > 0);
        result.Skipped = result.ReviewCount;
    }

    /// <summary>正式执行收尾：只有“零待确认、零枚举错误、零中断”才算成功。</summary>
    private static void CompleteFastResult(ExtensionSortResult result, bool broken)
        => result.Success = !broken && result.ReviewCount == 0 && result.EnumerationErrors.Count == 0;

    private static string FastSummary(SortResult result, List<MediaFile> files)
        => $"快速模式：横版 {result.HorizontalCount}，竖版 {result.VerticalCount}，方版 {result.SquareCount}，"
            + $"图片 {result.ImageRawCount}，待确认 {result.ReviewCount}；复制 {result.Copied}。";

    private static void ReportFastProgress(SortResult result, List<MediaFile> files, int completed, string prefix,
        Action<SortProgress>? progress)
    {
        var counts = new int[5];
        foreach (MediaFile file in files) counts[FastCategoryIndex(file)]++;
        progress?.Invoke(new SortProgress
        {
            Percent = 40 + (files.Count == 0 ? 0 : completed * 55 / files.Count),
            Message = prefix + completed + "/" + files.Count,
            Counts = counts
        });
    }

    /// <summary>逐文件 CSV 报告；写到应用数据目录，素材盘里不留任何报告夹。</summary>
    private static string WriteFastReport(string root, ExtensionSortResult result)
    {
        string directory = SorterStatePaths.Reports(root);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "orientation_sort_"
            + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_"
            + Guid.NewGuid().ToString("N") + ".csv");
        using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(true));
        writer.WriteLine("分类,原文件,相对路径,归类文件夹,分类目标,已写入,失败原因");
        foreach (MediaFile file in result.Files)
        {
            string bucket = file.TargetPath.Length == 0 || string.IsNullOrWhiteSpace(file.GroupFolder)
                ? string.Empty : Path.GetFileName(Path.GetDirectoryName(file.TargetPath)) ?? string.Empty;
            ExtensionSortOutcome? outcome = result.Outcomes.FirstOrDefault(item =>
                string.Equals(item.Source, file.Path, StringComparison.OrdinalIgnoreCase));
            writer.WriteLine(string.Join(",", new[]
            {
                CategoryText(file), file.Path, file.RelativePath, bucket, file.TargetPath,
                outcome?.Copied == true ? "true" : "false", file.Error
            }.Select(Csv)));
        }
        foreach (string error in result.EnumerationErrors) writer.WriteLine(",,,,,," + Csv(error));
        return path;
    }

    private static string CategoryText(MediaFile file) => file.Category switch
    {
        MediaOrientation.Horizontal => "横版素材",
        MediaOrientation.Vertical => "竖版素材",
        MediaOrientation.Square => "方版素材",
        MediaOrientation.Image => "图片·" + Path.GetExtension(file.Path).TrimStart('.').ToLowerInvariant(),
        MediaOrientation.Review => "待确认",
        _ => "待确认"
    };
}
