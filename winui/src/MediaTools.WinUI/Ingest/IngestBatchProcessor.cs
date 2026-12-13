#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI.Ingest
{
    internal sealed class IngestBatchProcessor
    {
        private readonly CardIngestService _service;
        private readonly IngestTaskCoordinator _tasks;
        public IngestBatchProcessor(CardIngestService service, IngestTaskCoordinator? tasks = null)
        { _service = service; _tasks = tasks ?? IngestTaskCoordinator.Shared; }

        public async Task CompleteAsync(IngestSession session, SorterOptions options,
            Action<IngestProgress> progress, CancellationToken cancellation, SettingsService? settings = null)
        {
            _tasks.Register(_service, session);
            session.VerificationState = IngestVerificationState.Skipped;
            session.VerificationError = string.Empty;
            // XML 等附件照原收卡选项保留；它们不属于媒体分类，也不应反复出现“继续整理”。
            foreach (var file in session.Files.Where(file => session.Options.CopyAndSort && file.IsCopied
                && !SorterService.SupportsExtension(file.CopyDestination)))
                file.SortHandled = true;
            if (session.Options.CopyAndSort && !session.Files.Any(file => file.IsCopied && !file.SortHandled))
                session.SortStatus = "本轮没有待分类的媒体；已拷入附件保留原位。";
            if (!session.Options.CopyAndSort) session.SortStatus = "未启用拷贝并整理";
            else foreach (string directory in session.Directories)
            {
                var files = session.Files.Where(file => file.IsCopied && !file.SortHandled
                    && IngestFinalLocations.Within(directory, file.CopyDestination)).ToArray();
                string[] batch = files.Select(file => file.CopyDestination).ToArray();
                if (batch.Length == 0) continue;
                cancellation.ThrowIfCancellationRequested();
                session.SortStatus = "按后缀整理中（仅本轮文件）";
                progress(new(0, 0, string.Empty, session.SortStatus, directory));
                await _service.PersistAsync(session);
                if (session.ManifestError.Length > 0) throw new IOException(session.ManifestError);
                try
                {
                    // 仍持有全应用写租约；新结果只登记位置投影，不登记为撤销清单。
                    await _tasks.MutateAsync(async () =>
                    {
                        var sorter = new SorterService();
                        var batchOptions = WinUiSettings.CopySorter(options);
                        batchOptions.SortByOrientation = false;
                        var result = (ExtensionSortResult)await Task.Run(() => sorter.Run(directory, batchOptions,
                            value => progress(new(value.Percent + 1, 101, value.Message, "按后缀整理", directory)),
                            _ => { }, () => cancellation.IsCancellationRequested, batch));
                        if (result.LocationRecordPath.Length > 0)
                            session.SortManifestPaths.Add(result.LocationRecordPath);
                        foreach (ExtensionSortOutcome outcome in result.Outcomes)
                        {
                            var file = files.First(item => IngestFinalLocations.Comparer.Equals(item.CopyDestination, outcome.Source));
                            // 仅完整移动成功才标记完成；失败保留源位置及逐项错误供重试。
                            file.SortHandled = outcome.Copied;
                            file.SortError = outcome.Error;
                            if (outcome.Copied) file.Destination = outcome.Target;
                        }
                        session.SortStatus = result.Message;
                        if (result.EnumerationErrors.Count > 0)
                            session.SortStatus += " " + string.Join("；", result.EnumerationErrors);
                        _tasks.Remember(directory, string.Empty);
                        if (settings is not null)
                        {
                            var snapshot = settings.Snapshot;
                            snapshot.Sorter.LastRoot = directory;
                            snapshot.Sorter.LastManifestPath = string.Empty;
                            try { settings.Save(snapshot); }
                            catch (Exception error) { session.SortStatus += "；设置未保存：" + error.Message; }
                        }
                        return result;
                    }, cancellation, "收卡后台整理");
                }
                catch (Exception error)
                {
                    session.SortStatus = "整理未完成：" + error.Message;
                    foreach (var file in files.Where(file => !file.SortHandled)) file.SortError = error.Message;
                    throw;
                }
            }
            await _service.PersistAsync(session);
            session.VerificationState = IngestVerificationState.Skipped;
            session.VerificationError = string.Empty;
            await _service.PersistAsync(session);
            progress(new(1, 1, string.Empty, "本批已结束", session.Directories.LastOrDefault() ?? string.Empty));
        }
    }
}
