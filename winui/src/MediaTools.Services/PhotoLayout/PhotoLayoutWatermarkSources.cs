#nullable enable
using System.Collections.Generic;
using System.Linq;
using MediaTools.Services.Watermark;

namespace MediaTools.Services.PhotoLayout;

public sealed record PhotoLayoutWatermarkSource(string Label, string Path, double Opacity);

public static class PhotoLayoutWatermarkSourceCatalog
{
    private sealed class SourceRequest
    {
        public WatermarkOptionsWire PresetOptions { get; set; } = new();
        public PhotoWatermarkWire Watermark { get; set; } = new();
        public string WatermarksRoot { get; set; } = string.Empty;
    }
    private sealed class SourceDto
    {
        public string Label { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public double Opacity { get; set; }
    }
    private sealed class SourceResponse { public SourceDto[] Sources { get; set; } = []; }

    public static IReadOnlyList<PhotoLayoutWatermarkSource> Build(WatermarkOptions options, PhotoLayoutWatermark watermark)
    {
        SourceResponse response = PhotoNativeBridge.Execute<SourceRequest, SourceResponse>(
            "photo.layout.watermark.sources", new SourceRequest
            {
                PresetOptions = WatermarkNativeMapping.From(options),
                Watermark = PhotoWatermarkWire.From(watermark),
                WatermarksRoot = WatermarkPresetStore.BaseRoot
            });
        return response.Sources
            .Select(source => new PhotoLayoutWatermarkSource(source.Label, source.Path, source.Opacity))
            .ToArray();
    }
}
