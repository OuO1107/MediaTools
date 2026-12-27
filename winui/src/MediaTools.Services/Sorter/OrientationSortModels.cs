#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MediaTools.Core.Settings;

namespace MediaTools.Modules.Sorter
{
    public enum OrientationGroupMode { Auto, Selected, Date }
    public enum OrientationDetectionMode { Fast, Accurate }

    internal static class OrientationRecognitionPolicy
    {
        internal const string Metadata = "metadata";
        internal const string OnnxAgreesMetadata = "onnx_agrees_metadata_v1";
        internal const string OnnxCorrectsMetadata = "onnx_corrects_metadata_v1";

        internal static bool Accepts(string source, OrientationDetectionMode mode) => mode switch
        {
            OrientationDetectionMode.Fast => source == Metadata,
            OrientationDetectionMode.Accurate => source is OnnxAgreesMetadata or OnnxCorrectsMetadata,
            _ => false
        };

        internal static OrientationVisualDecision DecideVisual(string metadataCategory, int metadataRotation,
            OrientationContentResult content, bool formatSupportsRotationFix)
        {
            bool sideways = content.Sideways!.Value != (metadataRotation is 90 or 270);
            string visualCategory = sideways
                ? metadataCategory == "horizontal" ? "vertical" : metadataCategory == "vertical" ? "horizontal" : "square"
                : metadataCategory;
            if (visualCategory == metadataCategory)
                return new OrientationVisualDecision(visualCategory, OnnxAgreesMetadata, false, 0, string.Empty);
            bool targetMatchesContent = content.Rotation is 0 or 90 or 180 or 270
                && ((content.Rotation is 90 or 270) == content.Sideways.Value);
            bool canFix = formatSupportsRotationFix && targetMatchesContent
                && content.FramesUsed >= 3 && content.ThreeFramesAgree && content.Score >= 0.90;
            return canFix
                ? new OrientationVisualDecision(visualCategory, OnnxCorrectsMetadata, true, content.Rotation, string.Empty)
                : new OrientationVisualDecision("review", "visual_conflict_review", false, 0,
                    $"accurate mode conflict: metadata {metadataCategory}, visual {visualCategory}; 需要三帧一致高置信且格式可只改旋转标记，否则原位待人工确认");
        }

        internal static string InheritedRejectionReason(OrientationDetectionMode mode, string category,
            string source, int framesUsed, bool requiresRotationFix)
        {
            if (category is not ("horizontal" or "vertical" or "square") || !Accepts(source, mode))
                return "识别清单不含当前模式的有效结论，原位保留待人工确认";
            if (mode == OrientationDetectionMode.Accurate && framesUsed < 1)
                return "准确模式缺少内容核验帧，拒绝继承未核验结论";
            if (requiresRotationFix && framesUsed < 3)
                return "旋转修正需要三帧一致内容核验，拒绝复用不足帧结论";
            return string.Empty;
        }
    }

    internal sealed record OrientationVisualDecision(
        string Category,
        string OrientationSource,
        bool RequiresRotationFix,
        int TargetRotation,
        string Error);

    public sealed class OrientationSortOptions
    {
        public OrientationGroupMode GroupMode { get; set; } = OrientationGroupMode.Auto;
        public OrientationDetectionMode OrientationMode { get; set; } = OrientationDetectionMode.Fast;
        public string DateFolderRegex { get; set; } = @"^\d{4,6}$";
        public int Workers { get; set; } = 8;
        public bool SkipExisting { get; set; }
        public bool OverwriteMismatched { get; set; }
        public bool DeleteOriginalsAfterVerify { get; set; }
        public string ReportDirectory { get; set; } = "_orientation_sort_reports";
        public string FfprobePath { get; set; } = "ffprobe";
        public string FfmpegPath { get; set; } = "ffmpeg";
        public string OnnxModelPath { get; set; } = string.Empty;
        public bool EnableDirectMl { get; set; } = true;
        public string HorizontalFolderName { get; set; } = SortBatchNaming.DefaultHorizontalFolderName;
        public string VerticalFolderName { get; set; } = SortBatchNaming.DefaultVerticalFolderName;
        public Action<string>? Log { get; set; }

        public static OrientationSortOptions FromSettings(SorterOptions settings, ToolOptions? tools = null) => new()
        {
            GroupMode = (OrientationGroupMode)settings.GroupMode,
            OrientationMode = settings.OrientationMode == 1 ? OrientationDetectionMode.Accurate : OrientationDetectionMode.Fast,
            Workers = settings.Workers,
            DeleteOriginalsAfterVerify = settings.DeleteOriginalsAfterVerify,
            OnnxModelPath = settings.OnnxModelPath,
            EnableDirectMl = settings.EnableDirectMl,
            FfprobePath = string.IsNullOrWhiteSpace(tools?.FfprobePath) ? "ffprobe" : tools.FfprobePath,
            FfmpegPath = !string.IsNullOrWhiteSpace(settings.FfmpegPath) ? settings.FfmpegPath
                : string.IsNullOrWhiteSpace(tools?.FfmpegPath) ? "ffmpeg" : tools.FfmpegPath,
            HorizontalFolderName = SortBatchNaming.NormalizeOrientationFolderNames(
                settings.HorizontalFolderName, settings.VerticalFolderName).Horizontal,
            VerticalFolderName = SortBatchNaming.NormalizeOrientationFolderNames(
                settings.HorizontalFolderName, settings.VerticalFolderName).Vertical
        };
    }

    public sealed class OrientationSortPlan
    {
        [JsonPropertyName("source")] public string Source { get; set; } = string.Empty;
        [JsonPropertyName("group_name")] public string GroupName { get; set; } = string.Empty;
        [JsonPropertyName("group_folder")] public string GroupFolder { get; set; } = string.Empty;
        [JsonPropertyName("category")] public string Category { get; set; } = "unknown";
        [JsonPropertyName("category_name")] public string CategoryName { get; set; } = string.Empty;
        [JsonPropertyName("width")] public int? Width { get; set; }
        [JsonPropertyName("height")] public int? Height { get; set; }
        [JsonPropertyName("rotation")] public int Rotation { get; set; }
        [JsonPropertyName("display_width")] public int? DisplayWidth { get; set; }
        [JsonPropertyName("display_height")] public int? DisplayHeight { get; set; }
        [JsonPropertyName("orientation_source")] public string OrientationSource { get; set; } = string.Empty;
        [JsonPropertyName("visual_rotation")] public int VisualRotation { get; set; }
        [JsonPropertyName("visual_score")] public double VisualScore { get; set; }
        [JsonPropertyName("frames_used")] public int FramesUsed { get; set; }
        [JsonPropertyName("requires_rotation_fix")] public bool RequiresRotationFix { get; set; }
        [JsonPropertyName("target_rotation")] public int TargetRotation { get; set; }
        [JsonPropertyName("rotation_fixed")] public bool RotationFixed { get; set; }
        [JsonPropertyName("review")] public bool Review { get; set; }
        [JsonPropertyName("error")] public string Error { get; set; } = string.Empty;
        [JsonPropertyName("source_length")] public long SourceLength { get; set; } = -1;
        [JsonPropertyName("source_mtime_ns")] public long SourceMtimeNanoseconds { get; set; } = -1;
        [JsonPropertyName("identify_ms")] public double IdentifyMilliseconds { get; set; }
        [JsonPropertyName("visual_ms")] public double VisualMilliseconds { get; set; }
        [JsonPropertyName("ffprobe_processes")] public int FfprobeProcesses { get; set; }
        [JsonIgnore] public string Destination { get; set; } = string.Empty;
        [JsonIgnore] public string? ArchiveDestination { get; set; }
        [JsonIgnore] public string Status { get; set; } = "planned";
        [JsonIgnore] public bool WasCopied { get; set; }
    }

    public sealed class OrientationSortProgress
    {
        public string Stage { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public int Current { get; init; }
        public int Total { get; init; }
        public long Completed { get; init; }
        public long TotalUnits { get; init; }
        public double Percent { get; init; }
        public int[]? Counts { get; init; }
        public int Copied { get; init; }
        public int CompletedSlot { get; init; } = -1;
        public int PreviousSlot { get; init; } = -1;
    }

    public sealed class OrientationSortResult
    {
        public bool Success { get; internal set; }
        public int ExitCode { get; internal set; } = 1;
        public int Copied { get; internal set; }
        public int Skipped { get; internal set; }
        public int Review { get; internal set; }
        public int Verified { get; internal set; }
        public int MissingOrBad { get; internal set; }
        public int Deleted { get; internal set; }
        public int DeleteSkipped { get; internal set; }
        public string ReportPath { get; internal set; } = string.Empty;
        public string MarkdownReportPath { get; internal set; } = string.Empty;
        public string ManifestPath { get; internal set; } = string.Empty;
        public string Message { get; internal set; } = string.Empty;
        public IReadOnlyList<OrientationSortPlan> Plans { get; internal set; } = Array.Empty<OrientationSortPlan>();
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> Summary { get; internal set; }
            = new Dictionary<string, IReadOnlyDictionary<string, int>>();
        public IReadOnlyDictionary<string, int> StatusCounts { get; internal set; } = new Dictionary<string, int>();
    }
}
