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
