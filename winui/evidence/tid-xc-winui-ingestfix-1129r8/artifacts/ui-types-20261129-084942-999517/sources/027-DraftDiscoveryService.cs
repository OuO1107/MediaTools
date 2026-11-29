using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MediaTools.Core.Logging;

namespace MediaTools.Modules.Resolve
{
    /// <summary>
    /// 剪映草稿扫描。逻辑从素材工作台的 WpfApp.cs 抽出来，
    /// 原来是 UI 里的私有方法，现在独立成服务，可测试、可复用。
    /// </summary>
    public class DraftDiscoveryService
    {
        private const string ModuleName = "Resolve";
        private const int MaxDepth = 4;
        private const string DraftFileName = "draft_content.json";

        private static readonly string[] SkipFolders = { "Resources", "video", "common_attachment" };

        public List<ProjectEntry> Scan(string root)
        {
            List<ProjectEntry> projects = new List<ProjectEntry>();
            if (string.IsNullOrEmpty(root)) return projects;

            List<string> draftFiles = new List<string>();
            if (File.Exists(root) && Path.GetFileName(root).Equals(DraftFileName, StringComparison.OrdinalIgnoreCase))
            {
                draftFiles.Add(root);
            }
            else if (Directory.Exists(root))
            {
                Collect(root, 0, draftFiles);
            }
            else
            {
                return projects;
            }

            Dictionary<string, ProjectEntry> map = new Dictionary<string, ProjectEntry>();
            Dictionary<string, Dictionary<string, string>> timelineNames =
                new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in draftFiles)
            {
                DraftEntry entry = Build(file, timelineNames);
                string projectPath = entry.ProjectPath;
                ProjectEntry project;
                if (!map.TryGetValue(projectPath, out project))
                {
                    project = new ProjectEntry();
                    project.Path = projectPath;
                    project.Name = Path.GetFileName(projectPath);
                    if (string.IsNullOrEmpty(project.Name)) project.Name = projectPath;
                    map[projectPath] = project;
                }
                project.Drafts.Add(entry);
                if (entry.Modified > project.Modified) project.Modified = entry.Modified;
            }

            projects.AddRange(map.Values);
            projects.Sort(delegate(ProjectEntry a, ProjectEntry b)
            {
                return b.Modified.CompareTo(a.Modified);
            });
            AppLog.Info(ModuleName, "扫描到 " + projects.Count + " 个工程，" + draftFiles.Count + " 条时间线。");
            return projects;
        }

        private static void Collect(string directory, int depth, List<string> found)
        {
            if (depth > MaxDepth) return;

            string[] files;
            try { files = Directory.GetFiles(directory, DraftFileName); }
            catch { files = new string[0]; }
            found.AddRange(files);

            string[] children;
            try { children = Directory.GetDirectories(directory); }
            catch { children = new string[0]; }

            foreach (string child in children)
            {
                string name = Path.GetFileName(child);
                if (Array.IndexOf(SkipFolders, name) >= 0) continue;
                Collect(child, depth + 1, found);
            }
        }

        private static DraftEntry Build(string jsonPath, Dictionary<string, Dictionary<string, string>> timelineNames)
        {
            DraftEntry entry = new DraftEntry();
            entry.JsonPath = jsonPath;
            try
            {
                entry.Modified = File.GetLastWriteTime(jsonPath);
            }
            catch
            {
                entry.Modified = DateTime.MinValue;
            }

            DirectoryInfo directory = Directory.GetParent(jsonPath);
            string lower = jsonPath.Replace('\\', '/').ToLowerInvariant();
            int marker = lower.LastIndexOf("/timelines/", StringComparison.Ordinal);

            if (marker >= 0)
            {
                entry.IsSubTimeline = true;
                string projectRoot = jsonPath.Substring(0, marker);
                entry.ProjectPath = projectRoot;
                entry.Title = ReadSubTimelineName(projectRoot, directory == null ? string.Empty : directory.Name, timelineNames);
                entry.Subtitle = "子时间线";
            }
            else
            {
                entry.IsSubTimeline = false;
                entry.ProjectPath = directory == null ? string.Empty : directory.FullName;
                entry.Title = directory == null ? jsonPath : directory.Name;
                entry.Subtitle = "主草稿";
            }

            entry.OutputDirectory = Path.Combine(entry.ProjectPath, "resolve_output");
            return entry;
        }

        /// <summary>
        /// 同次扫描每个 project.json 只读取、解析一次；id/name 必须来自同一个对象。
        /// </summary>
        private static string ReadSubTimelineName(string projectRoot, string folderName,
            Dictionary<string, Dictionary<string, string>> timelineNames)
        {
            Dictionary<string, string> names;
            if (timelineNames.TryGetValue(projectRoot, out names))
                return names.TryGetValue(folderName, out string cached) ? cached : folderName;
            names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // 无清单／坏 JSON 也在本次扫描缓存，避免每条子时间线重复失败。
            timelineNames[projectRoot] = names;
            try
            {
                string projectJson = Path.Combine(projectRoot, "Timelines", "project.json");
                if (!File.Exists(projectJson)) return folderName;
                string text = File.ReadAllText(projectJson);
                using (JsonDocument document = JsonDocument.Parse(text))
                    CollectTimelineNames(document.RootElement, names);
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "读取子时间线名称失败，使用目录名代替。", ex);
            }
            return names.TryGetValue(folderName, out string title) ? title : folderName;
        }

        private static void CollectTimelineNames(JsonElement element, Dictionary<string, string> names)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray()) CollectTimelineNames(item, names);
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                JsonElement id, name;
                if (element.TryGetProperty("id", out id) && id.ValueKind == JsonValueKind.String
                    && element.TryGetProperty("name", out name) && name.ValueKind == JsonValueKind.String)
                    names.TryAdd(id.GetString(), name.GetString());
                foreach (JsonProperty property in element.EnumerateObject()) CollectTimelineNames(property.Value, names);
            }
        }
    }
}
