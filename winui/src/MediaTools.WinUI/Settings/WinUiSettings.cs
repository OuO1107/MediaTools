#nullable enable

using System;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Settings
{
    /// <summary>新宿主自己的设置；只复用已存在的整理字段，不读取旧版配置。</summary>
    public sealed class WinUiSettings
    {
        public int Version { get; set; } = 1;
        public string ThemeMode { get; set; } = "System";
        public bool SorterOpenOutputFolder { get; set; } = true;
        public bool IngestOpenOutputFolder { get; set; } = true;
        public bool IngestCopyXml { get; set; }
        public bool IngestCopyAndSort { get; set; } = true;
        public SorterOptions Sorter { get; set; } = new SorterOptions();

        public void Normalize()
        {
            if (ThemeMode is not ("System" or "Light" or "Dark"))
            {
                ThemeMode = "System";
            }

            Sorter ??= new SorterOptions();
            Sorter.OrientationMode = Sorter.OrientationMode == 1 ? 1 : 0;
            Sorter.GroupMode = Sorter.GroupMode is >= 0 and <= 2 ? Sorter.GroupMode : 0;
            Sorter.Workers = Math.Clamp(Sorter.Workers, 1, 32);
            Sorter.AccurateSamples = Sorter.AccurateSamples is 3 or 5 or 8 or 10
                ? Sorter.AccurateSamples : 5;
            Sorter.LastRoot ??= string.Empty;
            Sorter.LastManifestPath ??= string.Empty;
        }

        public WinUiSettings Copy()
        {
            return new WinUiSettings
            {
                Version = Version,
                ThemeMode = ThemeMode,
                SorterOpenOutputFolder = SorterOpenOutputFolder,
                IngestOpenOutputFolder = IngestOpenOutputFolder,
                IngestCopyXml = IngestCopyXml,
                IngestCopyAndSort = IngestCopyAndSort,
                Sorter = CopySorter(Sorter ?? new SorterOptions())
            };
        }

        // 任务启动时取副本，不能让将来的后台整理读取正在编辑的对象。
        public static SorterOptions CopySorter(SorterOptions source)
        {
            return new SorterOptions
            {
                LastRoot = source.LastRoot,
                LastManifestPath = source.LastManifestPath,
                OrientationMode = source.OrientationMode,
                GroupMode = source.GroupMode,
                Workers = source.Workers,
                AccurateSamples = source.AccurateSamples,
                DeleteOriginalsAfterVerify = source.DeleteOriginalsAfterVerify
            };
        }
    }
}
