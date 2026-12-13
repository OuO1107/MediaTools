#nullable enable

using System;
using System.Collections.Generic;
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
                IngestFinalLocations.Refresh(session);
                _sessions.Add((service, session));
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
            Changed?.Invoke();
        }

        public async Task<T> MutateAsync<T>(Func<Task<T>> operation, CancellationToken cancellation, string taskName = "后台整理")
        {
            long writerId;
            lock (_sync)
            {
                writerId = ++_writerSequence;
                _writerNames.Add(writerId, taskName);
                _writers++;
                _reader?.Cancel();
            }
            Changed?.Invoke();
            bool entered = false;
            try
            {
                await _gate.WaitAsync(cancellation);
                entered = true;
                return await operation();
            }
            finally
            {
                try
                {
                    if (entered)
                        foreach (var item in Sessions)
                        {
                            IngestFinalLocations.Refresh(item.Session);
                            await item.Service.PersistAsync(item.Session);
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
                    Changed?.Invoke();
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
                await service.VerifyAsync(session, progress, linked.Token);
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
                    bool checkpointed = false;
                    void Checkpoint()
                    {
                        if (checkpointed || string.IsNullOrWhiteSpace(sorter.LastManifestPath)) return;
                        foreach (var item in Sessions)
                            if (item.Session.Files.Exists(file => IngestFinalLocations.Within(root, file.CopyDestination)))
                            {
                                if (!item.Session.SortManifestPaths.Contains(sorter.LastManifestPath))
                                    item.Session.SortManifestPaths.Add(sorter.LastManifestPath);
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
                    foreach (var item in Sessions)
                        if (item.Session.Files.Exists(file => IngestFinalLocations.Within(root, file.CopyDestination))
                            && !item.Session.SortManifestPaths.Contains(sorter.LastManifestPath))
                            item.Session.SortManifestPaths.Add(sorter.LastManifestPath);
                    Remember(root, sorter.LastManifestPath);
                }
                else if (!options.SortByOrientation && !options.DryRun) Remember(root, string.Empty);
            }
        }, cancellation, "素材整理");
    }
}
