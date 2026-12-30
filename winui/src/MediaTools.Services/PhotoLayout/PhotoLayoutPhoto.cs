#nullable enable
using System;
using System.Collections.Generic;

namespace MediaTools.Services.PhotoLayout;

public sealed class PhotoLayoutPhoto
{
    private sealed class CopyRequest
    {
        public PhotoWire Photo { get; set; } = new();
        public int Mode { get; set; }
    }
    private sealed class CopyResult
    {
        public string Id { get; set; } = string.Empty;
        public string SourcePath { get; set; } = string.Empty;
        public string X { get; set; } = "0";
        public string Y { get; set; } = "0";
        public string Width { get; set; } = "0";
        public string Height { get; set; } = "0";
        public int PixelWidth { get; set; }
        public int PixelHeight { get; set; }
        public string CropAspectRatio { get; set; } = "0";
        public string ImageScale { get; set; } = "1";
        public string ImageOffsetX { get; set; } = "0";
        public string ImageOffsetY { get; set; } = "0";
        public string RotationDegrees { get; set; } = "0";
    }
    private sealed class CopyResponse { public CopyResult Photo { get; set; } = new(); }

    public Guid Id { get; set; } = Guid.NewGuid();
    public string SourcePath { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public double CropAspectRatio { get; set; }
    public double ImageScale { get; set; } = 1;
    public double ImageOffsetX { get; set; }
    public double ImageOffsetY { get; set; }
    public double RotationDegrees { get; set; }
    public double CenterX => X + Width / 2;
    public double CenterY => Y + Height / 2;

    // 导出线程持有独立副本。网格的取景倍率只在网格内生效，原图上的编辑值保留。
    public PhotoLayoutPhoto CopyForExport(PhotoLayoutOrientation mode)
    {
        CopyResponse response = PhotoNativeBridge.Execute<CopyRequest, CopyResponse>(
            "photo.layout.copy-for-export", new CopyRequest
            {
                Photo = PhotoWire.From(this),
                Mode = (int)mode
            });
        CopyResult value = response.Photo;
        return new PhotoLayoutPhoto
        {
            Id = string.IsNullOrEmpty(value.Id) ? Guid.Empty : Guid.Parse(value.Id),
            SourcePath = value.SourcePath ?? string.Empty,
            X = PhotoNativeBridge.P(value.X),
            Y = PhotoNativeBridge.P(value.Y),
            Width = PhotoNativeBridge.P(value.Width),
            Height = PhotoNativeBridge.P(value.Height),
            PixelWidth = value.PixelWidth,
            PixelHeight = value.PixelHeight,
            CropAspectRatio = PhotoNativeBridge.P(value.CropAspectRatio),
            ImageScale = PhotoNativeBridge.P(value.ImageScale),
            ImageOffsetX = PhotoNativeBridge.P(value.ImageOffsetX),
            ImageOffsetY = PhotoNativeBridge.P(value.ImageOffsetY),
            RotationDegrees = PhotoNativeBridge.P(value.RotationDegrees)
        };
    }
}

public readonly record struct PhotoLayoutBounds(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
    public double CenterX => Left + Width / 2;
    public double CenterY => Top + Height / 2;
}

public sealed record PhotoLayoutGroup(Guid Key, IReadOnlyList<PhotoLayoutPhoto> Photos, PhotoLayoutBounds Bounds)
{
    // 旧画布每单位对应 10 像素，新拼版按实际像素排版。
    public double PixelsPerUnit { get; init; } = 10;
}

public enum PhotoLayoutDirection
{
    Left,
    Right,
    Up,
    Down
}

public readonly record struct PhotoLayoutSnap(Guid NeighborId, PhotoLayoutDirection Direction, double X, double Y, double Distance);

public readonly record struct PhotoLayoutInsertion(PhotoLayoutDirection Direction, double Seam, double X, double Y,
    IReadOnlyList<Guid> ShiftedPhotoIds);
