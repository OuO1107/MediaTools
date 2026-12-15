using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using MediaTools.Core;

namespace MediaTools.Modules.Resolve
{
    public sealed class ResolveTimelineConverter
    {
        private static readonly string[] MediaPathKeys = {
            "path", "file_path", "filepath", "source_path", "src_path", "local_path", "resource_path",
            "material_path", "origin_path", "import_path", "video_path", "audio_path", "music_path", "url"
        };
        private static readonly string[] NameKeys = { "name", "file_name", "filename", "display_name", "material_name", "text" };
        private static readonly string[] TextKeys = { "content", "text", "words", "caption", "recognize_text", "plain_text", "original_text" };
        private static readonly HashSet<string> MediaExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".3gp", ".avi", ".m2ts", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg", ".mpg", ".mts", ".mxf", ".webm", ".wmv",
            ".aac", ".aif", ".aiff", ".flac", ".m4a", ".mp3", ".ogg", ".wav", ".wma"
        };

        internal static bool HasMediaExtension(string path) => MediaExtensions.Contains(Path.GetExtension(path));

        public ResolveTimelineExportResult Export(string draftJson, string outputXml, string reportPath,
            ResolveTimelineOptions options = null, Func<bool> isCancelled = null) =>
            ExportCore(draftJson, outputXml, reportPath, options, isCancelled, new ResolveMediaProbe(null), null, null);

        internal ResolveTimelineExportResult ExportCore(string draftJson, string outputXml, string reportPath,
            ResolveTimelineOptions options, Func<bool> isCancelled, ResolveMediaProbe probe, string originalDraft, string publishedXml)
        {
            ResolveJson.CheckCancelled(isCancelled);
            string draftPath = ResolveJson.FindDraft(draftJson);
            outputXml = string.IsNullOrEmpty(outputXml)
                ? Path.Combine(Path.GetDirectoryName(draftPath), new DirectoryInfo(Path.GetDirectoryName(draftPath)).Name + "_resolve.xml")
                : Path.GetFullPath(outputXml);
            reportPath = string.IsNullOrEmpty(reportPath) ? Path.ChangeExtension(outputXml, ".report.txt") : Path.GetFullPath(reportPath);
            ResolveJson.CheckOutput(outputXml, ".xml");
            ResolveJson.CheckOutput(reportPath, ".report.txt");
            options ??= new ResolveTimelineOptions();
            ValidateOptions(options);
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(draftPath, Encoding.UTF8),
                new JsonDocumentOptions { MaxDepth = 1024 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("draft_content.json 不是 JSON 对象。");
            if (AppPaths.IsTestIsolationEnabled)
                CheckMediaReferences(document.RootElement, Path.GetDirectoryName(draftPath), isCancelled);
            Timeline timeline = BuildTimeline(document.RootElement, originalDraft ?? draftPath, options, probe, isCancelled);
            XDocument xml = BuildXml(timeline, isCancelled);
            Directory.CreateDirectory(Path.GetDirectoryName(outputXml));
            SaveXml(xml, outputXml);
            ResolveJson.CheckCancelled(isCancelled);
            WriteReport(timeline, publishedXml ?? outputXml, reportPath);
            return new ResolveTimelineExportResult {
                XmlPath = outputXml, ReportPath = reportPath,
                VideoClips = timeline.Clips.Count(clip => clip.Kind == "video"),
                AudioClips = timeline.Clips.Count(clip => clip.Kind == "audio"),
                Markers = timeline.Markers.Count, Warnings = timeline.Warnings.Count,
                Width = timeline.Width, Height = timeline.Height, Fps = timeline.Fps
            };
        }

        private static void ValidateOptions(ResolveTimelineOptions options)
        {
            if (options.Fps.HasValue && (!double.IsFinite(options.Fps.Value) || options.Fps.Value <= 0))
                throw new ArgumentOutOfRangeException(nameof(options), "帧率必须是正数。");
            if (options.Width.HasValue && options.Width.Value <= 0 || options.Height.HasValue && options.Height.Value <= 0)
                throw new ArgumentOutOfRangeException(nameof(options), "时间线宽高必须是正整数。");
        }

        private static Timeline BuildTimeline(JsonElement draft, string draftPath, ResolveTimelineOptions options, ResolveMediaProbe probe, Func<bool> isCancelled)
        {
            string draftDirectory = Path.GetDirectoryName(draftPath);
            Dictionary<string, Material> materials = ScanMaterials(draft, draftDirectory, isCancelled);
            var resolution = MediaTools.Services.Resolve.Stage4Timeline.ResolveResolution(draft, draftPath);
            var timeline = new Timeline {
                DraftName = ResolveJson.FirstValue(draft, "draft_name", "name"), DraftPath = draftPath,
                Width = options.Width ?? resolution?.Width ?? 1920, Height = options.Height ?? resolution?.Height ?? 1080,
                Fps = options.Fps ?? ResolveJson.ProjectFps(draft)
            };
            if (string.IsNullOrEmpty(timeline.DraftName)) timeline.DraftName = new DirectoryInfo(draftDirectory).Name;
            JsonElement tracks = ResolveJson.Get(draft, "tracks");
            if (tracks.ValueKind != JsonValueKind.Array) throw new InvalidDataException("草稿缺少顶层 tracks 列表。");
            int trackIndex = 0, disabled = 0, damaged = 0;
            var warnedMedia = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string unsupportedCompound = null;
            foreach (JsonElement track in tracks.EnumerateArray())
            {
                trackIndex++;
                ResolveJson.CheckCancelled(isCancelled);
                if (track.ValueKind != JsonValueKind.Object) { damaged++; continue; }
                if (!ResolveJson.Enabled(track)) { disabled++; continue; }
                string trackName = ResolveJson.FirstValue(track, "name", "id");
                if (string.IsNullOrEmpty(trackName)) trackName = "Track " + trackIndex;
                JsonElement segments = ResolveJson.Get(track, "segments");
                if (segments.ValueKind != JsonValueKind.Array)
                {
                    if (!MediaTools.Services.Resolve.Stage4Timeline.IsEmptyTrack(track)) damaged++;
                    continue;
                }
                int segmentIndex = 0;
                foreach (JsonElement segment in segments.EnumerateArray())
                {
                    segmentIndex++;
                    ResolveJson.CheckCancelled(isCancelled);
                    if (segment.ValueKind != JsonValueKind.Object) { damaged++; continue; }
                    if (!ResolveJson.Enabled(segment)) { disabled++; continue; }
                    string materialId = MaterialReference(segment);
                    JsonElement refs = ResolveJson.Get(segment, "extra_material_refs");
                    if (materialId == null)
                    {
                        if (refs.ValueKind == JsonValueKind.Array)
                            materialId = refs.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                                .Select(value => value.GetString().Trim()).FirstOrDefault(value => materials.TryGetValue(value, out var candidate) && candidate.Kind is "video" or "audio");
                    }
                    materials.TryGetValue(materialId ?? string.Empty, out Material material);
                    string rawType = ResolveJson.FirstValue(track, "type", "track_type");
                    string kind = Classify(rawType, default);
                    if (kind == "other" && material != null) kind = material.Kind;
                    if (kind == "audio" && !options.IncludeAudioTracks) continue;
                    (long Start, long Duration) target = ResolveJson.Range(segment, "target_timerange");
                    (long Start, long Duration) source = ResolveJson.Range(segment, "source_timerange");
                    string segmentId = ResolveJson.FirstValue(segment, "id");
                    if (string.IsNullOrEmpty(segmentId)) segmentId = "t" + trackIndex + "s" + segmentIndex;
                    long targetEnd = checked(target.Start + target.Duration);
                    if (target.Start < 0 && targetEnd > 0)
                    {
                        timeline.Warn("已裁掉序列起点之前的内容。", trackName, segmentId);
                        source.Start = checked(source.Start - target.Start);
                        if (source.Duration > 0) source.Duration = Math.Max(0, checked(source.Duration + target.Start));
                        target = (0, targetEnd);
                    }
                    if (targetEnd <= 0 || target.Duration <= 0 || timeline.Rate.Frames(targetEnd) <= timeline.Rate.Frames(target.Start))
                    {
                        damaged++;
                        timeline.Warn("跳过无有效时长或不足一个可用帧的片段。", trackName, segmentId);
                        continue;
                    }
                    string name = material == null ? ResolveJson.FirstValue(segment, "name") : material.Name;
                    if (string.IsNullOrEmpty(name)) name = segmentId;
                    string path = material == null ? ResolveJson.NormalizePath(FindMediaPath(segment), draftDirectory) : material.Path;
                    var clip = new Clip {
                        ClipId = segmentId, Kind = kind, TrackIndex = trackIndex, TrackName = trackName,
                        Name = name, Path = path, TargetStart = target.Start,
                        TargetDuration = target.Duration, SourceStart = source.Start, SourceDuration = source.Duration,
                        Material = material
                    };
                    if (kind == "video" || kind == "audio")
                    {
                        bool audible = ResolveJson.Audible(track) && ResolveJson.Audible(segment)
                            && (material == null || ResolveJson.Audible(material.Raw));
                        if (kind == "audio" && !audible) { disabled++; continue; }
                        bool compound = ResolveJson.IsCompound(segment) || material != null &&
                            (ResolveJson.IsCompound(material.Raw) || ResolveJson.EffectLabel(material.Section) == "复合片段");
                        if (refs.ValueKind == JsonValueKind.Array && !compound)
                            compound = refs.EnumerateArray().Any(reference => reference.ValueKind == JsonValueKind.String
                                && materials.TryGetValue(reference.GetString(), out Material extra)
                                && ResolveJson.EffectLabel(extra.Section) == "复合片段");
                        if (compound)
                        {
                            string detail = "无法等效还原复合片段内部的轨道和效果。" + (string.IsNullOrEmpty(path)
                                ? "缺少独立媒体，请单独转换子草稿。" : "仅引用关联媒体，请核对剪辑。");
                            unsupportedCompound ??= $"{trackName} / {segmentId} · {detail}";
                            timeline.Warn(detail, trackName, segmentId);
                            if (options.IncludeMarkers) timeline.Markers.Add(new Marker {
                                Name = "未还原：复合片段", Start = target.Start, Duration = target.Duration,
                                Comment = $"{detail} | track={trackName} | segment={segmentId}" });
                            if (string.IsNullOrEmpty(path)) continue;
                        }
                        if (string.IsNullOrEmpty(path))
                        {
                            damaged++;
                            timeline.Warn("片段缺少可读媒体路径：" + name, trackName, segmentId);
                            if (options.IncludeMarkers && material != null)
                                timeline.Markers.Add(new Marker { Name = "缺少媒体路径", Start = target.Start,
                                    Duration = target.Duration, Comment = $"{trackName} / {segmentId} / {name}" });
                            continue;
                        }
                        clip.Media = probe.Get(path, isCancelled);
                        if (clip.Media.Warning.Length > 0 && warnedMedia.Add(path))
                            timeline.Warn(clip.Media.Warning + " | " + path, trackName, segmentId);
                        if (kind == "audio" && !clip.Media.HasAudio)
                        {
                            damaged++;
                            timeline.Warn("未确认音频流，已跳过独立音频：" + name, trackName, segmentId);
                            continue;
                        }
                        var losses = new HashSet<string>();
                        if (ResolveJson.Get(segment, "reverse").ValueKind == JsonValueKind.True
                            || ResolveJson.Get(segment, "is_reverse").ValueKind == JsonValueKind.True) losses.Add("倒放");
                        if (source.Duration != 0 && Math.Abs((double)source.Duration - target.Duration) > Math.Round(1000000 / timeline.Fps)
                            || ResolveJson.Number(ResolveJson.Get(segment, "speed")) is double speed && Math.Abs(speed - 1) > .0001)
                            losses.Add("变速");
                        if (refs.ValueKind == JsonValueKind.Array)
                            foreach (JsonElement reference in refs.EnumerateArray())
                                if (reference.ValueKind == JsonValueKind.String && materials.TryGetValue(reference.GetString(), out Material extra))
                                {
                                    string label = ResolveJson.EffectLabel(extra.Section);
                                    if (label == "变速" && ResolveJson.Number(ResolveJson.Get(extra.Raw, "speed")) == 1
                                        && !ResolveJson.Truthy(ResolveJson.Get(extra.Raw, "curve_speed"))) continue;
                                    if (label.Length > 0 && label != "复合片段") losses.Add(label);
                                }
                        foreach (string label in losses)
                        {
                            timeline.Warn("未还原剪映" + label, trackName, segmentId);
                            if (options.IncludeMarkers) timeline.Markers.Add(new Marker {
                                Name = "未还原：" + label, Start = target.Start, Duration = target.Duration,
                                Comment = $"{label} | track={trackName} | segment={segmentId}" });
                        }
                        timeline.Clips.Add(clip);
                        if (options.IncludeVideoAudio && kind == "video" && audible && clip.Media.HasAudio)
                            timeline.Clips.Add(new Clip {
                                ClipId = segmentId + "_audio", Kind = "audio", TrackIndex = 10000 + trackIndex,
                                TrackName = "Audio from " + trackName, Name = name + " audio",
                                Path = path, TargetStart = target.Start, TargetDuration = target.Duration,
                                SourceStart = source.Start, SourceDuration = source.Duration, Material = material, Media = clip.Media
                            });
                    }
                    else
                    {
                        string markerName = kind switch { "text" => "Jianying text", "sticker" => "Jianying sticker", "effect" => "Jianying effect", _ => "Unsupported " + kind };
                        timeline.Warn("Unsupported Jianying item preserved as marker: " + markerName, trackName, segmentId);
                        if (options.IncludeMarkers)
                        {
                            string text = ExtractText(segment, material);
                            timeline.Markers.Add(new Marker {
                                Name = markerName, Start = target.Start, Duration = target.Duration,
                                Comment = ResolveJson.Limit(string.IsNullOrEmpty(text) ? name : text, 500)
                            });
                        }
                    }
                }
            }
            if (timeline.Clips.Count == 0 && timeline.Markers.Count == 0 && unsupportedCompound != null)
                throw new InvalidDataException(unsupportedCompound + " 没有可导出内容。");
            if (timeline.Clips.Count == 0 && timeline.Markers.Count == 0)
                throw new InvalidDataException(damaged > 0 ? "草稿轨道或片段损坏，没有可导出内容。"
                    : disabled > 0 ? "草稿中的片段已全部禁用或静音，没有可导出内容。"
                    : "空时间线：没有可导出的片段或标记。");
            if (damaged > 0) timeline.Warn($"已跳过 {damaged} 个无效轨道或片段。", "", "");
            return timeline;
        }

        private static Dictionary<string, Material> ScanMaterials(JsonElement draft, string draftDirectory, Func<bool> isCancelled)
        {
            var materials = new Dictionary<string, Material>(StringComparer.Ordinal);
            JsonElement root = ResolveJson.Get(draft, "materials");
            if (root.ValueKind != JsonValueKind.Object) return materials;
            foreach (JsonProperty section in root.EnumerateObject())
            {
                foreach (JsonElement item in ResolveJson.Items(section.Value))
                {
                    ResolveJson.CheckCancelled(isCancelled);
                    string materialId = ResolveJson.FirstValue(item, "id", "material_id").Trim();
                    if (string.IsNullOrEmpty(materialId)) continue;
                    string name = ResolveJson.FirstString(item, NameKeys);
                    if (name != null) name = ResolveJson.Limit(StripJsonText(name), 120);
                    else
                    {
                        string media = FindMediaPath(item);
                        if (!string.IsNullOrEmpty(media)) name = media.Replace('\\', '/').Split('/').LastOrDefault();
                    }
                    if (string.IsNullOrEmpty(name)) name = materialId;
                    long? duration = null;
                    foreach (string key in new[] { "duration", "duration_us", "total_duration", "source_duration" })
                    {
                        long candidate = ResolveJson.Time(ResolveJson.Get(item, key));
                        if (candidate > 0) { duration = candidate; break; }
                    }
                    materials[materialId] = new Material {
                        Kind = Classify(section.Name, item), Section = section.Name, Name = name,
                        Path = ResolveJson.NormalizePath(FindMediaPath(item), draftDirectory), Duration = duration, Raw = item
                    };
                }
            }
            return materials;
        }

        internal static string MaterialReference(JsonElement segment) => ResolveJson.FirstString(segment,
            new[] { "material_id", "materialID", "materialId", "ref_id", "resource_id", "video_id", "audio_id" });

        internal static string Classify(string section, JsonElement item)
        {
            string joined = (section + " " + ResolveJson.Text(ResolveJson.Get(item, "type"))).ToLowerInvariant();
            if (joined.Contains("video")) return "video";
            if (joined.Contains("audio") || joined.Contains("music") || joined.Contains("sound")) return "audio";
            if (joined.Contains("text") || joined.Contains("caption") || joined.Contains("subtitle")) return "text";
            if (joined.Contains("sticker")) return "sticker";
            if (joined.Contains("effect") || joined.Contains("filter") || joined.Contains("transition")) return "effect";
            return "other";
        }

        // 同一素材可能同时有本地路径、备用地址和嵌套引用，不能只检查最终选中的第一个。
        private static void CheckMediaReferences(JsonElement element, string draftDirectory, Func<bool> isCancelled)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in element.EnumerateArray()) CheckMediaReferences(item, draftDirectory, isCancelled);
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                ResolveJson.CheckCancelled(isCancelled);
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String && Array.IndexOf(MediaPathKeys, property.Name) >= 0)
                        ResolveJson.NormalizePath(property.Value.GetString(), draftDirectory);
                    else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        CheckMediaReferences(property.Value, draftDirectory, isCancelled);
                }
            }
        }

        internal static string FindMediaPath(JsonElement element)
        {
            foreach (string key in MediaPathKeys)
            {
                JsonElement value = ResolveJson.Get(element, key);
                if (value.ValueKind != JsonValueKind.String) continue;
                string path = value.GetString().Trim();
                if (path.StartsWith("file://", StringComparison.Ordinal) || path.StartsWith("http://", StringComparison.Ordinal)
                    || path.StartsWith("https://", StringComparison.Ordinal) || path.Contains('\\') || path.Contains('/')
                    || Regex.IsMatch(path, @"[A-Za-z]:[\\/]")) return value.GetString();
                if (HasMediaExtension(path.Replace('\\', '/'))) return value.GetString();
            }
            if (element.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Name is "cover_path" or "thumbnail" or "preview_path" or "icon_path") continue;
                    if (property.Value.ValueKind != JsonValueKind.Object) continue;
                    string nested = FindMediaPath(property.Value);
                    if (!string.IsNullOrEmpty(nested)) return nested;
                }
            return null;
        }

        private static string StripJsonText(string value)
        {
            value = value.Trim();
            if (!value.StartsWith('{') && !value.StartsWith('[')) return value;
            try
            {
                using JsonDocument document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 1024 });
                var collected = new List<string>();
                CollectText(document.RootElement, collected);
                string text = string.Join(" ", collected).Trim();
                return text.Length == 0 ? value : text;
            }
            catch (JsonException) { return value; }
        }

        private static void CollectText(JsonElement element, List<string> collected)
        {
            if (element.ValueKind == JsonValueKind.Object)
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (Array.IndexOf(TextKeys, property.Name) >= 0 && property.Value.ValueKind == JsonValueKind.String)
                    {
                        string text = property.Value.GetString().Trim();
                        if (text.Length > 0) collected.Add(text);
                    }
                    else CollectText(property.Value, collected);
                }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in element.EnumerateArray()) CollectText(item, collected);
        }

        private static string ExtractText(JsonElement segment, Material material)
        {
            var texts = new List<string>();
            foreach (JsonElement element in new[] { segment, material == null ? default : material.Raw })
                foreach (string key in TextKeys)
                {
                    JsonElement value = ResolveJson.Get(element, key);
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        string text = StripJsonText(value.GetString());
                        if (text.Length > 0) texts.Add(text);
                    }
                    else if (value.ValueKind is JsonValueKind.Array or JsonValueKind.Object) CollectText(value, texts);
                }
            return string.Join(" ", texts).Trim();
        }

        internal static (int Width, int Height)? LegacyResolution(JsonElement draft)
        {
            long width = ResolveJson.Integer(ResolveJson.Get(draft, "width"));
            long height = ResolveJson.Integer(ResolveJson.Get(draft, "height"));
            if (width >= 100 && height >= 100) return (checked((int)width), checked((int)height));
            var candidates = new List<(int Width, int Height)>();
            foreach (string key in new[] { "canvas_config", "canvas", "config", "project_settings", "sequence", "timeline", "video_settings", "draft_canvas", "resolution" })
                CollectResolutions(ResolveJson.Get(draft, key), candidates);
            if (candidates.Count == 0) return null;
            (int Width, int Height) biggest = candidates.OrderByDescending(pair => (long)pair.Width * pair.Height)
                .ThenByDescending(pair => pair.Width).First();
            return biggest;
        }

        private static void CollectResolutions(JsonElement element, List<(int Width, int Height)> candidates)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                long width = 0, height = 0;
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Name.Equals("width", StringComparison.OrdinalIgnoreCase)) width = ResolveJson.Integer(property.Value);
                    if (property.Name.Equals("height", StringComparison.OrdinalIgnoreCase)) height = ResolveJson.Integer(property.Value);
                }
                if (width >= 100 && height >= 100) candidates.Add((checked((int)width), checked((int)height)));
                foreach (JsonProperty property in element.EnumerateObject()) CollectResolutions(property.Value, candidates);
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in element.EnumerateArray()) CollectResolutions(item, candidates);
        }

        private static XDocument BuildXml(Timeline timeline, Func<bool> isCancelled)
        {
            var sequence = new XElement("sequence", new XAttribute("id", "sequence-1"), Text("name", timeline.DraftName));
            var rate = timeline.Rate;
            long duration = timeline.Clips.Select(clip => rate.Frames(checked(clip.TargetStart + clip.TargetDuration)))
                .Concat(timeline.Markers.Select(marker => rate.Frames(checked(marker.Start + marker.Duration)))).Max();
            sequence.Add(Text("duration", duration), Rate(rate));
            sequence.Add(new XElement("timecode", Rate(rate), Text("string", "00:00:00:00"), Text("frame", 0), Text("displayformat", "NDF")));
            foreach (Marker marker in timeline.Markers.OrderBy(item => item.Start))
            {
                long start = rate.Frames(marker.Start);
                sequence.Add(new XElement("marker", Text("name", marker.Name), Text("comment", marker.Comment),
                    Text("in", start), Text("out", rate.Frames(checked(marker.Start + marker.Duration)))));
            }
            var video = new XElement("video", new XElement("format", VideoSample(timeline, rate)));
            var audio = new XElement("audio", Text("numOutputChannels", 2), new XElement("format", AudioSample()));
            sequence.Add(new XElement("media", video, audio));
            var fileIds = timeline.Clips.Select(clip => clip.Key).Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal)
                .Select((key, index) => (Key: key, Id: "file-" + (index + 1))).ToDictionary(item => item.Key, item => item.Id, StringComparer.Ordinal);
            var emitted = new Dictionary<string, long>(StringComparer.Ordinal);
            int clipNumber = 0;
            foreach (string kind in new[] { "video", "audio" })
                foreach (IGrouping<int, Clip> group in timeline.Clips.Where(clip => clip.Kind == kind).GroupBy(clip => clip.TrackIndex).OrderBy(group => group.Key))
                {
                    var track = new XElement("track");
                    (kind == "video" ? video : audio).Add(track);
                    if (kind == "audio") track.Add(Text("enabled", "TRUE"), Text("locked", "FALSE"));
                    foreach (Clip clip in group.OrderBy(item => item.TargetStart).ThenBy(item => item.ClipId, StringComparer.Ordinal))
                    {
                        ResolveJson.CheckCancelled(isCancelled);
                        // 序列按绝对边界量化。片段入出点和时长使用源文件帧数，不能混用序列帧。
                        long start = rate.Frames(clip.TargetStart);
                        long end = rate.Frames(checked(clip.TargetStart + clip.TargetDuration));
                        ResolveFrameRate sourceRate = clip.Media.Rate ?? rate;
                        var (sourceIn, sourceOut, fileFrames) = SourceRange(clip, timeline, sourceRate, end - start);
                        var clipItem = new XElement("clipitem", new XAttribute("id", "clipitem-" + ++clipNumber),
                            Text("name", clip.Name), Text("enabled", "TRUE"), Text("duration", fileFrames),
                            Rate(sourceRate), Text("start", start), Text("end", end), Text("in", sourceIn), Text("out", sourceOut));
                        string fileId = fileIds[clip.Key];
                        var file = new XElement("file", new XAttribute("id", fileId));
                        if (emitted.TryAdd(fileId, fileFrames)) AddFileDefinition(file, clip, timeline, sourceRate, fileFrames);
                        else if (emitted[fileId] != fileFrames)
                            throw new InvalidDataException($"轨道 {clip.TrackName} 的片段 {clip.ClipId} 同一素材时长声明不一致，未发布。");
                        clipItem.Add(file, new XElement("sourcetrack", Text("mediatype", kind), Text("trackindex", 1)));
                        track.Add(clipItem);
                    }
                }
            return new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement("xmeml", new XAttribute("version", "5"), sequence));
        }

        private static (long In, long Out, long FileFrames) SourceRange(Clip clip, Timeline timeline,
            ResolveFrameRate rate, long targetFrames)
        {
            var media = clip.Media;
            string location = $"轨道 {clip.TrackName} 的片段 {clip.ClipId}（{clip.Name}）";
            // 优先使用实测帧数。无帧数时只允许使用流或草稿中明确声明的时长，不能用出点反推素材长度。
            long? duration = media.VideoDuration ?? media.AudioDuration ?? clip.Material?.Duration;
            long fileFrames = media.Frames ?? (duration.HasValue ? rate.Frames(duration.Value) : 0);
            if (fileFrames <= 0) throw new InvalidDataException($"{location} 无法确定素材时长，不能核验源出点。");
            long limit = clip.Kind == "audio" && media.AudioDuration is long audioUs
                ? Math.Min(fileFrames, rate.Frames(audioUs)) : fileFrames;
            long sourceIn = rate.Frames(clip.SourceStart);
            long absoluteEnd = rate.Frames(checked(clip.SourceStart + clip.TargetDuration));
            long sourceOut = rate == timeline.Rate ? checked(sourceIn + targetFrames) : Math.Max(sourceIn + 1, absoluteEnd);
            long requestedEnd = clip.SourceDuration > 0 ? rate.Frames(checked(clip.SourceStart + clip.SourceDuration)) : absoluteEnd;

            // 切点落在不同帧相位时，序列跨度可能比源绝对边界多量化一帧。
            // 仅允许在原入点相邻的下边界取整，保持目标帧数、绝对末帧和音画关系。
            if (limit == fileFrames && sourceOut == limit + 1 && absoluteEnd == limit && requestedEnd == limit && rate == timeline.Rate
                && sourceIn > 0 && rate.FramesFloor(clip.SourceStart) == sourceIn - 1)
            {
                sourceIn--;
                sourceOut--;
                timeline.Warn("源末帧边界舍入：源入点向下取整一帧，保留完整目标时长。", clip.TrackName, clip.ClipId);
            }
            if (sourceIn < 0 || sourceIn >= limit || requestedEnd > limit || sourceOut > limit)
                throw new InvalidDataException($"{location} 源区间越界：需要 [{sourceIn}, {Math.Max(requestedEnd, sourceOut)})，"
                    + $"{(clip.Kind == "audio" ? "音频" : "视频")}素材仅 {limit} 帧。无法保留完整目标段，未发布。");
            return (sourceIn, sourceOut, fileFrames);
        }

        private static void AddFileDefinition(XElement file, Clip clip, Timeline timeline, ResolveFrameRate rate, long fileFrames)
        {
            var info = clip.Media;
            file.Add(Text("name", clip.Name), Text("pathurl", FileUrl(clip.Path)));
            file.Add(Rate(rate), Text("duration", fileFrames));
            if (info.Timecode is long frame)
                file.Add(new XElement("timecode", Rate(rate), Text("string", rate.FormatTimecode(frame, info.SourceDf)),
                    Text("frame", frame), Text("displayformat", info.SourceDf ? "DF" : "NDF")));
            var media = new XElement("media");
            file.Add(media);
            if (clip.Kind == "video" || info.Rate.HasValue) media.Add(new XElement("video", VideoSample(timeline, rate)));
            if (info.HasAudio) media.Add(new XElement("audio", Text("channelcount", info.Channels > 0 ? info.Channels : 2),
                AudioSample(info.SampleRate)));
        }

        private static XElement VideoSample(Timeline timeline, ResolveFrameRate rate)
        {
            return new XElement("samplecharacteristics", Rate(rate), Text("width", timeline.Width), Text("height", timeline.Height),
                Text("anamorphic", "FALSE"), Text("pixelaspectratio", "square"), Text("fielddominance", "none"));
        }

        private static XElement AudioSample(int sampleRate = 48000)
        {
            return new XElement("samplecharacteristics", Text("depth", 16), Text("samplerate", sampleRate > 0 ? sampleRate : 48000));
        }

        internal static XElement Text(string tag, object value)
        {
            string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            return new XElement(tag, Regex.Replace(text, @"[\x00-\x08\x0B\x0C\x0E-\x1F]", string.Empty));
        }

        private static XElement Rate(ResolveFrameRate rate) => new XElement("rate",
            Text("timebase", rate.Timebase), Text("ntsc", rate.Ntsc ? "TRUE" : "FALSE"));

        private static string FileUrl(string path)
        {
            if (path.StartsWith("http://", StringComparison.Ordinal) || path.StartsWith("https://", StringComparison.Ordinal)) return path;
            string normalized = path.Replace('\\', '/');
            string quoted = string.Join("/", normalized.Split('/').Select(part => Uri.EscapeDataString(part).Replace("%3A", ":")));
            return normalized.StartsWith("//", StringComparison.Ordinal) ? "file://localhost" + quoted : "file://localhost/" + quoted;
        }

        internal static void SaveXml(XDocument document, string output)
        {
            ResolveJson.CheckOutput(output, ".xml");
            using XmlWriter writer = XmlWriter.Create(output, new XmlWriterSettings {
                Encoding = new UTF8Encoding(false), Indent = true, IndentChars = "  ", NewLineChars = "\n", NewLineHandling = NewLineHandling.Entitize
            });
            document.Save(writer);
        }

        private static void WriteReport(Timeline timeline, string xmlPath, string reportPath)
        {
            var lines = new List<string> {
                "Jianying to Resolve conversion report", new string('=', 40),
                "Draft: " + timeline.DraftName, "Draft JSON: " + timeline.DraftPath, "XML: " + xmlPath,
                "Timeline: " + timeline.Width + "x" + timeline.Height + " @ " + timeline.Fps.ToString("G", CultureInfo.InvariantCulture) + " fps",
                "Video clips: " + timeline.Clips.Count(clip => clip.Kind == "video"),
                "Audio clips: " + timeline.Clips.Count(clip => clip.Kind == "audio"),
                "Markers: " + timeline.Markers.Count, "Warnings: " + timeline.Warnings.Count, string.Empty,
                "Notes:", "- DF 优先使用支持丢帧的各自帧率。NDF 补偿按同一绝对帧号重算显示时间码，不另加容器音频偏移。",
                "- Import the XML in DaVinci Resolve with File > Import Timeline > Import AAF/EDL/XML.",
                "- If Resolve asks to relink media, point it to the original素材 folders.",
                "- Jianying effects, transitions, stickers, masks, AI captions styling, and templates are not fully portable.", string.Empty
            };
            if (timeline.Warnings.Count > 0)
            {
                lines.Add("Warnings:");
                lines.AddRange(timeline.Warnings.Select(warning => "- " + warning));
            }
            ResolveJson.CheckOutput(reportPath, ".report.txt");
            File.WriteAllText(reportPath, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        }

        private sealed class Material
        {
            internal string Kind, Name, Path, Section;
            internal long? Duration;
            internal JsonElement Raw;
        }

        private sealed class Clip
        {
            internal string ClipId, Kind, TrackName, Name, Path;
            internal int TrackIndex;
            internal long TargetStart, TargetDuration, SourceStart, SourceDuration;
            internal Material Material;
            internal ResolveMediaInfo Media;
            internal string Key => Path;
        }

        private sealed class Marker
        {
            internal string Name, Comment;
            internal long Start, Duration;
        }

        private sealed class Timeline
        {
            internal readonly List<Clip> Clips = new List<Clip>();
            internal readonly List<Marker> Markers = new List<Marker>();
            internal readonly List<string> Warnings = new List<string>();
            internal string DraftName, DraftPath;
            internal int Width, Height;
            internal double Fps;
            internal ResolveFrameRate Rate => ResolveFrameRate.FromFps(Fps);

            internal void Warn(string message, string track, string segmentId)
            {
                Warnings.Add(message + (string.IsNullOrEmpty(track) ? string.Empty : " | track=" + track)
                    + (string.IsNullOrEmpty(segmentId) ? string.Empty : " | segment=" + segmentId));
            }
        }
    }
}
