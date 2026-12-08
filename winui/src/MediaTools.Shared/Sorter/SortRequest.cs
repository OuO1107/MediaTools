#nullable enable
using System.Collections.Generic;
using MediaTools.Core.Settings;

namespace MediaTools.Modules.Sorter;

public enum SortMode { Fast = 0, Accurate = 1 }

public sealed class SortRequest
{
    public string Root { get; init; } = string.Empty;
    public SortMode Mode { get; init; } = SortMode.Accurate;
    public bool DryRun { get; init; }
    public bool FixWrongRotation { get; init; }
    public string ModelPath { get; init; } = string.Empty;
    public string FfmpegPath { get; init; } = string.Empty;
    public string FfprobePath { get; init; } = string.Empty;
    public bool EnableDirectMl { get; init; } = true;
    public int GroupMode { get; init; }
    public IReadOnlyCollection<string>? OnlyFiles { get; init; }

    public SorterOptions ToOptions() => new()
    {
        OrientationMode = (int)Mode, GroupMode = GroupMode, DryRun = DryRun,
        FixWrongRotation = FixWrongRotation, OnnxModelPath = ModelPath,
        FfmpegPath = FfmpegPath, EnableDirectMl = EnableDirectMl
    };
}
