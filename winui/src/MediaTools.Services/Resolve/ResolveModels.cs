using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaTools.Modules.Resolve
{
    public class DraftEntry
    {
        public string Title { get; set; }
        public string JsonPath { get; set; }
        public string ProjectPath { get; set; }
        public string ParentTimelinePath { get; set; } = string.Empty;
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

    // XMEML 用整数 timebase 和 ntsc 表示速率。切点、源入出点和时间码必须使用同一个有理数。
    internal readonly record struct ResolveFrameRate(int Timebase, bool Ntsc)
    {
        internal static ResolveFrameRate FromFps(double fps)
        {
            int nominal = Math.Max(1, checked((int)Math.Round(fps)));
            bool ntsc = nominal is 24 or 30 or 48 or 60 or 120 && Math.Abs(fps - nominal * 1000.0 / 1001) < .02;
            return new ResolveFrameRate(nominal, ntsc);
        }

        internal int DropCount => Ntsc && Timebase is 30 or 60 ? Timebase / 15 : 0;

        private decimal ExactFrames(long microseconds) => (decimal)microseconds * Timebase / (Ntsc ? 1_001_000 : 1_000_000);
        internal long Frames(long microseconds) => checked((long)Math.Round(ExactFrames(microseconds), MidpointRounding.ToEven));
        internal long FramesFloor(long microseconds) => checked((long)Math.Floor(ExactFrames(microseconds)));

        internal bool TryReadTimecode(string text, out long frame)
        {
            frame = 0;
            if (!Regex.IsMatch(text, @"\A[0-9]{2}:[0-9]{2}:[0-9]{2}[:;][0-9]{2,3}\z")) return false;
            int hours = int.Parse(text.AsSpan(0, 2), CultureInfo.InvariantCulture);
            int minutes = int.Parse(text.AsSpan(3, 2), CultureInfo.InvariantCulture);
            int seconds = int.Parse(text.AsSpan(6, 2), CultureInfo.InvariantCulture);
            int frames = int.Parse(text.AsSpan(9), CultureInfo.InvariantCulture);
            if (hours >= 24 || minutes >= 60 || seconds >= 60 || frames >= Timebase) return false;
            int drop = text[8] == ';' ? DropCount : 0;
            if (text[8] == ';' && (drop == 0 || (minutes % 10 != 0 && seconds == 0 && frames < drop))) return false;
            int totalMinutes = hours * 60 + minutes;
            frame = (totalMinutes * 60L + seconds) * Timebase + frames - drop * (totalMinutes - totalMinutes / 10);
            return true;
        }

        internal string FormatTimecode(long frame, bool dropFrame)
        {
            // 输出模式只改变显示编号，源帧序号和素材速率保持不变。
            int drop = dropFrame ? DropCount : 0;
            if (drop > 0)
            {
                int tenMinutes = 600 * Timebase - 9 * drop;
                long minutes = frame / tenMinutes * 9 + Math.Max(0, frame % tenMinutes - drop) / (60 * Timebase - drop);
                frame += drop * minutes;
            }
            long seconds = frame / Timebase;
            return FormattableString.Invariant($"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}{(drop > 0 ? ';' : ':')}{frame % Timebase:00}");
        }
    }

    public sealed class ResolveTimelineOptions
    {
        public double? Fps { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public bool IncludeVideoAudio { get; set; } = true;
        internal bool IncludeAudioTracks { get; set; } = true;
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
