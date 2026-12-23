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
    ///
    /// 新版剪映（11.x）有两种子时间线布局，扫描必须都认：
    ///   .../&lt;工程&gt;/Timelines/&lt;guid&gt;/draft_content.json   旧版多时间线
    ///   .../&lt;工程&gt;/subdraft/&lt;guid&gt;/draft_content.json    新版复合片段子草稿
    /// 过去只认 /Timelines/，于是 subdraft 下每条子草稿都被当成独立工程，
    /// 工程数被放大、缩进层级失效、标题退化成 GUID、输出目录还落进 GUID 目录。
    /// </summary>
    public class DraftDiscoveryService
    {
        private const string ModuleName = "Resolve";
        private const int MaxDepth = 5;
        private const string DraftFileName = "draft_content.json";
        private const string DraftInfoFileName = "draft_info.json";
        private const string SubDraftConfigName = "sub_draft_config.json";

        /// <summary>剪映草稿主文件候选名（Windows 常用 draft_content.json，CapCut/旧版/模板常用 draft_info.json）。</summary>
        public static readonly string[] DraftFileNames = { DraftFileName, DraftInfoFileName };

        /// <summary>预设剪映默认草稿目录（严格由环境变量 LocalApplicationData 拼接，不写死用户名）。</summary>
        public static string DefaultJianyingDraftRoot()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(local)
                ? string.Empty
                : Path.Combine(local, "JianyingPro", "User Data", "Projects", "com.lveditor.draft");
        }

        /// <summary>判断文件名或完整路径是否为受支持的剪映草稿主文件。</summary>
        public static bool IsDraftFileName(string nameOrPath)
        {
            if (string.IsNullOrWhiteSpace(nameOrPath)) return false;
            string name = Path.GetFileName(nameOrPath);
            foreach (string candidate in DraftFileNames)
                if (name.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static readonly string[] SkipFolders = { "Resources", "video", "common_attachment" };

        /// <summary>
        /// 子时间线在磁盘上的两个标记（小写、正斜杠）：旧版多时间线 <c>Timelines/&lt;guid&gt;</c>
        /// 与新版复合片段 <c>subdraft/&lt;guid&gt;</c>。这里是唯一权威定义，
        /// 时间线预览侧（<c>DraftTimelineReader</c> 反推工程根）也读这一份，不许再抄一遍。
        /// </summary>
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

        /// <summary>
        /// 同一根目录的重复扫描结果缓存。改造前每次切页/连点扫描都整盘重走一遍
        /// （日志里出现过连续 9 次「扫描到 757 个工程，1062 条时间线」），
        /// 757 个草稿的全盘遍历要好几秒，点草稿切时间线根本快不起来。
        /// </summary>
        private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(8);
        private static readonly object CacheGate = new object();
        private static readonly Dictionary<string, ScanCache> Cache = new Dictionary<string, ScanCache>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, object> Gates = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        private sealed class ScanCache
        {
            public DateTime ScannedAt;
            public DateTime RootStamp;
            public List<ProjectEntry> Projects;
        }

        /// <summary>扫描草稿目录；相同根目录在缓存有效期内直接复用上次结果。</summary>
        public List<ProjectEntry> Scan(string root)
        {
            return Scan(root, false);
        }

        /// <summary>refresh=true 表示用户明确要求重新发现，跳过结果缓存。</summary>
        public List<ProjectEntry> Scan(string root, bool refresh)
        {
            if (string.IsNullOrEmpty(root)) return new List<ProjectEntry>();
            if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("草稿根必须是完整路径。", nameof(root));
            if (!Directory.Exists(root)
                && !(File.Exists(root) && IsDraftFileName(root)))
                throw new DirectoryNotFoundException("草稿根不存在。" + root);
            string key;
            try { key = Path.GetFullPath(root); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 规范化失败才会落到这里：退回原始串当 key（缓存可能不命中，但不能静默当成功）。
                AppLog.Warn(ModuleName, "草稿根路径无法规范化，缓存键退回原始串：" + root, error);
                key = root;
            }

            object gate;
            lock (CacheGate)
            {
                if (!Gates.TryGetValue(key, out gate))
                {
                    gate = new object();
                    Gates[key] = gate;
                }
            }

            // 同一根目录的并发请求串行化：后到的请求会在第一个扫完后命中缓存，
            // 不再各自重走一遍全盘遍历。
            lock (gate)
            {
                DateTime stamp = Stamp(key);
                if (!refresh)
                {
                    lock (CacheGate)
                    {
                        ScanCache cached;
                        if (Cache.TryGetValue(key, out cached) && cached.RootStamp == stamp
                            && DateTime.UtcNow - cached.ScannedAt < CacheLifetime)
                        {
                            AppLog.Info(ModuleName, "复用草稿扫描结果（" + cached.Projects.Count + " 个工程），跳过重复全盘扫描。");
                            return Clone(cached.Projects);
                        }
                    }
                }

                if (refresh) MediaTools.Services.Resolve.Stage4DraftReader.Invalidate(key);
                List<ProjectEntry> projects = ScanCore(key);
                lock (CacheGate)
                {
                    Cache[key] = new ScanCache { ScannedAt = DateTime.UtcNow, RootStamp = stamp, Projects = projects };
                }
                return Clone(projects);
            }
        }

        /// <summary>目录/文件最后写入时间：子目录增删改名都会变，用它做缓存有效性戳。</summary>
        private static DateTime Stamp(string key)
        {
            try
            {
                if (Directory.Exists(key)) return Directory.GetLastWriteTimeUtc(key);
                if (File.Exists(key)) return File.GetLastWriteTimeUtc(key);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 戳不到就让缓存失效（返回 MinValue 永远对不上真实戳），但要留下一行话，
                // 否则现场只看到“每次都要重新全盘扫描”。
                AppLog.Warn(ModuleName, "读取草稿根时间戳失败，本次不命中扫描缓存：" + key, error);
            }
            return DateTime.MinValue;
        }

        /// <summary>
        /// 缓存里保存的是「干净」实例，对外必须给副本：
        /// 展示层会把 Drafts 换成 Stage4DraftDisplay，直接返回缓存实例会污染下一次结果。
        /// </summary>
        private static List<ProjectEntry> Clone(List<ProjectEntry> source)
        {
            List<ProjectEntry> copy = new List<ProjectEntry>(source.Count);
            foreach (ProjectEntry project in source)
            {
                ProjectEntry clone = new ProjectEntry();
                clone.Name = project.Name;
                clone.Path = project.Path;
                clone.Modified = project.Modified;
                foreach (DraftEntry draft in project.Drafts)
                {
                    DraftEntry item = new DraftEntry();
                    item.Title = draft.Title;
                    item.JsonPath = draft.JsonPath;
                    item.ProjectPath = draft.ProjectPath;
                    item.ParentTimelinePath = draft.ParentTimelinePath;
                    item.OutputDirectory = draft.OutputDirectory;
                    item.Subtitle = draft.Subtitle;
                    item.IsSubTimeline = draft.IsSubTimeline;
                    item.Modified = draft.Modified;
                    clone.Drafts.Add(item);
                }
                copy.Add(clone);
            }
            return copy;
        }

        private List<ProjectEntry> ScanCore(string root)
        {
            // 空 root 已由 Scan 判过；这里不再重复一次永不触发的判空。
            List<ProjectEntry> projects = new List<ProjectEntry>();

            List<string> draftFiles = new List<string>();
            if (File.Exists(root) && IsDraftFileName(root))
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
            HashSet<string> namesLoaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in draftFiles)
            {
                DraftEntry entry = Build(file, timelineNames, namesLoaded);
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

            foreach (string candidate in DraftFileNames)
            {
                string[] files;
                try { files = Directory.GetFiles(directory, candidate); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or PathTooLongException) { continue; }
                bool addedHere = false;
                foreach (string file in files)
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                        {
                            found.Add(file);
                            addedHere = true;
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                // 同目录同时有 draft_content.json 与 draft_info.json 时优先前者，不重复列出同一草稿。
                if (addedHere) break;
            }

            string[] children;
            try { children = Directory.GetDirectories(directory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PathTooLongException) { children = new string[0]; }

            foreach (string child in children)
            {
                string name = Path.GetFileName(child);
                if (IsSkipped(name)) continue;
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (FileNotFoundException) { continue; }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                Collect(child, depth + 1, found);
            }
        }

        /// <summary>过去用 Ordinal 区分大小写比较，实际目录大小写不一致时会漏跳过。</summary>
        private static bool IsSkipped(string name)
        {
            foreach (string skip in SkipFolders)
                if (string.Equals(skip, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static DraftEntry Build(string jsonPath, Dictionary<string, Dictionary<string, string>> timelineNames,
            HashSet<string> namesLoaded)
        {
            DraftEntry entry = new DraftEntry();
            entry.JsonPath = jsonPath;
            try
            {
                entry.Modified = File.GetLastWriteTime(jsonPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PathTooLongException or ArgumentException)
            {
                entry.Modified = DateTime.MinValue;
            }

            DirectoryInfo directory = Directory.GetParent(jsonPath);
            var (marker, parent) = TimelineMarkers(jsonPath);

            if (marker >= 0)
            {
                entry.IsSubTimeline = true;
                string projectRoot = jsonPath.Substring(0, marker);
                entry.ProjectPath = projectRoot;
                entry.ParentTimelinePath = jsonPath.Substring(0, parent);
                string folderName = directory == null ? string.Empty : directory.Name;
                entry.Title = ReadSubTimelineName(entry.ParentTimelinePath, directory, folderName, timelineNames, namesLoaded);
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
        /// 新版 subdraft 子草稿的名字不在 project.json 里，改读同目录的 sub_draft_config.json。
        /// </summary>
        private static string ReadSubTimelineName(string projectRoot, DirectoryInfo directory, string folderName,
            Dictionary<string, Dictionary<string, string>> timelineNames, HashSet<string> namesLoaded)
        {
            Dictionary<string, string> names;
            if (!timelineNames.TryGetValue(projectRoot, out names))
            {
                names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                // 无清单／坏 JSON 也在本次扫描缓存，避免每条子时间线重复失败。
                timelineNames[projectRoot] = names;
            }

            if (!namesLoaded.Contains(projectRoot))
            {
                namesLoaded.Add(projectRoot);
                try
                {
                    string projectJson = Path.Combine(projectRoot, "Timelines", "project.json");
                    if (File.Exists(projectJson))
                    {
                        string text = File.ReadAllText(projectJson);
                        using (JsonDocument document = JsonDocument.Parse(text))
                            CollectTimelineNames(document.RootElement, names);
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn(ModuleName, "读取子时间线名称失败，使用目录名代替。", ex);
                }
            }

            string title;
            if (names.TryGetValue(folderName, out title)) return title;
            if (directory != null)
            {
                string subDraftName = ReadSubDraftConfigName(Path.Combine(directory.FullName, SubDraftConfigName));
                if (subDraftName.Length > 0)
                {
                    names[folderName] = subDraftName;
                    return subDraftName;
                }
            }
            return folderName;
        }

        /// <summary>sub_draft_config.json 只有几百字节，直接读 name；读不到就用目录名。</summary>
        private static string ReadSubDraftConfigName(string configPath)
        {
            try
            {
                if (!File.Exists(configPath)) return string.Empty;
                if (new FileInfo(configPath).Length > 256 * 1024) return string.Empty;
                using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(configPath)))
                {
                    JsonElement name;
                    if (document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.TryGetProperty("name", out name)
                        && name.ValueKind == JsonValueKind.String)
                        return (name.GetString() ?? string.Empty).Trim();
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(ModuleName, "读取 sub_draft_config.json 失败，使用目录名代替。", ex);
            }
            return string.Empty;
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
