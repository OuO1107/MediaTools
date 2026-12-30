#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    internal static JsonObject ErrorCodesJson() => new()
    {
        ["settingsUnreadable"] = McpErrorCodes.SettingsUnreadable,
        ["aiAccessDisabled"] = McpErrorCodes.AiAccessDisabled,
        ["unknownTool"] = McpErrorCodes.UnknownTool,
        ["invalidArgument"] = McpErrorCodes.InvalidArgument,
        ["cancelled"] = McpErrorCodes.Cancelled,
        ["toolException"] = McpErrorCodes.ToolException,
        ["noSupportedFiles"] = McpErrorCodes.NoSupportedFiles,
        ["missingTools"] = McpErrorCodes.MissingTools,
        ["directoryNotFound"] = McpErrorCodes.DirectoryNotFound,
        ["fileNotFound"] = McpErrorCodes.FileNotFound,
        ["draftRootNotFound"] = McpErrorCodes.DraftRootNotFound,
        ["invalidUrl"] = McpErrorCodes.InvalidUrl,
        ["authRequired"] = McpErrorCodes.AuthRequired,
        ["parseFailed"] = McpErrorCodes.ParseFailed,
        ["presetNotFound"] = McpErrorCodes.PresetNotFound,
        ["presetSlotMissing"] = McpErrorCodes.PresetSlotMissing,
        ["pngSizeLimitExceeded"] = McpErrorCodes.PngSizeLimitExceeded,
        ["exportFailed"] = McpErrorCodes.ExportFailed,
        ["noSortRecord"] = McpErrorCodes.NoSortRecord,
        ["undoNotAvailable"] = McpErrorCodes.UndoNotAvailable,
        ["undoFailed"] = McpErrorCodes.UndoFailed
    };

    private static JsonObject Rust(string operation, JsonObject payload)
        => AutomationNative.Call(operation, payload);

    private static McpToolCallResult Blocked(JsonObject response)
    {
        JsonObject payload = response["payload"]?.DeepClone() as JsonObject ?? new JsonObject();
        return new McpToolCallResult(false, payload);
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
                _ => UnknownTool(toolName)
            };
        }
        catch (OperationCanceledException)
        {
            return Caught(toolName, "cancelled", string.Empty);
        }
        catch (Exception ex)
        {
            AppLog.Warn("MCP", $"工具 {toolName} 执行异常：{ex.Message}", ex);
            return Caught(toolName, "exception", ex.Message);
        }
    }

    private static McpToolCallResult UnknownTool(string toolName)
    {
        JsonObject response = Rust("automation.executor.unknown", new JsonObject
        {
            ["toolName"] = toolName,
            ["errorCodes"] = ErrorCodesJson()
        });
        return new McpToolCallResult(false, response["payload"]?.DeepClone() as JsonObject ?? new JsonObject());
    }

    private static McpToolCallResult Caught(string toolName, string kind, string message)
    {
        JsonObject response = Rust("automation.executor.caught", new JsonObject
        {
            ["toolName"] = toolName,
            ["kind"] = kind,
            ["message"] = message,
            ["errorCodes"] = ErrorCodesJson()
        });
        return new McpToolCallResult(false, response["payload"]?.DeepClone() as JsonObject ?? new JsonObject());
    }

    // ─────────────────────────── 1. get_ingest_status ───────────────────────────

    private McpToolCallResult ExecuteGetIngestStatus(JsonObject args, WinUiSettings settings)
    {
        JsonObject plan = Rust("automation.get_ingest_status.plan", new JsonObject
        {
            ["args"] = args.DeepClone(),
            ["ingestDestinationRoot"] = settings.Workspace.IngestDestinationRoot ?? string.Empty,
            ["defaultDestinationRoot"] = CardIngestService.DefaultDestinationRoot
        });
        bool includeTools = plan["includeTools"]?.GetValue<bool>() ?? true;
        string destRoot = plan["destinationRoot"]?.GetValue<string>() ?? string.Empty;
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
                ["spaceText"] = card.SpaceText
            });
        }

        JsonObject destInfo = BuildDestinationDriveInfo(destRoot);
        JsonArray missing = includeTools ? SerializeMissingTools(GetMissingToolsSafe(settings)) : new JsonArray();

        JsonObject payload = Rust("automation.get_ingest_status.finish", new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["settings"] = new JsonObject
            {
                ["ingestCopyXml"] = settings.IngestCopyXml,
                ["ingestCopyAndSort"] = settings.IngestCopyAndSort,
                ["ingestOpenOutputFolder"] = settings.IngestOpenOutputFolder
            },
            ["cards"] = cardsArray,
            ["destination"] = destInfo,
            ["appVersion"] = McpSkillGuide.ResolveAppVersion(),
            ["configDirectory"] = _configDirectory,
            ["missingTools"] = missing
        });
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
        JsonObject prepared = Rust("automation.convert_format.plan_args", new JsonObject
        {
            ["args"] = args.DeepClone(),
            ["formatConvert"] = new JsonObject
            {
                ["outputDirectory"] = settings.FormatConvert.OutputDirectory ?? string.Empty,
                ["preferredAudioTarget"] = settings.FormatConvert.PreferredAudioTarget ?? string.Empty,
                ["preferredVideoTarget"] = settings.FormatConvert.PreferredVideoTarget ?? string.Empty,
                ["preferredImageTarget"] = settings.FormatConvert.PreferredImageTarget ?? string.Empty,
                ["preferredEncryptedTarget"] = settings.FormatConvert.PreferredEncryptedTarget ?? string.Empty
            },
            ["errorCodes"] = ErrorCodesJson()
        });
        if (prepared["blocked"]?.GetValue<bool>() == true)
            return Blocked(prepared);
        JsonObject plan = prepared["plan"] as JsonObject ?? new JsonObject();
        List<string> rawInputs = ReadStringArray(plan["rawInputs"]);
        string requestedTarget = plan["requestedTarget"]?.GetValue<string>() ?? string.Empty;
        string explicitOutputDir = plan["explicitOutputDir"]?.GetValue<string>() ?? string.Empty;
        JsonObject fmtSettings = plan["formatConvert"] as JsonObject ?? new JsonObject();
        string settingsOutputDir = fmtSettings["outputDirectory"]?.GetValue<string>() ?? string.Empty;

        string? effectiveOutputDir = !string.IsNullOrWhiteSpace(explicitOutputDir)
            ? Path.GetFullPath(explicitOutputDir)
            : !string.IsNullOrWhiteSpace(settingsOutputDir)
                ? settingsOutputDir
                : null;

        var prefs = new FormatConvertPreferences(
            AudioTargetId: fmtSettings["preferredAudioTarget"]?.GetValue<string>() ?? string.Empty,
            VideoTargetId: fmtSettings["preferredVideoTarget"]?.GetValue<string>() ?? string.Empty,
            ImageTargetId: fmtSettings["preferredImageTarget"]?.GetValue<string>() ?? string.Empty,
            EncryptedTargetId: fmtSettings["preferredEncryptedTarget"]?.GetValue<string>() ?? string.Empty);

        List<string> missingInputs = new();
        List<string> existingInputs = new();
        foreach (string item in rawInputs)
        {
            string full = Path.GetFullPath(item);
            if (File.Exists(full) || Directory.Exists(full)) existingInputs.Add(full);
            else missingInputs.Add(item);
        }

        List<string> expanded = FormatConvertCatalog.ExpandSupportedPaths(existingInputs);
        var planEntries = new List<(string Path, FormatMediaCategory Category, string SourceBadge, FormatTargetOption? Target, string? PlanError)>(expanded.Count);
        var entryJson = new JsonArray();
        foreach (string filePath in expanded)
        {
            if (!FormatConvertCatalog.TryClassify(filePath, out FormatMediaCategory category, out string badge))
            {
                string planError = "不受支持的扩展名";
                planEntries.Add((filePath, FormatMediaCategory.Audio, Path.GetExtension(filePath), null, planError));
                entryJson.Add(new JsonObject
                {
                    ["path"] = filePath,
                    ["category"] = FormatMediaCategory.Audio.ToString(),
                    ["sourceBadge"] = Path.GetExtension(filePath),
                    ["planError"] = planError,
                    ["requiresFfmpeg"] = false
                });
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
                    string planError = $"目标格式 '{requestedTarget.Trim()}' 不适用于当前媒体类型（可用：{validList}）。";
                    planEntries.Add((filePath, category, badge, null, planError));
                    entryJson.Add(new JsonObject
                    {
                        ["path"] = filePath,
                        ["category"] = category.ToString(),
                        ["sourceBadge"] = badge,
                        ["planError"] = planError,
                        ["requiresFfmpeg"] = false
                    });
                    continue;
                }
            }

            bool requiresFfmpeg = FormatConvertCatalog.RequiresFfmpeg(category, matched.Id);
            planEntries.Add((filePath, category, badge, matched, null));
            entryJson.Add(new JsonObject
            {
                ["path"] = filePath,
                ["category"] = category.ToString(),
                ["sourceBadge"] = badge,
                ["targetId"] = matched.Id,
                ["targetLabel"] = matched.DisplayLabel,
                ["isLossless"] = matched.IsLossless,
                ["requiresFfmpeg"] = requiresFfmpeg
            });
        }

        string? ffmpegPath = _resolveToolPath(settings, "ffmpeg");
        string? ffprobePath = _resolveToolPath(settings, "ffprobe");
        JsonNode? missingFfmpeg = string.IsNullOrWhiteSpace(ffmpegPath)
            ? SerializeMissingTool(ResolveMissingTool(settings, "ffmpeg"))
            : null;
        JsonObject planResult = Rust("automation.convert_format.plan_result", new JsonObject
        {
            ["entries"] = entryJson,
            ["missingInputs"] = ToJsonArray(missingInputs),
            ["ffmpegAvailable"] = !string.IsNullOrWhiteSpace(ffmpegPath),
            ["missingFfmpeg"] = missingFfmpeg?.DeepClone(),
            ["errorCodes"] = ErrorCodesJson()
        });
        if (planResult["blocked"]?.GetValue<bool>() == true)
            return Blocked(planResult);

        var converter = new FormatConversionService();
        var pathResolver = new FormatOutputPathResolver();
        var resultsArray = new JsonArray();
        var outputDirs = new List<string>();
        var imageRequests = planEntries.Where(entry => entry.Category == FormatMediaCategory.Image && entry.Target is not null)
            .Select(entry => new FormatConvertRequest(entry.Path, entry.Category, entry.Target!.Id,
                effectiveOutputDir, ffmpegPath, ffprobePath)).ToArray();
        IReadOnlyList<FormatConvertResult>? imageResults = null;
        int imageIndex = 0;
        foreach (var entry in planEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Target is null)
            {
                resultsArray.Add(new JsonObject
                {
                    ["kind"] = "plan_error",
                    ["sourcePath"] = entry.Path,
                    ["category"] = entry.Category.ToString(),
                    ["sourceFormat"] = entry.SourceBadge,
                    ["error"] = entry.PlanError ?? string.Empty
                });
                continue;
            }

            FormatConvertResult res;
            if (entry.Category == FormatMediaCategory.Image)
            {
                imageResults ??= await converter.ConvertImagesBatchAsync(imageRequests, pathResolver,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                res = imageResults[imageIndex++];
            }
            else
            {
                var req = new FormatConvertRequest(entry.Path, entry.Category, entry.Target.Id,
                    effectiveOutputDir, ffmpegPath, ffprobePath);
                res = await converter.ConvertAsync(req, pathResolver, progress: null,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (res.Success)
            {
                string? outDir = Path.GetDirectoryName(res.OutputPath);
                if (!string.IsNullOrWhiteSpace(outDir)) outputDirs.Add(outDir);
                AppLog.Info("格式转换", $"[MCP] 完成：{entry.Path} -> {res.OutputPath}（{entry.Target.DisplayLabel}）");
            }
            else
            {
                AppLog.Warn("格式转换", $"[MCP] 失败：{entry.Path}（{entry.Target.Id}）原因：{res.ErrorMessage}");
            }

            bool isLossless = entry.Target.IsLossless && !res.UsedTranscode;
            resultsArray.Add(new JsonObject
            {
                ["kind"] = "converted",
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

        JsonObject payload = Rust("automation.convert_format.finish", new JsonObject
        {
            ["results"] = resultsArray,
            ["missingInputs"] = ToJsonArray(missingInputs),
            ["outputDirectories"] = ToJsonArray(outputDirs),
            ["errorCodes"] = ErrorCodesJson()
        });
        return new McpToolCallResult(payload["ok"]?.GetValue<bool>() ?? false, payload);
    }

    // ─────────────────────────── 3. sort_media ───────────────────────────

    private McpToolCallResult ExecuteSortMedia(JsonObject args, WinUiSettings settings, CancellationToken cancellationToken)
    {
        string? resolvedFfmpeg = _resolveToolPath(settings, "ffmpeg");
        string? resolvedFfprobe = _resolveToolPath(settings, "ffprobe");
        string? resolvedModel = _resolveToolPath(settings, "orientation-model");
        JsonArray missingAll = SerializeMissingTools(GetMissingToolsSafe(settings));
        JsonObject planResponse = Rust("automation.sort_media.plan", new JsonObject
        {
            ["args"] = args.DeepClone(),
            ["sorter"] = new JsonObject
            {
                ["lastRoot"] = settings.Sorter.LastRoot ?? string.Empty,
                ["lastManifestPath"] = settings.Sorter.LastManifestPath ?? string.Empty,
                ["dryRun"] = settings.Sorter.DryRun,
                ["sortByOrientation"] = settings.Sorter.SortByOrientation,
                ["orientationMode"] = settings.Sorter.OrientationMode,
                ["groupMode"] = settings.Sorter.GroupMode,
                ["workers"] = settings.Sorter.Workers,
                ["fixWrongRotation"] = settings.Sorter.FixWrongRotation,
                ["ffmpegPath"] = settings.Sorter.FfmpegPath ?? string.Empty,
                ["ffprobePath"] = settings.Sorter.FfprobePath ?? string.Empty
            },
            ["onnxModelPath"] = settings.OnnxModelPath ?? string.Empty,
            ["gpuAccelerationEnabled"] = settings.GpuAccelerationEnabled,
            ["resolved"] = new JsonObject
            {
                ["ffmpeg"] = resolvedFfmpeg,
                ["ffprobe"] = resolvedFfprobe,
                ["orientationModel"] = resolvedModel
            },
            ["missingTools"] = missingAll,
            ["errorCodes"] = ErrorCodesJson()
        });
        if (planResponse["blocked"]?.GetValue<bool>() == true)
            return Blocked(planResponse);
        JsonObject plan = planResponse["plan"] as JsonObject ?? new JsonObject();
        string directory = plan["directory"]?.GetValue<string>() ?? string.Empty;
        string effectiveMode = plan["mode"]?.GetValue<string>() ?? string.Empty;
        bool dryRun = plan["dryRun"]?.GetValue<bool>() ?? true;
        JsonObject opt = plan["options"] as JsonObject ?? new JsonObject();
        SorterOptions options = new()
        {
            LastRoot = opt["lastRoot"]?.GetValue<string>() ?? string.Empty,
            LastManifestPath = opt["lastManifestPath"]?.GetValue<string>() ?? string.Empty,
            DryRun = opt["dryRun"]?.GetValue<bool>() ?? dryRun,
            SortByOrientation = opt["sortByOrientation"]?.GetValue<bool>() ?? false,
            OrientationMode = opt["orientationMode"]?.GetValue<int>() ?? 0,
            GroupMode = opt["groupMode"]?.GetValue<int>() ?? 0,
            Workers = opt["workers"]?.GetValue<int>() ?? settings.Sorter.Workers,
            DeleteOriginalsAfterVerify = false,
            FixWrongRotation = opt["fixWrongRotation"]?.GetValue<bool>() ?? false,
            EnableDirectMl = opt["enableDirectMl"]?.GetValue<bool>() ?? false,
            FfmpegPath = NullableString(opt, "ffmpegPath"),
            FfprobePath = NullableString(opt, "ffprobePath"),
            OnnxModelPath = NullableString(opt, "onnxModelPath")
        };

        OnnxOrientationClassifier.ConfigureRuntimePath(settings.OnnxRuntimePath);

        var logs = new List<string>();
        var sorter = new SorterService();
        SortResult result = dryRun
            ? sorter.Preview(directory, options, _ => { }, logs.Add, () => cancellationToken.IsCancellationRequested)
            : sorter.Run(directory, options, _ => { }, logs.Add, () => cancellationToken.IsCancellationRequested);

        JsonObject record = Rust("automation.sort_media.record", new JsonObject
        {
            ["resultManifestPath"] = result.ManifestPath ?? string.Empty,
            ["lastManifestPath"] = sorter.LastManifestPath ?? string.Empty,
            ["lastUndoRecordPath"] = sorter.LastUndoRecordPath ?? string.Empty
        });
        string undoRecordPath = record["undoRecordPath"]?.GetValue<string>() ?? string.Empty;
        string? recordIndexError = null;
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
                recordIndexError = error.Message;
            }
        }

        var filesArray = new JsonArray();
        foreach (MediaFile file in result.Files)
        {
            filesArray.Add(new JsonObject
            {
                ["path"] = file.Path,
                ["targetPath"] = file.TargetPath,
                ["isVideo"] = file.IsVideo,
                ["category"] = file.Category.ToString(),
                ["group"] = file.Group,
                ["review"] = file.Review,
                ["error"] = file.Error
            });
        }
        var resultJson = new JsonObject
        {
            ["success"] = result.Success,
            ["cancelled"] = result.Cancelled,
            ["message"] = result.Message,
            ["files"] = filesArray,
            ["copied"] = result.Copied,
            ["skipped"] = result.Skipped,
            ["review"] = result.Review,
            ["rotationFixedCount"] = result.RotationFixedCount,
            ["horizontalCount"] = result.HorizontalCount,
            ["verticalCount"] = result.VerticalCount,
            ["squareCount"] = result.SquareCount,
            ["imageRawCount"] = result.ImageRawCount,
            ["reviewCount"] = result.ReviewCount,
            ["reportPath"] = result.ReportPath,
            ["markdownReportPath"] = result.MarkdownReportPath
        };
        var finishRequest = new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["result"] = resultJson,
            ["undoRecordPath"] = undoRecordPath,
            ["errorCodes"] = ErrorCodesJson()
        };
        if (recordIndexError is not null) finishRequest["recordIndexError"] = recordIndexError;
        JsonObject payload = Rust("automation.sort_media.finish", finishRequest);
        return new McpToolCallResult(payload["ok"]?.GetValue<bool>() ?? false, payload);
    }

    private McpToolCallResult ExecuteUndoSort(JsonObject args, WinUiSettings settings, CancellationToken cancellationToken)
    {
        JsonObject planResponse = Rust("automation.undo_sort.plan", new JsonObject
        {
            ["args"] = args.DeepClone(),
            ["settingsLastManifestPath"] = settings.Sorter.LastManifestPath ?? string.Empty,
            ["errorCodes"] = ErrorCodesJson()
        });
        if (planResponse["blocked"]?.GetValue<bool>() == true)
            return Blocked(planResponse);
        JsonObject plan = planResponse["plan"] as JsonObject ?? new JsonObject();
        string manifestPath = plan["manifestPath"]?.GetValue<string>() ?? string.Empty;

        var undoService = new SortUndoService();
        if (!undoService.CanUndo(manifestPath, out string reason))
        {
            JsonObject unavailable = Rust("automation.undo_sort.unavailable", new JsonObject
            {
                ["manifestPath"] = manifestPath,
                ["reason"] = reason,
                ["errorCodes"] = ErrorCodesJson()
            });
            return Blocked(unavailable);
        }

        var logs = new List<string>();
        SortUndoResult result = undoService.Undo(manifestPath, logs.Add, () => cancellationToken.IsCancellationRequested);
        var resultJson = new JsonObject
        {
            ["success"] = result.Success,
            ["manifestPath"] = result.ManifestPath ?? string.Empty,
            ["restoredCount"] = result.RestoredCount,
            ["skippedCount"] = result.SkippedCount,
            ["rotationRestoredCount"] = result.RotationRestoredCount,
            ["skippedItems"] = ToJsonArray(result.SkippedItems),
            ["message"] = result.Message
        };
        JsonObject resultPlan = Rust("automation.undo_sort.result_plan", new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["result"] = resultJson.DeepClone(),
            ["settingsLastManifestPath"] = settings.Sorter.LastManifestPath ?? string.Empty,
            ["errorCodes"] = ErrorCodesJson()
        });
        bool clearIndex = resultPlan["clearIndex"]?.GetValue<bool>() ?? false;
        string? saveError = null;
        if (clearIndex)
        {
            try
            {
                settings.Sorter.LastManifestPath = string.Empty;
                new JsonSettingsStore(_configDirectory).Save(settings);
            }
            catch (Exception error)
            {
                saveError = error.Message;
            }
        }

        bool complete = resultPlan["complete"]?.GetValue<bool>() ?? false;
        bool canUndoAgain = !complete && undoService.CanUndo(manifestPath, out _);
        var finishRequest = new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["result"] = resultJson,
            ["settingsLastManifestPath"] = settings.Sorter.LastManifestPath ?? string.Empty,
            ["canUndoAgain"] = canUndoAgain,
            ["errorCodes"] = ErrorCodesJson()
        };
        if (saveError is not null) finishRequest["saveError"] = saveError;
        JsonObject payload = Rust("automation.undo_sort.finish", finishRequest);
        return new McpToolCallResult(payload["ok"]?.GetValue<bool>() ?? false, payload);
    }

    // ─────────────────────────── 4. parse_media ───────────────────────────

    private async Task<McpToolCallResult> ExecuteParseMediaAsync(JsonObject args, WinUiSettings settings, CancellationToken cancellationToken)
    {
        JsonObject planResponse = Rust("automation.parse_media.plan", new JsonObject
        {
            ["args"] = args.DeepClone(),
            ["configDirectory"] = _configDirectory,
            ["errorCodes"] = ErrorCodesJson()
        });
        if (planResponse["blocked"]?.GetValue<bool>() == true)
            return Blocked(planResponse);
        JsonObject plan = planResponse["plan"] as JsonObject ?? new JsonObject();
        string rawInput = plan["rawInput"]?.GetValue<string>() ?? string.Empty;
        string[] extracted = ParserLinkExtractor.ExtractWebLinks(rawInput);
        string link = extracted.Length > 0 ? extracted[0] : rawInput.Trim();
        bool linkValid = ParserLinkExtractor.IsWebLink(link);
        JsonObject validated = Rust("automation.parse_media.validate_url", new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["link"] = link,
            ["linkValid"] = linkValid,
            ["errorCodes"] = ErrorCodesJson()
        });
        if (validated["blocked"]?.GetValue<bool>() == true)
            return Blocked(validated);
        plan = validated["plan"] as JsonObject ?? new JsonObject();
        string parserDir = plan["parserDir"]?.GetValue<string>() ?? string.Empty;
        string explicitSource = plan["explicitSource"]?.GetValue<string>() ?? string.Empty;
        string selectedSource = ResolveParserSource(explicitSource, parserDir);
        plan["selectedSource"] = selectedSource;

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
            JsonObject response = Rust("automation.parse_media.exception", new JsonObject
            {
                ["kind"] = "tool_missing",
                ["message"] = missingEx.Message,
                ["missingTool"] = SerializeMissingTool(ResolveMissingTool(settings, missingEx.ToolId)),
                ["errorCodes"] = ErrorCodesJson()
            });
            return new McpToolCallResult(false, response["payload"]?.DeepClone() as JsonObject ?? new JsonObject());
        }
        catch (ParserAuthenticationException authEx)
        {
            JsonObject response = Rust("automation.parse_media.exception", new JsonObject
            {
                ["kind"] = "auth",
                ["message"] = authEx.Message,
                ["errorCodes"] = ErrorCodesJson()
            });
            return new McpToolCallResult(false, response["payload"]?.DeepClone() as JsonObject ?? new JsonObject());
        }
        catch (ParserApiException apiEx)
        {
            JsonObject response = Rust("automation.parse_media.exception", new JsonObject
            {
                ["kind"] = "api",
                ["message"] = apiEx.Message,
                ["errorCodes"] = ErrorCodesJson()
            });
            return new McpToolCallResult(false, response["payload"]?.DeepClone() as JsonObject ?? new JsonObject());
        }

        var mediaArr = new JsonArray();
        foreach (ParserMediaItem item in parsed.MediaItems)
        {
            mediaArr.Add(new JsonObject
            {
                ["id"] = item.Id,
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
        var parsedJson = new JsonObject
        {
            ["isEmpty"] = parsed.IsEmpty,
            ["title"] = parsed.Title,
            ["text"] = parsed.Text,
            ["summary"] = parsed.Summary,
            ["usedImageFallback"] = parsed.UsedImageFallback,
            ["fallbackReason"] = parsed.FallbackReason,
            ["mediaItems"] = mediaArr
        };

        JsonObject afterParse = Rust("automation.parse_media.after_parse", new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["parsed"] = parsedJson.DeepClone(),
            ["errorCodes"] = ErrorCodesJson()
        });
        string action = afterParse["action"]?.GetValue<string>() ?? "finish";
        if (action == "error")
        {
            return new McpToolCallResult(false, afterParse["payload"]?.DeepClone() as JsonObject ?? new JsonObject());
        }

        var finishRequest = new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["parsed"] = parsedJson.DeepClone(),
            ["errorCodes"] = ErrorCodesJson()
        };
        if (action == "download")
        {
            JsonObject targetItem = afterParse["targetItem"] as JsonObject ?? new JsonObject();
            int qualityIndex = plan["qualityIndex"]?.GetValue<int>() ?? 0;
            string explicitDownloadDir = plan["explicitDownloadDir"]?.GetValue<string>() ?? string.Empty;
            string downloadDir = ResolveParserDownloadDirectory(explicitDownloadDir, parserDir);
            Directory.CreateDirectory(downloadDir);
            using var manager = new ParserDownloadManager(Path.Combine(parserDir, "partials"));
            var tcs = new TaskCompletionSource<ParserDownloadUpdateEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            string entryId = "mcp-" + Guid.NewGuid().ToString("N")[..8];
            string targetItemId = targetItem["id"]?.GetValue<string>() ?? string.Empty;
            manager.Changed += (_, ev) =>
            {
                if (ev.EntryId != entryId || ev.ItemId != targetItemId) return;
                if (ev.Status is ParserDownloadStatus.Completed or ParserDownloadStatus.Failed or ParserDownloadStatus.Cancelled)
                    tcs.TrySetResult(ev);
            };
            using var reg = cancellationToken.Register(() =>
            {
                manager.Cancel(entryId, targetItemId);
                tcs.TrySetCanceled(cancellationToken);
            });
            manager.Enqueue(new ParserDownloadRequest
            {
                EntryId = entryId,
                ItemId = targetItemId,
                Url = targetItem["url"]?.GetValue<string>() ?? string.Empty,
                OriginalLink = link,
                Title = parsed.Title,
                ItemName = targetItem["name"]?.GetValue<string>() ?? string.Empty,
                Type = targetItem["type"]?.GetValue<string>() ?? string.Empty,
                Format = targetItem["format"]?.GetValue<string>() ?? string.Empty,
                DownloadDirectory = downloadDir,
                AllowFlyparseProxy = !string.Equals(selectedSource, ParserSource.ParseVideo, StringComparison.Ordinal)
            });
            ParserDownloadUpdateEventArgs finished = await tcs.Task.ConfigureAwait(false);
            finishRequest["download"] = new JsonObject
            {
                ["completed"] = finished.Status == ParserDownloadStatus.Completed,
                ["status"] = finished.Status.ToString(),
                ["path"] = finished.Status == ParserDownloadStatus.Completed ? finished.LocalPath : string.Empty,
                ["error"] = finished.ErrorMessage ?? string.Empty
            };
            _ = qualityIndex;
        }
        JsonObject payload = Rust("automation.parse_media.finish", finishRequest);
        return new McpToolCallResult(payload["ok"]?.GetValue<bool>() ?? false, payload);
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
        WatermarkOptions wmOptions = settings.Watermark.Copy();
        wmOptions.Normalize();
        var presetsJson = new JsonArray();
        foreach (WatermarkPreset p in wmOptions.Presets)
        {
            presetsJson.Add(new JsonObject
            {
                ["id"] = p.Id.ToString(),
                ["name"] = p.Name,
                ["opacity"] = p.Opacity
            });
        }
        JsonNode? activePresetJson = wmOptions.ActivePreset is { } activePreset
            ? new JsonObject
            {
                ["id"] = activePreset.Id.ToString(),
                ["name"] = activePreset.Name,
                ["opacity"] = activePreset.Opacity
            }
            : null;
        JsonObject watermarkDto = new()
        {
            ["activePreset"] = activePresetJson,
            ["presets"] = presetsJson
        };
        JsonObject planResponse = Rust("automation.apply_watermark.plan", new JsonObject
        {
            ["args"] = args.DeepClone(),
            ["watermark"] = watermarkDto,
            ["errorCodes"] = ErrorCodesJson()
        });
        if (planResponse["blocked"]?.GetValue<bool>() == true)
            return Blocked(planResponse);
        if (planResponse["throw"] is JsonValue throwNode)
            throw new InvalidOperationException(throwNode.GetValue<string>());
        JsonObject plan = planResponse["plan"] as JsonObject ?? new JsonObject();
        string presetId = plan["presetId"]?.GetValue<string>() ?? string.Empty;
        WatermarkPreset? preset = wmOptions.Presets.FirstOrDefault(p => string.Equals(p.Id.ToString(), presetId, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
            throw new InvalidOperationException("原生返回的水印预设不存在：" + presetId);
        if (plan["opacity"] is JsonValue opacityNode)
            preset.Opacity = AsDouble(opacityNode) ?? preset.Opacity;
        wmOptions.ActivePresetId = preset.Id;

        string explicitOutputDir = plan["explicitOutputDir"]?.GetValue<string>() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(explicitOutputDir))
        {
            wmOptions.UseCustomOutputDirectory = true;
            wmOptions.CustomOutputDirectory = Path.GetFullPath(explicitOutputDir);
        }
        if (plan["outputFormat"] is JsonValue formatNode)
        {
            string formatValue = formatNode.GetValue<string>();
            if (!Enum.TryParse<OutputFormat>(formatValue, ignoreCase: true, out OutputFormat parsedFormat))
                throw new InvalidOperationException("无效的 outputFormat：" + formatValue);
            wmOptions.OutputFormat = parsedFormat;
        }

        List<string> rawInputs = ReadStringArray(plan["rawInputs"]);
        List<(string Path, string? Root)> expanded = WatermarkOutputPlanner.Expand(rawInputs, cancellationToken).ToList();
        var probed = new JsonArray();
        var itemsByIndex = new Dictionary<int, WatermarkQueueItem>();
        for (int index = 0; index < expanded.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string path, string? root) = expanded[index];
            try
            {
                (int width, int height) = await WicImageProbe.ReadAsync(path, cancellationToken).ConfigureAwait(false);
                var item = new WatermarkQueueItem(path, root, width, height);
                itemsByIndex[index] = item;
                probed.Add(new JsonObject
                {
                    ["ok"] = true,
                    ["sourcePath"] = path,
                    ["portrait"] = item.Portrait,
                    ["ready"] = WatermarkPresetStore.IsReady(preset, item.Portrait)
                });
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                probed.Add(new JsonObject
                {
                    ["ok"] = false,
                    ["sourcePath"] = path,
                    ["error"] = DescribeException(error)
                });
            }
        }

        JsonObject prepared = Rust("automation.apply_watermark.prepare_export", new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["expandedCount"] = expanded.Count,
            ["probed"] = probed,
            ["errorCodes"] = ErrorCodesJson()
        });
        if (prepared["blocked"]?.GetValue<bool>() == true)
            return Blocked(prepared);
        JsonObject exportPlan = prepared["plan"] as JsonObject ?? new JsonObject();
        var readyQueue = new List<WatermarkQueueItem>();
        if (exportPlan["readyIndices"] is JsonArray readyIndices)
        {
            foreach (JsonNode? idxNode in readyIndices)
            {
                if (idxNode is null) continue;
                int idx = idxNode.GetValue<int>();
                if (itemsByIndex.TryGetValue(idx, out WatermarkQueueItem? readyItem))
                    readyQueue.Add(readyItem);
            }
        }

        var processor = new WicWatermarkProcessor();
        WatermarkBatchExportResult exported = await WatermarkOutputPlanner.ExportBatchAsync(
            readyQueue, wmOptions, processor.RenderBatchAsync, (_, _) => { },
            () => Task.CompletedTask, cancellationToken).ConfigureAwait(false);

        var readyResults = new JsonArray();
        foreach (WatermarkQueueItem item in readyQueue)
        {
            if (!exported.Outputs.TryGetValue(item.SourcePath, out string? outputPath))
            {
                readyResults.Add(new JsonObject
                {
                    ["found"] = false,
                    ["sourcePath"] = item.SourcePath,
                    ["error"] = exported.Failures.TryGetValue(item.SourcePath, out string? failure) ? failure : string.Empty
                });
            }
            else
            {
                readyResults.Add(new JsonObject
                {
                    ["found"] = true,
                    ["sourcePath"] = item.SourcePath,
                    ["outputPath"] = outputPath
                });
            }
        }
        JsonObject payload = Rust("automation.apply_watermark.finish", new JsonObject
        {
            ["plan"] = exportPlan.DeepClone(),
            ["readyResults"] = readyResults,
            ["errorCodes"] = ErrorCodesJson()
        });
        return new McpToolCallResult(payload["ok"]?.GetValue<bool>() ?? false, payload);
    }

    // ─────────────────────────── 6. create_photo_layout ───────────────────────────

    private async Task<McpToolCallResult> ExecuteCreatePhotoLayoutAsync(JsonObject args, CancellationToken cancellationToken)
    {
        JsonObject planResponse = Rust("automation.create_photo_layout.plan", new JsonObject
        {
            ["args"] = args.DeepClone(),
            ["errorCodes"] = ErrorCodesJson()
        });
        if (planResponse["blocked"]?.GetValue<bool>() == true)
            return Blocked(planResponse);
        JsonObject plan = planResponse["plan"] as JsonObject ?? new JsonObject();
        List<string> rawInputs = ReadStringArray(plan["rawInputs"]);

        var workspace = new PhotoLayoutWorkspace(new WicPhotoLayoutExporter(), WicImageProbe.ReadAsync, _configDirectory);
        workspace.RestorePreferences();
        PhotoLayoutModeState layout = workspace.ReadSavedLayout();
        string modeArg = plan["mode"]?.GetValue<string>() ?? string.Empty;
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
                throw new InvalidOperationException("原生返回了未知拼版模式：" + modeArg);
            layout = layout with { Mode = parsedMode.Value };
        }
        if (AsInt(plan["gap"]) is int gap) layout = layout with { Gap = gap };
        if (AsInt(plan["rows"]) is int rows) layout = layout with { Rows = rows };
        if (AsInt(plan["columns"]) is int columns) layout = layout with { Columns = columns };

        PhotoLayoutImportResult imported = await workspace.ImportAsync(
            rawInputs,
            (_, _) => Task.FromResult(PhotoLayoutImportChoice.Both)).ConfigureAwait(false);
        if (!imported.Applied || !workspace.AllPhotos.Any())
        {
            var req = new JsonObject { ["errorCodes"] = ErrorCodesJson() };
            if (imported.Warning is not null) req["warning"] = imported.Warning;
            JsonObject response = Rust("automation.create_photo_layout.import_failed", req);
            return new McpToolCallResult(false, response["payload"]?.DeepClone() as JsonObject ?? new JsonObject());
        }

        workspace.ChangeLayout(layout);
        string formatArg = plan["format"]?.GetValue<string>() ?? string.Empty;
        int? widthArg = AsInt(plan["outputWidth"]);
        double? maxSizeMbArg = AsDouble(plan["maxSizeMb"]);
        bool? transparentBgArg = plan["transparentBackground"] is JsonValue bgNode ? bgNode.GetValue<bool>() : null;
        bool useSavedWatermark = plan["useSavedWatermark"] is JsonValue savedNode ? savedNode.GetValue<bool>() : true;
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

        JsonObject outputDirResponse = Rust("automation.create_photo_layout.output_dir", new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["workspaceOutputDirectory"] = workspace.GetOutputDirectory() ?? string.Empty,
            ["errorCodes"] = ErrorCodesJson()
        });
        if (outputDirResponse["blocked"]?.GetValue<bool>() == true)
            return Blocked(outputDirResponse);
        string outputDir = outputDirResponse["outputDir"]?.GetValue<string>() ?? string.Empty;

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

        JsonObject finishResponse = Rust("automation.create_photo_layout.finish", new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["modeString"] = workspace.Layout.Mode.ToString(),
            ["photoCount"] = workspace.AllPhotos.Count(),
            ["outputDir"] = outputDir,
            ["committed"] = ToJsonArray(committed),
            ["lastFeedback"] = lastFeedback,
            ["pngLimitExceeded"] = pngLimitExceeded,
            ["errorCodes"] = ErrorCodesJson()
        });
        JsonObject payload = finishResponse["payload"]?.DeepClone() as JsonObject ?? finishResponse.DeepClone() as JsonObject ?? new JsonObject();
        return new McpToolCallResult(payload["ok"]?.GetValue<bool>() ?? false, payload);
    }

    // ─────────────────────────── 7. split_lut ───────────────────────────

    private McpToolCallResult ExecuteSplitLut(JsonObject args, CancellationToken cancellationToken)
    {
        JsonObject planResponse = Rust("automation.split_lut.plan", new JsonObject
        {
            ["args"] = args.DeepClone(),
            ["errorCodes"] = ErrorCodesJson()
        });
        if (planResponse["blocked"]?.GetValue<bool>() == true)
            return Blocked(planResponse);
        JsonObject plan = planResponse["plan"] as JsonObject ?? new JsonObject();
        string rawInput = plan["rawInput"]?.GetValue<string>() ?? string.Empty;
        string resolvedInput = ResolveLutInputPath(rawInput);
        JsonObject resolvedResponse = Rust("automation.split_lut.resolve", new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["resolvedInput"] = resolvedInput,
            ["configDirectory"] = _configDirectory,
            ["errorCodes"] = ErrorCodesJson()
        });
        if (resolvedResponse["blocked"]?.GetValue<bool>() == true)
            return Blocked(resolvedResponse);
        JsonObject resolvedPlan = resolvedResponse["plan"] as JsonObject ?? new JsonObject();
        string action = resolvedPlan["action"]?.GetValue<string>() ?? "export";
        string mode = resolvedPlan["mode"]?.GetValue<string>() ?? "all";
        string outputPath = resolvedPlan["outputPath"]?.GetValue<string>() ?? string.Empty;
        LutExportOptions? exportOptions = null;
        if (resolvedResponse["exportOptions"] is JsonObject eo)
        {
            int? targetSize = AsInt(eo["targetSize"]);
            LutInterpolationMethod interp = (eo["interpolation"]?.GetValue<string>() ?? "Tetrahedral") == "Trilinear"
                ? LutInterpolationMethod.Trilinear
                : LutInterpolationMethod.Tetrahedral;
            int precision = AsInt(eo["precision"]) ?? 9;
            exportOptions = new LutExportOptions(targetSize, interp, precision);
        }
        var request = new LutSplitRequest(
            Action: action,
            InputPath: resolvedInput,
            OutputPath: outputPath,
            Mode: mode,
            ColorStrength: AsInt(resolvedPlan["colorStrength"]) ?? 100,
            LightStrength: AsInt(resolvedPlan["lightStrength"]) ?? 100,
            Protect: AsInt(resolvedPlan["protect"]) ?? 0,
            SlogConservative: resolvedPlan["slogConservative"] is JsonValue scNode && scNode.GetValue<bool>(),
            Overwrite: resolvedPlan["overwrite"] is JsonValue owNode && owNode.GetValue<bool>(),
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
        var resultJson = new JsonObject
        {
            ["success"] = res.Success,
            ["cancelled"] = res.Cancelled,
            ["title"] = res.Title,
            ["sourceSize"] = res.SourceSize,
            ["size"] = res.Size,
            ["message"] = res.Message,
            ["outputs"] = ToJsonArray(res.Outputs),
            ["verifications"] = verifications
        };
        JsonObject payload = Rust("automation.split_lut.finish", new JsonObject
        {
            ["plan"] = resolvedPlan.DeepClone(),
            ["result"] = resultJson,
            ["errorCodes"] = ErrorCodesJson()
        });
        return new McpToolCallResult(payload["ok"]?.GetValue<bool>() ?? false, payload);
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

    // ─────────────────────────── 8. convert_timeline ───────────────────────────

    private McpToolCallResult ExecuteConvertTimeline(JsonObject args, WinUiSettings settings, CancellationToken cancellationToken)
    {
        JsonObject planResponse = Rust("automation.convert_timeline.plan", new JsonObject
        {
            ["args"] = args.DeepClone(),
            ["workspaceDraftRoot"] = settings.Workspace.DraftRoot ?? string.Empty,
            ["resolveDraftRoot"] = settings.Resolve.DraftRoot ?? string.Empty,
            ["resolveOutputDirectory"] = settings.Resolve.OutputDirectory ?? string.Empty,
            ["timecodeMode"] = settings.Resolve.TimecodeMode,
            ["defaultDraftRoot"] = DraftDiscoveryService.DefaultJianyingDraftRoot() ?? string.Empty,
            ["errorCodes"] = ErrorCodesJson()
        });
        if (planResponse["blocked"]?.GetValue<bool>() == true)
            return Blocked(planResponse);
        JsonObject plan = planResponse["plan"] as JsonObject ?? new JsonObject();
        string action = plan["action"]?.GetValue<string>() ?? string.Empty;
        if (action == "list_drafts")
        {
            string draftRoot = plan["draftRoot"]?.GetValue<string>() ?? string.Empty;
            List<ProjectEntry> projects = new DraftDiscoveryService().Scan(draftRoot, refresh: true);
            var projectsArray = new JsonArray();
            foreach (ProjectEntry proj in projects)
            {
                var draftsArray = new JsonArray();
                foreach (DraftEntry d in proj.Drafts)
                {
                    draftsArray.Add(new JsonObject
                    {
                        ["title"] = d.Title,
                        ["jsonPath"] = d.JsonPath,
                        ["outputDirectory"] = d.OutputDirectory,
                        ["isSubTimeline"] = d.IsSubTimeline,
                        ["modified"] = d.Modified.ToString("O")
                    });
                }
                projectsArray.Add(new JsonObject
                {
                    ["name"] = proj.Name,
                    ["path"] = proj.Path,
                    ["draftCount"] = proj.DraftCount,
                    ["modified"] = proj.Modified.ToString("O"),
                    ["drafts"] = draftsArray
                });
            }
            JsonObject listPayload = Rust("automation.convert_timeline.finish_list", new JsonObject
            {
                ["plan"] = plan.DeepClone(),
                ["projects"] = projectsArray,
                ["errorCodes"] = ErrorCodesJson()
            });
            return new McpToolCallResult(true, listPayload);
        }

        string fullInput = plan["inputPath"]?.GetValue<string>() ?? string.Empty;
        string outputDir = plan["outputDirectory"]?.GetValue<string>() ?? string.Empty;
        string outputTypes = plan["outputTypes"]?.GetValue<string>() ?? string.Empty;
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
        var resultJson = new JsonObject
        {
            ["success"] = res.Success,
            ["outputDirectory"] = res.OutputDirectory,
            ["summaryPath"] = res.SummaryPath,
            ["finalXml"] = res.Summary?.FinalXml ?? string.Empty,
            ["backupXml"] = res.Summary?.BackupXml ?? string.Empty,
            ["report"] = res.Summary?.Report ?? string.Empty,
            ["message"] = res.Message
        };
        JsonObject payload = Rust("automation.convert_timeline.finish_convert", new JsonObject
        {
            ["plan"] = plan.DeepClone(),
            ["result"] = resultJson,
            ["missingTools"] = SerializeMissingTools(missingTools),
            ["errorCodes"] = ErrorCodesJson()
        });
        return new McpToolCallResult(payload["ok"]?.GetValue<bool>() ?? false, payload);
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

    private static List<string> ReadStringArray(JsonNode? node)
    {
        var list = new List<string>();
        if (node is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is JsonValue value && value.TryGetValue(out string? text) && text is not null)
                    list.Add(text);
            }
        }
        return list;
    }

    private static string? NullableString(JsonObject obj, string key)
    {
        JsonNode? node = obj[key];
        if (node is null) return null;
        return node.GetValue<string>();
    }

    private static int? AsInt(JsonNode? node)
    {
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

    private static double? AsDouble(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue(out double doubleValue) && double.IsFinite(doubleValue)) return doubleValue;
        if (value.TryGetValue(out int intValue)) return intValue;
        if (value.TryGetValue(out long longValue)) return longValue;
        if (value.TryGetValue(out decimal decimalValue)) return (double)decimalValue;
        return null;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (string value in values) arr.Add(value);
        return arr;
    }
}
