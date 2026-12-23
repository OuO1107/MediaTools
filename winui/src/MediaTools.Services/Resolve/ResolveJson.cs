using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaTools.Core;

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

        internal static double ProjectFps(JsonElement draft)
        {
            foreach (var node in new[] { draft, Get(draft, "config"), Get(draft, "project_settings"), Get(draft, "sequence"), Get(draft, "timeline") })
                foreach (string key in new[] { "fps", "frame_rate", "framerate" })
                {
                    JsonElement value = Get(node, key);
                    if (value.ValueKind is JsonValueKind.Number or JsonValueKind.String && Number(value) is double fps && fps is >= 1 and <= 240)
                        return fps;
                }
            return 30;
        }

        internal static bool Enabled(JsonElement item)
        {
            foreach (string key in new[] { "enable", "enabled", "visible", "is_visible" })
                if (Get(item, key).ValueKind == JsonValueKind.False) return false;
            return true;
        }

        internal static bool Audible(JsonElement item)
        {
            foreach (string key in new[] { "mute", "muted", "is_mute", "is_muted" })
                if (Get(item, key).ValueKind == JsonValueKind.True) return false;
            foreach (string key in new[] { "volume", "audio_volume", "sound_volume" })
                if (Number(Get(item, key)) is <= 0.0001) return false;
            return true;
        }

        internal static string EffectLabel(string section) => section switch
        {
            "transitions" => "转场", "masks" or "common_mask" => "蒙版", "effects" or "filters" => "滤镜",
            "video_effects" or "audio_effects" => "效果", "stickers" => "贴纸", "templates" => "剪映模板",
            "drafts" or "subdrafts" or "compound_clips" => "复合片段",
            "speeds" => "变速", _ => ""
        };

        internal static bool IsCompound(JsonElement item) => Get(item, "is_compound").ValueKind == JsonValueKind.True
            || FirstString(item, new[] { "draft_id", "subdraft_id", "compound_id" }) != null
            || Get(item, "draft").ValueKind == JsonValueKind.Object
            || FirstValue(item, "type") is "compound" or "compound_clip" or "subdraft";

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
            foreach (string candidate in DraftDiscoveryService.DraftFileNames)
            {
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(directory, candidate, SearchOption.TopDirectoryOnly); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                bool foundInCurrent = false;
                foreach (string file in files)
                {
                    bool safe;
                    try { safe = (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0; }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    if (safe) { foundInCurrent = true; yield return file; }
                }
                // 同目录同时存在两种文件时优先 draft_content.json，不重复返回。
                if (foundInCurrent) break;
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
            if (AppPaths.IsTestIsolationEnabled)
            {
                // 隔离转换只读选中的草稿文件，不递归查找，也不接受任意 JSON 作为输入。
                string draft = TestPath(input, "草稿");
                if (!DraftDiscoveryService.IsDraftFileName(draft)
                    || !File.Exists(draft))
                    throw new InvalidDataException("隔离转换只接受 TestRoot 内已有的 draft_content.json 或 draft_info.json。");
                if (new FileInfo(draft).Length > MediaTools.Services.Resolve.Stage4DraftReader.DraftReadLimit)
                    throw new InvalidDataException("草稿超过隔离读取上限。");
                return draft;
            }
            string full = Path.GetFullPath(input);
            if (File.Exists(full))
            {
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("草稿文件是重解析点，拒绝跟随。" + full);
                return full;
            }
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("草稿目录是重解析点，拒绝跟随。" + full);
            foreach (string candidate in DraftDiscoveryService.DraftFileNames)
            {
                string direct = Path.Combine(full, candidate);
                if (File.Exists(direct)) return direct;
            }
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException("草稿目录不存在：" + full);
            string match = FindDraftInTree(full)
                .OrderBy(path => path.Length).FirstOrDefault();
            return match ?? throw new FileNotFoundException("没有找到 draft_content.json 或 draft_info.json", input);
        }

        private static string TestPath(string path, string kind)
        {
            // 不接受 UNC、设备路径、驱动器相对路径或文件的备用数据流。
            if (!Path.IsPathFullyQualified(path) || path[0] is '\\' or '/' || path.IndexOf(':', 2) >= 0)
                throw new InvalidDataException($"隔离{kind}必须使用本地文件路径。");
            string full = Path.GetFullPath(path);
            if (!AppPaths.IsPathWithinTestRoot(full))
                throw new InvalidDataException($"隔离{kind}路径越出 TestRoot 或包含链接，已停止转换。");
            return full;
        }

        internal static void CheckOutput(string path, string suffix = null)
        {
            if (!AppPaths.IsTestIsolationEnabled) return;
            string root = Path.Combine(AppPaths.TestRoot, "TimelineOutput");
            string full = Path.TrimEndingDirectorySeparator(TestPath(path, "输出"));
            if (!(suffix == null && full.Equals(root, StringComparison.OrdinalIgnoreCase))
                && (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || suffix != null && !full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("隔离转换只能在 TestRoot 的 TimelineOutput 目录写入指定类型的产物。");
        }

        internal static string CheckMedia(string path)
        {
            if (!ResolveTimelineConverter.HasMediaExtension(path))
                throw new InvalidDataException("隔离转换只接受支持的音视频文件引用。");
            string full = TestPath(path, "媒体");
            if (!File.Exists(full)) throw new InvalidDataException("草稿引用的隔离媒体不存在，请检查测试样本。");
            return full;
        }

        internal static string NormalizePath(string path, string draftDirectory)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            path = path.Trim();
            if (AppPaths.IsTestIsolationEnabled)
            {
                // 只解码本地文件 URI，不展开环境变量、用户目录或网络协议。
                if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Uri.TryCreate(path, UriKind.Absolute, out Uri uri) || !uri.IsFile
                        || (uri.Host.Length != 0 && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                        || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                        throw new InvalidDataException("隔离媒体引用不是本地文件。");
                    path = Uri.UnescapeDataString(uri.AbsolutePath);
                    if (Regex.IsMatch(path, @"^/[A-Za-z]:/")) path = path.Substring(1);
                }
                else if (!Path.IsPathRooted(path)) path = Path.Combine(draftDirectory, path);
                return CheckMedia(path);
            }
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
