#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Core.Settings;
using MediaTools.Modules.Resolve;
using MediaTools.Services.Native;

namespace MediaTools.Modules.Resolve
{
    /// <summary>
    /// 时间线转换入口。明文转换、产物校验、摘要写入以及临时目录回滚/原子发布都在原生后端完成；
    /// 这里只保留公开结果模型、进度/日志事件转发与用户可见的错误语义。
    /// </summary>
    public class ResolveConversionService
    {
        private const string ModuleName = "Resolve";

        public ConvertResult Convert(DraftEntry? draft, ResolveOptions? options,
            Action<ConvertProgress>? progress, Action<string>? log, Func<bool>? isCancelled)
        {
            if (draft == null) return new ConvertResult { Message = "请先选择一条时间线。" };
            options ??= new ResolveOptions();
            return Convert(new ResolveConversionRequest {
                InputPath = draft.JsonPath,
                OutputDirectory = !AppPaths.IsTestIsolationEnabled && string.IsNullOrEmpty(options.OutputDirectory)
                    ? draft.OutputDirectory : options.OutputDirectory,
                OutputTypes = options.TimecodeMode == 1 ? "audio_comp" : "audio_df"
            }, progress, log, isCancelled);
        }

        public ConvertResult Convert(ResolveConversionRequest? request, Action<ConvertProgress>? progress = null,
            Action<string>? log = null, Func<bool>? isCancelled = null)
        {
            var result = new ConvertResult();
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.InputPath))
                    throw new ArgumentException("请先选择一条时间线。");
                ResolveTimelineOptions options = request.Timeline ?? new ResolveTimelineOptions();
                var probe = new ResolveMediaProbe(request.FfprobePath, log);
                ConversionRequest payload = new()
                {
                    InputPath = request.InputPath,
                    OutputDirectory = request.OutputDirectory ?? string.Empty,
                    OutputTypes = request.OutputTypes ?? string.Empty,
                    FfprobePath = probe.FfprobePath,
                    Options = new ExportOptionsData
                    {
                        Fps = options.Fps,
                        Width = options.Width,
                        Height = options.Height,
                        IncludeVideoAudio = options.IncludeVideoAudio,
                        IncludeAudioTracks = options.IncludeAudioTracks,
                        IncludeMarkers = options.IncludeMarkers
                    }
                };
                NativeResponse<ConversionWire> response = ResolveNative.InvokeProgress<ConversionWire, NativeLogEvent>(
                    "resolve.conversion.run", payload,
                    ev =>
                    {
                        if (ev.Type == "log")
                        {
                            if (!string.IsNullOrEmpty(ev.Message)) log?.Invoke(ev.Message!);
                        }
                        else if (ev.Type == "progress")
                        {
                            progress?.Invoke(new ConvertProgress { Percent = ev.Percent, Message = ev.Message ?? string.Empty });
                        }
                    }, isCancelled);
                if (response.Cancelled) throw new OperationCanceledException();
                if (response.TimedOut) throw new TimeoutException("操作超时。");
                if (!response.Success) throw new InvalidOperationException(response.Error ?? "转换失败。");
                ConversionWire wire = response.Payload ?? new ConversionWire();
                result.Success = true;
                result.OutputDirectory = wire.OutputDirectory ?? string.Empty;
                result.SummaryPath = wire.SummaryPath ?? string.Empty;
                result.Message = wire.Message ?? string.Empty;
                result.Summary = MapSummary(wire.Summary);
                if (!wire.CompletionDelivered)
                    AppLog.Warn(ModuleName, "新版本已发布，完成通知未送达。", new InvalidOperationException("完成通知未送达。"));
                AppLog.Info(ModuleName, result.Message);
            }
            catch (OperationCanceledException)
            {
                result.Message = "已取消，未发布本次转换结果。";
                log?.Invoke(result.Message);
            }
            catch (Exception exception)
            {
                result.Message = "转换失败：" + exception.Message;
                log?.Invoke(result.Message);
                AppLog.Error(ModuleName, result.Message, exception);
            }
            return result;
        }

        private static ResolveConversionSummary MapSummary(SummaryData? data)
        {
            data ??= new SummaryData();
            return new ResolveConversionSummary
            {
                Draft = data.Draft ?? string.Empty,
                Decrypted = data.Decrypted ?? string.Empty,
                FinalXml = data.FinalXml ?? string.Empty,
                BackupXml = data.BackupXml ?? string.Empty,
                PureVideoXml = data.PureVideoXml ?? string.Empty,
                Report = data.Report ?? string.Empty,
                FinalStats = MapStats(data.FinalStats),
                BackupStats = MapStats(data.BackupStats),
                VideoStats = MapStats(data.VideoStats)
            };
        }

        private static ResolveXmlStatistics? MapStats(SummaryStatsData? data)
        {
            if (data is null) return null;
            var stats = new ResolveXmlStatistics
            {
                Expanded = data.Expanded,
                Timecodes = data.Timecodes,
                Clips = data.Clips,
                Video = data.Video,
                Audio = data.Audio,
                Paths = data.Paths,
                Missing = data.Missing
            };
            if (data.MissingSample != null) stats.MissingSample.AddRange(data.MissingSample);
            return stats;
        }
    }

    internal sealed class ConversionRequest
    {
        public string InputPath { get; set; } = string.Empty;
        public string OutputDirectory { get; set; } = string.Empty;
        public string OutputTypes { get; set; } = string.Empty;
        public string FfprobePath { get; set; } = string.Empty;
        public ExportOptionsData? Options { get; set; }
    }

    internal sealed class ConversionWire
    {
        public string? OutputDirectory { get; set; }
        public string? SummaryPath { get; set; }
        public string? Message { get; set; }
        public bool CompletionDelivered { get; set; } = true;
        public SummaryData? Summary { get; set; }
    }

    internal sealed class SummaryData
    {
        [JsonPropertyName("draft")] public string? Draft { get; set; }
        [JsonPropertyName("decrypted")] public string? Decrypted { get; set; }
        [JsonPropertyName("final_xml")] public string? FinalXml { get; set; }
        [JsonPropertyName("backup_xml")] public string? BackupXml { get; set; }
        [JsonPropertyName("pure_video_xml")] public string? PureVideoXml { get; set; }
        [JsonPropertyName("report")] public string? Report { get; set; }
        [JsonPropertyName("final_stats")] public SummaryStatsData? FinalStats { get; set; }
        [JsonPropertyName("backup_stats")] public SummaryStatsData? BackupStats { get; set; }
        [JsonPropertyName("video_stats")] public SummaryStatsData? VideoStats { get; set; }
    }

    internal sealed class SummaryStatsData
    {
        [JsonPropertyName("expanded")] public int Expanded { get; set; }
        [JsonPropertyName("timecodes")] public int Timecodes { get; set; }
        [JsonPropertyName("clips")] public int Clips { get; set; }
        [JsonPropertyName("video")] public int Video { get; set; }
        [JsonPropertyName("audio")] public int Audio { get; set; }
        [JsonPropertyName("paths")] public int Paths { get; set; }
        [JsonPropertyName("missing")] public int Missing { get; set; }
        [JsonPropertyName("missing_sample")] public List<string>? MissingSample { get; set; }
    }
}
