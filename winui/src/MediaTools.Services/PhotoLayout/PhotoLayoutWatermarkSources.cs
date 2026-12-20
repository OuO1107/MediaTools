#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaTools.Services.Watermark;

namespace MediaTools.Services.PhotoLayout;

public sealed record PhotoLayoutWatermarkSource(string Label, string Path, double Opacity);

public static class PhotoLayoutWatermarkSourceCatalog
{
    public static IReadOnlyList<PhotoLayoutWatermarkSource> Build(WatermarkOptions options, PhotoLayoutWatermark watermark)
    {
        var sources = new List<PhotoLayoutWatermarkSource>();
        foreach (WatermarkPreset preset in options.Presets ?? [])
        {
            Add(preset, false);
            Add(preset, true);
        }
        if (!string.IsNullOrWhiteSpace(watermark.SourcePath) && File.Exists(watermark.SourcePath)
            && !sources.Any(source => string.Equals(source.Path, watermark.SourcePath, StringComparison.OrdinalIgnoreCase)))
            sources.Add(new("导入水印 · " + Path.GetFileName(watermark.SourcePath), watermark.SourcePath, watermark.Opacity));
        return sources;

        void Add(WatermarkPreset preset, bool portrait)
        {
            string path = WatermarkPresetStore.FilePath(preset, portrait);
            if (path.Length == 0 || !File.Exists(path)) return;
            string orientation = portrait ? "竖版" : "横版";
            sources.Add(new(preset.Name + " · " + orientation, path, preset.Opacity));
        }
    }
}
