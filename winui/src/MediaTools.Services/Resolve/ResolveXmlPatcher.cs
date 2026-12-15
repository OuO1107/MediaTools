using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        internal static ResolveXmlStatistics Patch(string inputXml, string outputXml,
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
            foreach (XElement timecode in document.Descendants("timecode"))
            {
                ResolveJson.CheckCancelled(isCancelled);
                var rate = new ResolveFrameRate((int)timecode.Element("rate").Element("timebase"),
                    (string)timecode.Element("rate").Element("ntsc") == "TRUE");
                bool displayDf = dropFrame && rate.DropCount > 0;
                timecode.SetElementValue("string", rate.FormatTimecode((long)timecode.Element("frame"), displayDf));
                timecode.SetElementValue("displayformat", displayDf ? "DF" : "NDF");
                if (timecode.Parent?.Name == "file") statistics.Timecodes++;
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
    }

    internal sealed record ResolveMediaInfo(ResolveFrameRate? Rate = null, bool HasAudio = false,
        int Channels = 0, int SampleRate = 0, long? Frames = null, long? Timecode = null,
        bool SourceDf = false, string Warning = "", long? VideoDuration = null, long? AudioDuration = null);

    // 每次转换独享，DF、补偿和纯视频三个输出共用同一份流信息。
    internal sealed class ResolveMediaProbe
    {
        private readonly Dictionary<string, ResolveMediaInfo> _cache = new(StringComparer.OrdinalIgnoreCase);
        private string _ffprobe;
        private readonly Action<string> _log;

        internal ResolveMediaProbe(string requested, Action<string> log = null)
        {
            _log = log;
            if (!AppPaths.IsTestIsolationEnabled) { _ffprobe = FindFfprobe(requested); return; }
            // 隔离时不采信草稿、请求或用户设置指定的可执行文件。
            ToolStatus probe = ToolLocator.LocateFfprobe(null, probeVersion: false);
            if (probe.Found && Path.IsPathFullyQualified(probe.Path) && !probe.Path.StartsWith(@"\\", StringComparison.Ordinal)
                && !Path.GetFullPath(probe.Path).StartsWith(AppPaths.TestRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                _ffprobe = probe.Path;
        }

        private static string FindFfprobe(string requested)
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

        internal ResolveMediaInfo Get(string path, Func<bool> isCancelled)
        {
            ResolveJson.CheckCancelled(isCancelled);
            if (_cache.TryGetValue(path, out var info)) return info;
            if (string.IsNullOrEmpty(_ffprobe)) info = new(Warning: "没有可用的本机 ffprobe");
            else
            {
                try { info = Probe(path, isCancelled); }
                catch (System.ComponentModel.Win32Exception error)
                {
                    _ffprobe = null;
                    info = new(Warning: "ffprobe 无法启动：" + error.Message);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or TimeoutException)
                {
                    info = new(Warning: "ffprobe 探测失败：" + error.Message);
                }
            }
            ResolveJson.CheckCancelled(isCancelled);
            if (info.Warning.Length > 0) _log?.Invoke("警告：" + info.Warning + " | " + path);
            return _cache[path] = info;
        }

        private ResolveMediaInfo Probe(string path, Func<bool> isCancelled)
        {
            bool isolated = AppPaths.IsTestIsolationEnabled;
            var start = new ProcessStartInfo(_ffprobe) {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = isolated, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            if (isolated)
            {
                // 只允许从管道回寻已检查的字节，不放行 file 或网络协议。
                start.ArgumentList.Add("-protocol_whitelist");
                start.ArgumentList.Add("cache,pipe");
                start.Environment.Remove("FFREPORT");
                foreach (string key in new[] { "TMP", "TEMP", "TMPDIR" }) start.Environment[key] = AppPaths.TestRoot;
            }
            foreach (string argument in new[] { "-v", "error", "-of", "json", "-show_entries",
                "stream=codec_type,codec_tag_string,r_frame_rate,avg_frame_rate,nb_frames,duration,start_time,channels,sample_rate:stream_tags=timecode:format_tags=timecode",
                isolated ? "cache:pipe:0" : path }) start.ArgumentList.Add(argument);
            using FileStream media = isolated ? File.OpenRead(ResolveJson.CheckMedia(path)) : null;
            using Process process = Process.Start(start);
            var clock = Stopwatch.StartNew();
            using var stop = new System.Threading.CancellationTokenSource();
            Task<string> stdout = Task.FromResult(string.Empty), stderr = stdout;
            Task input = Task.CompletedTask;
            try
            {
                stdout = process.StandardOutput.ReadToEndAsync(stop.Token);
                stderr = process.StandardError.ReadToEndAsync(stop.Token);
                if (isolated) input = FeedProbeAsync(media, process.StandardInput.BaseStream, stop.Token);
                // 连同管道排空一起限时，子进程继承句柄也不能无限阻塞转换。
                while (!process.HasExited || !stdout.IsCompleted || !stderr.IsCompleted || !input.IsCompleted)
                {
                    ResolveJson.CheckCancelled(isCancelled);
                    if (clock.Elapsed >= TimeSpan.FromSeconds(15)) throw new TimeoutException("单个素材探测超时（15 秒）。");
                    if (process.WaitForExit(50) && (!stdout.IsCompleted || !stderr.IsCompleted || !input.IsCompleted))
                        System.Threading.Thread.Sleep(10);
                }
                ResolveJson.CheckCancelled(isCancelled);
                if (process.ExitCode != 0) return new(Warning: "ffprobe 读取失败：" + ResolveJson.Limit(stderr.GetAwaiter().GetResult().Trim(), 500));
                try { input.GetAwaiter().GetResult(); }
                catch (IOException) { /* 探测器读够头部后可能提前关闭管道。 */ }
                using JsonDocument document = JsonDocument.Parse(stdout.GetAwaiter().GetResult());
                return ReadStreams(document.RootElement);
            }
            finally
            {
                stop.Cancel();
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); process.WaitForExit(2000); }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
                    { /* 进程可能已自行退出，保留原取消或超时结果。 */ }
                }
                if (!input.IsCompletedSuccessfully || !stdout.IsCompletedSuccessfully || !stderr.IsCompletedSuccessfully)
                    DrainPipesAsync(input, stdout, stderr).Wait(500);
            }
        }

        // 等待有上限，迟到的断管异常仍由该任务接收，不覆盖探测本身的失败或取消。
        private static async Task DrainPipesAsync(Task input, Task stdout, Task stderr)
        {
            try { await Task.WhenAll(input, stdout, stderr).ConfigureAwait(false); }
            catch (Exception) { /* 探测失败或主动结束进程后的管道收尾。 */ }
        }

        private static ResolveMediaInfo ReadStreams(JsonElement root)
        {
            static string Tag(JsonElement item) => ResolveJson.Text(ResolveJson.Get(ResolveJson.Get(item, "tags"), "timecode")).Trim();
            var streams = ResolveJson.Items(ResolveJson.Get(root, "streams")).ToArray();
            var video = streams.FirstOrDefault(item => ResolveJson.FirstValue(item, "codec_type") == "video");
            var audio = streams.FirstOrDefault(item => ResolveJson.FirstValue(item, "codec_type") == "audio");
            if (video.ValueKind == JsonValueKind.Undefined && audio.ValueKind == JsonValueKind.Undefined)
                return new(Warning: "ffprobe 未找到音视频流");
            ResolveFrameRate? rate = null;
            foreach (string field in new[] { "r_frame_rate", "avg_frame_rate" })
            {
                string[] parts = ResolveJson.FirstValue(video, field).Split('/');
                if (parts.Length == 2 && int.TryParse(parts[0], out int n) && int.TryParse(parts[1], out int d)
                    && d > 0 && (double)n / d is >= 1 and <= 1000)
                {
                    rate = ResolveFrameRate.FromFps((double)n / d);
                    break;
                }
            }
            string tc = Tag(video);
            if (tc.Length == 0) tc = streams.Select(Tag).FirstOrDefault(value => value.Length > 0) ?? Tag(ResolveJson.Get(root, "format"));
            long? frame = null;
            string warning = "";
            if (rate == null && video.ValueKind != JsonValueKind.Undefined) warning = "无法确定源帧率，按项目帧率换算，源时间码留空";
            else if (tc.Length > 0)
            {
                if (rate.HasValue && rate.Value.TryReadTimecode(tc, out long parsed)) frame = parsed;
                else warning = "无效源时间码，已留空：" + ResolveJson.Limit(tc, 80);
            }
            else if (streams.Any(item => ResolveJson.FirstValue(item, "codec_tag_string") == "tmcd"))
                warning = "素材含 tmcd 轨道，但未读到时间码，可能受探测寻址限制";
            if (ResolveJson.Number(ResolveJson.Get(video, "start_time")) is double videoStart
                && ResolveJson.Number(ResolveJson.Get(audio, "start_time")) is double audioStart
                && Math.Abs(audioStart - videoStart) >= .000001)
            {
                string offset = FormattableString.Invariant($"{(audioStart - videoStart) * 1000:+0.###;-0.###} ms");
                warning += (warning.Length == 0 ? "" : "。") + $"容器音频相对视频起始偏移 {offset}，无法确认剪映是否已补偿。"
                    + "保留草稿入点和切点，不额外平移音频，请在达芬奇中核对同步。";
            }
            // 音频 nb_frames 是压缩包数，换算源边界要用音频流时长。
            static long? DurationUs(JsonElement stream)
            {
                double? seconds = ResolveJson.Number(ResolveJson.Get(stream, "duration"));
                return seconds is > 0 and < 9e12 ? checked((long)Math.Round(seconds.Value * 1_000_000)) : null;
            }
            long frames = ResolveJson.Integer(ResolveJson.Get(video, "nb_frames"));
            return new(rate, audio.ValueKind != JsonValueKind.Undefined,
                (int)ResolveJson.Integer(ResolveJson.Get(audio, "channels")), (int)ResolveJson.Integer(ResolveJson.Get(audio, "sample_rate")),
                frames > 0 ? frames : null, frame, tc.Contains(';'), warning, DurationUs(video), DurationUs(audio));
        }

        private static async Task FeedProbeAsync(Stream source, Stream input, System.Threading.CancellationToken token)
        {
            using (input) await source.CopyToAsync(input, token).ConfigureAwait(false);
        }
    }
}
