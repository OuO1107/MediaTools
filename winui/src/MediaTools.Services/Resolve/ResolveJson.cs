using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaTools.Modules.Resolve
{
    internal static class ResolveJson
    {
        internal static JsonElement Get(JsonElement element, string key)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out JsonElement value)
                ? value : default;
        }

        internal static bool Truthy(JsonElement value)
        {
            return value.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
                JsonValueKind.String => value.GetString().Length > 0,
                JsonValueKind.Array => value.GetArrayLength() > 0,
                JsonValueKind.Object => value.EnumerateObject().Any(),
                JsonValueKind.Number => !value.TryGetDouble(out double number) || number != 0,
                _ => true
            };
        }

        internal static string Text(JsonElement value)
        {
            return value.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null => string.Empty,
                JsonValueKind.String => value.GetString(),
                JsonValueKind.True => "True",
                JsonValueKind.False => "False",
                _ => value.ToString()
            };
        }

        internal static string FirstValue(JsonElement element, params string[] keys)
        {
            foreach (string key in keys)
            {
                JsonElement value = Get(element, key);
                if (Truthy(value)) return Text(value);
            }
            return string.Empty;
        }

        internal static string FirstString(JsonElement element, IEnumerable<string> keys)
        {
            foreach (string key in keys)
            {
                JsonElement value = Get(element, key);
                if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                    return value.GetString().Trim();
            }
            return null;
        }

        internal static double? Number(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.True) return 1;
            if (value.ValueKind == JsonValueKind.False) return 0;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)) return number;
            if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(),
                NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) return parsed;
            return null;
        }

        internal static long Integer(JsonElement value, long fallback = 0)
        {
            double? number = Number(value);
            if (!number.HasValue || !double.IsFinite(number.Value)) return fallback;
            return checked((long)Math.Round(number.Value, MidpointRounding.ToEven));
        }

        internal static long Time(JsonElement value)
        {
            long number = Integer(value);
            return Math.Abs((double)number) > 48L * 60 * 60 * 1000000 && number % 1000 == 0
                ? number / 1000 : number;
        }

        internal static (long Start, long Duration) Range(JsonElement element, string key)
        {
            JsonElement range = Get(element, key);
            return (Time(Get(range, "start")), Time(Get(range, "duration")));
        }

        internal static IEnumerable<JsonElement> Items(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in value.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object) yield return item;
            }
            else if (value.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in value.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Object) yield return property.Value;
                    else if (property.Value.ValueKind == JsonValueKind.Array)
                        foreach (JsonElement item in Items(property.Value)) yield return item;
                }
            }
        }

        private static IEnumerable<string> FindDraftInTree(string directory)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(directory, "draft_content.json", SearchOption.TopDirectoryOnly); }
            catch (IOException) { yield break; }
            catch (UnauthorizedAccessException) { yield break; }
            foreach (string file in files)
            {
                bool safe;
                try { safe = (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0; }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if (safe) yield return file;
            }
            foreach (string child in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                foreach (string nested in FindDraftInTree(child)) yield return nested;
            }
        }

        internal static string FindDraft(string input)
        {
            string full = Path.GetFullPath(input);
            if (File.Exists(full))
            {
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("草稿文件是重解析点，拒绝跟随。" + full);
                return full;
            }
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("草稿目录是重解析点，拒绝跟随。" + full);
            string direct = Path.Combine(full, "draft_content.json");
            if (File.Exists(direct)) return direct;
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException("草稿目录不存在：" + full);
            string match = FindDraftInTree(full)
                .OrderBy(path => path.Length).FirstOrDefault();
            return match ?? throw new FileNotFoundException("没有找到 draft_content.json", input);
        }

        internal static string NormalizePath(string path, string draftDirectory)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            path = path.Trim();
            if (path.StartsWith("file://", StringComparison.Ordinal))
            {
                var uri = new Uri(path);
                string decoded = Uri.UnescapeDataString(uri.AbsolutePath);
                if (Regex.IsMatch(decoded, @"^/[A-Za-z]:/")) decoded = decoded.Substring(1);
                return decoded.Replace('/', Path.DirectorySeparatorChar);
            }
            if (path.StartsWith("http://", StringComparison.Ordinal) || path.StartsWith("https://", StringComparison.Ordinal))
                return path;
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
                path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path.Substring(1);
            path = Environment.ExpandEnvironmentVariables(path);
            path = Regex.Replace(path, @"\$(?:\{(?<name>[^}]+)\}|(?<name>\w+))", match =>
                Environment.GetEnvironmentVariable(match.Groups["name"].Value) ?? match.Value);
            return Path.IsPathRooted(path) ? path : Path.Combine(draftDirectory, path);
        }

        internal static void CheckCancelled(Func<bool> isCancelled)
        {
            if (isCancelled != null && isCancelled()) throw new OperationCanceledException();
        }

        internal static string Limit(string value, int count)
        {
            return string.Concat(value.EnumerateRunes().Take(count).Select(rune => rune.ToString()));
        }
    }
}
