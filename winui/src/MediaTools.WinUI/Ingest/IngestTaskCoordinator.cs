#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using MediaTools.Services.Ingest;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;

namespace MediaTools.WinUI.Ingest
{
    // 收卡后台、手动整理、原有撤销共用一把生命周期锁；校验持有可被写任务打断的只读租约。
    internal sealed class IngestTaskCoordinator
    {
        public static IngestTaskCoordinator Shared { get; } = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _sync = new();
        private readonly List<(CardIngestService Service, IngestSession Session)> _sessions = new();
        private CancellationTokenSource? _reader;
        private readonly Dictionary<long, string> _writerNames = new();
        private long _writerSequence;
        private int _writers;
        public bool IsMutating { get { lock (_sync) return _writers > 0; } }
        public string ActiveTaskName
        {
            get
            {
                lock (_sync)
                {
                    using var names = _writerNames.Values.GetEnumerator();
                    return names.MoveNext() ? names.Current : string.Empty;
                }
            }
        }
        public string RecentRoot { get; private set; } = string.Empty;
        public string RecentManifest { get; private set; } = string.Empty;
        public bool RecentUndone { get; private set; }
        public int Revision { get; private set; }
        public event Action? Changed;

        public void Register(CardIngestService service, IngestSession session)
        {
            lock (_sync)
            {
                if (_sessions.Exists(item => ReferenceEquals(item.Session, session))) return;
                // 重读同一批次替换旧实例，避免随后持久化时旧实例覆盖新结果。
                _sessions.RemoveAll(item => item.Session.Id == session.Id);
                if (session.ReadOnly) return;
                _sessions.Add((service, session));
                // 界面只提供最近批次，已落账的旧会话不应无限保留。重载时再按持久化位置恢复。
                if (_sessions.Count > 32) _sessions.RemoveAt(0);
            }
        }

        private (CardIngestService Service, IngestSession Session)[] Sessions
        {
            get { lock (_sync) return _sessions.ToArray(); }
        }

        public void Remember(string root, string manifest, bool undone = false)
        {
            RecentRoot = root;
            RecentManifest = manifest;
            RecentUndone = undone;
            Revision++;
            Notify();
        }

        internal string NotificationError { get; private set; } = string.Empty;
        private void Notify()
        {
            if (Changed is not Action changed) return;
            foreach (Action handler in changed.GetInvocationList())
            {
                try { handler(); }
                catch (Exception error)
                {
                    NotificationError = error.Message;
                    System.Diagnostics.Trace.TraceWarning("收卡状态通知失败：" + error);
                }
            }
        }

        public async Task<T> MutateAsync<T>(Func<Task<T>> operation, CancellationToken cancellation, string taskName = "后台整理")
        {
            long writerId;
            lock (_sync)
            {
                writerId = ++_writerSequence;
                _writerNames.Add(writerId, taskName);
                _writers++;
            }
            bool entered = false;
            int before = 0;
            try
            {
                lock (_sync) _reader?.Cancel();
                Notify();
                await _gate.WaitAsync(cancellation);
                entered = true;
                before = Revision;
                return await operation();
            }
            finally
            {
                try
                {
                    if (entered && before != Revision && RecentRoot.Length != 0)
                    {
                        string root = RecentRoot, manifest = RecentManifest;
                        var snapshot = Sessions;
                        await Task.Run(async () =>
                        {
                            var affected = IngestNativeBridge.Execute<IngestNativeBridge.CoordinatorAffectedRequest, IngestNativeBridge.CoordinatorAffectedResponse>(
                                "ingest.coordinator.affected", new IngestNativeBridge.CoordinatorAffectedRequest
                                {
                                    Root = root, Manifest = manifest,
                                    Sessions = snapshot.Select(item => new IngestNativeBridge.CoordinatorSessionDto
                                    {
                                        Files = item.Session.Files.Select(file => new IngestNativeBridge.CoordinatorFileDto
                                        {
                                            IsCopied = file.IsCopied, SortHandled = file.SortHandled,
                                            PublishedPath = file.PublishedPath, PublishedIdentity = file.PublishedIdentity,
                                            SortManifestPaths = item.Session.SortManifestPaths.ToArray()
                                        }).ToArray()
                                    }).ToArray()
                                });
                            foreach (int index in affected.Indices)
                            {
                                if (index >= 0 && index < snapshot.Length)
                                    await snapshot[index].Service.PersistAsync(snapshot[index].Session).ConfigureAwait(false);
                            }
                        });
                    }
                }
                finally
                {
                    if (entered) _gate.Release();
                    lock (_sync)
                    {
                        _writerNames.Remove(writerId);
                        _writers--;
                    }
                    Notify();
                }
            }
        }

        public async Task VerifyAsync(CardIngestService service, IngestSession session,
            Action<IngestProgress> progress, CancellationToken cancellation)
        {
            Register(service, session);
            await _gate.WaitAsync(cancellation);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            try
            {
                lock (_sync)
                {
                    _reader = linked;
                    if (_writers > 0) linked.Cancel();
                }
                IngestFinalLocations.Refresh(session);
                if (session.SortProjectionError.Length > 0)
                {
                    session.VerificationState = IngestVerificationState.Incomplete;
                    session.VerificationError = "校验未完成：" + session.SortProjectionError;
                    await service.PersistAsync(session);
                    return;
                }
                await service.VerifyAsync(session, progress, linked.Token, cancellation);
            }
            finally
            {
                lock (_sync) _reader = null;
                _gate.Release();
            }
        }

        public Task<SortResult> SortAsync(string root, SorterOptions options,
            IReadOnlyCollection<string>? onlyFiles, Action<SortProgress> progress, Action<string> log,
            CancellationToken cancellation) => SortAsync(new SorterService(), root, options, onlyFiles, progress, log, cancellation);

        // 页面仅传入本批预扫描实例；检查点、清单关联及共享写租约仍统一在此收口。
        public Task<SortResult> SortAsync(SorterService sorter, string root, SorterOptions options,
            IReadOnlyCollection<string>? onlyFiles, Action<SortProgress> progress, Action<string> log,
            CancellationToken cancellation) => MutateAsync(async () =>
        {
            try
            {
                SortResult result = await Task.Run(() =>
                {
                    var owned = Sessions.Select(item => (item.Service, item.Session,
                        Files: item.Session.Files.Where(file => file.IsCopied && IngestFinalLocations.Within(root, file.PublishedPath)
                            && (onlyFiles is null || onlyFiles.Contains(file.PublishedPath, IngestFinalLocations.Comparer))
                            && System.IO.File.Exists(file.PublishedPath) && IngestFileIdentity.Read(file.PublishedPath) == file.PublishedIdentity).ToArray()))
                        .Where(item => item.Files.Length > 0).ToArray();
                    bool checkpointed = false;
                    void Checkpoint()
                    {
                        if (checkpointed || string.IsNullOrWhiteSpace(sorter.LastManifestPath)) return;
                        foreach (var item in owned)
                        {
                            foreach (var file in item.Files) IngestFinalLocations.Bind(item.Session, file, sorter.LastManifestPath);
                            item.Service.PersistAsync(item.Session).GetAwaiter().GetResult();
                            if (item.Session.ManifestError.Length > 0) throw new System.IO.IOException(item.Session.ManifestError);
                        }
                        checkpointed = true;
                    }
                    return sorter.Run(root, options, value => { Checkpoint(); progress(value); },
                        message => { Checkpoint(); log(message); }, () => cancellation.IsCancellationRequested, onlyFiles!);
                });
                foreach (var item in Sessions) IngestFinalLocations.RememberCandidates(item.Session, result);
                return result;
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(sorter.LastManifestPath))
                {
                    Remember(root, sorter.LastManifestPath);
                }
                else if (!string.IsNullOrWhiteSpace(sorter.LastUndoRecordPath))
                {
                    Remember(root, sorter.LastUndoRecordPath);
                }
                else if (!options.SortByOrientation && !options.DryRun) Remember(root, string.Empty);
            }
        }, cancellation, "素材整理");
    }
}
