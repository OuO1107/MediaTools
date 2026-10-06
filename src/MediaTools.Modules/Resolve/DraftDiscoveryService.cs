using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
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
            foreach (string file in draftFiles)
            {
                DraftEntry entry = Build(file);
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

        private static DraftEntry Build(string jsonPath)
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
                entry.Title = ReadSubTimelineName(projectRoot, directory == null ? string.Empty : directory.Name);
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
        /// 子时间线名称在 Timelines\project.json 里，剪映写得不完全规范，
        /// 旧代码用正则取相邻 id/name，这里保留同样策略但加了失败兜底。
        /// </summary>
        private static string ReadSubTimelineName(string projectRoot, string folderName)
        {
            try
            {
                string projectJson = Path.Combine(projectRoot, "Timelines", "project.json");
                if (!File.Exists(projectJson)) return folderName;
                string text = File.ReadAllText(projectJson);
                MatchCollection ids = Regex.Matches(text, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                MatchCollection names = Regex.Matches(text, "\"name\"\\s*:\\s*\"([^\"]+)\"");
                for (int i = 0; i < ids.Count && i < names.Count; i++)
                {
                    if (ids[i].Groups[1].Value == folderName) return names[i].Groups[1].Value;
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "读取子时间线名称失败，使用目录名代替。", ex);
            }
            return folderName;
        }
    }
}
