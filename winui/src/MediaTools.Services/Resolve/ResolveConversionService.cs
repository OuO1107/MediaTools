using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.Core.Settings;
using MediaTools.Services.Resolve;

namespace MediaTools.Modules.Resolve
{
    public class ResolveConversionService
    {
        private const string ModuleName = "Resolve";
        private static readonly JsonSerializerOptions SummaryJsonOptions = new JsonSerializerOptions {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public ConvertResult Convert(DraftEntry draft, ResolveOptions options,
            Action<ConvertProgress> progress, Action<string> log, Func<bool> isCancelled)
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

        public ConvertResult Convert(ResolveConversionRequest request, Action<ConvertProgress> progress = null,
            Action<string> log = null, Func<bool> isCancelled = null)
        {
            var result = new ConvertResult();
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.InputPath))
                    throw new ArgumentException("请先选择一条时间线。");
                ResolveJson.CheckCancelled(isCancelled);
                HashSet<string> outputTypes = ParseOutputTypes(request.OutputTypes);
                string draftJson = ResolveJson.FindDraft(request.InputPath);
                string draftDirectory = Path.GetDirectoryName(draftJson);
                string draftName = Path.GetFileName(draftJson) == "draft_content.json"
                    ? new DirectoryInfo(draftDirectory).Name : Path.GetFileNameWithoutExtension(draftJson);
                bool isolated = AppPaths.IsTestIsolationEnabled;
                string outputDirectory = string.IsNullOrEmpty(request.OutputDirectory)
                    ? (isolated ? Path.Combine(AppPaths.TestRoot, "TimelineOutput") : draftDirectory)
                    : Path.GetFullPath(request.OutputDirectory);
                ResolveJson.CheckOutput(outputDirectory);
                result.OutputDirectory = outputDirectory;
                // 隔离时等明文与媒体全部校验后再由 Export 创建目录，解析失败也不尝试解密。
                if (!isolated) Directory.CreateDirectory(outputDirectory);
                string workRoot = Path.Combine(outputDirectory, ".resolve-work");
                ReportProgress(progress, isCancelled, 5, "读取草稿...");
                string workingJson = draftJson;
                if (isolated) log?.Invoke("隔离转换只解析明文 JSON，不加载剪映组件。");
                else if (IsPlainJson(draftJson)) log?.Invoke("草稿是明文 JSON。");
                else
                {
                    log?.Invoke("草稿已加密，开始自动解密...");
                    ReportProgress(progress, isCancelled, 20, "解密草稿（需要剪映 videoeditor.dll）...");
                    workingJson = Path.Combine(outputDirectory, draftName + "_draft_content.decrypted.json");
                    Stage4DraftReader.DecryptToFile(draftJson, workingJson,
                        request.JianyingAppsDirectory, log, isCancelled);
                    log?.Invoke("已写出明文草稿：" + workingJson);
                }
                var summary = new ResolveConversionSummary { Draft = draftJson, Decrypted = workingJson };
                string report = Path.Combine(outputDirectory, draftName + "_resolve.report.txt");
                string ffprobe = isolated ? string.Empty : ResolveXmlPatcher.FindFfprobe(request.FfprobePath);
                string temporaryDirectory = Path.GetFullPath(Path.Combine(workRoot, "xml_" + Guid.NewGuid().ToString("N")));
                ResolveJson.CheckOutput(temporaryDirectory);
                if (!isolated) Directory.CreateDirectory(temporaryDirectory);
                try
                {
                    bool needsAudio = outputTypes.Contains("audio_df") || outputTypes.Contains("audio_comp");
                    if (needsAudio)
                    {
                        ReportProgress(progress, isCancelled, 35, "生成基础 XML...");
                        string baseXml = Path.Combine(temporaryDirectory, draftName + "_resolve_base.xml");
                        ExportBase(workingJson, baseXml, report, request.Timeline, true, log, isCancelled);
                        log?.Invoke("修正带音频 XML 的达芬奇媒体路径、音视频声明和相机 DF 时间码...");
                        if (outputTypes.Contains("audio_df"))
                        {
                            ReportProgress(progress, isCancelled, 55, "写入达芬奇媒体路径与 DF 时间码...");
                            summary.FinalXml = Path.Combine(outputDirectory, draftName + "_resolve_带音频_DF最终版.xml");
                            summary.FinalStats = ResolveXmlPatcher.Patch(baseXml, summary.FinalXml, ffprobe, true, log, isCancelled);
                        }
                        if (outputTypes.Contains("audio_comp"))
                        {
                            ReportProgress(progress, isCancelled, 70, "生成偏移补偿备用 XML...");
                            summary.BackupXml = Path.Combine(outputDirectory, draftName + "_resolve_带音频_偏移补偿备用.xml");
                            summary.BackupStats = ResolveXmlPatcher.Patch(baseXml, summary.BackupXml, ffprobe, false, log, isCancelled);
                        }
                        PointReportAtFinalXml(report, string.IsNullOrEmpty(summary.FinalXml) ? summary.BackupXml : summary.FinalXml);
                    }
                    if (outputTypes.Contains("video_df"))
                    {
                        ReportProgress(progress, isCancelled, 80, "生成纯视频 XML...");
                        string baseXml = Path.Combine(temporaryDirectory, draftName + "_resolve_video_base.xml");
                        string videoReport = Path.Combine(outputDirectory, draftName + "_resolve_video.report.txt");
                        ExportBase(workingJson, baseXml, videoReport, request.Timeline, false, log, isCancelled);
                        log?.Invoke("修正不带内嵌音频 XML 的达芬奇媒体路径和相机 DF 时间码...");
                        summary.PureVideoXml = Path.Combine(outputDirectory, draftName + "_resolve_纯视频测试.xml");
                        summary.VideoStats = ResolveXmlPatcher.Patch(baseXml, summary.PureVideoXml, ffprobe, true, log, isCancelled);
                        PointReportAtFinalXml(videoReport, summary.PureVideoXml);
                        if (!needsAudio) report = videoReport;
                    }
                }
                finally
                {
                    CleanupTemporaryXml(temporaryDirectory, workRoot, log);
                }
                ReportProgress(progress, isCancelled, 90, "写出转换摘要...");
                summary.Report = report;
                string summaryPath = Path.Combine(outputDirectory, draftName + "_resolve_summary.json");
                WriteSummary(summaryPath, summary);
                ResolveJson.CheckCancelled(isCancelled);
                result.Summary = summary;
                result.SummaryPath = summaryPath;
                result.Success = true;
                result.Message = "转换完成：" + outputDirectory;
                log?.Invoke("转换完成。");
                log?.Invoke("推荐导入：" + (!string.IsNullOrEmpty(summary.FinalXml) ? summary.FinalXml
                    : !string.IsNullOrEmpty(summary.BackupXml) ? summary.BackupXml : summary.PureVideoXml));
                progress?.Invoke(new ConvertProgress { Percent = 100, Message = "转换完成" });
                AppLog.Info(ModuleName, result.Message);
            }
            catch (OperationCanceledException)
            {
                result.Success = false;
                result.Message = "已取消。已写出的部分产物保留在输出目录，未核验。";
                log?.Invoke(result.Message);
            }
            catch (Exception exception)
            {
                result.Success = false;
                result.Message = "转换失败：" + exception.Message;
                log?.Invoke(result.Message);
                AppLog.Error(ModuleName, result.Message, exception);
            }
            return result;
        }

        private static HashSet<string> ParseOutputTypes(string value)
        {
            var selected = new HashSet<string>((value ?? string.Empty).Split(',')
                .Select(item => item.Trim()).Where(item => item.Length > 0), StringComparer.Ordinal);
            if (selected.Count == 0) selected.Add("audio_df");
            string[] unknown = selected.Except(new[] { "audio_df", "audio_comp", "video_df" }, StringComparer.Ordinal)
                .OrderBy(item => item, StringComparer.Ordinal).ToArray();
            if (unknown.Length > 0) throw new ArgumentException("未知输出类型：" + string.Join(", ", unknown));
            return selected;
        }

        private static bool IsPlainJson(string path)
        {
            try
            {
                using FileStream stream = File.OpenRead(path);
                using JsonDocument document = JsonDocument.Parse(stream,
                    new JsonDocumentOptions { MaxDepth = 1024 });
                return true;
            }
            catch (JsonException) { return false; }
        }

        private static void ExportBase(string draft, string xml, string report, ResolveTimelineOptions options,
            bool includeAudio, Action<string> log, Func<bool> isCancelled)
        {
            options ??= new ResolveTimelineOptions();
            ResolveTimelineExportResult exported = new ResolveTimelineConverter().Export(draft, xml, report,
                new ResolveTimelineOptions {
                    Fps = options.Fps, Width = options.Width, Height = options.Height,
                    IncludeMarkers = options.IncludeMarkers, IncludeVideoAudio = includeAudio && options.IncludeVideoAudio
                }, isCancelled);
            log?.Invoke("基础 XML 已生成；片段 " + (exported.VideoClips + exported.AudioClips)
                + "，标记 " + exported.Markers + "，警告 " + exported.Warnings + "。");
            if (exported.Warnings > 0) log?.Invoke("警告：草稿有不完整迁移的内容，详见报告：" + exported.ReportPath);
        }

        private static void ReportProgress(Action<ConvertProgress> progress, Func<bool> isCancelled, int percent, string message)
        {
            ResolveJson.CheckCancelled(isCancelled);
            progress?.Invoke(new ConvertProgress { Percent = percent, Message = message });
        }

        private static void PointReportAtFinalXml(string report, string xml)
        {
            ResolveJson.CheckOutput(report, ".report.txt");
            ResolveJson.CheckOutput(xml, ".xml");
            string[] lines = File.ReadAllLines(report, Encoding.UTF8);
            for (int index = 0; index < lines.Length; index++)
                if (lines[index].StartsWith("XML: ", StringComparison.Ordinal)) lines[index] = "XML: " + xml;
            File.WriteAllText(report, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        }

        private static void WriteSummary(string path, ResolveConversionSummary summary)
        {
            ResolveJson.CheckOutput(path, "_resolve_summary.json");
            var payload = new Dictionary<string, object> {
                ["draft"] = summary.Draft, ["decrypted"] = summary.Decrypted,
                ["final_xml"] = summary.FinalXml, ["backup_xml"] = summary.BackupXml,
                ["pure_video_xml"] = summary.PureVideoXml, ["report"] = summary.Report,
                ["final_stats"] = (object)summary.FinalStats ?? new Dictionary<string, object>(),
                ["backup_stats"] = (object)summary.BackupStats ?? new Dictionary<string, object>(),
                ["video_stats"] = (object)summary.VideoStats ?? new Dictionary<string, object>()
            };
            File.WriteAllText(path, JsonSerializer.Serialize(payload, SummaryJsonOptions), new UTF8Encoding(false));
        }

        private static void CleanupTemporaryXml(string directory, string workRoot, Action<string> log)
        {
            string absoluteDirectory = Path.GetFullPath(directory);
            string absoluteRoot = Path.GetFullPath(workRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!absoluteDirectory.StartsWith(absoluteRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("临时输出目录越界，拒绝清理。");
            ResolveJson.CheckOutput(absoluteDirectory);
            if (AppPaths.IsTestIsolationEnabled && !Directory.Exists(absoluteDirectory)) return;
            try
            {
                foreach (string file in Directory.EnumerateFiles(absoluteDirectory, "*.xml", SearchOption.TopDirectoryOnly))
                {
                    ResolveJson.CheckOutput(file, ".xml");
                    File.Delete(file);
                }
                Directory.Delete(absoluteDirectory);
                if (!Directory.EnumerateFileSystemEntries(workRoot).Any()) Directory.Delete(workRoot);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                log?.Invoke("警告：临时 XML 清理失败：" + exception.Message);
            }
        }
    }
}
