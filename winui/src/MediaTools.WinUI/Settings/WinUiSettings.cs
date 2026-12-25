#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaTools.Core.Settings;
using MediaTools.Services.Watermark;

namespace MediaTools.WinUI.Settings
{
    public sealed class ToolInstallationRecord
    {
        public string Path { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public DateTimeOffset VerifiedAt { get; set; }

        public ToolInstallationRecord Copy() => (ToolInstallationRecord)MemberwiseClone();
    }

    public sealed class LegacyPendingBinding
    {
        public int Index { get; set; }
        public string Reason { get; set; } = "";
        public string Title { get; set; } = "";
        public string ProcessPath { get; set; } = "";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public JsonElement Original { get; set; }
        public string ResolvedBindingId { get; set; } = "";
        public override string ToString() => $"{Index + 1}. {Title} · {Reason}";
        public LegacyPendingBinding Copy() => (LegacyPendingBinding)MemberwiseClone();
    }

    public sealed class LegacyMigrationRecord
    {
        public string SourcePath { get; set; } = "";
        public string OriginalJson { get; set; } = "";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public JsonElement BossKeyCandidate { get; set; }
        public bool HotkeyNeedsRebind { get; set; }
        public bool StartupHandoffPending { get; set; }
        public LegacyPendingBinding[] PendingBindings { get; set; } = Array.Empty<LegacyPendingBinding>();
        internal void Validate()
        {
            if (PendingBindings is null || Array.Exists(PendingBindings, item => item is null))
                throw new InvalidDataException("旧设置待迁移绑定包含空列表或空项，已切换为只读，原文件未改动。");
        }

        public LegacyMigrationRecord Copy()
        {
            Validate();
            var copy = (LegacyMigrationRecord)MemberwiseClone();
            copy.PendingBindings = Array.ConvertAll(PendingBindings, item => item.Copy());
            return copy;
        }
    }

    public sealed class WinUiSettings
    {
        public LegacyMigrationRecord? LegacyMigration { get; set; }
        public ResolveOptions Resolve { get; set; } = new();
        public int Version { get; set; } = 1;
        public string ThemeMode { get; set; } = "System";
        public bool FollowAccentColor { get; set; } = true;
        public string CustomAccentColor { get; set; } = AccentColorSettings.DefaultColor;
        public string UiFontFamily { get; set; } = string.Empty;
        public bool GpuAccelerationEnabled { get; set; } = true;
        public string OnnxModelPath { get; set; } = string.Empty;
        public string OnnxRuntimePath { get; set; } = string.Empty;
        public Dictionary<string, ToolInstallationRecord> ToolInstallations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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
        public WatermarkOptions Watermark { get; set; } = new();
        public FormatConvertOptions FormatConvert { get; set; } = new();
        public AiAccessOptions AiAccess { get; set; } = new();

        // 仅可编辑的快照引用初始版本，内部版本不可变，不写入 JSON。
        internal WinUiSettings? Baseline { get; set; }
        internal WinUiSettings Snapshot()
        {
            var copy = Copy();
            copy.Baseline = this;
            return copy;
        }

        public void Normalize()
        {
            LegacyMigration?.Validate();
            if (ThemeMode is not ("System" or "Light" or "Dark"))
            {
                ThemeMode = "System";
            }

            CustomAccentColor = AccentColorSettings.Normalize(CustomAccentColor, AccentColorSettings.DefaultColor);
            UiFontFamily = UiFontCatalog.NormalizeFontFamily(UiFontFamily);
            OnnxModelPath = OnnxModelPath?.Trim() ?? string.Empty;
            OnnxRuntimePath = OnnxRuntimePath?.Trim() ?? string.Empty;
            ToolInstallations ??= new(StringComparer.OrdinalIgnoreCase);
            foreach (string id in ToolInstallations.Keys.ToArray())
            {
                ToolInstallationRecord? record = ToolInstallations[id];
                if (record is null) { ToolInstallations.Remove(id); continue; }
                record.Path = record.Path?.Trim() ?? string.Empty;
                record.Version = record.Version?.Trim() ?? string.Empty;
            }
            Startup ??= new StartupOptions();
            Tools ??= new ToolOptions();
            Tools.PythonPath = Tools.PythonPath?.Trim() ?? string.Empty;
            Tools.FfprobePath = Tools.FfprobePath?.Trim() ?? string.Empty;
            Tools.FfmpegPath = Tools.FfmpegPath?.Trim() ?? string.Empty;
            Tools.MpvPath = Tools.MpvPath?.Trim() ?? string.Empty;
            Tools.ParseVideoPath = Tools.ParseVideoPath?.Trim() ?? string.Empty;
            ToolPathSettings.NormalizeMpvPath(this);
            Sorter ??= new SorterOptions();
            Resolve ??= new ResolveOptions();
            Sorter.OrientationMode = Sorter.OrientationMode == 1 ? 1 : 0;
            Sorter.GroupMode = Sorter.GroupMode is >= 0 and <= 2 ? Sorter.GroupMode : 0;
            Sorter.Workers = Math.Clamp(Sorter.Workers, 1, 32);
            Sorter.AccurateSamples = Sorter.AccurateSamples is 3 or 5 or 8 or 10
                ? Sorter.AccurateSamples : 5;
            Sorter.HorizontalFolderName = NormalizeFolderName(Sorter.HorizontalFolderName, "横版素材");
            Sorter.VerticalFolderName = NormalizeFolderName(Sorter.VerticalFolderName, "竖版素材");
            Sorter.LastRoot ??= string.Empty;
            Sorter.LastManifestPath ??= string.Empty;
            Shell ??= new StudioShellOptions();
            if (Shell.LastPage is not ("home" or "ingest" or "sorter" or "timeline" or "lut" or "watermark" or "photolayout" or "convert" or "bosskey" or "assetparser" or "settings")) Shell.LastPage = "home";
            Shell.Width = double.IsFinite(Shell.Width) ? Math.Clamp(Shell.Width, 480, 3840) : 1180;
            Shell.Height = double.IsFinite(Shell.Height) ? Math.Clamp(Shell.Height, 360, 2160) : 800;
            Workspace ??= new WorkspaceOptions();
            Workspace.DraftRoot = Workspace.DraftRoot?.Trim() ?? string.Empty;
            Workspace.LastSelectedDraft = Workspace.LastSelectedDraft?.Trim() ?? string.Empty;
            Workspace.LutPath = Workspace.LutPath?.Trim() ?? string.Empty;
            Workspace.LutFolder = Workspace.LutFolder?.Trim() ?? string.Empty;
            Workspace.ReferencePath = Workspace.ReferencePath?.Trim() ?? string.Empty;
            Workspace.IngestDestinationRoot = Workspace.IngestDestinationRoot?.Trim() ?? string.Empty;
            Workspace.IngestPathTemplate = string.IsNullOrWhiteSpace(Workspace.IngestPathTemplate)
                ? WorkspaceOptions.DefaultIngestPathTemplate : Workspace.IngestPathTemplate.Trim();
            Workspace.FavoriteLuts = NormalizePathList(Workspace.FavoriteLuts);
            Workspace.RecentLuts = NormalizePathList(Workspace.RecentLuts, 10);
            Updates ??= new UpdateOptions();
            Watermark ??= new();
            Watermark.Normalize();
            FormatConvert ??= new();
            FormatConvert.Normalize();
            AiAccess ??= new();
            AiAccess.Normalize();
            if (Updates.Channel is not ("Stable" or "Prerelease")) Updates.Channel = "Stable";
            Updates.SkippedVersion ??= string.Empty;
            Updates.CheckIntervalHours = Updates.CheckIntervalHours is >= 1 and <= 168 ? Updates.CheckIntervalHours : 6;
        }

        public WinUiSettings Copy()
        {
            return new WinUiSettings
            {
                Version = Version,
                Watermark = Watermark?.Copy() ?? new(),
                FormatConvert = FormatConvert?.Copy() ?? new(),
                AiAccess = AiAccess?.Copy() ?? new(),
                LegacyMigration = LegacyMigration?.Copy(),
                Resolve = new ResolveOptions { DraftRoot = Resolve.DraftRoot, TimecodeMode = Resolve.TimecodeMode,
                    OutputDirectory = Resolve.OutputDirectory, OpenOutputAfterConvert = Resolve.OpenOutputAfterConvert },
                ThemeMode = ThemeMode,
                FollowAccentColor = FollowAccentColor,
                CustomAccentColor = CustomAccentColor,
                UiFontFamily = UiFontFamily,
                GpuAccelerationEnabled = GpuAccelerationEnabled,
                OnnxModelPath = OnnxModelPath,
                OnnxRuntimePath = OnnxRuntimePath,
                ToolInstallations = ToolInstallations is null
                    ? new(StringComparer.OrdinalIgnoreCase)
                    : ToolInstallations.ToDictionary(pair => pair.Key, pair => pair.Value.Copy(), StringComparer.OrdinalIgnoreCase),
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
                    FfmpegPath = Tools?.FfmpegPath ?? string.Empty,
                    MpvPath = Tools?.MpvPath ?? string.Empty,
                    ParseVideoPath = Tools?.ParseVideoPath ?? string.Empty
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

        private static List<string> NormalizePathList(List<string>? paths, int maxCount = 200)
        {
            var result = new List<string>();
            if (paths is null) return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? raw in paths)
            {
                string trimmed = raw?.Trim() ?? string.Empty;
                if (trimmed.Length == 0) continue;
                if (trimmed.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase))
                {
                    if (!global::MediaTools.Services.Lut.BuiltInLuts.TryGetDescriptorByPath(trimmed, out var preset) || preset is null) continue;
                    trimmed = "builtin:" + preset.Id;
                }
                else
                {
                    if (!Path.IsPathFullyQualified(trimmed) || trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0
                        || trimmed.Contains('*') || trimmed.Contains('?') || !trimmed.EndsWith(".cube", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        trimmed = Path.GetFullPath(trimmed);
                    }
                    catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { continue; }
                }
                if (seen.Add(trimmed))
                {
                    result.Add(trimmed);
                    if (result.Count >= maxCount) break;
                }
            }
            return result;
        }

        // 任务启动时取副本，不能让将来的后台整理读取正在编辑的对象。
        public static SorterOptions CopySorter(SorterOptions source)
        {
            return new SorterOptions
            {
                LastRoot = source.LastRoot,
                LastManifestPath = source.LastManifestPath,
                OrientationMode = source.OrientationMode,
                SortByOrientation = source.SortByOrientation,
                DryRun = source.DryRun,
                FfprobePath = source.FfprobePath,
                GroupMode = source.GroupMode,
                Workers = source.Workers,
                AccurateSamples = source.AccurateSamples,
                DeleteOriginalsAfterVerify = source.DeleteOriginalsAfterVerify,
                FixWrongRotation = source.FixWrongRotation,
                OnnxModelPath = source.OnnxModelPath,
                FfmpegPath = source.FfmpegPath,
                EnableDirectMl = source.EnableDirectMl,
                HorizontalFolderName = source.HorizontalFolderName,
                VerticalFolderName = source.VerticalFolderName
            };
        }

        private static string NormalizeFolderName(string? value, string fallback)
        {
            string name = (value ?? string.Empty).Trim();
            if (name.Length == 0 || name.Length > 255 || name is "." or ".."
                || name.EndsWith(" ", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal))
                return fallback;
            foreach (char character in name)
                if (char.IsControl(character) || "<>:\"/\\|?*".Contains(character)) return fallback;
            return name;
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
        public const string DefaultIngestPathTemplate = @"{年份}{月份}\{年份}{月份}{日期}";
        public string DraftRoot { get; set; } = string.Empty;
        public string IngestDestinationRoot { get; set; } = string.Empty;
        public string IngestPathTemplate { get; set; } = DefaultIngestPathTemplate;
        public string LastSelectedDraft { get; set; } = string.Empty;
        public string LutPath { get; set; } = string.Empty;
        public string LutFolder { get; set; } = string.Empty;
        public string ReferencePath { get; set; } = string.Empty;
        public List<string> FavoriteLuts { get; set; } = new();
        public List<string> RecentLuts { get; set; } = new();
        public WorkspaceOptions Copy()
        {
            var copy = (WorkspaceOptions)MemberwiseClone();
            copy.FavoriteLuts = FavoriteLuts is null ? new List<string>() : new List<string>(FavoriteLuts);
            copy.RecentLuts = RecentLuts is null ? new List<string>() : new List<string>(RecentLuts);
            return copy;
        }
    }

    public sealed class UpdateOptions
    {
        public bool AutoCheckUpdates { get; set; } = true;
        public bool AutoInstallUpdates { get; set; }
        public int CheckIntervalHours { get; set; } = 6;
        public string Channel { get; set; } = "Stable";
        public string SkippedVersion { get; set; } = string.Empty;
        public UpdateOptions Copy() => (UpdateOptions)MemberwiseClone();
    }

    public sealed class FormatConvertOptions
    {
        public string OutputDirectory { get; set; } = string.Empty;
        public bool OpenOutputFolderAfterConvert { get; set; } = true;
        public string PreferredAudioTarget { get; set; } = string.Empty;
        public string PreferredVideoTarget { get; set; } = string.Empty;
        public string PreferredImageTarget { get; set; } = string.Empty;
        public string PreferredEncryptedTarget { get; set; } = "restore";

        public void Normalize()
        {
            OutputDirectory = OutputDirectory?.Trim() ?? string.Empty;
            PreferredAudioTarget = PreferredAudioTarget?.Trim().ToLowerInvariant() ?? string.Empty;
            PreferredVideoTarget = PreferredVideoTarget?.Trim().ToLowerInvariant() ?? string.Empty;
            PreferredImageTarget = PreferredImageTarget?.Trim().ToLowerInvariant() ?? string.Empty;
            string enc = PreferredEncryptedTarget?.Trim().ToLowerInvariant() ?? string.Empty;
            PreferredEncryptedTarget = string.IsNullOrEmpty(enc) ? "restore" : enc;
        }

        public FormatConvertOptions Copy() => (FormatConvertOptions)MemberwiseClone();
    }

    public sealed class AiAccessOptions
    {
        public bool Enabled { get; set; } = false;

        public void Normalize()
        {
        }

        public AiAccessOptions Copy() => (AiAccessOptions)MemberwiseClone();
    }
}
