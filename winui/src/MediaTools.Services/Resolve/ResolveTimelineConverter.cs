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
            ResolveTimelineOptions options = null, Func<bool> isCancelled = null)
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
            Timeline timeline = BuildTimeline(document.RootElement, draftPath, options, isCancelled);
            XDocument xml = BuildXml(timeline, isCancelled);
            Directory.CreateDirectory(Path.GetDirectoryName(outputXml));
            SaveXml(xml, outputXml);
            ResolveJson.CheckCancelled(isCancelled);
            WriteReport(timeline, outputXml, reportPath);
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

        private static Timeline BuildTimeline(JsonElement draft, string draftPath, ResolveTimelineOptions options, Func<bool> isCancelled)
        {
            string draftDirectory = Path.GetDirectoryName(draftPath);
            Dictionary<string, Material> materials = ScanMaterials(draft, draftDirectory, isCancelled);
            (int? Width, int? Height) resolution = Resolution(draft);
            double? detectedFps = FindNumber(draft, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "fps", "frame_rate", "framerate" });
            var timeline = new Timeline {
                DraftName = ResolveJson.FirstValue(draft, "draft_name", "name"), DraftPath = draftPath,
                Width = options.Width ?? resolution.Width ?? 1920, Height = options.Height ?? resolution.Height ?? 1080,
                Fps = options.Fps ?? (detectedFps >= 1 && detectedFps <= 240 ? detectedFps.Value : 30.0)
            };
            if (string.IsNullOrEmpty(timeline.DraftName)) timeline.DraftName = new DirectoryInfo(draftDirectory).Name;
            JsonElement tracks = ResolveJson.Get(draft, "tracks");
            if (tracks.ValueKind != JsonValueKind.Array) throw new InvalidDataException("草稿缺少顶层 tracks 列表。");
            int trackIndex = 0;
            foreach (JsonElement track in tracks.EnumerateArray())
            {
                trackIndex++;
                ResolveJson.CheckCancelled(isCancelled);
                if (track.ValueKind != JsonValueKind.Object) continue;
                string trackName = ResolveJson.FirstValue(track, "name", "id");
                if (string.IsNullOrEmpty(trackName)) trackName = "Track " + trackIndex;
                JsonElement segments = ResolveJson.Get(track, "segments");
                if (segments.ValueKind != JsonValueKind.Array) continue;
                int segmentIndex = 0;
                foreach (JsonElement segment in segments.EnumerateArray())
                {
                    segmentIndex++;
                    ResolveJson.CheckCancelled(isCancelled);
                    if (segment.ValueKind != JsonValueKind.Object || !ClipEnabled(segment)) continue;
                    string materialId = ResolveJson.FirstString(segment,
                        new[] { "material_id", "materialID", "materialId", "ref_id", "resource_id", "video_id", "audio_id" });
                    if (materialId == null)
                    {
                        JsonElement refs = ResolveJson.Get(segment, "extra_material_refs");
                        if (refs.ValueKind == JsonValueKind.Array)
                            materialId = refs.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                                .Select(value => value.GetString().Trim()).FirstOrDefault(value => value.Length > 0);
                    }
                    materials.TryGetValue(materialId ?? string.Empty, out Material material);
                    string rawType = ResolveJson.FirstValue(track, "type", "track_type");
                    string kind = Classify(rawType, default);
                    if (kind == "other" && material != null) kind = material.Kind;
                    (long Start, long Duration) target = ResolveJson.Range(segment, "target_timerange");
                    (long Start, long Duration) source = ResolveJson.Range(segment, "source_timerange");
                    string segmentId = ResolveJson.FirstValue(segment, "id");
                    if (target.Duration <= 0)
                    {
                        timeline.Warn("Skipped segment with empty target duration.", trackName,
                            string.IsNullOrEmpty(segmentId) ? segmentIndex.ToString(CultureInfo.InvariantCulture) : segmentId);
                        continue;
                    }
                    if (string.IsNullOrEmpty(segmentId)) segmentId = "t" + trackIndex + "s" + segmentIndex;
                    string name = material == null ? ResolveJson.FirstValue(segment, "name") : material.Name;
                    if (string.IsNullOrEmpty(name)) name = segmentId;
                    string path = material == null ? ResolveJson.NormalizePath(FindMediaPath(segment), draftDirectory) : material.Path;
                    var clip = new Clip {
                        ClipId = segmentId, Kind = kind, TrackIndex = trackIndex, TrackName = trackName,
                        MaterialId = materialId, Name = name, Path = path, TargetStart = target.Start,
                        TargetDuration = target.Duration, SourceStart = source.Start, SourceDuration = source.Duration,
                        Material = material
                    };
                    if (kind == "video" || kind == "audio")
                    {
                        if (string.IsNullOrEmpty(path)) timeline.Warn("Clip has no readable media path: " + name, trackName, segmentId);
                        if (source.Duration != 0 && Math.Abs((double)source.Duration - target.Duration) > Math.Round(1000000 / timeline.Fps))
                            timeline.Warn("Retimed clip converted without speed effect: " + name, trackName, segmentId);
                        timeline.Clips.Add(clip);
                        if (options.IncludeVideoAudio && kind == "video" && !string.IsNullOrEmpty(path) && AudioAudible(segment, material))
                            timeline.Clips.Add(new Clip {
                                ClipId = segmentId + "_audio", Kind = "audio", TrackIndex = 10000 + trackIndex,
                                TrackName = "Audio from " + trackName, MaterialId = materialId, Name = name + " audio",
                                Path = path, TargetStart = target.Start, TargetDuration = target.Duration,
                                SourceStart = source.Start, SourceDuration = source.Duration, Material = material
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
                        Kind = Classify(section.Name, item), Name = name,
                        Path = ResolveJson.NormalizePath(FindMediaPath(item), draftDirectory), Duration = duration, Raw = item
                    };
                }
            }
            return materials;
        }

        private static string Classify(string section, JsonElement item)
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

        private static string FindMediaPath(JsonElement element)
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

        private static bool ClipEnabled(JsonElement segment)
        {
            foreach (string key in new[] { "enable", "enabled", "visible", "is_visible" })
                if (ResolveJson.Get(segment, key).ValueKind == JsonValueKind.False) return false;
            foreach (string key in new[] { "mute", "muted", "is_mute", "is_muted" })
                if (ResolveJson.Get(segment, key).ValueKind == JsonValueKind.True) return false;
            return true;
        }

        private static bool AudioAudible(JsonElement segment, Material material)
        {
            if (!ClipEnabled(segment)) return false;
            foreach (JsonElement element in new[] { segment, material == null ? default : material.Raw })
            {
                foreach (string key in new[] { "volume", "audio_volume", "sound_volume" })
                {
                    double? volume = ResolveJson.Number(ResolveJson.Get(element, key));
                    if (volume.HasValue) return volume.Value > 0.0001;
                }
                foreach (string key in new[] { "mute", "muted", "is_mute", "is_muted" })
                    if (ResolveJson.Get(element, key).ValueKind == JsonValueKind.True) return false;
            }
            return true;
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

        private static double? FindNumber(JsonElement element, HashSet<string> keys)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in element.EnumerateObject())
                    if (keys.Contains(property.Name))
                    {
                        double? number = ResolveJson.Number(property.Value);
                        if (number.HasValue) return number;
                    }
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    double? found = FindNumber(property.Value, keys);
                    if (found.HasValue) return found;
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in element.EnumerateArray())
                {
                    double? found = FindNumber(item, keys);
                    if (found.HasValue) return found;
                }
            return null;
        }

        private static (int? Width, int? Height) Resolution(JsonElement draft)
        {
            long width = ResolveJson.Integer(ResolveJson.Get(draft, "width"));
            long height = ResolveJson.Integer(ResolveJson.Get(draft, "height"));
            if (width >= 100 && height >= 100) return (checked((int)width), checked((int)height));
            var candidates = new List<(int Width, int Height)>();
            foreach (string key in new[] { "canvas_config", "canvas", "config", "project_settings", "sequence", "timeline", "video_settings", "draft_canvas", "resolution" })
                CollectResolutions(ResolveJson.Get(draft, key), candidates);
            if (candidates.Count == 0) return (null, null);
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
            var sequence = new XElement("sequence", new XAttribute("id", SanitizeId(timeline.DraftName, "sequence")), Text("name", timeline.DraftName));
            long duration = timeline.Clips.Select(clip => Frames(checked(clip.TargetStart + clip.TargetDuration), timeline.Fps))
                .Concat(timeline.Markers.Select(marker => Frames(checked(marker.Start + marker.Duration), timeline.Fps)))
                .DefaultIfEmpty(1).Max();
            sequence.Add(Text("duration", Math.Max(1, duration)), Rate(timeline.Fps));
            sequence.Add(new XElement("timecode", Rate(timeline.Fps), Text("string", "00:00:00:00"), Text("frame", 0), Text("displayformat", "NDF")));
            foreach (Marker marker in timeline.Markers.OrderBy(item => item.Start))
            {
                long start = Frames(marker.Start, timeline.Fps);
                sequence.Add(new XElement("marker", Text("name", marker.Name), Text("comment", marker.Comment),
                    Text("in", start), Text("out", checked(start + DurationFrames(marker.Duration, timeline.Fps)))));
            }
            var video = new XElement("video", new XElement("format", VideoSample(timeline)));
            var audio = new XElement("audio", Text("numOutputChannels", 2), new XElement("format", AudioSample()));
            sequence.Add(new XElement("media", video, audio));
            var fileIds = timeline.Clips.Select(clip => clip.Key).Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal)
                .Select((key, index) => (Key: key, Id: "file-" + (index + 1))).ToDictionary(item => item.Key, item => item.Id, StringComparer.Ordinal);
            var emitted = new HashSet<string>(StringComparer.Ordinal);
            foreach (string kind in new[] { "video", "audio" })
                foreach (IGrouping<int, Clip> group in timeline.Clips.Where(clip => clip.Kind == kind).GroupBy(clip => clip.TrackIndex).OrderBy(group => group.Key))
                {
                    var track = new XElement("track");
                    (kind == "video" ? video : audio).Add(track);
                    if (kind == "audio") track.Add(Text("enabled", "TRUE"), Text("locked", "FALSE"));
                    foreach (Clip clip in group.OrderBy(item => item.TargetStart).ThenBy(item => item.ClipId, StringComparer.Ordinal))
                    {
                        ResolveJson.CheckCancelled(isCancelled);
                        long start = Frames(clip.TargetStart, timeline.Fps);
                        long clipDuration = DurationFrames(clip.TargetDuration, timeline.Fps);
                        long sourceIn = Math.Max(0, Frames(clip.SourceStart, timeline.Fps));
                        long sourceOut = checked(sourceIn + clipDuration);
                        var clipItem = new XElement("clipitem", new XAttribute("id", SanitizeId("clipitem-" + clip.ClipId + "-" + kind, "clipitem")),
                            Text("name", clip.Name), Text("enabled", "TRUE"), Text("duration", Math.Max(sourceOut, clipDuration)),
                            Rate(timeline.Fps), Text("start", start), Text("end", checked(start + clipDuration)), Text("in", sourceIn), Text("out", sourceOut));
                        string fileId = fileIds[clip.Key];
                        var file = new XElement("file", new XAttribute("id", fileId));
                        if (emitted.Add(fileId)) AddFileDefinition(file, clip, timeline, Math.Max(sourceOut, clipDuration), kind);
                        clipItem.Add(file, new XElement("sourcetrack", Text("mediatype", kind), Text("trackindex", 1)));
                        track.Add(clipItem);
                    }
                }
            return new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement("xmeml", new XAttribute("version", "5"), sequence));
        }

        private static void AddFileDefinition(XElement file, Clip clip, Timeline timeline, long fallbackDuration, string kind)
        {
            file.Add(Text("name", clip.Name));
            if (!string.IsNullOrEmpty(clip.Path)) file.Add(Text("pathurl", FileUrl(clip.Path)));
            file.Add(Rate(timeline.Fps), Text("duration", Math.Max(1,
                clip.Material?.Duration > 0 ? DurationFrames(clip.Material.Duration.Value, timeline.Fps) : fallbackDuration)));
            var media = new XElement("media");
            file.Add(media);
            if (kind == "video" || clip.Material?.Kind == "video") media.Add(new XElement("video", VideoSample(timeline)));
            media.Add(new XElement("audio", Text("channelcount", 2), AudioSample()));
        }

        private static XElement VideoSample(Timeline timeline)
        {
            return new XElement("samplecharacteristics", Rate(timeline.Fps), Text("width", timeline.Width), Text("height", timeline.Height),
                Text("anamorphic", "FALSE"), Text("pixelaspectratio", "square"), Text("fielddominance", "none"));
        }

        private static XElement AudioSample()
        {
            return new XElement("samplecharacteristics", Text("depth", 16), Text("samplerate", 48000));
        }

        internal static XElement Text(string tag, object value)
        {
            string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            return new XElement(tag, Regex.Replace(text, @"[\x00-\x08\x0B\x0C\x0E-\x1F]", string.Empty));
        }

        private static XElement Rate(double fps)
        {
            int timebase = Math.Max(1, checked((int)Math.Round(fps, MidpointRounding.ToEven)));
            bool ntsc = false;
            foreach ((double Rate, int Base) rate in new[] { (23.976, 24), (29.97, 30), (59.94, 60) })
                if (Math.Abs(fps - rate.Rate) < 0.02) { timebase = rate.Base; ntsc = true; break; }
            return new XElement("rate", Text("timebase", timebase), Text("ntsc", ntsc ? "TRUE" : "FALSE"));
        }

        private static long Frames(long microseconds, double fps)
        {
            return checked((long)Math.Round(microseconds * fps / 1000000.0, MidpointRounding.ToEven));
        }

        private static long DurationFrames(long microseconds, double fps)
        {
            return microseconds <= 0 ? 0 : Math.Max(1, Frames(microseconds, fps));
        }

        private static string SanitizeId(string value, string prefix)
        {
            value = Regex.Replace(value.Trim(), "[^A-Za-z0-9_.-]+", "_").Trim('.', '_', '-');
            if (value.Length == 0) value = "item";
            if (!Regex.IsMatch(value, "^[A-Za-z_]")) value = prefix + "_" + value;
            return value.Length > 80 ? value.Substring(0, 80) : value;
        }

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
                "Notes:", "- Import the XML in DaVinci Resolve with File > Import Timeline > Import AAF/EDL/XML.",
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
            internal string Kind, Name, Path;
            internal long? Duration;
            internal JsonElement Raw;
        }

        private sealed class Clip
        {
            internal string ClipId, Kind, TrackName, MaterialId, Name, Path;
            internal int TrackIndex;
            internal long TargetStart, TargetDuration, SourceStart, SourceDuration;
            internal Material Material;
            internal string Key => Path ?? MaterialId ?? Name;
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

            internal void Warn(string message, string track, string segmentId)
            {
                Warnings.Add(message + (string.IsNullOrEmpty(track) ? string.Empty : " | track=" + track)
                    + (string.IsNullOrEmpty(segmentId) ? string.Empty : " | segment=" + segmentId));
            }
        }
    }
}
