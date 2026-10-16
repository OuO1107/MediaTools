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

        public ConvertResult()
        {
            OutputDirectory = string.Empty;
            Message = string.Empty;
        }
    }
}
