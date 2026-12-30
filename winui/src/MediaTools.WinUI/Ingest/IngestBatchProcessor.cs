#nullable enable

using System;
using System.Collections.Generic;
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
            var prepared = IngestNativeBridge.Execute<IngestNativeBridge.BatchPrepareRequest, IngestNativeBridge.BatchPrepareResponse>(
                "ingest.batch.prepare", new IngestNativeBridge.BatchPrepareRequest
                {
                    ReadOnly = session.ReadOnly, ManifestError = session.ManifestError, LocationError = session.LocationError,
                    SortProjectionError = session.SortProjectionError,
                    HasCorrupt = session.Files.Any(file => file.State == IngestState.Corrupt),
                    VerificationState = session.VerificationState.ToString(),
                    CopyFinished = session.CopyFinished,
                    AllCopied = session.CopyFinished && session.Files.All(file => file.IsCopied),
                    CopyAndSort = session.Options.CopyAndSort,
                    SortManifestCount = session.SortManifestPaths.Count,
                    Files = session.Files.Select(file => new IngestNativeBridge.BatchFileDto
                    {
                        IsCopied = file.IsCopied, SortHandled = file.SortHandled,
                        Supported = SorterService.SupportsExtension(file.CopyDestination), PublishedPath = file.PublishedPath
                    }).ToArray(),
                    Directories = session.Directories.ToArray()
                });
            if (!prepared.Ok) throw new IOException(prepared.Error);
            _tasks.Register(_service, session);
            if (prepared.VerificationState is not null)
                session.VerificationState = Enum.Parse<IngestVerificationState>(prepared.VerificationState);
            if (prepared.ClearCancelled) session.Cancelled = false;
            foreach (int index in prepared.MarkSortHandled)
                if (index >= 0 && index < session.Files.Count) session.Files[index].SortHandled = true;
            try
            {
                // 即使没有需要整理的文件，也要在 finally 持久化完成态并报告最终进度。
                if (prepared.Stop)
                {
                    if (prepared.Status.Length > 0) session.SortStatus = prepared.Status;
                    return;
                }
                foreach (var directoryPlan in prepared.Directories)
                {
                    string directory = directoryPlan.Directory;
                    var wanted = new HashSet<string>(directoryPlan.Paths, IngestFinalLocations.Comparer);
                    var files = session.Files.Where(file => file.IsCopied && !file.SortHandled
                        && wanted.Contains(file.PublishedPath) && IngestFinalLocations.Within(directory, file.PublishedPath))
                        .ToDictionary(file => file.PublishedPath, IngestFinalLocations.Comparer);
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
                    var applied = IngestNativeBridge.Execute<IngestNativeBridge.BatchApplyRequest, IngestNativeBridge.BatchApplyResponse>(
                        "ingest.batch.apply", new IngestNativeBridge.BatchApplyRequest
                        {
                            Directories = session.Directories.ToArray(),
                            Files = files.Values.Select(file => new IngestNativeBridge.CoordinatorFileDto
                            {
                                IsCopied = file.IsCopied, SortHandled = file.SortHandled,
                                PublishedPath = file.PublishedPath, PublishedIdentity = file.PublishedIdentity,
                                SortManifestPaths = session.SortManifestPaths.ToArray()
                            }).ToArray(),
                            Outcomes = result.Outcomes.Select(outcome => new IngestNativeBridge.BatchOutcomeDto
                            {
                                Source = outcome.Source, Copied = outcome.Copied, Error = outcome.Error, Target = outcome.Target
                            }).ToArray(),
                            RecordPath = result.LocationRecordPath, RecordFailed = result.LocationRecordFailed,
                            ResultSuccess = result.Success, ResultMessage = result.Message,
                            ResultCancelled = result.Cancelled, CancellationRequested = cancellation.IsCancellationRequested,
                            EnumerationErrors = result.EnumerationErrors.ToArray()
                        });
                    session.SortStatus = applied.Status;
                    if (applied.LocationError.Length > 0) session.LocationError = applied.LocationError;
                    foreach (var update in applied.Updates)
                    {
                        if (!files.TryGetValue(update.Source, out var file)) continue;
                        file.SortError = update.SortError;
                        if (update.BoundOk)
                        {
                            if (update.RecordPath.Length != 0) IngestFinalLocations.Bind(session, file, update.RecordPath);
                            file.SortHandled = true;
                            file.PublishedPath = file.Destination = update.PublishedPath;
                            file.FinalPaths.Clear();
                            file.FinalPaths.AddRange(update.FinalPaths);
                        }
                        else if (update.SortError.Length > 0)
                        {
                            MediaTools.Core.Logging.AppLog.Error("收卡", "整理回执位置关联失败 文件=" + file.RelativePath);
                        }
                    }
                    _tasks.Remember(directory, string.Empty);
                    if (result.LocationRecordFailed || (result.Copied > 0 && result.LocationRecordPath.Length == 0))
                        session.LocationError = "整理位置记录未保存，请先核对实际文件。" + result.Message;
                    if (applied.ThrowError == "__CANCEL__") throw new OperationCanceledException(cancellation);
                    if (session.LocationError.Length > 0) throw new IOException(session.LocationError);
                    if (applied.ThrowError.Length > 0) throw new IOException(applied.ThrowError);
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
