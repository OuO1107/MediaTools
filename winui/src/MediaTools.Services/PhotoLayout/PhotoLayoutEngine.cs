#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaTools.Services.PhotoLayout;

public static class PhotoLayoutEngine
{
    private const double ContactTolerance = 0.75;

    public static void SetCropAspectRatio(PhotoLayoutPhoto photo, double aspectRatio)
    {
        if (!double.IsFinite(aspectRatio)) throw new ArgumentOutOfRangeException(nameof(aspectRatio));
        if (aspectRatio <= 0)
        {
            photo.CropAspectRatio = 0;
            return;
        }

        double width = Math.Max(1, photo.Width);
        double height = Math.Max(1, photo.Height);
        double centerX = photo.CenterX;
        double centerY = photo.CenterY;
        if (width / height > aspectRatio) width = height * aspectRatio;
        else height = width / aspectRatio;
        photo.X = centerX - width / 2;
        photo.Y = centerY - height / 2;
        photo.Width = width;
        photo.Height = height;
        photo.CropAspectRatio = aspectRatio;
    }

    public static void ScalePhoto(PhotoLayoutPhoto photo, double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0) throw new ArgumentOutOfRangeException(nameof(factor));
        double width = Math.Max(1, photo.Width * factor);
        double height = Math.Max(1, photo.Height * factor);
        if (photo.CropAspectRatio > 0)
        {
            width = Math.Max(1, width);
            height = width / photo.CropAspectRatio;
        }
        double centerX = photo.CenterX;
        double centerY = photo.CenterY;
        photo.X = centerX - width / 2;
        photo.Y = centerY - height / 2;
        photo.Width = width;
        photo.Height = height;
    }

    public static double NormalizeRotation(double degrees)
    {
        if (!double.IsFinite(degrees)) return 0;
        double normalized = degrees % 360;
        return normalized < 0 ? normalized + 360 : normalized;
    }

    public static IReadOnlyList<PhotoLayoutGroup> GetGroups(IEnumerable<PhotoLayoutPhoto> source)
    {
        PhotoLayoutPhoto[] photos = source.Where(photo => photo.Width > 0 && photo.Height > 0).ToArray();
        var groups = new List<PhotoLayoutGroup>();
        var visited = new HashSet<Guid>();
        foreach (PhotoLayoutPhoto start in photos)
        {
            if (!visited.Add(start.Id)) continue;
            var members = new List<PhotoLayoutPhoto> { start };
            var pending = new Queue<PhotoLayoutPhoto>();
            pending.Enqueue(start);
            while (pending.Count > 0)
            {
                PhotoLayoutPhoto current = pending.Dequeue();
                foreach (PhotoLayoutPhoto candidate in photos)
                {
                    if (visited.Contains(candidate.Id) || !AreTouching(current, candidate)) continue;
                    visited.Add(candidate.Id);
                    members.Add(candidate);
                    pending.Enqueue(candidate);
                }
            }
            groups.Add(new(start.Id, members, BoundsOf(members)));
        }
        return groups.OrderBy(group => group.Bounds.Top).ThenBy(group => group.Bounds.Left).ToArray();
    }

    public static PhotoLayoutBounds BoundsOf(IEnumerable<PhotoLayoutPhoto> source)
    {
        PhotoLayoutPhoto[] photos = source.ToArray();
        if (photos.Length == 0) throw new ArgumentException("至少需要一张照片。", nameof(source));
        double left = photos.Min(photo => photo.X);
        double top = photos.Min(photo => photo.Y);
        double right = photos.Max(photo => photo.X + photo.Width);
        double bottom = photos.Max(photo => photo.Y + photo.Height);
        return new(left, top, right - left, bottom - top);
    }

    public static bool TryFindSnap(PhotoLayoutPhoto moving, IEnumerable<PhotoLayoutPhoto> source, double threshold,
        out PhotoLayoutSnap snap)
    {
        PhotoLayoutSnap? best = null;
        foreach (PhotoLayoutPhoto other in source)
        {
            if (other.Id == moving.Id) continue;
            Consider(other, PhotoLayoutDirection.Right, other.X + other.Width, other.CenterY - moving.Height / 2,
                Math.Abs(moving.X - (other.X + other.Width)), Math.Abs(moving.CenterY - other.CenterY), moving, threshold, ref best);
            Consider(other, PhotoLayoutDirection.Left, other.X - moving.Width, other.CenterY - moving.Height / 2,
                Math.Abs(moving.X + moving.Width - other.X), Math.Abs(moving.CenterY - other.CenterY), moving, threshold, ref best);
            Consider(other, PhotoLayoutDirection.Down, other.CenterX - moving.Width / 2, other.Y + other.Height,
                Math.Abs(moving.Y - (other.Y + other.Height)), Math.Abs(moving.CenterX - other.CenterX), moving, threshold, ref best);
            Consider(other, PhotoLayoutDirection.Up, other.CenterX - moving.Width / 2, other.Y - moving.Height,
                Math.Abs(moving.Y + moving.Height - other.Y), Math.Abs(moving.CenterX - other.CenterX), moving, threshold, ref best);
        }
        snap = best ?? default;
        return best.HasValue;
    }

    public static bool TryFindGroupSnap(IReadOnlyCollection<PhotoLayoutPhoto> movingGroup,
        IEnumerable<PhotoLayoutPhoto> source, double threshold, out (double DeltaX, double DeltaY) delta)
    {
        HashSet<Guid> movingIds = movingGroup.Select(photo => photo.Id).ToHashSet();
        PhotoLayoutSnap? best = null;
        PhotoLayoutPhoto? bestPhoto = null;
        foreach (PhotoLayoutPhoto member in movingGroup)
        {
            if (!TryFindSnap(member, source.Where(photo => !movingIds.Contains(photo.Id)), threshold, out PhotoLayoutSnap candidate)) continue;
            if (best is null || candidate.Distance < best.Value.Distance)
            {
                best = candidate;
                bestPhoto = member;
            }
        }
        if (best is null || bestPhoto is null)
        {
            delta = default;
            return false;
        }
        delta = (best.Value.X - bestPhoto.X, best.Value.Y - bestPhoto.Y);
        return true;
    }

    public static bool TryFindInsertion(IEnumerable<PhotoLayoutPhoto> source, double dropX, double dropY,
        double threshold, double targetWidth, double targetHeight, out PhotoLayoutInsertion insertion)
    {
        PhotoLayoutPhoto[] photos = source.ToArray();
        PhotoLayoutInsertion? best = null;
        double bestDistance = double.MaxValue;
        foreach (PhotoLayoutGroup group in GetGroups(photos))
        {
            foreach (PhotoLayoutPhoto first in group.Photos)
            foreach (PhotoLayoutPhoto second in group.Photos)
            {
                if (Math.Abs(first.X + first.Width - second.X) <= ContactTolerance)
                {
                    double low = Math.Max(first.Y, second.Y);
                    double high = Math.Min(first.Y + first.Height, second.Y + second.Height);
                    double distance = Math.Abs(dropX - (first.X + first.Width));
                    if (high > low && distance <= threshold && dropY >= low - threshold && dropY <= high + threshold && distance < bestDistance)
                    {
                        double seam = (first.X + first.Width + second.X) / 2;
                        double centerY = (first.CenterY + second.CenterY) / 2;
                        PhotoLayoutPhoto[] shifted = group.Photos.Where(photo => photo.X >= seam - ContactTolerance).ToArray();
                        best = new(PhotoLayoutDirection.Right, seam, seam, centerY - targetHeight / 2,
                            shifted.Select(photo => photo.Id).ToArray());
                        bestDistance = distance;
                    }
                }
                if (Math.Abs(second.X + second.Width - first.X) <= ContactTolerance)
                {
                    double low = Math.Max(first.Y, second.Y);
                    double high = Math.Min(first.Y + first.Height, second.Y + second.Height);
                    double distance = Math.Abs(dropX - (second.X + second.Width));
                    if (high > low && distance <= threshold && dropY >= low - threshold && dropY <= high + threshold && distance < bestDistance)
                    {
                        double seam = (second.X + second.Width + first.X) / 2;
                        double centerY = (first.CenterY + second.CenterY) / 2;
                        PhotoLayoutPhoto[] shifted = group.Photos.Where(photo => photo.X >= seam - ContactTolerance).ToArray();
                        best = new(PhotoLayoutDirection.Left, seam, seam, centerY - targetHeight / 2,
                            shifted.Select(photo => photo.Id).ToArray());
                        bestDistance = distance;
                    }
                }
                if (Math.Abs(first.Y + first.Height - second.Y) <= ContactTolerance)
                {
                    double low = Math.Max(first.X, second.X);
                    double high = Math.Min(first.X + first.Width, second.X + second.Width);
                    double distance = Math.Abs(dropY - (first.Y + first.Height));
                    if (high > low && distance <= threshold && dropX >= low - threshold && dropX <= high + threshold && distance < bestDistance)
                    {
                        double seam = (first.Y + first.Height + second.Y) / 2;
                        double centerX = (first.CenterX + second.CenterX) / 2;
                        PhotoLayoutPhoto[] shifted = group.Photos.Where(photo => photo.Y >= seam - ContactTolerance).ToArray();
                        best = new(PhotoLayoutDirection.Down, seam, centerX - targetWidth / 2, seam,
                            shifted.Select(photo => photo.Id).ToArray());
                        bestDistance = distance;
                    }
                }
                if (Math.Abs(second.Y + second.Height - first.Y) <= ContactTolerance)
                {
                    double low = Math.Max(first.X, second.X);
                    double high = Math.Min(first.X + first.Width, second.X + second.Width);
                    double distance = Math.Abs(dropY - (second.Y + second.Height));
                    if (high > low && distance <= threshold && dropX >= low - threshold && dropX <= high + threshold && distance < bestDistance)
                    {
                        double seam = (second.Y + second.Height + first.Y) / 2;
                        double centerX = (first.CenterX + second.CenterX) / 2;
                        PhotoLayoutPhoto[] shifted = group.Photos.Where(photo => photo.Y >= seam - ContactTolerance).ToArray();
                        best = new(PhotoLayoutDirection.Up, seam, centerX - targetWidth / 2, seam,
                            shifted.Select(photo => photo.Id).ToArray());
                        bestDistance = distance;
                    }
                }
            }
        }
        insertion = best ?? default;
        return best.HasValue;
    }

    public static bool AreTouching(PhotoLayoutPhoto first, PhotoLayoutPhoto second)
    {
        bool horizontal = Math.Abs(first.X + first.Width - second.X) <= ContactTolerance
            || Math.Abs(second.X + second.Width - first.X) <= ContactTolerance;
        double verticalOverlap = Math.Min(first.Y + first.Height, second.Y + second.Height) - Math.Max(first.Y, second.Y);
        if (horizontal && verticalOverlap > ContactTolerance) return true;

        bool vertical = Math.Abs(first.Y + first.Height - second.Y) <= ContactTolerance
            || Math.Abs(second.Y + second.Height - first.Y) <= ContactTolerance;
        double horizontalOverlap = Math.Min(first.X + first.Width, second.X + second.Width) - Math.Max(first.X, second.X);
        return vertical && horizontalOverlap > ContactTolerance;
    }

    private static void Consider(PhotoLayoutPhoto other, PhotoLayoutDirection direction, double x, double y,
        double edgeDistance, double centerDistance, PhotoLayoutPhoto moving, double threshold, ref PhotoLayoutSnap? best)
    {
        double overlap = direction is PhotoLayoutDirection.Left or PhotoLayoutDirection.Right
            ? Math.Min(moving.Y + moving.Height, other.Y + other.Height) - Math.Max(moving.Y, other.Y)
            : Math.Min(moving.X + moving.Width, other.X + other.Width) - Math.Max(moving.X, other.X);
        double maxCenterDistance = (direction is PhotoLayoutDirection.Left or PhotoLayoutDirection.Right
            ? moving.Height + other.Height : moving.Width + other.Width) / 2 + threshold;
        if (edgeDistance > threshold || overlap <= -threshold || centerDistance > maxCenterDistance) return;
        double score = edgeDistance + centerDistance * 0.08;
        if (best is null || score < best.Value.Distance)
            best = new(other.Id, direction, x, y, score);
    }
}
