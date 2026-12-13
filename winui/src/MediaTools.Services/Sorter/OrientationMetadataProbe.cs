#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using MediaTools.Modules.Sorter.Probing;
#if MEDIATOOLS_BUNDLED_MEDIA
using MediaTools.Services.Orientation;
#endif

namespace MediaTools.Modules.Sorter
{
    internal sealed record OrientationMetadata(int? Width, int? Height, int Rotation, int? DisplayWidth, int? DisplayHeight, string Error)
    {
        internal double DurationSeconds { get; init; }
        internal bool InProcess { get; init; }
    }

    internal static class OrientationMetadataProbe
    {
        internal static OrientationMetadata Probe(string path, string ffprobe, Func<bool>? isCancelled)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            // 常见容器先用进程内头部解析，失败才回落原有探测链；快速模式不启动逐文件子进程。
            if (ContainerHeaderProbe.TryProbe(path, out MediaProbeResult header))
                return new OrientationMetadata(header.Width, header.Height, header.Rotation,
                    header.DisplayWidth > 0 ? header.DisplayWidth : header.Width,
                    header.DisplayHeight > 0 ? header.DisplayHeight : header.Height, string.Empty)
                    { InProcess = true, DurationSeconds = header.DurationSeconds };
#if MEDIATOOLS_BUNDLED_MEDIA
            if (!File.Exists(ffprobe) && InProcessMediaProbe.IsAvailable)
            {
                if (InProcessMediaProbe.TryProbe(path, out var stream))
                    return new OrientationMetadata(stream.Width, stream.Height, stream.Rotation, stream.DisplayWidth, stream.DisplayHeight, string.Empty)
                        { DurationSeconds = stream.DurationSeconds, InProcess = true };
                return new OrientationMetadata(null, null, 0, null, null, stream.Error ?? "无法读取视频方向，请人工确认。") { InProcess = true };
            }
#endif
            try
            {
                var start = new ProcessStartInfo(ffprobe)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                OrientationFileSafety.RestrictIsolatedProcess(start);
                foreach (string argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries",
                    "stream=width,height,duration,sample_aspect_ratio,display_aspect_ratio:stream_tags=rotate:stream_side_data=rotation,displaymatrix:format=duration", "-of", "json", path })
                    start.ArgumentList.Add(argument);
                using var process = Process.Start(start) ?? throw new IOException("无法启动 ffprobe。");
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                var timer = Stopwatch.StartNew();
                while (!process.WaitForExit(100))
                {
                    bool cancelled = isCancelled?.Invoke() == true;
                    if (!cancelled && timer.ElapsedMilliseconds < 15000) continue;
                    try { process.Kill(true); } catch (InvalidOperationException) { }
                    if (!process.WaitForExit(3000)) throw new IOException("ffprobe 停止后未能确认退出。");
                    if (cancelled) throw new OperationCanceledException();
                    return new OrientationMetadata(null, null, 0, null, null, "ffprobe timed out after 15 seconds");
                }
                string json = output.GetAwaiter().GetResult();
                string stderr = error.GetAwaiter().GetResult().Trim();
                if (process.ExitCode != 0) return new OrientationMetadata(null, null, 0, null, null,
                    stderr.Length > 0 ? stderr : "ffprobe exited " + process.ExitCode);
                return Parse(json.Length == 0 ? "{}" : json);
            }
            catch (OperationCanceledException) { throw; }
            catch (System.ComponentModel.Win32Exception error) when (MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                throw new IOException("无法启动隔离区内的 ffprobe：" + error.Message, error);
            }
            catch (Exception error) { return new OrientationMetadata(null, null, 0, null, null, error.Message); }
        }

        internal static OrientationMetadata Parse(string text)
        {
            int? width = null, height = null;
            int rotation = 0;
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("streams", out JsonElement streams)
                    || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() == 0 || streams[0].ValueKind != JsonValueKind.Object)
                    throw new IOException("no valid first video stream");
                JsonElement stream = streams[0];
                width = Dimension(stream, "width");
                height = Dimension(stream, "height");
                if (width == null || height == null) throw new IOException("invalid first video stream dimensions");
                rotation = ReadRotation(stream);
                double? aspect = Ratio(stream, "sample_aspect_ratio");
                double display = aspect.HasValue ? Math.Round(width.Value * aspect.Value)
                    : (Ratio(stream, "display_aspect_ratio") is double dar ? Math.Round(height.Value * dar) : width.Value);
                if (!double.IsFinite(display) || display <= 0 || display > int.MaxValue) throw new IOException("invalid display dimensions");
                double duration = Duration(stream);
                if (duration <= 0 && root.TryGetProperty("format", out JsonElement format) && format.ValueKind == JsonValueKind.Object)
                    duration = Duration(format);
                return new OrientationMetadata(width, height, rotation, (int)display, height, string.Empty) { DurationSeconds = duration };
            }
            catch (Exception error) when (error is JsonException || error is IOException || error is FormatException || error is OverflowException || error is InvalidOperationException)
            {
                return new OrientationMetadata(width, height, rotation, null, null, error.Message);
            }
        }

        private static double Duration(JsonElement element) => element.TryGetProperty("duration", out JsonElement duration)
            && double.TryParse(duration.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
            && double.IsFinite(seconds) && seconds > 0 ? seconds : 0;

        private static int? Dimension(JsonElement stream, string name)
        {
            if (!stream.TryGetProperty(name, out JsonElement value)) return null;
            return int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int dimension) && dimension > 0 ? dimension : null;
        }

        private static double? Ratio(JsonElement stream, string name)
        {
            if (!stream.TryGetProperty(name, out JsonElement value)) return null;
            string[] parts = value.ToString().Split(':');
            if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double numerator)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double denominator)
                || numerator <= 0 || denominator <= 0) return null;
            double ratio = numerator / denominator;
            return double.IsFinite(ratio) ? ratio : null;
        }

        private static int ReadRotation(JsonElement stream)
        {
            var candidates = new List<JsonElement>();
            if (stream.TryGetProperty("tags", out JsonElement tags) && tags.ValueKind != JsonValueKind.Null)
            {
                if (tags.ValueKind != JsonValueKind.Object) throw new IOException("invalid rotation tags");
                if (tags.TryGetProperty("rotate", out JsonElement rotate)) candidates.Add(rotate);
            }
            if (stream.TryGetProperty("side_data_list", out JsonElement sides) && sides.ValueKind != JsonValueKind.Null)
            {
                if (sides.ValueKind != JsonValueKind.Array) throw new IOException("invalid display side data");
                foreach (JsonElement side in sides.EnumerateArray())
                {
                    if (side.ValueKind != JsonValueKind.Object) throw new IOException("invalid display side data");
                    if (side.TryGetProperty("displaymatrix", out JsonElement matrix)) ValidateMatrix(matrix.ToString());
                    if (side.TryGetProperty("rotation", out JsonElement rotate)) candidates.Add(rotate);
                }
            }
            int selected = 0;
            foreach (JsonElement candidate in candidates)
            {
                double angle = double.Parse(candidate.ToString(), CultureInfo.InvariantCulture);
                angle = (angle % 360 + 360) % 360;
                double rounded = Math.Round(angle / 90) * 90;
                if (!double.IsFinite(angle) || Math.Abs(angle - rounded) > 0.01)
                    throw new IOException("non-right-angle rotation; manual review required");
                selected = (int)rounded % 360;
            }
            return selected;
        }

        private static void ValidateMatrix(string text)
        {
            long[] values = text.Split('\n').Where(row => row.Contains(':')).SelectMany(row => row.Substring(row.IndexOf(':') + 1)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Select(value => long.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            if (values.Length != 9) throw new IOException("invalid display matrix");
            double first = values[0] / 65536.0, second = values[1] / 65536.0;
            double third = values[3] / 65536.0, fourth = values[4] / 65536.0;
            if (values[2] != 0 || values[5] != 0 || values[8] != 1073741824
                || Math.Abs(first * fourth - second * third - 1) > 0.0001
                || Math.Abs(first * third + second * fourth) > 0.0001
                || Math.Abs(Math.Abs(first) + Math.Abs(second) - 1) > 0.0001
                || Math.Abs(Math.Abs(third) + Math.Abs(fourth) - 1) > 0.0001)
                throw new IOException("unsupported display matrix; manual review required");
        }
    }
}
