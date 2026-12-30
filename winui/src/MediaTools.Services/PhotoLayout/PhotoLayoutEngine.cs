#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaTools.Services.PhotoLayout;

public static class PhotoLayoutEngine
{
    private sealed class PhotoOpRequest
    {
        public PhotoWire Photo { get; set; } = new();
        public string AspectRatio { get; set; } = "0";
        public string Factor { get; set; } = "0";
    }
    private sealed class PhotoOpResponse { public PhotoResult Photo { get; set; } = new(); }
    private sealed class RotationRequest { public string Degrees { get; set; } = "0"; }
    private sealed class RotationResponse { public double Degrees { get; set; } }
    private sealed class PhotosRequest { public PhotoWire[] Photos { get; set; } = []; }
    private sealed class GroupDto
    {
        public string Key { get; set; } = string.Empty;
        public int[] MemberIndices { get; set; } = [];
        public BoundsResult Bounds { get; set; } = new();
    }
    private sealed class GroupsResponse { public GroupDto[] Groups { get; set; } = []; }
    private sealed class TouchRequest { public PhotoWire First { get; set; } = new(); public PhotoWire Second { get; set; } = new(); }
    private sealed class TouchResponse { public bool Touching { get; set; } }
    private sealed class SnapRequest
    {
        public PhotoWire Moving { get; set; } = new();
        public PhotoWire[] Source { get; set; } = [];
        public string Threshold { get; set; } = "0";
    }
    private sealed class SnapDto
    {
        public string NeighborId { get; set; } = string.Empty;
        public int Direction { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Distance { get; set; }
    }
    private sealed class SnapResponse { public bool Found { get; set; } public SnapDto Snap { get; set; } = new(); }
    private sealed class GroupSnapRequest
    {
        public PhotoWire[] MovingGroup { get; set; } = [];
        public PhotoWire[] Source { get; set; } = [];
        public string Threshold { get; set; } = "0";
    }
    private sealed class GroupSnapResponse { public bool Found { get; set; } public double DeltaX { get; set; } public double DeltaY { get; set; } }
    private sealed class InsertionRequest
    {
        public PhotoWire?[] Source { get; set; } = [];
        public string DropX { get; set; } = "0";
        public string DropY { get; set; } = "0";
        public string Threshold { get; set; } = "0";
        public string TargetWidth { get; set; } = "0";
        public string TargetHeight { get; set; } = "0";
    }
    private sealed class InsertionDto
    {
        public int Direction { get; set; }
        public double Seam { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public string[] ShiftedPhotoIds { get; set; } = [];
    }
    private sealed class InsertionResponse { public bool Found { get; set; } public InsertionDto Insertion { get; set; } = new(); }

    public static void SetCropAspectRatio(PhotoLayoutPhoto photo, double aspectRatio)
    {
        if (!double.IsFinite(aspectRatio)) throw new ArgumentOutOfRangeException(nameof(aspectRatio));
        PhotoOpResponse response = PhotoNativeBridge.Execute<PhotoOpRequest, PhotoOpResponse>(
            "photo.layout.crop", new PhotoOpRequest
            {
                Photo = PhotoWire.From(photo),
                AspectRatio = PhotoNativeBridge.D(aspectRatio)
            });
        PhotoResult.Apply(response.Photo, photo);
    }

    public static void ScalePhoto(PhotoLayoutPhoto photo, double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0) throw new ArgumentOutOfRangeException(nameof(factor));
        PhotoOpResponse response = PhotoNativeBridge.Execute<PhotoOpRequest, PhotoOpResponse>(
            "photo.layout.scale", new PhotoOpRequest
            {
                Photo = PhotoWire.From(photo),
                Factor = PhotoNativeBridge.D(factor)
            });
        PhotoResult.Apply(response.Photo, photo);
    }

    public static double NormalizeRotation(double degrees)
    {
        RotationResponse response = PhotoNativeBridge.Execute<RotationRequest, RotationResponse>(
            "photo.layout.normalize-rotation", new RotationRequest { Degrees = PhotoNativeBridge.D(degrees) });
        return response.Degrees;
    }

    public static IReadOnlyList<PhotoLayoutGroup> GetGroups(IEnumerable<PhotoLayoutPhoto> source)
    {
        PhotoLayoutPhoto[] photos = source.ToArray();
        GroupsResponse response = PhotoNativeBridge.Execute<PhotosRequest, GroupsResponse>(
            "photo.layout.groups", new PhotosRequest { Photos = photos.Select(PhotoWire.From).ToArray() });
        return response.Groups.Select(group =>
        {
            PhotoLayoutPhoto[] members = group.MemberIndices.Select(index => photos[index]).ToArray();
            Guid key = string.IsNullOrEmpty(group.Key) ? Guid.Empty : Guid.Parse(group.Key);
            return new PhotoLayoutGroup(key, members, group.Bounds.ToBounds());
        }).ToArray();
    }

    public static PhotoLayoutBounds BoundsOf(IEnumerable<PhotoLayoutPhoto> source)
    {
        try
        {
            BoundsResult response = PhotoNativeBridge.Execute<PhotosRequest, BoundsResult>(
                "photo.layout.bounds-of", new PhotosRequest { Photos = source.Select(PhotoWire.From).ToArray() });
            return response.ToBounds();
        }
        catch (PhotoNativeException error)
        {
            throw new ArgumentException(error.Message, nameof(source));
        }
    }

    public static bool TryFindSnap(PhotoLayoutPhoto moving, IEnumerable<PhotoLayoutPhoto> source, double threshold,
        out PhotoLayoutSnap snap)
    {
        SnapResponse response = PhotoNativeBridge.Execute<SnapRequest, SnapResponse>(
            "photo.layout.find-snap", new SnapRequest
            {
                Moving = PhotoWire.From(moving),
                Source = source.Select(PhotoWire.From).ToArray(),
                Threshold = PhotoNativeBridge.D(threshold)
            });
        if (!response.Found)
        {
            snap = default;
            return false;
        }
        SnapDto value = response.Snap;
        snap = new PhotoLayoutSnap(
            string.IsNullOrEmpty(value.NeighborId) ? Guid.Empty : Guid.Parse(value.NeighborId),
            (PhotoLayoutDirection)value.Direction, value.X, value.Y, value.Distance);
        return true;
    }

    public static bool TryFindGroupSnap(IReadOnlyCollection<PhotoLayoutPhoto> movingGroup,
        IEnumerable<PhotoLayoutPhoto> source, double threshold, out (double DeltaX, double DeltaY) delta)
    {
        GroupSnapResponse response = PhotoNativeBridge.Execute<GroupSnapRequest, GroupSnapResponse>(
            "photo.layout.find-group-snap", new GroupSnapRequest
            {
                MovingGroup = movingGroup.Select(PhotoWire.From).ToArray(),
                Source = source.Select(PhotoWire.From).ToArray(),
                Threshold = PhotoNativeBridge.D(threshold)
            });
        delta = response.Found ? (response.DeltaX, response.DeltaY) : default;
        return response.Found;
    }

    public static bool TryFindInsertion(IEnumerable<PhotoLayoutPhoto> source, double dropX, double dropY,
        double threshold, double targetWidth, double targetHeight, out PhotoLayoutInsertion insertion)
    {
        InsertionResponse response = PhotoNativeBridge.Execute<InsertionRequest, InsertionResponse>(
            "photo.layout.find-insertion", new InsertionRequest
            {
                Source = source.Select(photo => (PhotoWire?)PhotoWire.From(photo)).ToArray(),
                DropX = PhotoNativeBridge.D(dropX),
                DropY = PhotoNativeBridge.D(dropY),
                Threshold = PhotoNativeBridge.D(threshold),
                TargetWidth = PhotoNativeBridge.D(targetWidth),
                TargetHeight = PhotoNativeBridge.D(targetHeight)
            });
        if (!response.Found)
        {
            insertion = default;
            return false;
        }
        InsertionDto value = response.Insertion;
        insertion = new PhotoLayoutInsertion(
            (PhotoLayoutDirection)value.Direction,
            value.Seam,
            value.X,
            value.Y,
            value.ShiftedPhotoIds.Select(id => string.IsNullOrEmpty(id) ? Guid.Empty : Guid.Parse(id)).ToArray());
        return true;
    }

    public static bool AreTouching(PhotoLayoutPhoto first, PhotoLayoutPhoto second)
    {
        TouchResponse response = PhotoNativeBridge.Execute<TouchRequest, TouchResponse>(
            "photo.layout.touching", new TouchRequest { First = PhotoWire.From(first), Second = PhotoWire.From(second) });
        return response.Touching;
    }
}
