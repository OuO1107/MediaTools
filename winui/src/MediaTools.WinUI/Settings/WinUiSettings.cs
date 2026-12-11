#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaTools.Core.Settings;

namespace MediaTools.WinUI.Settings
{
    /// <summary>新宿主自己的设置；只复用已存在的整理字段，不读取旧版配置。</summary>
    public sealed class WinUiSettings
    {
        public int Version { get; set; } = 1;
        public string ThemeMode { get; set; } = "System";
        public bool FollowAccentColor { get; set; } = true;
        public string CustomAccentColor { get; set; } = AccentColorSettings.DefaultColor;
        public bool GpuAccelerationEnabled { get; set; } = true;
        public string OnnxModelPath { get; set; } = string.Empty;
        public StartupOptions Startup { get; set; } = new StartupOptions();
        public ToolOptions Tools { get; set; } = new ToolOptions();
        // 并行页面或较新宿主添加的段不能在本页改主题时丢掉。
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalSettings { get; set; }
        public bool SorterOpenOutputFolder { get; set; } = true;
        public bool IngestOpenOutputFolder { get; set; } = true;
        public bool IngestCopyXml { get; set; }
        public bool IngestCopyAndSort { get; set; } = true;
        public SorterOptions Sorter { get; set; } = new SorterOptions();
        public StudioShellOptions Shell { get; set; } = new StudioShellOptions();
        public WorkspaceOptions Workspace { get; set; } = new WorkspaceOptions();
        public UpdateOptions Updates { get; set; } = new UpdateOptions();

        public void Normalize()
        {
            if (ThemeMode is not ("System" or "Light" or "Dark"))
            {
                ThemeMode = "System";
            }

            CustomAccentColor = AccentColorSettings.Normalize(CustomAccentColor, AccentColorSettings.DefaultColor);
            OnnxModelPath = OnnxModelPath?.Trim() ?? string.Empty;
            Startup ??= new StartupOptions();
            Tools ??= new ToolOptions();
            Tools.PythonPath = Tools.PythonPath?.Trim() ?? string.Empty;
            Tools.FfprobePath = Tools.FfprobePath?.Trim() ?? string.Empty;
            Tools.FfmpegPath = Tools.FfmpegPath?.Trim() ?? string.Empty;
            Sorter ??= new SorterOptions();
            Sorter.OrientationMode = Sorter.OrientationMode == 1 ? 1 : 0;
            Sorter.GroupMode = Sorter.GroupMode is >= 0 and <= 2 ? Sorter.GroupMode : 0;
            Sorter.Workers = Math.Clamp(Sorter.Workers, 1, 32);
            Sorter.AccurateSamples = Sorter.AccurateSamples is 3 or 5 or 8 or 10
                ? Sorter.AccurateSamples : 5;
            Sorter.LastRoot ??= string.Empty;
            Sorter.LastManifestPath ??= string.Empty;
            Shell ??= new StudioShellOptions();
            if (Shell.LastPage is not ("home" or "ingest" or "sorter" or "timeline" or "lut" or "bosskey" or "settings")) Shell.LastPage = "home";
            Shell.Width = double.IsFinite(Shell.Width) ? Math.Clamp(Shell.Width, 480, 3840) : 1180;
            Shell.Height = double.IsFinite(Shell.Height) ? Math.Clamp(Shell.Height, 360, 2160) : 800;
            Workspace ??= new WorkspaceOptions();
            Workspace.DraftRoot = Workspace.DraftRoot?.Trim() ?? string.Empty;
            Workspace.LastSelectedDraft = Workspace.LastSelectedDraft?.Trim() ?? string.Empty;
            Workspace.LutPath = Workspace.LutPath?.Trim() ?? string.Empty;
            Workspace.ReferencePath = Workspace.ReferencePath?.Trim() ?? string.Empty;
            Workspace.IngestDestinationRoot = Workspace.IngestDestinationRoot?.Trim() ?? string.Empty;
            Updates ??= new UpdateOptions();
            if (Updates.Channel is not ("Stable" or "Prerelease")) Updates.Channel = "Stable";
            Updates.SkippedVersion ??= string.Empty;
        }

        public WinUiSettings Copy()
        {
            return new WinUiSettings
            {
                Version = Version,
                ThemeMode = ThemeMode,
                FollowAccentColor = FollowAccentColor,
                CustomAccentColor = CustomAccentColor,
                GpuAccelerationEnabled = GpuAccelerationEnabled,
                OnnxModelPath = OnnxModelPath,
                Startup = new StartupOptions
                {
                    StartWithWindows = Startup?.StartWithWindows ?? false,
                    StartMinimized = Startup?.StartMinimized ?? false,
                    MinimizeToTrayOnClose = Startup?.MinimizeToTrayOnClose ?? true
                },
                Tools = new ToolOptions
                {
                    PythonPath = Tools?.PythonPath ?? string.Empty,
                    FfprobePath = Tools?.FfprobePath ?? string.Empty,
                    FfmpegPath = Tools?.FfmpegPath ?? string.Empty
                },
                AdditionalSettings = AdditionalSettings is null ? null
                    : new Dictionary<string, JsonElement>(AdditionalSettings),
                SorterOpenOutputFolder = SorterOpenOutputFolder,
                IngestOpenOutputFolder = IngestOpenOutputFolder,
                IngestCopyXml = IngestCopyXml,
                IngestCopyAndSort = IngestCopyAndSort,
                Shell = (Shell ?? new StudioShellOptions()).Copy(),
                Workspace = (Workspace ?? new WorkspaceOptions()).Copy(),
                Updates = (Updates ?? new UpdateOptions()).Copy(),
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
                DeleteOriginalsAfterVerify = source.DeleteOriginalsAfterVerify,
                FixWrongRotation = source.FixWrongRotation,
                OnnxModelPath = source.OnnxModelPath,
                FfmpegPath = source.FfmpegPath,
                EnableDirectMl = source.EnableDirectMl
            };
        }
    }

    public sealed class StudioShellOptions
    {
        public string LastPage { get; set; } = "home";
        public double Width { get; set; } = 1180;
        public double Height { get; set; } = 800;
        public bool Maximized { get; set; }
        public bool NarrowPaneOpen { get; set; }
        public StudioShellOptions Copy() => (StudioShellOptions)MemberwiseClone();
    }

    public sealed class WorkspaceOptions
    {
        public string DraftRoot { get; set; } = string.Empty;
        public string IngestDestinationRoot { get; set; } = string.Empty;
        public string LastSelectedDraft { get; set; } = string.Empty;
        public string LutPath { get; set; } = string.Empty;
        public string ReferencePath { get; set; } = string.Empty;
        public WorkspaceOptions Copy() => (WorkspaceOptions)MemberwiseClone();
    }

    public sealed class UpdateOptions
    {
        public bool AutoCheckUpdates { get; set; } = true;
        public string Channel { get; set; } = "Stable";
        public string SkippedVersion { get; set; } = string.Empty;
        public UpdateOptions Copy() => (UpdateOptions)MemberwiseClone();
    }
}
