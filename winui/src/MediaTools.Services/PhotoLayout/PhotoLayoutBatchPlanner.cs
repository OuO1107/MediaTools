#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaTools.Services.PhotoLayout;

public enum PhotoLayoutOrientation
{
    Horizontal,
    Vertical
}

public sealed record PhotoLayoutBatchValidation(
    bool IsCompatible,
    bool CanHorizontal,
    bool CanVertical,
    PhotoLayoutOrientation DefaultOrientation,
    IReadOnlyList<Guid> IncompatiblePhotoIds,
    string Message);

public static class PhotoLayoutBatchPlanner
{
    public static PhotoLayoutBatchValidation Validate(IEnumerable<PhotoLayoutPhoto> source)
    {
        PhotoLayoutPhoto[] photos = source.ToArray();
        if (photos.Length == 0)
            return new(false, false, false, PhotoLayoutOrientation.Horizontal, [], "请先导入照片。");

        PhotoLayoutPhoto[] invalid = photos.Where(photo => photo.PixelWidth <= 0 || photo.PixelHeight <= 0).ToArray();
        if (invalid.Length > 0)
            return new(false, false, false, PhotoLayoutOrientation.Horizontal, invalid.Select(photo => photo.Id).ToArray(),
                "有照片无法读取尺寸，请检查文件后重试。");

        bool sameHeight = photos.Select(photo => photo.PixelHeight).Distinct().Count() == 1;
        bool sameWidth = photos.Select(photo => photo.PixelWidth).Distinct().Count() == 1;
        bool sameRatio = photos.Skip(1).All(photo => SameAspectRatio(photos[0], photo));
        bool canHorizontal = sameHeight || sameRatio;
        bool canVertical = sameWidth || sameRatio;
        if (!canHorizontal && !canVertical)
        {
            return new(false, false, false, PhotoLayoutOrientation.Horizontal, photos.Skip(1).Select(photo => photo.Id).ToArray(),
                "这些照片尺寸不匹配。需要全部同高、全部同宽，或全部保持相同比例。");
        }

        PhotoLayoutOrientation defaultOrientation = canHorizontal
            ? PhotoLayoutOrientation.Horizontal
            : PhotoLayoutOrientation.Vertical;
        return new(true, canHorizontal, canVertical, defaultOrientation, [], string.Empty);
    }

    public static void ApplyLayout(IList<PhotoLayoutPhoto> photos, PhotoLayoutOrientation orientation)
    {
        PhotoLayoutBatchValidation validation = Validate(photos);
        if (!validation.IsCompatible)
            throw new InvalidOperationException(validation.Message);
        if (orientation == PhotoLayoutOrientation.Horizontal && !validation.CanHorizontal
            || orientation == PhotoLayoutOrientation.Vertical && !validation.CanVertical)
            throw new InvalidOperationException("当前照片尺寸不支持所选拼接方向。");

        double offset = 0;
        if (orientation == PhotoLayoutOrientation.Horizontal)
        {
            int height = photos.Min(photo => photo.PixelHeight);
            foreach (PhotoLayoutPhoto photo in photos)
            {
                double scale = (double)height / photo.PixelHeight;
                photo.Width = photo.PixelWidth * scale;
                photo.Height = height;
                photo.X = offset;
                photo.Y = 0;
                offset += photo.Width;
                ResetPhotoEdits(photo);
            }
            return;
        }

        int width = photos.Min(photo => photo.PixelWidth);
        foreach (PhotoLayoutPhoto photo in photos)
        {
            double scale = (double)width / photo.PixelWidth;
            photo.Width = width;
            photo.Height = photo.PixelHeight * scale;
            photo.X = 0;
            photo.Y = offset;
            offset += photo.Height;
            ResetPhotoEdits(photo);
        }
    }

    private static bool SameAspectRatio(PhotoLayoutPhoto first, PhotoLayoutPhoto second)
    {
        double firstRatio = (double)first.PixelWidth / first.PixelHeight;
        double secondRatio = (double)second.PixelWidth / second.PixelHeight;
        return Math.Abs(firstRatio - secondRatio) <= Math.Max(firstRatio, secondRatio) * 0.000001;
    }

    private static void ResetPhotoEdits(PhotoLayoutPhoto photo)
    {
        photo.CropAspectRatio = 0;
        photo.ImageScale = 1;
        photo.ImageOffsetX = 0;
        photo.ImageOffsetY = 0;
        photo.RotationDegrees = 0;
    }
}
