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
            string staging = null;
            var ownedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.InputPath))
                    throw new ArgumentException("请先选择一条时间线。");
                ResolveJson.CheckCancelled(isCancelled);
                HashSet<string> outputTypes = ParseOutputTypes(request.OutputTypes);
                string draftJson = ResolveJson.FindDraft(request.InputPath);
                string draftDirectory = Path.GetDirectoryName(draftJson);
                string draftName = DraftDiscoveryService.IsDraftFileName(draftJson)
                    ? new DirectoryInfo(draftDirectory).Name : Path.GetFileNameWithoutExtension(draftJson);
                bool isolated = AppPaths.IsTestIsolationEnabled;
                string outputDirectory = string.IsNullOrEmpty(request.OutputDirectory)
                    ? (isolated ? Path.Combine(AppPaths.TestRoot, "TimelineOutput") : draftDirectory)
                    : Path.GetFullPath(request.OutputDirectory);
                ResolveJson.CheckOutput(outputDirectory);
                // 工作目录与最终版本是同卷兄弟。提交前任何路径（包括解密副本）都不写入旧版本。
                string batch = Guid.NewGuid().ToString("N");
                string version = Path.Combine(outputDirectory, $"{draftName}_{DateTime.Now:yyyyMMdd-HHmmss}_{batch[..8]}");
                staging = Path.Combine(outputDirectory, ".resolve-work-" + batch);
                ResolveJson.CheckOutput(version);
                ResolveJson.CheckOutput(staging);
                if (Directory.Exists(staging)) throw new IOException("临时目录已存在，请重试。");
                var outputs = new List<string>();
                string Stage(string suffix, bool publish = true)
                {
                    string file = Path.Combine(staging, draftName + suffix);
                    ResolveJson.CheckOutput(file);
                    ownedFiles.Add(file);
                    if (publish) outputs.Add(file);
                    return file;
                }
                string Published(string file) => Path.Combine(version, Path.GetFileName(file));

                ReportProgress(progress, isCancelled, 5, "读取草稿...");
                string workingJson = draftJson;
                if (isolated) log?.Invoke("隔离转换只解析明文 JSON，不加载剪映组件。");
                else if (IsPlainJson(draftJson)) log?.Invoke("草稿是明文 JSON。");
                else
                {
                    log?.Invoke("草稿已加密，开始自动解密...");
                    ReportProgress(progress, isCancelled, 20, "解密草稿（需要剪映 videoeditor.dll）...");
                    Directory.CreateDirectory(staging);
                    workingJson = Stage("_draft_content.decrypted.json");
                    using (Stage4DraftReader.BeginDecryptBatch())
                    {
                        Stage4DraftReader.DecryptToFile(draftJson, workingJson,
                            request.JianyingAppsDirectory, log, isCancelled);
                    }
                }
                var summary = new ResolveConversionSummary {
                    Draft = draftJson, Decrypted = workingJson == draftJson ? draftJson : Published(workingJson)
                };
                var probe = new ResolveMediaProbe(request.FfprobePath, log);
                bool needsAudio = outputTypes.Contains("audio_df") || outputTypes.Contains("audio_comp");
                if (needsAudio)
                {
                    ReportProgress(progress, isCancelled, 35, "生成基础 XML...");
                    string baseXml = Stage("_resolve_base.xml", false);
                    string report = Stage("_resolve.report.txt");
                    string df = outputTypes.Contains("audio_df") ? Stage("_resolve_带音频_DF最终版.xml") : null;
                    string comp = outputTypes.Contains("audio_comp") ? Stage("_resolve_带音频_偏移补偿备用.xml") : null;
                    summary.Report = Published(report);
                    ExportBase(workingJson, baseXml, report, request.Timeline, true, probe, draftJson, Published(df ?? comp), log, isCancelled);
                    if (df != null)
                    {
                        ReportProgress(progress, isCancelled, 55, "写入达芬奇媒体路径与源时间码...");
                        summary.FinalXml = Published(df);
                        summary.FinalStats = ResolveXmlPatcher.Patch(baseXml, df, true, log, isCancelled);
                    }
                    if (comp != null)
                    {
                        ReportProgress(progress, isCancelled, 70, "生成偏移补偿备用 XML...");
                        summary.BackupXml = Published(comp);
                        summary.BackupStats = ResolveXmlPatcher.Patch(baseXml, comp, false, log, isCancelled);
                    }
                    File.Delete(baseXml);
                }
                if (outputTypes.Contains("video_df"))
                {
                    ReportProgress(progress, isCancelled, 80, "生成纯视频 XML...");
                    string baseXml = Stage("_resolve_video_base.xml", false);
                    string report = Stage("_resolve_video.report.txt");
                    string video = Stage("_resolve_纯视频测试.xml");
                    summary.PureVideoXml = Published(video);
                    if (!needsAudio) summary.Report = Published(report);
                    ExportBase(workingJson, baseXml, report, request.Timeline, false, probe, draftJson, summary.PureVideoXml, log, isCancelled);
                    summary.VideoStats = ResolveXmlPatcher.Patch(baseXml, video, true, log, isCancelled);
                    File.Delete(baseXml);
                }
                ReportProgress(progress, isCancelled, 90, "写出转换摘要...");
                string summaryPath = Stage("_resolve_summary.json");
                WriteSummary(summaryPath, summary);
                var sizes = outputs.ToDictionary(path => path, path => new FileInfo(path).Length);
                ReportProgress(progress, isCancelled, 95, "核对本次产物...");
                foreach (string file in outputs)
                {
                    ResolveJson.CheckOutput(file);
                    using var stream = File.OpenRead(file);
                    if (stream.Length == 0 || stream.Length != sizes[file])
                        throw new InvalidDataException("本次产物为空或已被修改：" + Path.GetFileName(file));
                }
                if (Directory.EnumerateFileSystemEntries(staging).Count() != outputs.Count)
                    throw new IOException("临时目录包含未预期的文件，未发布。");
                ResolveJson.CheckCancelled(isCancelled);
                Directory.Move(staging, version);
                result.Success = true;
                result.Summary = summary;
                result.SummaryPath = Published(summaryPath);
                result.OutputDirectory = version;
                result.Message = "转换完成：" + version;
                log?.Invoke("转换完成。");
                log?.Invoke("推荐导入：" + (!string.IsNullOrEmpty(summary.FinalXml) ? summary.FinalXml
                    : !string.IsNullOrEmpty(summary.BackupXml) ? summary.BackupXml : summary.PureVideoXml));
                progress?.Invoke(new ConvertProgress { Percent = 100, Message = "转换完成" });
                AppLog.Info(ModuleName, result.Message);
            }
            catch (Exception exception) when (result.Success)
            {
                // 已提交，迟到的取消或通知异常不能把成功改成失败。
                AppLog.Warn(ModuleName, "新版本已发布，完成通知未送达。", exception);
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
            finally
            {
                if (!result.Success && ownedFiles.Count > 0) CleanupStaging(staging, ownedFiles, log);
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
            bool includeAudio, ResolveMediaProbe probe, string originalDraft, string publishedXml,
            Action<string> log, Func<bool> isCancelled)
        {
            options ??= new ResolveTimelineOptions();
            ResolveTimelineExportResult exported = new ResolveTimelineConverter().ExportCore(draft, xml, report,
                new ResolveTimelineOptions {
                    Fps = options.Fps, Width = options.Width, Height = options.Height,
                IncludeMarkers = options.IncludeMarkers, IncludeVideoAudio = includeAudio && options.IncludeVideoAudio,
                IncludeAudioTracks = includeAudio
                }, isCancelled, probe, originalDraft, publishedXml);
            log?.Invoke("基础 XML 已生成；片段 " + (exported.VideoClips + exported.AudioClips)
                + "，标记 " + exported.Markers + "，警告 " + exported.Warnings + "。");
            if (exported.Warnings > 0) log?.Invoke("警告：存在未完整迁移的内容，详见报告：" + Path.GetFileName(exported.ReportPath));
        }

        private static void ReportProgress(Action<ConvertProgress> progress, Func<bool> isCancelled, int percent, string message)
        {
            ResolveJson.CheckCancelled(isCancelled);
            progress?.Invoke(new ConvertProgress { Percent = percent, Message = message });
            ResolveJson.CheckCancelled(isCancelled);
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

        private static void CleanupStaging(string directory, IEnumerable<string> files, Action<string> log)
        {
            if (!Directory.Exists(directory)) return;
            // 只清理由本批生成且仍位于临时目录内的文件，不递归删除意外出现的条目。
            foreach (string path in files)
            {
                try
                {
                    ResolveJson.CheckOutput(path);
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) break;
                    File.Delete(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                { log?.Invoke("警告：临时文件清理失败：" + error.Message); }
            }
            try { ResolveJson.CheckOutput(directory); Directory.Delete(directory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { log?.Invoke("警告：临时目录未清理：" + directory + "；" + error.Message); }
        }
    }
}
