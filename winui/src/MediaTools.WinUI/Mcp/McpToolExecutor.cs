#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Core.Settings;
using MediaTools.Modules.Lut;
using MediaTools.Modules.Resolve;
using MediaTools.Modules.Sorter;
using MediaTools.Services;
using MediaTools.Services.AssetParser;
using MediaTools.Services.FormatConvert;
using MediaTools.Services.Gpu;
using MediaTools.Services.Lut;
using MediaTools.Services.PhotoLayout;
using MediaTools.Services.Watermark;
using MediaTools.Windows.PhotoLayout;
using MediaTools.Windows.Watermark;
using MediaTools.WinUI.Ingest;
using MediaTools.WinUI.Pages;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI.Mcp;

/// <summary>MediaTools MCP 9 项业务工具执行器，共用配置家（预设/路径/外部工具），全部返回结构化 JSON。</summary>
internal sealed class McpToolExecutor
{
    private readonly string _configDirectory;
    private readonly Func<IReadOnlyList<RemovableCard>> _getRemovableDrives;
    private readonly Func<WinUiSettings, string, string?> _resolveToolPath;

    public McpToolExecutor(
        string configDirectory,
        Func<IReadOnlyList<RemovableCard>>? getRemovableDrives = null,
        Func<WinUiSettings, string, string?>? resolveToolPath = null)
    {
        _configDirectory = Path.GetFullPath(configDirectory);
        _getRemovableDrives = getRemovableDrives ?? CardIngestService.GetRemovableDrives;
        _resolveToolPath = resolveToolPath ?? DefaultResolveToolPath;
    }

    public async Task<McpToolCallResult> ExecuteAsync(
        string toolName,
        JsonObject? args,
        WinUiSettings settings,
        CancellationToken cancellationToken)
    {
        args ??= new JsonObject();
        if (McpToolCatalog.ValidateArguments(toolName, args) is McpToolCallResult invalid)
            return invalid;
        AppLog.Info("MCP", $"执行工具：{toolName}");
        try
        {
            return toolName switch
            {
                McpToolCatalog.ToolGetIngestStatus => ExecuteGetIngestStatus(args, settings),
                McpToolCatalog.ToolConvertFormat => await ExecuteConvertFormatAsync(args, settings, cancellationToken).ConfigureAwait(false),
                McpToolCatalog.ToolSortMedia => await Task.Run(() => ExecuteSortMedia(args, settings, cancellationToken), cancellationToken).ConfigureAwait(false),
                McpToolCatalog.ToolUndoSort => await Task.Run(() => ExecuteUndoSort(args, settings, cancellationToken), cancellationToken).ConfigureAwait(false),
                McpToolCatalog.ToolParseMedia => await ExecuteParseMediaAsync(args, settings, cancellationToken).ConfigureAwait(false),
                McpToolCatalog.ToolApplyWatermark => await ExecuteApplyWatermarkAsync(args, settings, cancellationToken).ConfigureAwait(false),
                McpToolCatalog.ToolCreatePhotoLayout => await ExecuteCreatePhotoLayoutAsync(args, cancellationToken).ConfigureAwait(false),
                McpToolCatalog.ToolSplitLut => await Task.Run(() => ExecuteSplitLut(args, cancellationToken), cancellationToken).ConfigureAwait(false),
                McpToolCatalog.ToolConvertTimeline => await Task.Run(() => ExecuteConvertTimeline(args, settings, cancellationToken), cancellationToken).ConfigureAwait(false),
                _ => Error(McpErrorCodes.UnknownTool, $"未知工具：{toolName}")
            };
        }
        catch (OperationCanceledException)
        {
            return Error(McpErrorCodes.Cancelled, $"工具 {toolName} 已取消执行。");
        }
        catch (Exception ex)
        {
            AppLog.Warn("MCP", $"工具 {toolName} 执行异常：{ex.Message}", ex);
            return Error(McpErrorCodes.ToolException, $"{toolName} 执行失败：{ex.Message}");
        }
    }

    // ─────────────────────────── 1. get_ingest_status ───────────────────────────

    private McpToolCallResult ExecuteGetIngestStatus(JsonObject args, WinUiSettings settings)
    {
        bool includeTools = GetBool(args, "includeToolsStatus") ?? true;
        IReadOnlyList<RemovableCard> drives = _getRemovableDrives();

        var cardsArray = new JsonArray();
        foreach (RemovableCard card in drives)
        {
            cardsArray.Add(new JsonObject
            {
                ["root"] = card.Root,
                ["label"] = card.Label,
                ["title"] = card.Title,
                ["capacityBytes"] = card.Capacity,
                ["availableBytes"] = card.Available,
                ["usedBytes"] = Math.Max(0, card.Capacity - card.Available),
                ["spaceText"] = card.SpaceText
            });
        }

        string destRoot = !string.IsNullOrWhiteSpace(settings.Workspace.IngestDestinationRoot)
            ? settings.Workspace.IngestDestinationRoot
            : CardIngestService.DefaultDestinationRoot;

        JsonObject destInfo = BuildDestinationDriveInfo(destRoot);

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["tool"] = McpToolCatalog.ToolGetIngestStatus,
            ["appVersion"] = McpSkillGuide.ResolveAppVersion(),
            ["configDirectory"] = _configDirectory,
            ["cardCount"] = drives.Count,
            ["cards"] = cardsArray,
            ["destinationRoot"] = destRoot,
            ["destination"] = destInfo,
            ["ingestPreferences"] = new JsonObject
            {
                ["copyXml"] = settings.IngestCopyXml,
                ["copyAndSort"] = settings.IngestCopyAndSort,
                ["openOutputFolder"] = settings.IngestOpenOutputFolder
            }
        };

        if (includeTools)
        {
            IReadOnlyList<MissingToolInfo> missing = GetMissingToolsSafe(settings);
            payload["toolsReady"] = missing.Count == 0;
            payload["missingTools"] = SerializeMissingTools(missing);
        }

        return new McpToolCallResult(true, payload);
    }

    private static JsonObject BuildDestinationDriveInfo(string destRoot)
    {
        var obj = new JsonObject
        {
            ["path"] = destRoot,
            ["exists"] = Directory.Exists(destRoot)
        };
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(destRoot));
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                obj["drive"] = drive.Name;
                if (drive.IsReady)
                {
                    obj["driveReady"] = true;
                    obj["totalBytes"] = drive.TotalSize;
                    obj["availableBytes"] = drive.AvailableFreeSpace;
                    obj["availableGiB"] = Math.Round(drive.AvailableFreeSpace / 1073741824.0, 2);
                }
                else
                {
                    obj["driveReady"] = false;
                }
            }
        }
        catch (Exception ex)
        {
            obj["driveReady"] = false;
            obj["driveError"] = ex.Message;
        }
        return obj;
    }

    // ─────────────────────────── 2. convert_format ───────────────────────────

    private async Task<McpToolCallResult> ExecuteConvertFormatAsync(
        JsonObject args,
        WinUiSettings settings,
        CancellationToken cancellationToken)
    {
        List<string> rawInputs = GetStringList(args, "inputs");
        if (rawInputs.Count == 0)
            return ArgumentError("inputs", "请提供至少一个待转换的文件或文件夹路径。");

        string requestedTarget = GetString(args, "target");
        string explicitOutputDir = GetString(args, "outputDirectory");

        string? effectiveOutputDir = !string.IsNullOrWhiteSpace(explicitOutputDir)
            ? Path.GetFullPath(explicitOutputDir)
            : !string.IsNullOrWhiteSpace(settings.FormatConvert.OutputDirectory)
                ? settings.FormatConvert.OutputDirectory
                : null;

        var prefs = new FormatConvertPreferences(
            AudioTargetId: settings.FormatConvert.PreferredAudioTarget,
            VideoTargetId: settings.FormatConvert.PreferredVideoTarget,
            ImageTargetId: settings.FormatConvert.PreferredImageTarget,
            EncryptedTargetId: settings.FormatConvert.PreferredEncryptedTarget);

        List<string> missingInputs = new();
        List<string> existingInputs = new();
        foreach (string item in rawInputs)
        {
            string full = Path.GetFullPath(item);
            if (File.Exists(full) || Directory.Exists(full)) existingInputs.Add(full);
            else missingInputs.Add(item);
        }

        List<string> expanded = FormatConvertCatalog.ExpandSupportedPaths(existingInputs);
        if (expanded.Count == 0)
        {
            var payload = new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = McpErrorCodes.NoSupportedFiles,
                ["message"] = missingInputs.Count > 0
                    ? $"未找到可转换的支持文件（有 {missingInputs.Count} 个输入路径不存在）。"
                    : "输入中未发现受支持的音频/视频/图片/加密音乐文件。",
                ["missingInputs"] = ToJsonArray(missingInputs)
            };
            return new McpToolCallResult(false, payload);
        }

        // 规划每项的目标格式并检测 FFmpeg 依赖
        var plan = new List<(string Path, FormatMediaCategory Category, string SourceBadge, FormatTargetOption? Target, string? PlanError)>(expanded.Count);
        bool anyRequiresFfmpeg = false;

        foreach (string filePath in expanded)
        {
            if (!FormatConvertCatalog.TryClassify(filePath, out FormatMediaCategory category, out string badge))
            {
                plan.Add((filePath, FormatMediaCategory.Audio, Path.GetExtension(filePath), null, "不受支持的扩展名"));
                continue;
            }

            FormatTargetOption? matched;
            if (string.IsNullOrWhiteSpace(requestedTarget))
            {
                matched = FormatConvertCatalog.SelectDefaultTarget(category, filePath, prefs);
            }
            else
            {
                matched = FormatConvertCatalog.FindTarget(category, requestedTarget.Trim());
                if (matched is null)
                {
                    string validList = string.Join("/", FormatConvertCatalog.GetTargets(category).Select(o => o.Id));
                    plan.Add((filePath, category, badge, null, $"目标格式 '{requestedTarget.Trim()}' 不适用于当前媒体类型（可用：{validList}）。"));
                    continue;
                }
            }

            if (FormatConvertCatalog.RequiresFfmpeg(category, matched.Id))
                anyRequiresFfmpeg = true;

            plan.Add((filePath, category, badge, matched, null));
        }

        string? ffmpegPath = _resolveToolPath(settings, "ffmpeg");
        string? ffprobePath = _resolveToolPath(settings, "ffprobe");

        if (anyRequiresFfmpeg && string.IsNullOrWhiteSpace(ffmpegPath))
        {
            var missingTools = new JsonArray();
            missingTools.Add(SerializeMissingTool(ResolveMissingTool(settings, "ffmpeg")));
            var payload = new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = McpErrorCodes.MissingTools,
                ["message"] = "当前转换任务需要 FFmpeg，但本机尚未下载或配置有效路径。请在 MediaTools「设置 → 外部工具」下载 FFmpeg 后重试。",
                ["missingTools"] = missingTools
            };
            return new McpToolCallResult(false, payload);
        }

        var converter = new FormatConversionService();
        var pathResolver = new FormatOutputPathResolver();
        var resultsArray = new JsonArray();
        var outputDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int succeeded = 0, failed = 0;

        foreach (var entry in plan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Target is null)
            {
                failed++;
                resultsArray.Add(new JsonObject
                {
                    ["sourcePath"] = entry.Path,
                    ["category"] = entry.Category.ToString(),
                    ["sourceFormat"] = entry.SourceBadge,
                    ["ok"] = false,
                    ["error"] = entry.PlanError ?? "目标格式无效"
                });
                continue;
            }

            var req = new FormatConvertRequest(
                SourcePath: entry.Path,
                Category: entry.Category,
                TargetId: entry.Target.Id,
                OutputDirectory: effectiveOutputDir,
                FfmpegPath: ffmpegPath,
                FfprobePath: ffprobePath);

            FormatConvertResult res = await converter.ConvertAsync(
                req,
                pathResolver,
                progress: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (res.Success)
            {
                succeeded++;
                string? outDir = Path.GetDirectoryName(res.OutputPath);
                if (!string.IsNullOrWhiteSpace(outDir)) outputDirs.Add(outDir);
                AppLog.Info("格式转换", $"[MCP] 完成：{entry.Path} -> {res.OutputPath}（{entry.Target.DisplayLabel}）");
            }
            else
            {
                failed++;
                AppLog.Warn("格式转换", $"[MCP] 失败：{entry.Path}（{entry.Target.Id}）原因：{res.ErrorMessage}");
            }

            bool isLossless = entry.Target.IsLossless && !res.UsedTranscode;
            resultsArray.Add(new JsonObject
            {
                ["sourcePath"] = entry.Path,
                ["category"] = entry.Category.ToString(),
                ["sourceFormat"] = entry.SourceBadge,
                ["targetId"] = entry.Target.Id,
                ["targetLabel"] = entry.Target.DisplayLabel,
                ["ok"] = res.Success,
                ["outputPath"] = res.OutputPath,
                ["outputExtension"] = res.OutputExtension,
                ["isLossless"] = isLossless,
                ["usedTranscode"] = res.UsedTranscode,
                ["summary"] = res.SummaryText,
                ["error"] = res.ErrorMessage
            });
        }

        bool allOk = succeeded > 0 && failed == 0 && missingInputs.Count == 0;
        var finalPayload = new JsonObject
        {
            ["ok"] = allOk,
            ["tool"] = McpToolCatalog.ToolConvertFormat,
            ["totalCount"] = plan.Count,
            ["succeededCount"] = succeeded,
            ["failedCount"] = failed,
            ["outputDirectories"] = ToJsonArray(outputDirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase)),
            ["missingInputs"] = ToJsonArray(missingInputs),
            ["results"] = resultsArray,
            ["message"] = allOk
                ? $"已完成 {succeeded} 个文件转换。"
                : $"转换结束：成功 {succeeded} 个，失败 {failed} 个" + (missingInputs.Count > 0 ? $"，缺失输入 {missingInputs.Count} 个" : string.Empty) + "。"
        };

        return new McpToolCallResult(allOk, finalPayload);
    }

    // ─────────────────────────── 3. sort_media ───────────────────────────

    private McpToolCallResult ExecuteSortMedia(JsonObject args, WinUiSettings settings, CancellationToken cancellationToken)
    {
        string directory = GetString(args, "directory");
        if (string.IsNullOrWhiteSpace(directory))
            directory = settings.Sorter.LastRoot;

        if (string.IsNullOrWhiteSpace(directory))
            return ArgumentError("directory", "未提供 directory，且界面尚未记忆上次素材整理目录。");

        directory = Path.GetFullPath(directory);
        if (!Directory.Exists(directory))
            return Error(McpErrorCodes.DirectoryNotFound, $"目标素材目录不存在：{directory}");

        bool dryRun = GetBool(args, "dryRun") ?? true;
        string modeArg = GetString(args, "mode").ToLowerInvariant();
        int? groupModeArg = GetInt(args, "groupMode");
        bool? fixRotationArg = GetBool(args, "fixWrongRotation");

        SorterOptions options = CloneSorterOptions(settings);
        options.DryRun = dryRun;

        if (!string.IsNullOrEmpty(modeArg))
        {
            switch (modeArg)
            {
                case "extension":
                    options.SortByOrientation = false;
                    break;
                case "orientation_fast":
                    options.SortByOrientation = true;
                    options.OrientationMode = 0;
                    break;
                case "orientation_accurate":
                    options.SortByOrientation = true;
                    options.OrientationMode = 1;
                    break;
                default:
                    return ArgumentError("mode", $"无效的 mode：{modeArg}（可用：extension / orientation_fast / orientation_accurate）。");
            }
        }

        if (groupModeArg.HasValue)
            options.GroupMode = groupModeArg.Value;
        if (fixRotationArg.HasValue)
            options.FixWrongRotation = fixRotationArg.Value;

        string effectiveMode = !options.SortByOrientation
            ? "extension"
            : options.OrientationMode == 1 ? "orientation_accurate" : "orientation_fast";

        var missingRelevant = new List<MissingToolInfo>();
        if (options.SortByOrientation && options.OrientationMode == 1)
        {
            foreach (MissingToolInfo item in GetMissingToolsSafe(settings))
            {
                if (item.Id is "orientation-model" or "onnx-runtime" or "ffmpeg" or "ffprobe")
                    missingRelevant.Add(item);
            }
        }

        if (missingRelevant.Count > 0)
        {
            var blockedPayload = new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = McpErrorCodes.MissingTools,
                ["tool"] = McpToolCatalog.ToolSortMedia,
                ["directory"] = directory,
                ["mode"] = effectiveMode,
                ["dryRun"] = dryRun,
                ["deleteOriginalsAfterVerify"] = false,
                ["message"] = "准确模式需要 FFmpeg、FFprobe、方向识别模型与 ONNX 推理库；当前有缺失项，已提前停止，未扫描、未预览、未移动任何文件。",
                ["missingTools"] = SerializeMissingTools(missingRelevant)
            };
            return new McpToolCallResult(false, blockedPayload);
        }

        OnnxOrientationClassifier.ConfigureRuntimePath(settings.OnnxRuntimePath);

        var logs = new List<string>();
        var sorter = new SorterService();
        SortResult result = dryRun
            ? sorter.Preview(directory, options, _ => { }, logs.Add, () => cancellationToken.IsCancellationRequested)
            : sorter.Run(directory, options, _ => { }, logs.Add, () => cancellationToken.IsCancellationRequested);

        string undoRecordPath = !string.IsNullOrWhiteSpace(result.ManifestPath)
            ? result.ManifestPath
            : !string.IsNullOrWhiteSpace(sorter.LastManifestPath)
                ? sorter.LastManifestPath
                : sorter.LastUndoRecordPath;
        string recordIndexWarning = string.Empty;
        if (!dryRun)
        {
            try
            {
                settings.Sorter.LastRoot = directory;
                settings.Sorter.LastManifestPath = undoRecordPath;
                new JsonSettingsStore(_configDirectory).Save(settings);
            }
            catch (Exception error)
            {
                recordIndexWarning = "整理已完成，但“最近一批撤销记录”未能写入设置：" + error.Message
                    + "。请保留本次返回的 manifestPath，并显式传给 undo_sort。";
            }
        }

        var itemsArray = new JsonArray();
        const int maxItems = 100;
        for (int i = 0; i < Math.Min(result.Files.Count, maxItems); i++)
        {
            MediaFile file = result.Files[i];
            itemsArray.Add(new JsonObject
            {
                ["sourcePath"] = file.Path,
                ["targetPath"] = file.TargetPath,
                ["isVideo"] = file.IsVideo,
                ["category"] = file.Category.ToString(),
                ["group"] = file.Group,
                ["review"] = file.Review,
                ["error"] = file.Error
            });
        }

        var payload = new JsonObject
        {
            ["ok"] = result.Success && !result.Cancelled,
            ["tool"] = McpToolCatalog.ToolSortMedia,
            ["directory"] = directory,
            ["mode"] = effectiveMode,
            ["dryRun"] = dryRun,
            ["requiresConfirmation"] = dryRun,
            ["cancelled"] = result.Cancelled,
            ["deleteOriginalsAfterVerify"] = false,
            ["message"] = result.Message,
            ["totalFiles"] = result.Files.Count,
            ["copied"] = result.Copied,
            ["skipped"] = result.Skipped,
            ["reviewCount"] = result.Review,
            ["rotationFixedCount"] = result.RotationFixedCount,
            ["counts"] = new JsonObject
            {
                ["horizontal"] = result.HorizontalCount,
                ["vertical"] = result.VerticalCount,
                ["square"] = result.SquareCount,
                ["image"] = result.ImageRawCount,
                ["review"] = result.ReviewCount
            },
            ["reportPath"] = result.ReportPath,
            ["markdownReportPath"] = result.MarkdownReportPath,
            ["manifestPath"] = undoRecordPath,
            ["undoRecordPath"] = undoRecordPath,
            ["itemsTruncated"] = result.Files.Count > maxItems,
            ["items"] = itemsArray,
            ["missingTools"] = SerializeMissingTools(missingRelevant),
            ["nextStep"] = dryRun
                ? "请把规划、计数与 items 报告给用户；只有用户明确确认后，才可用相同参数并传 dryRun=false 重新调用。"
                : "请报告实际移动数量、报告路径与 manifestPath；如需恢复可调用 undo_sort。"
        };
        if (recordIndexWarning.Length > 0) payload["recordIndexWarning"] = recordIndexWarning;

        return new McpToolCallResult(result.Success && !result.Cancelled, payload);
    }

    private McpToolCallResult ExecuteUndoSort(JsonObject args, WinUiSettings settings, CancellationToken cancellationToken)
    {
        string manifestPath = GetString(args, "manifestPath");
        if (string.IsNullOrWhiteSpace(manifestPath))
            manifestPath = settings.Sorter.LastManifestPath;

        if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
        {
            var missing = new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = McpErrorCodes.NoSortRecord,
                ["tool"] = McpToolCatalog.ToolUndoSort,
                ["manifestPath"] = manifestPath,
                ["message"] = "未找到可撤销的上一批整理记录。请先执行 sort_media（dryRun=false），或显式传入 sort_media 返回的 manifestPath。"
            };
            return new McpToolCallResult(false, missing);
        }

        var undoService = new SortUndoService();
        if (!undoService.CanUndo(manifestPath, out string reason))
        {
            var unavailable = new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = McpErrorCodes.UndoNotAvailable,
                ["tool"] = McpToolCatalog.ToolUndoSort,
                ["manifestPath"] = manifestPath,
                ["message"] = "该整理记录当前不可撤销：" + reason
            };
            return new McpToolCallResult(false, unavailable);
        }

        var logs = new List<string>();
        SortUndoResult result = undoService.Undo(manifestPath, logs.Add, () => cancellationToken.IsCancellationRequested);
        bool complete = result.Success && result.SkippedCount == 0;
        string indexWarning = string.Empty;
        if (complete && PathsEqual(settings.Sorter.LastManifestPath, manifestPath))
        {
            try
            {
                settings.Sorter.LastManifestPath = string.Empty;
                new JsonSettingsStore(_configDirectory).Save(settings);
            }
            catch (Exception error)
            {
                indexWarning = "撤销已完成，但清空“上一批整理”索引失败：" + error.Message + "。";
            }
        }

        var payload = new JsonObject
        {
            ["ok"] = complete,
            ["tool"] = McpToolCatalog.ToolUndoSort,
            ["manifestPath"] = string.IsNullOrWhiteSpace(result.ManifestPath) ? manifestPath : result.ManifestPath,
            ["operationSucceeded"] = result.Success,
            ["restoredCount"] = result.RestoredCount,
            ["skippedCount"] = result.SkippedCount,
            ["rotationRestoredCount"] = result.RotationRestoredCount,
            ["skippedItems"] = ToJsonArray(result.SkippedItems),
            ["canUndoAgain"] = !complete && undoService.CanUndo(manifestPath, out _),
            ["message"] = result.Message
        };
        if (!result.Success) payload["errorCode"] = McpErrorCodes.UndoFailed;
        if (indexWarning.Length > 0) payload["indexWarning"] = indexWarning;
        return new McpToolCallResult(complete, payload);
    }

    private SorterOptions CloneSorterOptions(WinUiSettings settings)
    {
        SorterOptions src = settings.Sorter;
        string? ffmpeg = _resolveToolPath(settings, "ffmpeg");
        string? ffprobe = _resolveToolPath(settings, "ffprobe");
        string? model = _resolveToolPath(settings, "orientation-model");

        return new SorterOptions
        {
            LastRoot = src.LastRoot,
            LastManifestPath = src.LastManifestPath,
            DryRun = src.DryRun,
            SortByOrientation = src.SortByOrientation,
            OrientationMode = src.OrientationMode,
            GroupMode = src.GroupMode,
            Workers = src.Workers,
            DeleteOriginalsAfterVerify = false,
            FixWrongRotation = src.FixWrongRotation,
            EnableDirectMl = settings.GpuAccelerationEnabled,
            FfmpegPath = ffmpeg ?? src.FfmpegPath,
            FfprobePath = ffprobe ?? src.FfprobePath,
            OnnxModelPath = model ?? settings.OnnxModelPath
        };
    }

    // ─────────────────────────── 4. parse_media ───────────────────────────

    private async Task<McpToolCallResult> ExecuteParseMediaAsync(JsonObject args, WinUiSettings settings, CancellationToken cancellationToken)
    {
        string rawInput = GetString(args, "url");
        if (string.IsNullOrWhiteSpace(rawInput))
            return ArgumentError("url", "请提供待解析的链接或分享文本。");

        string[] extracted = ParserLinkExtractor.ExtractWebLinks(rawInput);
        string link = extracted.Length > 0 ? extracted[0] : rawInput.Trim();
        if (!ParserLinkExtractor.IsWebLink(link))
            return Error(McpErrorCodes.InvalidUrl, "未能提取有效的 http/https 链接，请检查输入文本。");

        bool shouldDownload = GetBool(args, "download") ?? false;
        int qualityIndex = GetInt(args, "qualityIndex") ?? 0;
        string explicitDownloadDir = GetString(args, "downloadDirectory");
        string explicitSource = GetString(args, "source");

        string parserDir = Path.Combine(_configDirectory, "asset-parser");
        string selectedSource = ResolveParserSource(explicitSource, parserDir);

        ParserParseResult parsed;
        try
        {
            if (string.Equals(selectedSource, ParserSource.ParseVideo, StringComparison.Ordinal))
            {
                var cli = new ParseVideoCliClient(() => _resolveToolPath(settings, "parse-video"));
                parsed = await cli.ParseAsync(link, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var authStore = new DpapiParserAuthStore(parserDir);
                using var client = new MediaParserApiClient(authStore);
                parsed = await client.ParseAsync(link, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ParserToolMissingException missingEx)
        {
            var missingTools = new JsonArray();
            missingTools.Add(SerializeMissingTool(ResolveMissingTool(settings, missingEx.ToolId)));
            return new McpToolCallResult(false, new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = McpErrorCodes.MissingTools,
                ["message"] = missingEx.Message,
                ["missingTools"] = missingTools
            });
        }
        catch (ParserAuthenticationException authEx)
        {
            return Error(McpErrorCodes.AuthRequired, "flyparse 媒体解析账号未登录或会话已过期：" + authEx.Message + "。请在 MediaTools「设置 → 媒体解析账号」登录后重试。");
        }
        catch (ParserApiException apiEx)
        {
            return Error(McpErrorCodes.ParseFailed, "媒体解析失败：" + apiEx.Message);
        }

        var mediaArr = new JsonArray();
        for (int i = 0; i < parsed.MediaItems.Count; i++)
        {
            ParserMediaItem item = parsed.MediaItems[i];
            mediaArr.Add(new JsonObject
            {
                ["index"] = i,
                ["name"] = item.Name,
                ["type"] = item.Type,
                ["quality"] = item.Quality,
                ["bitrate"] = item.Bitrate,
                ["format"] = item.Format,
                ["size"] = item.Size,
                ["url"] = item.Url,
                ["thumbnailUrl"] = item.ThumbnailUrl
            });
        }

        string downloadedPath = string.Empty;
        string downloadStatus = shouldDownload ? "未开始" : "未请求下载";
        bool downloadOk = true;
        string downloadError = string.Empty;

        if (shouldDownload)
        {
            if (parsed.MediaItems.Count == 0)
            {
                downloadOk = false;
                downloadStatus = "无可下载条目";
                downloadError = "解析结果中不包含可下载的媒体条目。";
            }
            else
            {
                if (qualityIndex < 0 || qualityIndex >= parsed.MediaItems.Count)
                    return ArgumentError("qualityIndex", $"qualityIndex 超出可用范围：{qualityIndex}（解析结果共有 {parsed.MediaItems.Count} 项，允许 0 到 {parsed.MediaItems.Count - 1}）。");
                int selectedIdx = qualityIndex;
                ParserMediaItem targetItem = parsed.MediaItems[selectedIdx];
                string downloadDir = ResolveParserDownloadDirectory(explicitDownloadDir, parserDir);
                Directory.CreateDirectory(downloadDir);

                using var manager = new ParserDownloadManager(Path.Combine(parserDir, "partials"));
                var tcs = new TaskCompletionSource<ParserDownloadUpdateEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                string entryId = "mcp-" + Guid.NewGuid().ToString("N")[..8];
                manager.Changed += (_, ev) =>
                {
                    if (ev.EntryId != entryId || ev.ItemId != targetItem.Id) return;
                    if (ev.Status is ParserDownloadStatus.Completed or ParserDownloadStatus.Failed or ParserDownloadStatus.Cancelled)
                        tcs.TrySetResult(ev);
                };
                using var reg = cancellationToken.Register(() =>
                {
                    manager.Cancel(entryId, targetItem.Id);
                    tcs.TrySetCanceled(cancellationToken);
                });

                manager.Enqueue(new ParserDownloadRequest
                {
                    EntryId = entryId,
                    ItemId = targetItem.Id,
                    Url = targetItem.Url,
                    OriginalLink = link,
                    Title = parsed.Title,
                    ItemName = targetItem.Name,
                    Type = targetItem.Type,
                    Format = targetItem.Format,
                    DownloadDirectory = downloadDir,
                    AllowFlyparseProxy = !string.Equals(selectedSource, ParserSource.ParseVideo, StringComparison.Ordinal)
                });

                ParserDownloadUpdateEventArgs finished = await tcs.Task.ConfigureAwait(false);
                if (finished.Status == ParserDownloadStatus.Completed)
                {
                    downloadedPath = finished.LocalPath;
                    downloadStatus = "已完成";
                }
                else
                {
                    downloadOk = false;
                    downloadStatus = finished.Status.ToString();
                    downloadError = string.IsNullOrWhiteSpace(finished.ErrorMessage) ? "下载未完成。" : finished.ErrorMessage;
                }
            }
        }

        bool ok = !parsed.IsEmpty && downloadOk;
        var payload = new JsonObject
        {
            ["ok"] = ok,
            ["tool"] = McpToolCatalog.ToolParseMedia,
            ["parseSource"] = selectedSource,
            ["sourceUrl"] = link,
            ["title"] = parsed.Title,
            ["text"] = parsed.Text,
            ["summary"] = parsed.Summary,
            ["usedImageFallback"] = parsed.UsedImageFallback,
            ["fallbackReason"] = parsed.FallbackReason,
            ["mediaCount"] = parsed.MediaItems.Count,
            ["mediaItems"] = mediaArr,
            ["downloadedPath"] = downloadedPath,
            ["downloadStatus"] = downloadStatus,
            ["error"] = !downloadOk ? downloadError : (parsed.IsEmpty ? "解析结果为空。" : string.Empty)
        };
        return new McpToolCallResult(ok, payload);
    }

    private static string ResolveParserSource(string explicitSource, string parserDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitSource))
            return ParserSource.Normalize(explicitSource);
        try
        {
            var store = new ParserLocalStore(parserDir);
            ParserLocalData data = store.LoadAsync().GetAwaiter().GetResult();
            return ParserSource.Normalize(data.Options.ParseSource);
        }
        catch (Exception error)
        {
            AppLog.Warn("MCP", error.GetType().Name + " 读取解析源失败，回落默认解析源。", error);
            return ParserSource.Default;
        }
    }

    private static string ResolveParserDownloadDirectory(string explicitDir, string parserDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
            return Path.GetFullPath(explicitDir);

        try
        {
            var store = new ParserLocalStore(parserDir);
            ParserLocalData data = store.LoadAsync().GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(data.Options.DownloadDirectory))
                return Path.GetFullPath(data.Options.DownloadDirectory);
        }
        catch { }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrWhiteSpace(userProfile) ? AppContext.BaseDirectory : userProfile, "Downloads", "MediaTools");
    }

    // ─────────────────────────── 5. apply_watermark ───────────────────────────

    private async Task<McpToolCallResult> ExecuteApplyWatermarkAsync(
        JsonObject args,
        WinUiSettings settings,
        CancellationToken cancellationToken)
    {
        List<string> rawInputs = GetStringList(args, "inputs");
        if (rawInputs.Count == 0)
            return ArgumentError("inputs", "请提供至少一个图片或文件夹路径。");

        WatermarkOptions wmOptions = settings.Watermark.Copy();
        wmOptions.Normalize();

        string presetName = GetString(args, "presetName");
        WatermarkPreset? preset = string.IsNullOrWhiteSpace(presetName)
            ? wmOptions.ActivePreset
            : wmOptions.Presets.FirstOrDefault(p => string.Equals(p.Name, presetName, StringComparison.OrdinalIgnoreCase));

        if (preset is null)
        {
            string hint = wmOptions.Presets.Count == 0
                ? "当前配置家尚未创建任何水印预设，请先在 MediaTools「批量水印」页面导入透明 PNG 并保存预设。"
                : $"未找到名为「{presetName}」的水印预设（可用：{string.Join("、", wmOptions.Presets.Select(p => p.Name))}）。";
            return Error(McpErrorCodes.PresetNotFound, hint);
        }

        double? opacityArg = GetDouble(args, "opacity");
        if (opacityArg.HasValue)
            preset.Opacity = opacityArg.Value;
        wmOptions.ActivePresetId = preset.Id;

        string explicitOutputDir = GetString(args, "outputDirectory");
        if (!string.IsNullOrWhiteSpace(explicitOutputDir))
        {
            wmOptions.UseCustomOutputDirectory = true;
            wmOptions.CustomOutputDirectory = Path.GetFullPath(explicitOutputDir);
        }

        string formatArg = GetString(args, "outputFormat").ToLowerInvariant();
        if (!string.IsNullOrEmpty(formatArg))
        {
            wmOptions.OutputFormat = formatArg switch
            {
                "jpg" => OutputFormat.Jpeg,
                "png" => OutputFormat.Png,
                "original" => OutputFormat.Auto,
                _ => throw new InvalidOperationException("无效的 outputFormat：" + formatArg)
            };
        }

        List<(string Path, string? Root)> expanded = WatermarkOutputPlanner.Expand(rawInputs, cancellationToken).ToList();
        if (expanded.Count == 0)
            return Error(McpErrorCodes.NoSupportedFiles, "输入中未发现受支持的图片文件（JPG/PNG/BMP/TIFF/WebP/HEIC）。");

        var queue = new List<WatermarkQueueItem>(expanded.Count);
        var failed = new List<(string SourcePath, string Error)>();
        foreach ((string path, string? root) in expanded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                (int width, int height) = await WicImageProbe.ReadAsync(path, cancellationToken).ConfigureAwait(false);
                queue.Add(new WatermarkQueueItem(path, root, width, height));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failed.Add((path, DescribeException(error)));
            }
        }

        var readyQueue = new List<WatermarkQueueItem>(queue.Count);
        bool missingSlot = false;
        foreach (WatermarkQueueItem item in queue)
        {
            if (WatermarkPresetStore.IsReady(preset, item.Portrait))
            {
                readyQueue.Add(item);
            }
            else
            {
                missingSlot = true;
                failed.Add((item.SourcePath,
                    $"水印预设「{preset.Name}」缺少{(item.Portrait ? "竖版" : "横版")}透明 PNG，请在「批量水印」页面补齐。"));
            }
        }

        if (readyQueue.Count == 0)
        {
            var blocked = new JsonObject
            {
                ["ok"] = false,
                ["errorCode"] = missingSlot ? McpErrorCodes.PresetSlotMissing : McpErrorCodes.ExportFailed,
                ["tool"] = McpToolCatalog.ToolApplyWatermark,
                ["presetName"] = preset.Name,
                ["totalCount"] = expanded.Count,
                ["succeededCount"] = 0,
                ["failedCount"] = failed.Count,
                ["outputDirectories"] = new JsonArray(),
                ["outputs"] = new JsonArray(),
                ["failed"] = SerializeWatermarkFailures(failed),
                ["message"] = $"未生成任何水印成品：共 {expanded.Count} 张，失败 {failed.Count} 张。"
            };
            return new McpToolCallResult(false, blocked);
        }

        var exportedPaths = new string?[readyQueue.Count];
        var exportErrors = new string?[readyQueue.Count];
        using var gate = new SemaphoreSlim(2, 2);
        async Task ExportOneAsync(int index)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                WatermarkQueueItem item = readyQueue[index];
                var processor = new WicWatermarkProcessor();
                Dictionary<string, string> outputs = await WatermarkOutputPlanner.ExportAsync(
                    new[] { item },
                    wmOptions,
                    (queued, temp, ext, ct) =>
                    {
                        string png = WatermarkPresetStore.FilePath(preset, queued.Portrait);
                        var rect = WatermarkLayoutCalculator.Calculate(queued, preset);
                        return processor.RenderAsync(queued.SourcePath, png, temp, ext, wmOptions.JpegQuality,
                            wmOptions.KeepMetadata, preset.Opacity, rect, ct);
                    },
                    (_, _) => { },
                    () => Task.CompletedTask,
                    cancellationToken,
                    maxDegreeOfParallelism: 1).ConfigureAwait(false);
                exportedPaths[index] = outputs.TryGetValue(item.SourcePath, out string? path)
                    ? path
                    : outputs.Values.FirstOrDefault();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                exportErrors[index] = DescribeException(error);
            }
            finally
            {
                gate.Release();
            }
        }

        await Task.WhenAll(Enumerable.Range(0, readyQueue.Count).Select(ExportOneAsync)).ConfigureAwait(false);

        var outArray = new JsonArray();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int succeeded = 0;
        for (int index = 0; index < readyQueue.Count; index++)
        {
            WatermarkQueueItem item = readyQueue[index];
            string? outputPath = exportedPaths[index];
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                failed.Add((item.SourcePath, exportErrors[index] ?? "未生成输出文件。"));
                continue;
            }
            succeeded++;
            outArray.Add(new JsonObject
            {
                ["sourcePath"] = item.SourcePath,
                ["outputPath"] = outputPath
            });
            string? d = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(d)) dirs.Add(d);
        }

        bool ok = succeeded > 0 && failed.Count == 0;
        var payload = new JsonObject
        {
            ["ok"] = ok,
            ["tool"] = McpToolCatalog.ToolApplyWatermark,
            ["presetName"] = preset.Name,
            ["totalCount"] = expanded.Count,
            ["succeededCount"] = succeeded,
            ["failedCount"] = failed.Count,
            ["processedCount"] = succeeded,
            ["outputDirectories"] = ToJsonArray(dirs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)),
            ["outputs"] = outArray,
            ["failed"] = SerializeWatermarkFailures(failed),
            ["message"] = ok
                ? $"已完成 {succeeded} 张图片批量水印导出。"
                : $"水印导出结束：成功 {succeeded} 张，失败 {failed.Count} 张。"
        };
        if (succeeded == 0 && !payload.ContainsKey("errorCode"))
            payload["errorCode"] = McpErrorCodes.ExportFailed;
        return new McpToolCallResult(ok, payload);
    }

    // ─────────────────────────── 6. create_photo_layout ───────────────────────────

    private async Task<McpToolCallResult> ExecuteCreatePhotoLayoutAsync(JsonObject args, CancellationToken cancellationToken)
    {
        List<string> rawInputs = GetStringList(args, "inputs");
        if (rawInputs.Count == 0)
            return ArgumentError("inputs", "请提供至少一个照片文件或文件夹路径。");

        var workspace = new PhotoLayoutWorkspace(new WicPhotoLayoutExporter(), WicImageProbe.ReadAsync, _configDirectory);
        workspace.RestorePreferences();

        PhotoLayoutModeState layout = workspace.ReadSavedLayout();
        string modeArg = GetString(args, "mode").ToLowerInvariant();
        if (!string.IsNullOrEmpty(modeArg))
        {
            PhotoLayoutOrientation? parsedMode = modeArg switch
            {
                "horizontal" => PhotoLayoutOrientation.Horizontal,
                "vertical" => PhotoLayoutOrientation.Vertical,
                "grid" => PhotoLayoutOrientation.Grid,
                "justified" => PhotoLayoutOrientation.Justified,
                _ => null
            };
            if (parsedMode is null)
                return ArgumentError("mode", $"无效的拼版模式：{modeArg}（可用：horizontal / vertical / grid / justified）。");
            layout = layout with { Mode = parsedMode.Value };
        }

        if (GetInt(args, "gap") is int gap) layout = layout with { Gap = gap };
        if (GetInt(args, "rows") is int rows) layout = layout with { Rows = rows };
        if (GetInt(args, "columns") is int cols) layout = layout with { Columns = cols };

        PhotoLayoutImportResult imported = await workspace.ImportAsync(
            rawInputs,
            (_, _) => Task.FromResult(PhotoLayoutImportChoice.Both)).ConfigureAwait(false);

        if (!imported.Applied || !workspace.AllPhotos.Any())
            return Error(McpErrorCodes.NoSupportedFiles, imported.Warning ?? "输入中未找到可用于拼版的照片。");

        workspace.ChangeLayout(layout);

        string formatArg = GetString(args, "format").ToLowerInvariant();
        int? widthArg = GetInt(args, "outputWidth");
        double? maxSizeMbArg = GetDouble(args, "maxSizeMb");
        bool? transparentBgArg = GetBool(args, "transparentBackground");
        bool useSavedWatermark = GetBool(args, "useSavedWatermark") ?? true;

        workspace.EditExportSettings(s =>
        {
            if (formatArg == "png") s.Format = PhotoLayoutExportFormat.Png;
            else if (formatArg == "jpg") s.Format = PhotoLayoutExportFormat.Jpeg;
            if (widthArg.HasValue) s.OutputWidth = widthArg.Value;
            if (maxSizeMbArg.HasValue) s.MaximumFileSizeMegabytes = maxSizeMbArg.Value;
            if (transparentBgArg.HasValue) s.TransparentBackground = transparentBgArg.Value;
        });

        if (!useSavedWatermark)
            workspace.SetWatermark(new PhotoLayoutWatermark());

        string explicitDir = GetString(args, "outputDirectory");
        string? outputDir = !string.IsNullOrWhiteSpace(explicitDir)
            ? Path.GetFullPath(explicitDir)
            : workspace.GetOutputDirectory();

        if (string.IsNullOrWhiteSpace(outputDir))
            return ArgumentError("outputDirectory", "无法确定拼版输出目录，请指定 outputDirectory。");

        PhotoLayoutExportBatch batch = workspace.PrepareExport();
        IReadOnlyList<string> committed = Array.Empty<string>();
        string lastFeedback = string.Empty;
        bool pngLimitExceeded = false;

        var callbacks = new PhotoLayoutExportCallbacks(
            Feedback: msg => lastFeedback = msg,
            Progress: (_, _) => { },
            ChoosePngLimit: err =>
            {
                pngLimitExceeded = true;
                lastFeedback = err.Message;
                return Task.FromResult(PhotoLayoutPngChoice.Cancel);
            },
            UseJpeg: () => { })
        {
            Committed = files => committed = files
        };

        await workspace.ExportAsync(outputDir, batch, callbacks, cancellationToken).ConfigureAwait(false);

        if (committed.Count == 0)
        {
            return Error(
                pngLimitExceeded ? McpErrorCodes.PngSizeLimitExceeded : McpErrorCodes.ExportFailed,
                string.IsNullOrWhiteSpace(lastFeedback) ? "照片拼版未生成成品文件。" : lastFeedback);
        }

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["tool"] = McpToolCatalog.ToolCreatePhotoLayout,
            ["mode"] = workspace.Layout.Mode.ToString(),
            ["photoCount"] = workspace.AllPhotos.Count(),
            ["outputDirectory"] = outputDir,
            ["outputCount"] = committed.Count,
            ["outputs"] = ToJsonArray(committed),
            ["message"] = string.IsNullOrWhiteSpace(lastFeedback) ? $"已导出 {committed.Count} 张拼版成品。" : lastFeedback
        };
        return new McpToolCallResult(true, payload);
    }

    // ─────────────────────────── 7. split_lut ───────────────────────────

    private McpToolCallResult ExecuteSplitLut(JsonObject args, CancellationToken cancellationToken)
    {
        string rawInput = GetString(args, "inputPath");
        if (string.IsNullOrWhiteSpace(rawInput))
            return ArgumentError("inputPath", "请提供 inputPath（.cube 文件路径，或 builtin:sony-slog3-rec709 / builtin:sony-slog3-lc709）。");

        string resolvedInput = ResolveLutInputPath(rawInput);
        if (!File.Exists(resolvedInput))
            return Error(McpErrorCodes.FileNotFound, $"LUT 文件不存在：{resolvedInput}");

        string action = GetString(args, "action").ToLowerInvariant();
        if (string.IsNullOrEmpty(action)) action = "export";
        if (action is not ("inspect" or "export"))
            return ArgumentError("action", $"无效的 action：{action}（可用：inspect / export）。");

        string mode = GetString(args, "mode").ToLowerInvariant();
        if (string.IsNullOrEmpty(mode)) mode = "all";
        if (mode is not ("all" or "color" or "light" or "original" or "rebuild"))
            return ArgumentError("mode", $"无效的 mode：{mode}（可用：all / color / light / original / rebuild）。");

        int colorStrength = GetInt(args, "colorStrength") ?? 100;
        int lightStrength = GetInt(args, "lightStrength") ?? 100;
        int protect = GetInt(args, "protect") ?? 0;
        bool slogConservative = GetBool(args, "slogConservative") ?? false;
        bool overwrite = GetBool(args, "overwrite") ?? false;

        int? targetSize = GetInt(args, "targetSize");
        string interpArg = GetString(args, "interpolation").ToLowerInvariant();
        int precision = GetInt(args, "precision") ?? 9;

        LutExportOptions? exportOptions = null;
        if (action == "export")
        {
            LutInterpolationMethod interp = interpArg == "trilinear"
                ? LutInterpolationMethod.Trilinear
                : LutInterpolationMethod.Tetrahedral;
            exportOptions = new LutExportOptions(targetSize, interp, precision);
        }

        string outputPath = GetString(args, "outputPath");
        if (action == "export")
        {
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                string parent = Path.GetDirectoryName(resolvedInput) ?? _configDirectory;
                if (mode == "all")
                {
                    outputPath = parent;
                }
                else
                {
                    string stem = Path.GetFileNameWithoutExtension(resolvedInput);
                    string candidate = Path.Combine(parent, $"{stem}_{mode}.cube");
                    outputPath = overwrite ? candidate : ReserveNonOverwritingPath(candidate);
                }
            }
            else
            {
                outputPath = Path.GetFullPath(outputPath);
                if (mode != "all" && Directory.Exists(outputPath))
                {
                    string stem = Path.GetFileNameWithoutExtension(resolvedInput);
                    string candidate = Path.Combine(outputPath, $"{stem}_{mode}.cube");
                    outputPath = overwrite ? candidate : ReserveNonOverwritingPath(candidate);
                }
            }
        }

        var request = new LutSplitRequest(
            Action: action,
            InputPath: resolvedInput,
            OutputPath: outputPath,
            Mode: mode,
            ColorStrength: colorStrength,
            LightStrength: lightStrength,
            Protect: protect,
            SlogConservative: slogConservative,
            Overwrite: overwrite,
            ExportOptions: exportOptions);

        LutSplitResult res = new LutSplitService().Run(
            request,
            progress: null,
            isCancelled: () => cancellationToken.IsCancellationRequested);

        var verifications = new JsonArray();
        foreach (LutResampleVerification v in res.Verifications)
        {
            verifications.Add(new JsonObject
            {
                ["passed"] = v.Passed,
                ["summary"] = v.FormatSummary(),
                ["maxChannelError"] = v.MaxChannelError,
                ["rmseChannel"] = v.RmseChannel
            });
        }

        var payload = new JsonObject
        {
            ["ok"] = res.Success && !res.Cancelled,
            ["tool"] = McpToolCatalog.ToolSplitLut,
            ["action"] = action,
            ["mode"] = mode,
            ["inputPath"] = resolvedInput,
            ["title"] = res.Title,
            ["sourceSize"] = res.SourceSize,
            ["outputSize"] = res.Size,
            ["message"] = res.Message,
            ["outputs"] = ToJsonArray(res.Outputs),
            ["verifications"] = verifications
        };
        return new McpToolCallResult(res.Success && !res.Cancelled, payload);
    }

    private string ResolveLutInputPath(string rawInput)
    {
        if (BuiltInLuts.TryGetDescriptorByPath(rawInput, out BuiltInLutDescriptor? desc) && desc is not null)
        {
            string cacheDir = Path.Combine(_configDirectory, "lut-builtin-cache");
            return BuiltInLuts.EnsureCubeFile(desc.Id, cacheDir);
        }
        return Path.GetFullPath(rawInput);
    }

    private static string ReserveNonOverwritingPath(string desiredPath)
    {
        if (!File.Exists(desiredPath)) return desiredPath;
        string dir = Path.GetDirectoryName(desiredPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(desiredPath);
        string ext = Path.GetExtension(desiredPath);
        for (int i = 1; i < 10000; i++)
        {
            string candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    // ─────────────────────────── 8. convert_timeline ───────────────────────────

    private McpToolCallResult ExecuteConvertTimeline(JsonObject args, WinUiSettings settings, CancellationToken cancellationToken)
    {
        string inputPath = GetString(args, "inputPath");
        string action = GetString(args, "action").ToLowerInvariant();
        if (string.IsNullOrEmpty(action))
            action = string.IsNullOrWhiteSpace(inputPath) ? "list_drafts" : "convert";

        if (action == "list_drafts")
        {
            string draftRoot = !string.IsNullOrWhiteSpace(inputPath)
                ? Path.GetFullPath(inputPath)
                : !string.IsNullOrWhiteSpace(settings.Workspace.DraftRoot)
                    ? settings.Workspace.DraftRoot
                    : !string.IsNullOrWhiteSpace(settings.Resolve.DraftRoot)
                        ? settings.Resolve.DraftRoot
                        : DraftDiscoveryService.DefaultJianyingDraftRoot();

            if (string.IsNullOrWhiteSpace(draftRoot) || (!Directory.Exists(draftRoot) && !File.Exists(draftRoot)))
                return Error(McpErrorCodes.DraftRootNotFound, $"剪映草稿目录不存在：{draftRoot}。请先在时间线转换页指定草稿目录，或在 inputPath 中传入目录。");

            List<ProjectEntry> projects = new DraftDiscoveryService().Scan(draftRoot, refresh: true);
            var projArr = new JsonArray();
            int totalTimelines = 0;
            foreach (ProjectEntry proj in projects.Take(100))
            {
                var draftsArr = new JsonArray();
                foreach (DraftEntry d in proj.Drafts)
                {
                    totalTimelines++;
                    draftsArr.Add(new JsonObject
                    {
                        ["title"] = d.Title,
                        ["jsonPath"] = d.JsonPath,
                        ["outputDirectory"] = d.OutputDirectory,
                        ["isSubTimeline"] = d.IsSubTimeline,
                        ["modified"] = d.Modified.ToString("O")
                    });
                }
                projArr.Add(new JsonObject
                {
                    ["name"] = proj.Name,
                    ["path"] = proj.Path,
                    ["draftCount"] = proj.DraftCount,
                    ["modified"] = proj.Modified.ToString("O"),
                    ["drafts"] = draftsArr
                });
            }

            var payload = new JsonObject
            {
                ["ok"] = true,
                ["tool"] = McpToolCatalog.ToolConvertTimeline,
                ["action"] = "list_drafts",
                ["draftRoot"] = draftRoot,
                ["projectCount"] = projects.Count,
                ["timelineCount"] = totalTimelines,
                ["projectsTruncated"] = projects.Count > 100,
                ["projects"] = projArr,
                ["message"] = $"已发现 {projects.Count} 个剪映工程（共 {totalTimelines} 条时间线）。"
            };
            return new McpToolCallResult(true, payload);
        }

        if (action != "convert")
            return ArgumentError("action", $"无效的 action：{action}（可用：list_drafts / convert）。");

        if (string.IsNullOrWhiteSpace(inputPath))
            return ArgumentError("inputPath", "convert 模式必须提供 inputPath（草稿目录或 draft_content.json 路径）。");

        string fullInput = Path.GetFullPath(inputPath);
        if (!File.Exists(fullInput) && !Directory.Exists(fullInput))
            return Error(McpErrorCodes.FileNotFound, $"指定的草稿路径不存在：{fullInput}");

        string outputDir = GetString(args, "outputDirectory");
        if (string.IsNullOrWhiteSpace(outputDir))
            outputDir = settings.Resolve.OutputDirectory;

        string outputTypes = GetString(args, "outputTypes");
        if (string.IsNullOrWhiteSpace(outputTypes))
            outputTypes = settings.Resolve.TimecodeMode == 1 ? "audio_comp" : "audio_df";

        string? ffprobePath = _resolveToolPath(settings, "ffprobe");
        var missingTools = new List<MissingToolInfo>();
        if (string.IsNullOrWhiteSpace(ffprobePath))
            missingTools.Add(ResolveMissingTool(settings, "ffprobe"));

        var logs = new List<string>();
        var request = new ResolveConversionRequest
        {
            InputPath = fullInput,
            OutputDirectory = outputDir ?? string.Empty,
            OutputTypes = outputTypes,
            FfprobePath = ffprobePath ?? string.Empty
        };

        ConvertResult res = new ResolveConversionService().Convert(
            request,
            progress: null,
            log: logs.Add,
            isCancelled: () => cancellationToken.IsCancellationRequested);

        var resultPayload = new JsonObject
        {
            ["ok"] = res.Success,
            ["tool"] = McpToolCatalog.ToolConvertTimeline,
            ["action"] = "convert",
            ["inputPath"] = fullInput,
            ["outputTypes"] = outputTypes,
            ["outputDirectory"] = res.OutputDirectory,
            ["summaryPath"] = res.SummaryPath,
            ["finalXml"] = res.Summary?.FinalXml ?? string.Empty,
            ["backupXml"] = res.Summary?.BackupXml ?? string.Empty,
            ["report"] = res.Summary?.Report ?? string.Empty,
            ["message"] = res.Message,
            ["missingTools"] = SerializeMissingTools(missingTools)
        };
        return new McpToolCallResult(res.Success, resultPayload);
    }

    // ─────────────────────────── Helpers ───────────────────────────

    private IReadOnlyList<MissingToolInfo> GetMissingToolsSafe(WinUiSettings settings)
        => MediaToolStatus.GetMissingTools(settings, allowHostProbe: !AppPaths.IsTestIsolationEnabled);

    private MissingToolInfo ResolveMissingTool(WinUiSettings settings, string id)
    {
        MissingToolInfo? existing = GetMissingToolsSafe(settings)
            .FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing;
        string displayName = id.ToLowerInvariant() switch
        {
            "ffmpeg" => "FFmpeg 视频处理引擎",
            "ffprobe" => "FFprobe 媒体探测工具",
            "orientation-model" => "方向识别模型",
            "onnx-runtime" => "ONNX 推理库（DirectML）",
            _ => id
        };
        return new MissingToolInfo(
            id,
            displayName,
            MediaToolStatus.GetShortName(id, displayName),
            MediaToolStatus.GetImpactDescription(id),
            MediaToolStatus.ReadConfiguredPath(settings, id));
    }

    private static string? DefaultResolveToolPath(WinUiSettings settings, string id)
    {
        string? configured = MediaToolStatus.ReadConfiguredPath(settings, id);
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;
        if (string.Equals(id, "orientation-model", StringComparison.OrdinalIgnoreCase) && !AppPaths.IsTestIsolationEnabled)
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx");
            if (File.Exists(bundled)) return bundled;
        }
        if (!AppPaths.IsTestIsolationEnabled)
        {
            try
            {
                string? found = MediaDependencies.FindTool(id, configured);
                if (!string.IsNullOrWhiteSpace(found) && File.Exists(found)) return found;
            }
            catch { }
        }
        return null;
    }

    private static JsonArray SerializeMissingTools(IReadOnlyList<MissingToolInfo> missing)
    {
        var arr = new JsonArray();
        foreach (MissingToolInfo item in missing)
            arr.Add(SerializeMissingTool(item));
        return arr;
    }

    private static JsonObject SerializeMissingTool(MissingToolInfo item) => new()
    {
        ["id"] = item.Id,
        ["shortName"] = item.ShortName,
        ["displayName"] = item.DisplayName,
        ["impact"] = item.Impact,
        ["recordedPath"] = item.RecordedPath
    };

    private static JsonArray SerializeWatermarkFailures(IEnumerable<(string SourcePath, string Error)> failures)
    {
        var arr = new JsonArray();
        foreach ((string sourcePath, string error) in failures)
        {
            arr.Add(new JsonObject
            {
                ["sourcePath"] = sourcePath,
                ["error"] = error
            });
        }
        return arr;
    }

    private static McpToolCallResult Error(string code, string message) => new(false, new JsonObject
    {
        ["ok"] = false,
        ["errorCode"] = code,
        ["message"] = message
    });

    private static McpToolCallResult ArgumentError(string parameter, string message) => new(false, new JsonObject
    {
        ["ok"] = false,
        ["errorCode"] = McpErrorCodes.InvalidArgument,
        ["parameter"] = parameter,
        ["message"] = message
    });

    private static string DescribeException(Exception error)
    {
        if (error is AggregateException aggregate)
        {
            string[] messages = aggregate.Flatten().InnerExceptions
                .Select(item => string.IsNullOrWhiteSpace(item.Message) ? item.GetType().Name : item.Message)
                .Where(item => item.Length > 0)
                .ToArray();
            if (messages.Length > 0) return string.Join("；", messages);
        }
        return string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message;
    }

    private static bool PathsEqual(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string GetString(JsonObject args, string key)
    {
        JsonNode? node = args[key];
        if (node is null) return string.Empty;
        try { return node.GetValue<string>()?.Trim() ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static bool? GetBool(JsonObject args, string key)
    {
        JsonNode? node = args[key];
        if (node is null) return null;
        try { return node.GetValue<bool>(); }
        catch { return null; }
    }

    private static int? GetInt(JsonObject args, string key)
    {
        JsonNode? node = args[key];
        if (node is not JsonValue value) return null;
        if (value.TryGetValue(out int intValue)) return intValue;
        if (value.TryGetValue(out long longValue) && longValue >= int.MinValue && longValue <= int.MaxValue)
            return (int)longValue;
        if (value.TryGetValue(out double doubleValue) && double.IsFinite(doubleValue)
            && doubleValue == Math.Truncate(doubleValue) && doubleValue >= int.MinValue && doubleValue <= int.MaxValue)
            return (int)doubleValue;
        if (value.TryGetValue(out decimal decimalValue) && decimalValue == decimal.Truncate(decimalValue)
            && decimalValue >= int.MinValue && decimalValue <= int.MaxValue)
            return (int)decimalValue;
        return null;
    }

    private static double? GetDouble(JsonObject args, string key)
    {
        JsonNode? node = args[key];
        if (node is not JsonValue value) return null;
        if (value.TryGetValue(out double doubleValue) && double.IsFinite(doubleValue)) return doubleValue;
        if (value.TryGetValue(out int intValue)) return intValue;
        if (value.TryGetValue(out long longValue)) return longValue;
        if (value.TryGetValue(out decimal decimalValue)) return (double)decimalValue;
        return null;
    }

    private static List<string> GetStringList(JsonObject args, string key)
    {
        var list = new List<string>();
        JsonNode? node = args[key];
        if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is null) continue;
                try
                {
                    string s = item.GetValue<string>()?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(s)) list.Add(s);
                }
                catch { }
            }
        }
        else if (node is JsonValue)
        {
            string single = GetString(args, key);
            if (!string.IsNullOrEmpty(single)) list.Add(single);
        }
        return list;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (string v in values) arr.Add(v);
        return arr;
    }
}
