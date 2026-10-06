using System;
using System.Collections.Generic;

namespace MediaTools.Modules.Sorter
{
    /// <summary>素材分类。视频按画面方向，图片按后缀。</summary>
    public static class MediaCategory
    {
        public const string Horizontal = "horizontal";
        public const string Vertical = "vertical";
        public const string Square = "square";
        public const string Unknown = "unknown";
        public const string Image = "image";
        /// <summary>视觉判断与元数据冲突，留在原地等人工确认。</summary>
        public const string Review = "review";

        public static string Suffix(string category)
        {
            switch (category)
            {
                case Horizontal: return "横版素材";
                case Vertical: return "竖版素材";
                case Square: return "方版素材";
                case Unknown: return "无法识别";
                case Review: return "需人工确认";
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
        public int TotalFiles { get; set; }
        public int ReviewCount { get; set; }
        public bool FfprobeAvailable { get; set; }
        public string Message { get; set; }

        public ScanSummary()
        {
            Groups = new List<GroupSummary>();
            Message = string.Empty;
        }
    }

    public class SortProgress
    {
        public int Percent { get; set; }
        public string Message { get; set; }
    }

    public class SortResult
    {
        public bool Success { get; set; }
        public int Copied { get; set; }
        public int Skipped { get; set; }
        public int Review { get; set; }
        public string ReportPath { get; set; }
        public string Message { get; set; }

        public SortResult()
        {
            ReportPath = string.Empty;
            Message = string.Empty;
        }
    }

    public class MediaFile
    {
        public string Path { get; set; }
        public bool IsVideo { get; set; }
        public string Group { get; set; }
        public string GroupFolder { get; set; }
        public string RelativePath { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int Rotation { get; set; }
        public string Category { get; set; }
        public string Error { get; set; }
    }
}
