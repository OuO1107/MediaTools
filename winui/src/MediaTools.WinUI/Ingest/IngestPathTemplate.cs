#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace MediaTools.WinUI.Ingest
{
    internal static class IngestPathTemplate
    {
        internal const string DefaultTemplate = @"{年份}{月份}\{年份}{月份}{日期}";
        internal const string SampleProject = "项目示例";
        internal static readonly string[] Variables = { "{年份}", "{月份}", "{日期}", "{项目}" };
        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal static string NormalizeTemplate(string? template)
            => string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template!.Trim();

        internal static bool ContainsProjectVariable(string? template)
            => NormalizeTemplate(template).Contains("{项目}", StringComparison.Ordinal);

        internal static string Resolve(string root, string? template, DateTimeOffset now, string? project = null)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("收卡根目录不能为空。", nameof(root));
            string fullRoot;
            try
            {
                fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException("收卡根目录无效：" + error.Message, nameof(root));
            }

            string normalized = NormalizeTemplate(template);
            ValidateTemplate(normalized);
            if (normalized.StartsWith("\\", StringComparison.Ordinal) || normalized.StartsWith("/", StringComparison.Ordinal)
                || Path.IsPathRooted(normalized) || normalized.Length >= 2 && normalized[1] == ':')
                throw new ArgumentException("收卡路径模板必须是根目录下的相对路径，不能以盘符或分隔符开头。", nameof(template));

            bool hasProject = normalized.Contains("{项目}", StringComparison.Ordinal);
            string safeProject = ProjectSuffixPath.Sanitize(project);
            string year = now.ToString("yy", CultureInfo.InvariantCulture);
            string month = now.ToString("MM", CultureInfo.InvariantCulture);
            string day = now.ToString("dd", CultureInfo.InvariantCulture);

            var segments = new List<string>();
            foreach (string raw in normalized.Split(new[] { '\\', '/' }, StringSplitOptions.None))
            {
                bool usesProject = raw.Contains("{项目}", StringComparison.Ordinal);
                string segment = raw
                    .Replace("{年份}", year, StringComparison.Ordinal)
                    .Replace("{月份}", month, StringComparison.Ordinal)
                    .Replace("{日期}", day, StringComparison.Ordinal)
                    .Replace("{项目}", safeProject, StringComparison.Ordinal);
                if (usesProject && safeProject.Length == 0) segment = segment.TrimEnd(' ', '-', '_');
                if (segment.Length == 0) continue;
                ValidateSegment(segment);
                segments.Add(segment);
            }
            if (!hasProject && safeProject.Length > 0)
            {
                if (segments.Count == 0) segments.Add(IsReservedName(safeProject) ? "_" + safeProject : safeProject);
                else segments[^1] += "_" + safeProject;
            }
            if (segments.Count > 0) ValidateSegment(segments[^1]);

            string resolved = segments.Count == 0 ? fullRoot : Path.Combine(fullRoot, Path.Combine(segments.ToArray()));
            try
            {
                resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException("收卡路径模板生成的路径无效：" + error.Message, nameof(template));
            }
            string prefix = fullRoot + Path.DirectorySeparatorChar;
            if (!string.Equals(resolved, fullRoot, PathComparison)
                && !resolved.StartsWith(prefix, PathComparison))
                throw new ArgumentException("收卡路径模板不能越出收卡根目录。", nameof(template));
            return resolved;
        }

        private static void ValidateTemplate(string template)
        {
            for (int index = 0; index < template.Length; index++)
            {
                char current = template[index];
                if (current == '}')
                    throw new ArgumentException("路径模板存在多余的 }。", nameof(template));
                if (current != '{') continue;
                int end = template.IndexOf('}', index + 1);
                if (end < 0) throw new ArgumentException("路径模板中的变量缺少 }。", nameof(template));
                string token = template[index..(end + 1)];
                if (Array.IndexOf(Variables, token) < 0)
                    throw new ArgumentException("不支持的变量 " + token + "；可用变量：" + string.Join("、", Variables) + "。", nameof(template));
                index = end;
            }
        }

        private static void ValidateSegment(string segment)
        {
            if (segment is "." or "..") throw new ArgumentException("路径模板不允许 . 或 .. 目录。", nameof(segment));
            if (segment.Length > 255) throw new ArgumentException("路径模板中的目录名超过 255 个字符。", nameof(segment));
            if (segment.EndsWith(" ", StringComparison.Ordinal) || segment.EndsWith(".", StringComparison.Ordinal))
                throw new ArgumentException("路径模板中的目录名不能以空格或句点结尾：" + segment, nameof(segment));
            foreach (char character in segment)
            {
                if (char.IsControl(character) || "<>:\"|?*".Contains(character))
                    throw new ArgumentException("路径模板中的目录名包含非法字符：" + segment, nameof(segment));
            }
            if (IsReservedName(segment))
                throw new ArgumentException("路径模板不能使用 Windows 保留名称：" + segment, nameof(segment));
        }

        private static bool IsReservedName(string name)
        {
            string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            return stem is "CON" or "PRN" or "AUX" or "NUL"
                || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && "123456789¹²³".Contains(stem[3]));
        }
    }
}
