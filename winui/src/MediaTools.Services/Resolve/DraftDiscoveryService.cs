#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using MediaTools.Modules.Resolve;
using MediaTools.Core.Logging;
using MediaTools.Services.Native;

namespace MediaTools.Modules.Resolve
{
    /// <summary>
    /// 剪映草稿扫描。目录遍历、标题解析、缓存与去重全部在原生后端完成，这里只保留入口校验与 DTO 映射。
    /// </summary>
    public class DraftDiscoveryService
    {
        private const string ModuleName = "Resolve";
        private const string DraftFileName = "draft_content.json";
        private const string DraftInfoFileName = "draft_info.json";

        public static readonly string[] DraftFileNames = { DraftFileName, DraftInfoFileName };

        public static string DefaultJianyingDraftRoot()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(local)
                ? string.Empty
                : Path.Combine(local, "JianyingPro", "User Data", "Projects", "com.lveditor.draft");
        }

        public static bool IsDraftFileName(string nameOrPath)
        {
            if (string.IsNullOrWhiteSpace(nameOrPath)) return false;
            string name = Path.GetFileName(nameOrPath);
            foreach (string candidate in DraftFileNames)
                if (name.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static readonly string[] SubTimelineMarkers = { "/timelines/", "/subdraft/" };

        internal static (int Root, int Parent) TimelineMarkers(string path)
        {
            string normalized = path.Replace('\\', '/');
            int root = -1, parent = -1;
            foreach (string candidate in SubTimelineMarkers)
            {
                int first = normalized.IndexOf(candidate, StringComparison.OrdinalIgnoreCase);
                if (first < 0) continue;
                if (root < 0 || first < root) root = first;
                parent = Math.Max(parent, normalized.LastIndexOf(candidate, StringComparison.OrdinalIgnoreCase));
            }
            return (root, parent);
        }

        public List<ProjectEntry> Scan(string root) => Scan(root, false);

        public List<ProjectEntry> Scan(string root, bool refresh)
        {
            if (string.IsNullOrEmpty(root)) return new List<ProjectEntry>();
            if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("草稿根必须是完整路径。", nameof(root));
            if (!Directory.Exists(root) && !(File.Exists(root) && IsDraftFileName(root)))
                throw new DirectoryNotFoundException("草稿根不存在。" + root);
            string key;
            try { key = Path.GetFullPath(root); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                AppLog.Warn(ModuleName, "草稿根路径无法规范化，缓存键退回原始串：" + root, error);
                key = root;
            }
            if (refresh) MediaTools.Services.Resolve.Stage4DraftReader.Invalidate(key);
            ScanWire wire = ResolveNative.Execute<ScanWire>("resolve.discovery.scan", new { root = key, refresh });
            if (!string.IsNullOrEmpty(wire.Log)) AppLog.Info(ModuleName, wire.Log);
            var projects = new List<ProjectEntry>(wire.Projects?.Count ?? 0);
            foreach (ProjectData project in wire.Projects ?? new List<ProjectData>())
            {
                var entry = new ProjectEntry
                {
                    Name = project.Name ?? string.Empty,
                    Path = project.Path ?? string.Empty,
                    Modified = FromTicks(project.ModifiedTicks)
                };
                foreach (DraftData draft in project.Drafts ?? new List<DraftData>())
                {
                    entry.Drafts.Add(new DraftEntry
                    {
                        Title = draft.Title ?? string.Empty,
                        JsonPath = draft.JsonPath ?? string.Empty,
                        ProjectPath = draft.ProjectPath ?? string.Empty,
                        ParentTimelinePath = draft.ParentTimelinePath ?? string.Empty,
                        OutputDirectory = draft.OutputDirectory ?? string.Empty,
                        Subtitle = draft.Subtitle ?? string.Empty,
                        IsSubTimeline = draft.IsSubTimeline,
                        Modified = FromTicks(draft.ModifiedTicks)
                    });
                }
                projects.Add(entry);
            }
            return projects;
        }

        private static DateTime FromTicks(long ticks)
        {
            if (ticks <= 0) return DateTime.MinValue;
            try { return DateTimeOffset.FromFileTime(ticks).LocalDateTime; }
            catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
        }
    }

    internal sealed class ScanWire
    {
        public bool Reused { get; set; }
        public List<ProjectData>? Projects { get; set; }
        public string? Log { get; set; }
    }
    internal sealed class ProjectData
    {
        public string? Name { get; set; }
        public string? Path { get; set; }
        public List<DraftData>? Drafts { get; set; }
        public long ModifiedTicks { get; set; }
    }
    internal sealed class DraftData
    {
        public string? Title { get; set; }
        public string? JsonPath { get; set; }
        public string? ProjectPath { get; set; }
        public string? ParentTimelinePath { get; set; }
        public string? OutputDirectory { get; set; }
        public string? Subtitle { get; set; }
        public bool IsSubTimeline { get; set; }
        public long ModifiedTicks { get; set; }
    }
}
