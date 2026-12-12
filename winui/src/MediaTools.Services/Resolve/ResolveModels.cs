using System;
using System.Collections.Generic;

namespace MediaTools.Modules.Resolve
{
    public class DraftEntry
    {
        public string Title { get; set; }
        public string JsonPath { get; set; }
        public string ProjectPath { get; set; }
        public string OutputDirectory { get; set; }
        public string Subtitle { get; set; }
        public bool IsSubTimeline { get; set; }
        public DateTime Modified { get; set; }

        /// <summary>
        /// 列表显示用标题。子时间线加缩进前缀。
        ///
        /// 在展示层派生而不是改写 <see cref="Title"/>：Title 是数据，而每次扫描都会复用
        /// 同一批 DraftEntry 实例 —— 原地加前缀会越加越长（每扫一次多一层「  └ 」）。
        /// 改造前 OnRescan 里直接执行 draft.Title = "  └ " + draft.Title，
        /// 扫 N 次就叠 N 层前缀（"  └   └   └ 片段1"）；改成只读计算属性后，
        /// 无论扫多少次，显示永远只加一层，而底层 Title 始终保持干净。
        /// </summary>
        public string DisplayTitle
        {
            get { return IsSubTimeline ? "  └ " + Title : Title; }
        }

        public DraftEntry()
        {
            Title = string.Empty;
            JsonPath = string.Empty;
            ProjectPath = string.Empty;
            OutputDirectory = string.Empty;
            Subtitle = string.Empty;
        }
    }

    public class ProjectEntry
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public List<DraftEntry> Drafts { get; set; }
        public DateTime Modified { get; set; }

        public ProjectEntry()
        {
            Name = string.Empty;
            Path = string.Empty;
            Drafts = new List<DraftEntry>();
        }

        public int DraftCount
        {
            get { return Drafts.Count; }
        }
    }

    public class ConvertProgress
    {
        public int Percent { get; set; }
        public string Message { get; set; }
    }

    public class ConvertResult
    {
        public bool Success { get; set; }
        public string OutputDirectory { get; set; }
        public string Message { get; set; }
        public string SummaryPath { get; set; }
        public ResolveConversionSummary Summary { get; set; }

        public ConvertResult()
        {
            OutputDirectory = string.Empty;
            Message = string.Empty;
            SummaryPath = string.Empty;
        }
    }

    public sealed class ResolveConversionRequest
    {
        public string InputPath { get; set; } = string.Empty;
        public string OutputDirectory { get; set; } = string.Empty;
        public string OutputTypes { get; set; } = "audio_df";
        public string FfprobePath { get; set; } = string.Empty;
        public string JianyingAppsDirectory { get; set; } = string.Empty;
        public ResolveTimelineOptions Timeline { get; set; } = new ResolveTimelineOptions();
    }

    public sealed class ResolveTimelineOptions
    {
        public double? Fps { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public bool IncludeVideoAudio { get; set; } = true;
        public bool IncludeMarkers { get; set; } = true;
    }

    public sealed class ResolveTimelineExportResult
    {
        public string XmlPath { get; set; } = string.Empty;
        public string ReportPath { get; set; } = string.Empty;
        public int VideoClips { get; set; }
        public int AudioClips { get; set; }
        public int Markers { get; set; }
        public int Warnings { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double Fps { get; set; }
    }

    public sealed class ResolveConversionSummary
    {
        [System.Text.Json.Serialization.JsonPropertyName("draft")]
        public string Draft { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("decrypted")]
        public string Decrypted { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("final_xml")]
        public string FinalXml { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("backup_xml")]
        public string BackupXml { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("pure_video_xml")]
        public string PureVideoXml { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("report")]
        public string Report { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("final_stats")]
        public ResolveXmlStatistics FinalStats { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("backup_stats")]
        public ResolveXmlStatistics BackupStats { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("video_stats")]
        public ResolveXmlStatistics VideoStats { get; set; }
    }

    public sealed class ResolveXmlStatistics
    {
        [System.Text.Json.Serialization.JsonPropertyName("expanded")]
        public int Expanded { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("timecodes")]
        public int Timecodes { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("clips")]
        public int Clips { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("video")]
        public int Video { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("audio")]
        public int Audio { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("paths")]
        public int Paths { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("missing")]
        public int Missing { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("missing_sample")]
        public List<string> MissingSample { get; set; } = new List<string>();
    }
}
