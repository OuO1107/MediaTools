#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Native;

namespace MediaTools.Modules.Resolve
{
    /// <summary>
    /// 剪映时间线到达芬奇 XMEML 的转换服务。解析、轨道构建、XML 生成与报告写入全部由原生后端完成，
    /// 这里只保留公开 API 与结果映射。
    /// </summary>
    public sealed class ResolveTimelineConverter
    {
        private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase) {
            ".3gp", ".avi", ".m2ts", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg", ".mpg", ".mts", ".mxf", ".webm", ".wmv",
            ".aac", ".aif", ".aiff", ".flac", ".m4a", ".mp3", ".ogg", ".wav", ".wma"
        };

        internal static bool HasMediaExtension(string path) => MediaExtensions.Contains(Path.GetExtension(path));

        public ResolveTimelineExportResult Export(string draftJson, string outputXml, string reportPath,
            ResolveTimelineOptions? options = null, Func<bool>? isCancelled = null) =>
            ExportCore(draftJson, outputXml, reportPath, options, isCancelled, new ResolveMediaProbe(null), null, null);

        internal ResolveTimelineExportResult ExportCore(string draftJson, string outputXml, string reportPath,
            ResolveTimelineOptions? options, Func<bool>? isCancelled, ResolveMediaProbe? probe, string? originalDraft, string? publishedXml)
        {
            options ??= new ResolveTimelineOptions();
            ExportRequest payload = new()
            {
                DraftJson = draftJson ?? string.Empty,
                OutputXml = outputXml ?? string.Empty,
                ReportPath = reportPath ?? string.Empty,
                Options = new ExportOptionsData
                {
                    Fps = options.Fps,
                    Width = options.Width,
                    Height = options.Height,
                    IncludeVideoAudio = options.IncludeVideoAudio,
                    IncludeAudioTracks = options.IncludeAudioTracks,
                    IncludeMarkers = options.IncludeMarkers
                },
                FfprobePath = probe?.FfprobePath ?? ResolveMediaProbe.ResolveFfprobePath(null),
                OriginalDraft = originalDraft,
                PublishedXml = publishedXml
            };
            NativeResponse<ExportWire> response = ResolveNative.InvokeProgress<ExportWire, NativeLogEvent>(
                "resolve.converter.export", payload,
                ev =>
                {
                    if (ev.Type == "log" && !string.IsNullOrEmpty(ev.Message))
                        probe?.EmitLog(ev.Message!);
                }, isCancelled);
            ResolveNative.EnsureSuccess(response);
            ExportResultData result = response.Payload?.Result ?? new ExportResultData();
            return new ResolveTimelineExportResult
            {
                XmlPath = result.XmlPath ?? string.Empty,
                ReportPath = result.ReportPath ?? string.Empty,
                VideoClips = result.VideoClips,
                AudioClips = result.AudioClips,
                Markers = result.Markers,
                Warnings = result.Warnings,
                Width = result.Width,
                Height = result.Height,
                Fps = result.Fps
            };
        }
    }

    internal sealed class ExportRequest
    {
        public string DraftJson { get; set; } = string.Empty;
        public string OutputXml { get; set; } = string.Empty;
        public string ReportPath { get; set; } = string.Empty;
        public ExportOptionsData? Options { get; set; }
        public string FfprobePath { get; set; } = string.Empty;
        public string? OriginalDraft { get; set; }
        public string? PublishedXml { get; set; }
    }

    internal sealed class ExportOptionsData
    {
        public double? Fps { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public bool IncludeVideoAudio { get; set; } = true;
        public bool IncludeAudioTracks { get; set; } = true;
        public bool IncludeMarkers { get; set; } = true;
    }

    internal sealed class NativeLogEvent
    {
        public string? Type { get; set; }
        public string? Message { get; set; }
        public int Percent { get; set; }
    }

    internal sealed class ExportWire { public ExportResultData? Result { get; set; } }

    internal sealed class ExportResultData
    {
        public string? XmlPath { get; set; }
        public string? ReportPath { get; set; }
        public int VideoClips { get; set; }
        public int AudioClips { get; set; }
        public int Markers { get; set; }
        public int Warnings { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double Fps { get; set; }
    }
}
