#nullable enable

using System;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Settings
{
    /// <summary>只在落盘成功后推进会话快照；页面重建不会重置设置。</summary>
    public sealed class SettingsService
    {
        private readonly JsonSettingsStore? _store;
        private WinUiSettings _current = new WinUiSettings();

        public string? LoadError { get; }
        public bool CanSave => _store is not null && LoadError is null;
        public string? FilePath => _store?.FilePath;
        public WinUiSettings Snapshot => _current.Copy();

        public SettingsService(JsonSettingsStore store)
        {
            _store = store;
            // 异常由 App 转成只读状态并在设置页显示，绝不默默覆盖坏文件。
            _current = store.Load();
        }

        private SettingsService(string loadError)
        {
            LoadError = loadError;
        }

        public static SettingsService ReadOnly(string error) => new SettingsService(error);

        public void Save(WinUiSettings settings)
        {
            if (!CanSave)
            {
                throw new InvalidOperationException("设置尚未成功读取，不能覆盖原文件。");
            }
            var candidate = settings.Copy();
            candidate.Normalize();
            _store!.Save(candidate);
            _current = candidate;
        }

        // 段 2 可直接交给 SorterService；本段不运行服务，不碰任何素材。
        public SorterOptions CreateSorterOptions()
        {
            SorterOptions options = WinUiSettings.CopySorter(_current.Sorter);
            options.EnableDirectMl = _current.GpuAccelerationEnabled && options.EnableDirectMl;
            options.OnnxModelPath = string.IsNullOrWhiteSpace(_current.OnnxModelPath)
                ? options.OnnxModelPath : _current.OnnxModelPath;
            options.FfprobePath = _current.Tools.FfprobePath;
            if (!string.IsNullOrWhiteSpace(_current.Tools.FfmpegPath)) options.FfmpegPath = _current.Tools.FfmpegPath;
            options.DeleteOriginalsAfterVerify = false;
            return options;
        }
    }
}
