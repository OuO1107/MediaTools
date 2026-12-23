#nullable enable

using System;
using System.Diagnostics;
using System.Threading.Tasks;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Settings
{
    /// <summary>偏好先更新会话，后台合并落盘。需要回滚外部操作的设置仍同步提交。</summary>
    public sealed class SettingsService
    {
        private readonly JsonSettingsStore? _store;
        private readonly object _gate = new();
        private readonly object _writer = new();
        private WinUiSettings _current;
        private WinUiSettings _saved;
        private Task? _worker;
        private Exception? _deferredError;

        public string? LoadError { get; }
        public bool CanSave => _store is not null && LoadError is null;
        public string? FilePath => _store?.FilePath;
        public WinUiSettings Snapshot { get { lock (_gate) return _current.Snapshot(); } }
        public event Action<Exception>? DeferredSaveFailed;

        public SettingsService(JsonSettingsStore store)
        {
            _store = store;
            // 异常由 App 转成只读状态并在设置页显示，绝不默默覆盖坏文件。
            _current = _saved = store.Read();
        }

        private SettingsService(string loadError)
        {
            LoadError = loadError;
            _current = _saved = new WinUiSettings();
        }

        public static SettingsService ReadOnly(string error) => new SettingsService(error);

        public void ReloadFromStore()
        {
            if (_store is null) return;
            lock (_writer)
            lock (_gate)
            {
                var reloaded = _store.Read();
                _current = _saved = reloaded;
                _deferredError = null;
            }
        }

        private WinUiSettings Prepare(WinUiSettings settings, out WinUiSettings edited)
        {
            if (!CanSave) throw new InvalidOperationException("设置尚未成功读取，不能覆盖原文件。");
            edited = settings.Copy();
            edited.Normalize();
            return settings.Baseline is { } before ? JsonSettingsStore.Merge(before, edited, _current) : edited;
        }

        public void Save(WinUiSettings settings)
        {
            lock (_writer)
            lock (_gate)
            {
                var candidate = Prepare(settings, out var edited);
                _current = _saved = _store!.Commit(_saved, candidate);
                settings.Baseline = edited;
                _deferredError = null;
            }
        }

        public void SaveDeferred(WinUiSettings settings)
        {
            lock (_gate)
            {
                _current = Prepare(settings, out var edited);
                settings.Baseline = edited;
                _worker ??= Task.Run(WritePendingAsync);
            }
        }

        private async Task WritePendingAsync()
        {
            while (true)
            {
                await Task.Delay(120).ConfigureAwait(false);
                Exception? failure = null;
                lock (_writer)
                {
                    WinUiSettings sending;
                    lock (_gate)
                    {
                        if (ReferenceEquals(_current, _saved)) { _worker = null; return; }
                        sending = _current;
                    }
                    WinUiSettings? committed = null;
                    try
                    {
                        // 刷盘期间不持会话锁。晚到的编辑仅把增量叠到磁盘已合并的新版本上。
                        committed = _store!.Commit(_saved, sending);
                        lock (_gate)
                        {
                            _saved = committed;
                            _current = ReferenceEquals(_current, sending) ? committed
                                : JsonSettingsStore.Merge(sending, _current, committed);
                            _deferredError = null;
                        }
                    }
                    catch (Exception error)
                    {
                        lock (_gate)
                        {
                            // 失败版本已被更新：下一轮用完整的新快照提交，不丢掉在途编辑。
                            if (committed is null && !ReferenceEquals(_current, sending)) continue;
                            _current = _saved;
                            failure = _deferredError = error;
                        }
                    }
                }
                if (failure is not null)
                {
                    try { DeferredSaveFailed?.Invoke(failure); }
                    catch (Exception error) { Debug.WriteLine("[WinUI.Settings.Notify] " + error); }
                }
                lock (_gate)
                {
                    if (ReferenceEquals(_current, _saved)) { _worker = null; return; }
                }
            }
        }

        public async Task FlushAsync()
        {
            while (true)
            {
                Task? worker;
                lock (_gate)
                {
                    worker = _worker;
                    if (worker is null)
                    {
                        if (_deferredError is not null) throw _deferredError;
                        return;
                    }
                }
                await worker.ConfigureAwait(false);
            }
        }

        public SorterOptions CreateSorterOptions()
        {
            var saved = Snapshot;
            SorterOptions options = saved.Sorter;
            options.EnableDirectMl = saved.GpuAccelerationEnabled && options.EnableDirectMl;
            options.OnnxModelPath = string.IsNullOrWhiteSpace(saved.OnnxModelPath)
                ? options.OnnxModelPath : saved.OnnxModelPath;
            options.FfprobePath = saved.Tools.FfprobePath;
            if (!string.IsNullOrWhiteSpace(saved.Tools.FfmpegPath)) options.FfmpegPath = saved.Tools.FfmpegPath;
            return options;
        }
    }
}
