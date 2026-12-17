using MediaTools.Services.PhotoLayout;

internal static class PhotoLayoutEngineSelfTest
{
    private static int _checks;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS {++_checks} {name}");
    }

    public static void Main()
    {
        var crop = new PhotoLayoutPhoto { X = 10, Y = 20, Width = 160, Height = 90, PixelWidth = 160, PixelHeight = 90 };
        PhotoLayoutEngine.SetCropAspectRatio(crop, 4d / 3);
        Check(Math.Abs(crop.Width - 120) < 0.001 && Math.Abs(crop.Height - 90) < 0.001,
            "固定比例裁切不拉伸照片");
        Check(Math.Abs(crop.CenterX - 90) < 0.001 && Math.Abs(crop.CenterY - 65) < 0.001,
            "切换裁切比例保持中心位置");
        PhotoLayoutEngine.ScalePhoto(crop, 1.5);
        Check(Math.Abs(crop.Width / crop.Height - 4d / 3) < 0.001, "等比例缩放保持裁切比例");
        PhotoLayoutEngine.SetCropAspectRatio(crop, 0);
        Check(crop.CropAspectRatio == 0, "自由裁切解除比例锁定");
        foreach (double ratio in new[]
        {
            160d / 90, 1d, 4d / 3, 3d / 2, 16d / 9, 9d / 16, 21d / 9, 2d / 3, 3d / 4
        })
        {
            PhotoLayoutEngine.SetCropAspectRatio(crop, ratio);
            Check(Math.Abs(crop.Width / crop.Height - ratio) < 0.001, $"裁切比例 {ratio:0.###} 保持不变形");
        }
        PhotoLayoutEngine.SetCropAspectRatio(crop, 0);
        Check(Math.Abs(PhotoLayoutEngine.NormalizeRotation(-45) - 315) < 0.001,
            "自由旋转角度归一化");

        var anchor = new PhotoLayoutPhoto { X = 0, Y = 0, Width = 100, Height = 100 };
        foreach (var pair in new[]
        {
            (new PhotoLayoutPhoto { X = 112, Y = 0, Width = 100, Height = 100 }, PhotoLayoutDirection.Right, 100d, 0d),
            (new PhotoLayoutPhoto { X = -112, Y = 0, Width = 100, Height = 100 }, PhotoLayoutDirection.Left, -100d, 0d),
            (new PhotoLayoutPhoto { X = 0, Y = 112, Width = 100, Height = 100 }, PhotoLayoutDirection.Down, 0d, 100d),
            (new PhotoLayoutPhoto { X = 0, Y = -112, Width = 100, Height = 100 }, PhotoLayoutDirection.Up, 0d, -100d)
        })
        {
            Check(PhotoLayoutEngine.TryFindSnap(pair.Item1, [anchor], 15, out var snap), $"{pair.Item2} 方向识别");
            Check(snap.Direction == pair.Item2 && snap.X == pair.Item3 && snap.Y == pair.Item4, $"{pair.Item2} 无缝落位");
        }

        var left = new PhotoLayoutPhoto { X = 0, Y = 0, Width = 100, Height = 100 };
        var middle = new PhotoLayoutPhoto { X = 100, Y = 0, Width = 100, Height = 100 };
        var loose = new PhotoLayoutPhoto { X = 400, Y = 0, Width = 100, Height = 100 };
        Check(PhotoLayoutEngine.GetGroups([left, middle, loose]).Count == 2, "贴合照片自动成组");
        middle.X = 210;
        Check(PhotoLayoutEngine.GetGroups([left, middle, loose]).Count == 3, "拖开照片拆组");

        middle.X = 100;
        Check(PhotoLayoutEngine.TryFindInsertion([left, middle], 100, 50, 12, 100, 100, out var horizontal), "识别横向接缝");
        middle.X += 100;
        left.X = horizontal.X - 100;
        left.Y = horizontal.Y;
        var insertedHorizontal = new PhotoLayoutPhoto { X = horizontal.X, Y = horizontal.Y, Width = 100, Height = 100 };
        Check(insertedHorizontal.X == left.X + left.Width && middle.X == insertedHorizontal.X + insertedHorizontal.Width,
            "横向插入让位且无缝");

        left = new PhotoLayoutPhoto { X = 0, Y = 0, Width = 100, Height = 100 };
        middle = new PhotoLayoutPhoto { X = 0, Y = 100, Width = 100, Height = 100 };
        Check(PhotoLayoutEngine.TryFindInsertion([left, middle], 50, 100, 12, 100, 100, out var vertical), "识别纵向接缝");
        middle.Y += 100;
        var insertedVertical = new PhotoLayoutPhoto { X = vertical.X, Y = vertical.Y, Width = 100, Height = 100 };
        Check(insertedVertical.Y == left.Y + left.Height && middle.Y == insertedVertical.Y + insertedVertical.Height,
            "纵向插入让位且无缝");

        var sameRatio = new List<PhotoLayoutPhoto>
        {
            new() { PixelWidth = 2400, PixelHeight = 1600 },
            new() { PixelWidth = 1800, PixelHeight = 1200 },
            new() { PixelWidth = 900, PixelHeight = 600 },
            new() { PixelWidth = 600, PixelHeight = 400 },
            new() { PixelWidth = 300, PixelHeight = 200 }
        };
        var sameRatioCheck = PhotoLayoutBatchPlanner.Validate(sameRatio);
        Check(sameRatioCheck.IsCompatible && sameRatioCheck.CanHorizontal && sameRatioCheck.CanVertical
            && sameRatioCheck.DefaultOrientation == PhotoLayoutOrientation.Horizontal,
            "相同比例的不同像素尺寸允许两种方向并默认横拼");
        PhotoLayoutBatchPlanner.ApplyLayout(sameRatio, PhotoLayoutOrientation.Horizontal);
        Check(sameRatio.All(photo => Math.Abs(photo.Height - 200) < 0.001)
            && Math.Abs(sameRatio[0].Width - 300) < 0.001 && Math.Abs(sameRatio[4].Width - 300) < 0.001
            && sameRatio.Zip(sameRatio.Skip(1)).All(pair => Math.Abs(pair.First.X + pair.First.Width - pair.Second.X) < 0.001),
            "横拼按最低分辨率等比排列且无缝");
        PhotoLayoutBatchPlanner.ApplyLayout(sameRatio, PhotoLayoutOrientation.Vertical);
        Check(sameRatio.All(photo => Math.Abs(photo.Width - 300) < 0.001)
            && sameRatio.Zip(sameRatio.Skip(1)).All(pair => Math.Abs(pair.First.Y + pair.First.Height - pair.Second.Y) < 0.001),
            "竖拼按最低分辨率等比排列且无缝");

        var sameHeight = new[]
        {
            new PhotoLayoutPhoto { PixelWidth = 400, PixelHeight = 200 },
            new PhotoLayoutPhoto { PixelWidth = 300, PixelHeight = 200 }
        };
        var sameHeightCheck = PhotoLayoutBatchPlanner.Validate(sameHeight);
        Check(sameHeightCheck.IsCompatible && sameHeightCheck.CanHorizontal && !sameHeightCheck.CanVertical,
            "同高照片只允许横拼");
        PhotoLayoutBatchPlanner.ApplyLayout(sameHeight, PhotoLayoutOrientation.Horizontal);
        Check(sameHeight.All(photo => photo.Height == 200), "同高照片不放大且保持原高度");

        var sameWidth = new[]
        {
            new PhotoLayoutPhoto { PixelWidth = 200, PixelHeight = 400 },
            new PhotoLayoutPhoto { PixelWidth = 200, PixelHeight = 300 }
        };
        var sameWidthCheck = PhotoLayoutBatchPlanner.Validate(sameWidth);
        Check(sameWidthCheck.IsCompatible && !sameWidthCheck.CanHorizontal && sameWidthCheck.CanVertical,
            "同宽照片只允许竖拼");

        var invalidBatch = new[]
        {
            new PhotoLayoutPhoto { PixelWidth = 400, PixelHeight = 200 },
            new PhotoLayoutPhoto { PixelWidth = 200, PixelHeight = 300 },
            new PhotoLayoutPhoto { PixelWidth = 120, PixelHeight = 250 }
        };
        Check(!PhotoLayoutBatchPlanner.Validate(invalidBatch).IsCompatible,
            "无共同边且不同比例时拒绝整批");

        var differentSize = new PhotoLayoutPhoto { X = 0, Y = 112, Width = 80, Height = 80 };
        Check(PhotoLayoutEngine.TryFindSnap(differentSize, [anchor], 15, out var centered)
            && Math.Abs(centered.X - 10) < 0.001 && centered.Y == 100, "不同尺寸照片沿边居中吸附");
        Console.WriteLine($"PASS_PHOTO_LAYOUT_ENGINE checks={_checks}");
    }
}
