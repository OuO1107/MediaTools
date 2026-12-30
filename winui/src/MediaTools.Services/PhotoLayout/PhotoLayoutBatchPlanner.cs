#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaTools.Services.PhotoLayout;

public enum PhotoLayoutOrientation
{
    Horizontal,
    Vertical,
    Grid,
    Justified
}

public sealed record PhotoLayoutOptions(
    PhotoLayoutOrientation Mode = PhotoLayoutOrientation.Horizontal,
    int OutputWidth = 0,
    int Gap = 0,
    int Rows = 0,
    int Columns = 0);

public sealed record PhotoLayoutBatchValidation(
    bool IsCompatible,
    bool CanHorizontal,
    bool CanVertical,
    PhotoLayoutOrientation DefaultOrientation,
    IReadOnlyList<Guid> IncompatiblePhotoIds,
    string Message);

public static class PhotoLayoutBatchPlanner
{
    private sealed class ValidateRequest { public PhotoWire?[] Photos { get; set; } = []; }
    private sealed class ValidateResponse
    {
        public bool IsCompatible { get; set; }
        public bool CanHorizontal { get; set; }
        public bool CanVertical { get; set; }
        public int DefaultOrientation { get; set; }
        public string[] IncompatiblePhotoIds { get; set; } = [];
        public string Message { get; set; } = string.Empty;
    }
    private sealed class GridRequest { public int Count { get; set; } public int Rows { get; set; } public int Columns { get; set; } }
    private sealed class GridResponse { public int Rows { get; set; } public int Columns { get; set; } }
    private sealed class OptionsWire
    {
        public int Mode { get; set; }
        public int OutputWidth { get; set; }
        public int Gap { get; set; }
        public int Rows { get; set; }
        public int Columns { get; set; }
    }
    private sealed class ComputeRequest
    {
        public PhotoWire?[] Photos { get; set; } = [];
        public OptionsWire? Options { get; set; }
    }
    private sealed class ComputeResponse
    {
        public BoundsResult[] Tiles { get; set; } = [];
        public BoundsResult Canvas { get; set; } = new();
    }

    public static PhotoLayoutBatchValidation Validate(IEnumerable<PhotoLayoutPhoto?>? source)
    {
        PhotoWire?[] wires = (source ?? []).Select(photo => photo is null ? null : PhotoWire.From(photo)).ToArray();
        ValidateResponse response = PhotoNativeBridge.Execute<ValidateRequest, ValidateResponse>(
            "photo.layout.validate", new ValidateRequest { Photos = wires });
        Guid[] ids = response.IncompatiblePhotoIds
            .Select(id => string.IsNullOrEmpty(id) ? Guid.Empty : Guid.Parse(id))
            .ToArray();
        return new(response.IsCompatible, response.CanHorizontal, response.CanVertical,
            (PhotoLayoutOrientation)response.DefaultOrientation, ids, response.Message ?? string.Empty);
    }

    public static (int Rows, int Columns) ResolveGrid(int count, int rows, int columns)
    {
        GridResponse response = PhotoNativeBridge.Execute<GridRequest, GridResponse>(
            "photo.layout.resolve-grid", new GridRequest { Count = count, Rows = rows, Columns = columns });
        return (response.Rows, response.Columns);
    }

    public static PhotoLayoutBounds[] Plan(IReadOnlyList<PhotoLayoutPhoto?>? photos, PhotoLayoutOptions? options)
    {
        ComputeResponse response = Compute(photos, options);
        return response.Tiles.Select(tile => tile.ToBounds()).ToArray();
    }

    public static void ApplyLayout(IList<PhotoLayoutPhoto>? photos, PhotoLayoutOrientation orientation)
        => ApplyLayout(photos, new PhotoLayoutOptions(orientation));

    public static PhotoLayoutBounds ApplyLayout(IList<PhotoLayoutPhoto>? photos, PhotoLayoutOptions? options)
    {
        if (photos is null) return default;
        PhotoLayoutPhoto?[] snapshot = photos.Select(photo => (PhotoLayoutPhoto?)photo).ToArray();
        ComputeResponse response = Compute(snapshot, options);
        for (int index = 0; index < response.Tiles.Length; index++)
        {
            if (photos[index] is not { } photo) continue;
            BoundsResult tile = response.Tiles[index];
            photo.X = tile.Left;
            photo.Y = tile.Top;
            photo.Width = tile.Width;
            photo.Height = tile.Height;
        }
        return response.Canvas.ToBounds();
    }

    private static ComputeResponse Compute(IReadOnlyList<PhotoLayoutPhoto?>? photos, PhotoLayoutOptions? options)
    {
        var request = new ComputeRequest
        {
            Photos = (photos ?? []).Select(photo => photo is null ? null : PhotoWire.From(photo)).ToArray(),
            Options = options is null ? null : new OptionsWire
            {
                Mode = (int)options.Mode,
                OutputWidth = options.OutputWidth,
                Gap = options.Gap,
                Rows = options.Rows,
                Columns = options.Columns
            }
        };
        return PhotoNativeBridge.Execute<ComputeRequest, ComputeResponse>("photo.layout.compute", request);
    }
}
