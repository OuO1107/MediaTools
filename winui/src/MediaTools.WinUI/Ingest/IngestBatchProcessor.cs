#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.Services.Ingest;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI.Ingest
{
    internal sealed class IngestBatchProcessor
    {
        private readonly CardIngestService _service;
        private readonly IngestTaskCoordinator _tasks;
        public IngestBatchProcessor(CardIngestService service, IngestTaskCoordinator? tasks = null)
        { _service = service; _tasks = tasks ?? IngestTaskCoordinator.Shared; }

        public Task CompleteAsync(IngestSession session, SorterOptions options,
            Action<IngestProgress> progress, CancellationToken cancellation, SettingsService? settings = null) =>
            _tasks.MutateAsync(async () =>
            {
                await CompleteUnderLeaseAsync(session, options, progress, cancellation, settings);
                return true;
            }, cancellation, "收卡后台整理");

        // 页面从复制/补拷开始持有同一份租约，独立继续整理才需要重新排队。
        internal async Task CompleteUnderLeaseAsync(IngestSession session, SorterOptions options,
            Action<IngestProgress> progress, CancellationToken cancellation, SettingsService? settings = null)
        {
            if (session.ReadOnly || session.ManifestError.Length > 0 || session.LocationError.Length > 0)
                throw new IOException("请先核对收卡清单及文件落点。" + session.ManifestError + session.LocationError);
            _tasks.Register(_service, session);
            if (session.SortProjectionError.Length > 0) throw new IOException(session.SortProjectionError);
            if (session.Files.Any(file => file.State == IngestState.Corrupt)) throw new IOException("存在校验坏项，请先核对副本。");
            if (session.VerificationState == IngestVerificationState.NotStarted)
                session.VerificationState = IngestVerificationState.Skipped;
            if (session.CopyFinished && session.Files.All(file => file.IsCopied)) session.Cancelled = false;
            try
            {
                if (!session.Options.CopyAndSort) { session.SortStatus = "未启用拷贝并整理"; return; }
                foreach (var file in session.Files.Where(file => file.IsCopied && !SorterService.SupportsExtension(file.CopyDestination)))
                    file.SortHandled = true;
                if (!session.Files.Any(file => file.IsCopied && !file.SortHandled))
                {
                    if (session.SortManifestPaths.Count == 0) session.SortStatus = "本轮没有待分类的媒体，已拷入附件保留原位。";
                    return;
                }
                foreach (string directory in session.Directories)
                {
                    var files = session.Files.Where(file => file.IsCopied && !file.SortHandled
                        && IngestFinalLocations.Within(directory, file.PublishedPath)).ToDictionary(file => file.PublishedPath, IngestFinalLocations.Comparer);
                    if (files.Count == 0) continue;
                    cancellation.ThrowIfCancellationRequested();
                    session.SortStatus = "按后缀整理中（仅本轮文件）";
                    progress(new(0, 0, string.Empty, session.SortStatus, directory));
                    await _service.PersistAsync(session);
                    if (session.ManifestError.Length > 0 || session.SortProjectionError.Length > 0)
                        throw new IOException(session.ManifestError + session.SortProjectionError);
                    var sorter = new SorterService
                    {
                        BeforeExtensionMove = path =>
                        {
                            cancellation.ThrowIfCancellationRequested();
                            if (!files.TryGetValue(path, out var file)) throw new IOException("移动请求不在收卡清单中。");
                            IngestFileIdentity.Require(path, file.PublishedIdentity);
                        }
                    };
                    var batchOptions = WinUiSettings.CopySorter(options);
                    batchOptions.SortByOrientation = false;
                    batchOptions.GroupMode = (int)OrientationGroupMode.Selected;
                    batchOptions.DryRun = false;
                    var result = (ExtensionSortResult)await Task.Run(() => sorter.Run(directory, batchOptions,
                        value => progress(new(value.Percent + 1, 101, value.Message, "按后缀整理", directory)),
                        _ => { }, () => cancellation.IsCancellationRequested, files.Keys.ToArray()));
                    session.SortStatus = result.Message;
                    if (result.EnumerationErrors.Count > 0) session.SortStatus += " " + string.Join("、", result.EnumerationErrors);
                    foreach (var outcome in result.Outcomes)
                    {
                        if (!files.Remove(outcome.Source, out var file)) throw new IOException("整理回执包含未请求或重复的文件。");
                        file.SortError = outcome.Error;
                        if (outcome.Copied)
                        {
                            // 即使位置记录发布失败，也必须保存实际移动后的路径，禁止拿平铺旧路径重拷。
                            try { CardIngestService.BindMove(session, file, result.LocationRecordFailed ? string.Empty : result.LocationRecordPath, outcome.Target); }
                            catch (IOException error)
                            {
                                session.LocationError = file.SortError = error.Message;
                                MediaTools.Core.Logging.AppLog.Error("收卡", "整理回执位置关联失败 文件=" + file.RelativePath, error);
                            }
                        }
                    }
                    _tasks.Remember(directory, string.Empty);
                    if (result.LocationRecordFailed || (result.Copied > 0 && result.LocationRecordPath.Length == 0))
                        session.LocationError = "整理位置记录未保存，请先核对实际文件。" + result.Message;
                    if (result.Cancelled || cancellation.IsCancellationRequested) throw new OperationCanceledException(cancellation);
                    if (session.LocationError.Length > 0) throw new IOException(session.LocationError);
                    if (files.Count != 0) throw new IOException($"缺少 {files.Count} 项回执。" + result.Message);
                    if (!result.Success && !session.Files.Any(file => file.SortError.Length > 0))
                        throw new IOException(result.Message);
                    if (settings is not null && settings.CanSave)
                    {
                        var snapshot = settings.Snapshot;
                        snapshot.Sorter.LastRoot = directory;
                        snapshot.Sorter.LastManifestPath = string.Empty;
                        try { settings.SaveDeferred(snapshot); }
                        catch (Exception error)
                        {
                            session.SortStatus += "，设置未保存：" + error.Message;
                            MediaTools.Core.Logging.AppLog.Warn("收卡", "整理设置未保存", error);
                        }
                    }
                }
            }
            catch (OperationCanceledException error)
            {
                session.Cancelled = true;
                session.SortStatus = "整理已停止，已拷入文件保留，可继续整理。";
                foreach (var file in session.Files.Where(file => file.IsCopied && !file.SortHandled)) file.SortError = "整理已取消";
                MediaTools.Core.Logging.AppLog.Warn("收卡", "整理被调用者主动取消", error);
                throw;
            }
            catch (Exception error)
            {
                session.SortStatus = "整理未完成：" + error.Message;
                foreach (var file in session.Files.Where(file => file.IsCopied && !file.SortHandled && file.SortError.Length == 0)) file.SortError = error.Message;
                MediaTools.Core.Logging.AppLog.Error("收卡", "整理内部故障 类型=" + error.GetType().FullName, error);
                throw;
            }
            finally
            {
                await _service.PersistAsync(session);
                long bytes = session.Files.Where(file => file.IsCopied).Sum(file => file.SourceSize);
                long total = session.Files.Sum(file => file.SourceSize);
                bool success = IngestResultPresentation.IsSuccessful(session);
                double percent = session.Options.CopyAndSort && !success && session.Files.Count > 0
                    ? 100.0 * session.Files.Count(file => file.IsCopied && file.SortHandled) / session.Files.Count
                    : IngestResultPresentation.RetainedCopyPercent(session);
                progress(new(session.CopiedCount, session.Files.Count, string.Empty,
                    session.Cancelled ? "已取消" : success ? "本批已结束" : "本批未完成", session.Directories.LastOrDefault() ?? string.Empty,
                    BatchCopiedBytes: bytes, BatchTotalBytes: total, TerminalPercent: percent));
            }
        }
    }
}
