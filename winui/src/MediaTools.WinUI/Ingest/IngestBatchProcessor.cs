#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Settings;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI.Ingest
{
    internal sealed class IngestBatchProcessor
    {
        private readonly CardIngestService _service;
        private readonly IngestTaskCoordinator _tasks;
        public IngestBatchProcessor(CardIngestService service, IngestTaskCoordinator? tasks = null)
        {
            _service = service;
            _tasks = tasks ?? IngestTaskCoordinator.Shared;
        }

        public async Task CompleteAsync(IngestSession session, SorterOptions options,
            Action<IngestProgress> progress, CancellationToken cancellation, SettingsService? settings = null)
        {
            _tasks.Register(_service, session);
            if (session.Options.CopyAndSort)
            {
                foreach (string directory in session.Directories)
                {
                    string[] batch = session.Files.Where(file => file.IsCopied && !file.SortHandled
                        && IngestFinalLocations.Within(directory, file.CopyDestination))
                        .Select(file => file.CopyDestination).ToArray();
                    if (batch.Length == 0) continue;
                    cancellation.ThrowIfCancellationRequested();
                    session.SortStatus = "整理进行中（仅本轮文件）";
                    progress(new(0, 0, string.Empty, session.SortStatus, directory));
                    await _service.PersistAsync(session);
                    if (session.ManifestError.Length > 0) throw new IOException(session.ManifestError);
                    int manifestsBefore = session.SortManifestPaths.Count;
                    try
                    {
                        var result = await _tasks.SortAsync(directory, WinUiSettings.CopySorter(options), batch,
                            value => progress(new(value.Percent + 1, 101, value.Message, "后台整理", directory)),
                            _ => { }, cancellation);
                        session.SortStatus = result.Success ? "整理完成（仅本轮文件）" : "整理已结束：" + result.Message;
                    }
                    catch (Exception error)
                    {
                        session.SortStatus = "整理未完成：" + error.Message;
                        if (session.SortManifestPaths.Count == manifestsBefore) throw;
                    }
                    finally
                    {
                        // 部分成功不重跑；最终位置按已确认动作还原，未确认动作必须停在未完成。
                        if (session.SortManifestPaths.Count > manifestsBefore)
                            foreach (IngestFile file in session.Files.Where(file => batch.Contains(file.CopyDestination, IngestFinalLocations.Comparer)))
                                file.SortHandled = true;
                        if (settings is not null && _tasks.RecentManifest.Length > 0)
                        {
                            var snapshot = settings.Snapshot;
                            snapshot.Sorter.LastRoot = _tasks.RecentRoot;
                            snapshot.Sorter.LastManifestPath = _tasks.RecentManifest;
                            try { settings.Save(snapshot); }
                            catch (Exception error) { session.SortStatus += "；最近撤销索引未保存：" + error.Message; }
                        }
                        await _service.PersistAsync(session);
                    }
                }
            }
            else session.SortStatus = "未启用拷贝并整理";
            // 即使整理部分失败，也只核验可确认的实际位置；有 Pending 则明确未完成，不假过。
            await _tasks.VerifyAsync(_service, session, progress, cancellation);
        }
    }
}
