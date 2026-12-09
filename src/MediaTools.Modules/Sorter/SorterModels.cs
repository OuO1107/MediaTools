using System.Collections.Generic;

namespace MediaTools.Modules.Sorter
{
    /// <summary>
    /// 素材分类。视频按画面方向，图片按后缀。
    ///
    /// 改造前这里是 <c>static class MediaCategory</c> + 6 个 <c>const string</c>，
    /// <see cref="MediaFile.Category"/> 也是 <c>string</c>，SorterService 用
    /// <c>switch (file.Category)</c> 配字符串常量作 case 标签 —— 拼错一个字符
    /// 编译期完全无感（case 标签仍是合法字符串），运行期静默走 default。
    /// 改成枚举后拼错 = 编译错误。
    ///
    /// 值语义一一对应旧常量：Unknown 是默认值（0），对应原来的 "unknown"。
    /// </summary>
    public enum MediaOrientation
    {
        /// <summary>尚未判定（视频还没探测时）。也是枚举默认值，对应旧 "unknown"。</summary>
        Unknown = 0,
        Horizontal,
        Vertical,
        Square,
        /// <summary>图片：按后缀分类，不判方向。</summary>
        Image,
        /// <summary>视觉判断与元数据冲突，留在原地等人工确认。</summary>
        Review
    }

    /// <summary>分类 → 输出目录名的中文映射。与枚举分离：枚举是逻辑，这里是展示文案。</summary>
    public static class MediaOrientationText
    {
        /// <summary>
        /// 目录名后缀。与改造前的 <c>MediaCategory.Suffix</c> 逐项对应：
        /// Unknown → 无法识别、Review → 需人工确认，Image 不在表内（图片走扩展名分子目录），
        /// default 仍返回「其他」。
        /// </summary>
        public static string FolderName(MediaOrientation value)
        {
            switch (value)
            {
                case MediaOrientation.Horizontal: return "横版素材";
                case MediaOrientation.Vertical: return "竖版素材";
                case MediaOrientation.Square: return "方版素材";
                case MediaOrientation.Unknown: return "无法识别";
                case MediaOrientation.Review: return "需人工确认";
                default: return "其他";
            }
        }
    }

    public class GroupSummary
    {
        public string Name { get; set; }
        public string Folder { get; set; }
        public int VideoCount { get; set; }
        public int Horizontal { get; set; }
        public int Vertical { get; set; }
        public int Square { get; set; }
        public int Unknown { get; set; }
        public int ImageCount { get; set; }
        public int Review { get; set; }
        public string Status { get; set; }

        public GroupSummary()
        {
            Folder = string.Empty;
            Name = string.Empty;
            Status = "待整理";
        }

        public int Total
        {
            get { return VideoCount + ImageCount; }
        }
    }

    public class ScanSummary
    {
        public List<GroupSummary> Groups { get; set; }
        public List<MediaFile> Files { get; set; }
        public int TotalFiles { get; set; }
        public int ReviewCount { get; set; }
        public bool FfprobeAvailable { get; set; }
        public string Message { get; set; }

        public ScanSummary()
        {
            Groups = new List<GroupSummary>();
            Files = new List<MediaFile>();
            Message = string.Empty;
        }
    }

    public class SortProgress
    {
        public int Percent { get; set; }
        public string Message { get; set; }

        /// <summary>
        /// 可选：本批当前五项分类实时计数（横版、竖版、方版、图片、待确认）。
        /// 页面靠它把图例、占比条和画布同步刷成真实数字，而不是等整批结束才显示。
        /// 为空表示这条进度不携带计数（例如单纯的心跳）。
        /// </summary>
        public int[] Counts { get; set; }
    }

    public class SortResult
    {
        public int HorizontalCount { get; set; }
        public int VerticalCount { get; set; }
        public int SquareCount { get; set; }
        public int ImageRawCount { get; set; }
        public int ReviewCount { get; set; }
        public bool DryRun { get; set; }
        public int RotationFixPlannedCount { get; set; }
        public int RotationFixedCount { get; set; }
        public List<string> RotationFixedFiles { get; set; } = new List<string>();
        public List<MediaFile> Files { get; set; }
        public bool Success { get; set; }
        public int Copied { get; set; }
        public int Skipped { get; set; }
        public int Review { get; set; }
        public string ReportPath { get; set; }
        public string ManifestPath { get; set; }
        public string Message { get; set; }

        public SortResult()
        {
            Files = new List<MediaFile>();
            ReportPath = string.Empty;
            ManifestPath = string.Empty;
            Message = string.Empty;
        }
    }

    public class MediaFile
    {
        public string TargetPath { get; set; } = string.Empty;
        public int FramesUsed { get; set; }
        public double AiConfidence { get; set; }
        public float[] OrientationProbabilities { get; set; } = new float[0];
        public int DesiredRotation { get; set; }
        public bool RotationFixPlanned { get; set; }
        public string Path { get; set; }
        public bool IsVideo { get; set; }
        public string Group { get; set; }
        public string GroupFolder { get; set; }
        public string RelativePath { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Rotation { get; set; }
        public int DisplayWidth { get; set; }
        public int DisplayHeight { get; set; }
        public string ProbeSource { get; set; }
        public bool Review { get; set; }
        public MediaOrientation Category { get; set; }
        public string Error { get; set; }
        /// <summary>未开启删除时，成功归类后原件的归置路径。</summary>
        public string OriginalArchivePath { get; set; }
        public bool SourceStateKnown { get; set; }
        public long SourceLength { get; set; }
        public long SourceLastWriteUtcTicks { get; set; }
        public bool CacheHit { get; set; }
        public double IdentifyMilliseconds { get; set; }
        public double VisualMilliseconds { get; set; }
        public int FfprobeProcesses { get; set; }

        public MediaFile()
        {
            ProbeSource = string.Empty;
            Error = string.Empty;
            OriginalArchivePath = string.Empty;
        }
    }
}
