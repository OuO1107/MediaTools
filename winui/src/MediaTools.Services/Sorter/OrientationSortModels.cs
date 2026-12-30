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

        private sealed record Acceptance(bool Accepted);

        internal static bool Accepts(string source, OrientationDetectionMode mode)
            => SortPlanNative.Call<Acceptance>("sortplan.orientation.accepts",
                new { mode, source = source ?? string.Empty }).Accepted;

        internal static OrientationVisualDecision DecideVisual(string metadataCategory, int metadataRotation,
            OrientationContentResult content, bool formatSupportsRotationFix)
        {
            if (!content.Sideways.HasValue) throw new InvalidOperationException("尚无可用的方向结论。");
            return SortPlanNative.Call<OrientationVisualDecision>("sortplan.orientation.visual",
                new { metadataCategory, metadataRotation, content, formatSupportsRotationFix });
        }

        internal static string InheritedRejectionReason(OrientationDetectionMode mode, string category,
            string source, int framesUsed, bool requiresRotationFix)
            => SortPlanNative.Call<string>("sortplan.orientation.inherited",
                new { mode, category = category ?? string.Empty, source = source ?? string.Empty, framesUsed, requiresRotationFix });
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
