using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using MediaTools.Core;
using MediaTools.Core.Platform;

namespace MediaTools.Modules.Resolve
{
    internal static class ResolveXmlPatcher
    {
        internal static ResolveXmlStatistics Patch(string inputXml, string outputXml, string ffprobe,
            bool dropFrame, Action<string> log, Func<bool> isCancelled)
        {
            ResolveJson.CheckCancelled(isCancelled);
            ResolveJson.CheckOutput(inputXml, ".xml");
            ResolveJson.CheckOutput(outputXml, ".xml");
            bool isolated = AppPaths.IsTestIsolationEnabled;
            XDocument document;
            if (isolated)
            {
                using var stream = File.OpenRead(inputXml);
                using var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings { XmlResolver = null });
                document = XDocument.Load(reader);
            }
            else document = XDocument.Load(inputXml);
            foreach (XElement url in document.Descendants("pathurl"))
            {
                string path = DecodeUrl(url.Value);
                url.Value = EncodeUrl(isolated ? ResolveJson.CheckMedia(path) : path);
            }
            Dictionary<string, XElement> definitions = document.Descendants("file").Where(file => file.HasElements)
                .GroupBy(file => (string)file.Attribute("id"), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => new XElement(group.Last()), StringComparer.Ordinal);
            var statistics = new ResolveXmlStatistics();
            foreach (XElement clip in document.Descendants("clipitem").ToList())
            {
                ResolveJson.CheckCancelled(isCancelled);
                XElement existing = clip.Element("file");
                string oldId = (string)existing?.Attribute("id");
                if (oldId != null && definitions.TryGetValue(oldId, out XElement definition))
                {
                    statistics.Expanded++;
                    var replacement = new XElement(definition);
                    string clipId = (string)clip.Attribute("id") ?? string.Empty;
                    replacement.SetAttributeValue("id", oldId + "_" + statistics.Expanded + "_" + Regex.Replace(clipId, "[^A-Za-z0-9_-]", "_"));
                    if (replacement.Element("name") != null && clip.Element("name") != null)
                        clip.Element("name").Value = replacement.Element("name").Value;
                    existing.ReplaceWith(replacement);
                }
                string mediaType = clip.Element("sourcetrack")?.Element("mediatype")?.Value;
                XElement fileMedia = clip.Element("file")?.Element("media");
                if (mediaType == "video") fileMedia?.Elements("audio").Remove();
                else if (mediaType == "audio") fileMedia?.Elements("video").Remove();
            }
            var cache = new Dictionary<string, string>(StringComparer.Ordinal);
            bool probeUnavailable = false;
            if (isolated)
            {
                // 不信任草稿、请求或隔离设置指定的程序，也不通过当前工作目录猜测可执行文件。
                ToolStatus probe = ToolLocator.LocateFfprobe(null, probeVersion: false);
                probeUnavailable = !probe.Found || !Path.IsPathFullyQualified(probe.Path)
                    || probe.Path.StartsWith(@"\\", StringComparison.Ordinal)
                    || Path.GetFullPath(probe.Path).StartsWith(AppPaths.TestRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (probeUnavailable) log?.Invoke("警告：没有可用的本机 ffprobe，素材时间码留空。");
                else ffprobe = probe.Path;
            }
            foreach (XElement file in document.Descendants("file").Where(item => item.HasElements))
            {
                ResolveJson.CheckCancelled(isCancelled);
                string url = file.Element("pathurl")?.Value;
                if (url == null) continue;
                string local = DecodeUrl(url);
                if (!cache.TryGetValue(local, out string timecode))
                {
                    timecode = probeUnavailable ? string.Empty : ReadTimecode(ffprobe, local, log, isCancelled, out probeUnavailable);
                    cache[local] = timecode;
                }
                if (string.IsNullOrEmpty(timecode)) continue;
                Match parsed = Regex.Match(timecode, @"^(\d\d):(\d\d):(\d\d)[:;](\d\d)$");
                long frame = 0;
                if (parsed.Success)
                {
                    int hours = int.Parse(parsed.Groups[1].Value, CultureInfo.InvariantCulture);
                    int minutes = int.Parse(parsed.Groups[2].Value, CultureInfo.InvariantCulture);
                    int seconds = int.Parse(parsed.Groups[3].Value, CultureInfo.InvariantCulture);
                    int frames = int.Parse(parsed.Groups[4].Value, CultureInfo.InvariantCulture);
                    int totalMinutes = hours * 60 + minutes;
                    frame = ((hours * 60L + minutes) * 60 + seconds) * 60 + frames - 4L * (totalMinutes - totalMinutes / 10);
                }
                string displayTimecode = dropFrame ? Regex.Replace(timecode, @":(\d\d)$", ";$1") : FrameToTimecode(frame);
                var timecodeElement = new XElement("timecode",
                    new XElement("rate", ResolveTimelineConverter.Text("timebase", 60), ResolveTimelineConverter.Text("ntsc", dropFrame ? "TRUE" : "FALSE")),
                    ResolveTimelineConverter.Text("string", displayTimecode), ResolveTimelineConverter.Text("frame", frame),
                    ResolveTimelineConverter.Text("displayformat", dropFrame ? "DF" : "NDF"));
                XElement previous = file.Element("timecode");
                if (previous != null) previous.ReplaceWith(timecodeElement);
                else if (file.Element("media") != null) file.Element("media").AddBeforeSelf(timecodeElement);
                else file.Add(timecodeElement);
                if (dropFrame)
                    foreach (XElement ntsc in file.Descendants("ntsc"))
                        if (ntsc.Value == "FALSE") ntsc.Value = "TRUE";
                statistics.Timecodes++;
            }
            ResolveJson.CheckCancelled(isCancelled);
            ResolveTimelineConverter.SaveXml(document, outputXml);
            string[] paths = document.Descendants("pathurl").Select(url => DecodeUrl(url.Value)).Distinct(StringComparer.Ordinal)
                .Select(path => isolated ? ResolveJson.CheckMedia(path) : path)
                .OrderBy(path => path, StringComparer.Ordinal).ToArray();
            string[] missing = paths.Where(path => !File.Exists(path) && !Directory.Exists(path)).ToArray();
            statistics.Clips = document.Descendants("clipitem").Count();
            statistics.Video = document.Descendants("sourcetrack").Count(track => track.Element("mediatype")?.Value == "video");
            statistics.Audio = document.Descendants("sourcetrack").Count(track => track.Element("mediatype")?.Value == "audio");
            statistics.Paths = paths.Length;
            statistics.Missing = missing.Length;
            statistics.MissingSample.AddRange(missing.Take(10));
            if (statistics.Missing > 0) log?.Invoke("警告：有 " + statistics.Missing + " 个媒体路径不存在，详见转换摘要。");
            return statistics;
        }

        internal static string FindFfprobe(string requested)
        {
            if (!string.IsNullOrWhiteSpace(requested)) return requested;
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string candidate in new[] {
                Path.Combine(baseDirectory, "tools", "ffprobe.exe"),
                Path.Combine(baseDirectory, "_tools", "ffmpeg", "ffmpeg-8.1.1-essentials_build", "bin", "ffprobe.exe"),
                Path.GetFullPath(Path.Combine(baseDirectory, "..", "_tools", "ffmpeg", "ffmpeg-8.1.1-essentials_build", "bin", "ffprobe.exe"))
            }) if (File.Exists(candidate)) return candidate;
            return "ffprobe";
        }

        private static string ReadTimecode(string ffprobe, string localPath, Action<string> log,
            Func<bool> isCancelled, out bool unavailable)
        {
            unavailable = false;
            try
            {
                bool isolated = AppPaths.IsTestIsolationEnabled;
                var start = new ProcessStartInfo(ffprobe) {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardInput = isolated, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                // 只把已检查的文件内容送入探测器，防止媒体清单再按文件名或网址打开其他引用。
                if (isolated)
                {
                    start.ArgumentList.Add("-protocol_whitelist");
                    start.ArgumentList.Add("pipe");
                    start.Environment.Remove("FFREPORT");
                }
                foreach (string argument in new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", isolated ? "pipe:0" : localPath })
                    start.ArgumentList.Add(argument);
                using FileStream media = isolated ? File.OpenRead(ResolveJson.CheckMedia(localPath)) : null;
                using Process process = Process.Start(start);
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                try
                {
                    Task input = isolated ? FeedProbeAsync(media, process.StandardInput.BaseStream) : Task.CompletedTask;
                    while (!process.WaitForExit(100)) ResolveJson.CheckCancelled(isCancelled);
                    ResolveJson.CheckCancelled(isCancelled);
                    process.WaitForExit();
                    try { input.GetAwaiter().GetResult(); }
                    catch (IOException) when (process.ExitCode == 0) { /* 探测器读够头部后可能提前关闭管道。 */ }
                    string output = stdout.GetAwaiter().GetResult();
                    string error = stderr.GetAwaiter().GetResult();
                    if (process.ExitCode != 0)
                        log?.Invoke("警告：ffprobe 未能读取时间码：" + localPath + (string.IsNullOrWhiteSpace(error) ? string.Empty : "；" + error.Trim()));
                    if (string.IsNullOrWhiteSpace(output)) return string.Empty;
                    using JsonDocument document = JsonDocument.Parse(output);
                    JsonElement streams = ResolveJson.Get(document.RootElement, "streams");
                    if (streams.ValueKind == JsonValueKind.Array)
                        foreach (JsonElement stream in streams.EnumerateArray())
                        {
                            string tc = ResolveJson.Text(ResolveJson.Get(ResolveJson.Get(stream, "tags"), "timecode"));
                            if (!string.IsNullOrEmpty(tc)) return tc;
                        }
                    return ResolveJson.Text(ResolveJson.Get(ResolveJson.Get(ResolveJson.Get(document.RootElement, "format"), "tags"), "timecode"));
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(true); process.WaitForExit(); }
                        catch (InvalidOperationException) { }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (System.ComponentModel.Win32Exception exception)
            {
                unavailable = true;
                log?.Invoke("警告：ffprobe 无法启动，素材时间码留空：" + exception.Message);
                return string.Empty;
            }
            catch (Exception exception) when (exception is JsonException || exception is IOException || exception is InvalidOperationException)
            {
                log?.Invoke("警告：素材时间码读取失败：" + localPath + "；" + exception.Message);
                return string.Empty;
            }
        }

        private static async Task FeedProbeAsync(Stream source, Stream input)
        {
            using (input) await source.CopyToAsync(input).ConfigureAwait(false);
        }

        private static string DecodeUrl(string url)
        {
            foreach (string prefix in new[] { "file://localhost/", "file:///", "file://" })
                if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { url = url.Substring(prefix.Length); break; }
            url = Uri.UnescapeDataString(url);
            if (url.Length > 2 && url.Substring(1, 2) == ":/") url = url.Replace('/', '\\');
            return url;
        }

        private static string EncodeUrl(string path)
        {
            return "file://localhost/" + string.Join("/", path.Replace('\\', '/').Split('/')
                .Select(part => Uri.EscapeDataString(part).Replace("%20", " ")));
        }

        private static string FrameToTimecode(long frame)
        {
            frame = Math.Max(0, frame);
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}:{3:00}",
                frame / (60 * 3600), frame / (60 * 60) % 60, frame / 60 % 60, frame % 60);
        }
    }
}
