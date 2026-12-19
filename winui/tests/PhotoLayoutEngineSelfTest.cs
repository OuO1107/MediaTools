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
        Check(sameHeightCheck.IsCompatible && sameHeightCheck.CanHorizontal && sameHeightCheck.CanVertical,
            "同高不同宽照片允许横拼和竖拼");
        PhotoLayoutBatchPlanner.ApplyLayout(sameHeight, PhotoLayoutOrientation.Horizontal);
        Check(sameHeight.All(photo => photo.Height == 200), "同高照片不放大且保持原高度");

        var sameWidth = new[]
        {
            new PhotoLayoutPhoto { PixelWidth = 200, PixelHeight = 400 },
            new PhotoLayoutPhoto { PixelWidth = 200, PixelHeight = 300 }
        };
        var sameWidthCheck = PhotoLayoutBatchPlanner.Validate(sameWidth);
        Check(sameWidthCheck.IsCompatible && sameWidthCheck.CanHorizontal && sameWidthCheck.CanVertical,
            "同宽不同高照片允许横拼和竖拼");

        CheckBatchLayouts();

        var differentSize = new PhotoLayoutPhoto { X = 0, Y = 112, Width = 80, Height = 80 };
        Check(PhotoLayoutEngine.TryFindSnap(differentSize, [anchor], 15, out var centered)
            && Math.Abs(centered.X - 10) < 0.001 && centered.Y == 100, "不同尺寸照片沿边居中吸附");
        Console.WriteLine($"PASS_PHOTO_LAYOUT_ENGINE checks={_checks}");
    }

    private static void CheckBatchLayouts()
    {
        var photos = new List<PhotoLayoutPhoto>
        {
            new() { PixelWidth = 720, PixelHeight = 360 },
            new() { PixelWidth = 450, PixelHeight = 300 },
            new() { PixelWidth = 460, PixelHeight = 460 }
        };
        var valid = PhotoLayoutBatchPlanner.Validate(photos);
        Check(valid.IsCompatible && valid.CanHorizontal && valid.CanVertical && valid.IncompatiblePhotoIds.Count == 0,
            "无共同边且不同比例的照片允许两种方向");
        var horizontal = new PhotoLayoutOptions(PhotoLayoutOrientation.Horizontal, OutputWidth: 1380, Gap: 15);
        var tiles = PhotoLayoutBatchPlanner.Plan(photos, horizontal);
        Check(tiles.Length == 3 && tiles[0] == new PhotoLayoutBounds(0, 0, 600, 300)
            && tiles[1] == new PhotoLayoutBounds(615, 0, 450, 300) && tiles[2] == new PhotoLayoutBounds(1080, 0, 300, 300),
            "横拼宽 1380 间距 15，三张图同高且各自保留原比例");
        Check(photos.All(p => p.Width == 0 && p.Height == 0 && p.X == 0 && p.Y == 0), "预排版不改原图位置或大小");
        var canvas = PhotoLayoutBatchPlanner.ApplyLayout(photos, new PhotoLayoutOptions());
        Check(canvas == new PhotoLayoutBounds(0, 0, 1350, 300) && photos[2].X == 1050,
            "横拼自然宽度随原图尺寸计算");

        var portraits = new[]
        {
            new PhotoLayoutPhoto { PixelWidth = 200, PixelHeight = 300 },
            new PhotoLayoutPhoto { PixelWidth = 220, PixelHeight = 440 },
            new PhotoLayoutPhoto { PixelWidth = 400, PixelHeight = 500 }
        };
        canvas = PhotoLayoutBatchPlanner.ApplyLayout(portraits,
            new PhotoLayoutOptions(PhotoLayoutOrientation.Vertical, OutputWidth: 320, Gap: 9));
        Check(canvas == new PhotoLayoutBounds(0, 0, 320, 1538) && portraits.All(p => p.Width == 320 && p.X == 0)
            && portraits.Select(p => p.Height).SequenceEqual([480d, 640d, 400d])
            && portraits.Select(p => p.Y).SequenceEqual([0d, 489d, 1138d]), "竖拼宽 320 间距 9，按高宽比计算高度与起点");

        var grid = new PhotoLayoutOptions(PhotoLayoutOrientation.Grid, OutputWidth: 1200, Gap: 15);
        var nine = Enumerable.Range(0, 9).Select(i => new PhotoLayoutPhoto { PixelWidth = 720 + i, PixelHeight = 480 }).ToArray();
        canvas = PhotoLayoutBatchPlanner.ApplyLayout(nine, grid);
        Check(canvas == new PhotoLayoutBounds(0, 0, 1200, 1200) && nine.All(p => p.Width == 390 && p.Height == 390)
            && nine[4].X == 405 && nine[4].Y == 405 && nine[8].X == 810 && nine[8].Y == 810,
            "九张照片自动排成 3×3，含间距铺满 1200 像素");
        canvas = PhotoLayoutBatchPlanner.ApplyLayout(photos, grid with { OutputWidth = 610, Gap = 10, Rows = 4, Columns = 2 });
        Check(canvas == new PhotoLayoutBounds(0, 0, 610, 1230) && photos[2].X == 0 && photos[2].Y == 310,
            "指定四行两列含空行，画布高度按实设行数保留");
        Check(PhotoLayoutBatchPlanner.ResolveGrid(7, 2, 0) == (2, 4)
            && PhotoLayoutBatchPlanner.ResolveGrid(7, 0, 2) == (4, 2)
            && PhotoLayoutBatchPlanner.ResolveGrid(7, 2, 3) == (3, 3), "只指定行或列可补齐另一边，容量不足时加行");

        photos.Add(new() { PixelWidth = 600, PixelHeight = 400 });
        photos.Add(new() { PixelWidth = 500, PixelHeight = 500 });
        canvas = PhotoLayoutBatchPlanner.ApplyLayout(photos,
            new PhotoLayoutOptions(PhotoLayoutOrientation.Justified, OutputWidth: 1060, Gap: 10));
        Check(canvas.Width == 1060 && Math.Abs(canvas.Height - (310 + 1040 / 3.5)) < 0.001
            && photos[0].Height == 300 && photos[1].Height == 300 && photos[1].X + photos[1].Width == 1060
            && photos.Skip(2).All(p => p.Y == 310 && p.Height == photos[2].Height)
            && Math.Abs(photos[^1].X + photos[^1].Width - 1060) < 0.001
            && photos.All(p => Math.Abs(p.Width / p.Height - (double)p.PixelWidth / p.PixelHeight) < 0.001),
            "等高行按比例分成两行，首末行均铺满 1060 像素且所有照片保留原比例");

        var edited = photos[0];
        edited.CropAspectRatio = 1.25;
        edited.ImageScale = 1.8;
        edited.ImageOffsetX = -0.3;
        edited.ImageOffsetY = 0.6;
        edited.RotationDegrees = 22;
        PhotoLayoutBatchPlanner.ApplyLayout(photos, grid);
        photos.RemoveAt(0);
        photos.Add(edited);
        canvas = PhotoLayoutBatchPlanner.ApplyLayout(photos, horizontal);
        Check(Math.Abs(edited.X + edited.Width - canvas.Width) < 0.001 && Math.Abs(edited.Width / edited.Height - 1.25) < 0.001
            && edited.CropAspectRatio == 1.25 && edited.ImageScale == 1.8 && edited.ImageOffsetX == -0.3
            && edited.ImageOffsetY == 0.6 && edited.RotationDegrees == 22, "调序和切换模式保留照片裁切、缩放、偏移和旋转");

        var damaged = new PhotoLayoutPhoto { PixelWidth = -1, PixelHeight = 0, CropAspectRatio = double.NaN };
        var invalid = PhotoLayoutBatchPlanner.Validate([photos[0], damaged]);
        Check(!invalid.IsCompatible && invalid.IncompatiblePhotoIds.SequenceEqual([damaged.Id]), "损坏尺寸只标出对应的照片");
        Check(PhotoLayoutBatchPlanner.ApplyLayout(Array.Empty<PhotoLayoutPhoto>(), grid) == default, "空画布重排返回空边界");
        Check(!PhotoLayoutBatchPlanner.Validate(null).IsCompatible
            && PhotoLayoutBatchPlanner.Plan(null, null).Length == 0
            && PhotoLayoutBatchPlanner.ApplyLayout(null, null) == default, "空序列返回空边界");
        var mixedNulls = System.Text.Json.JsonSerializer.Deserialize<List<PhotoLayoutPhoto>>(
            """[null,{"PixelWidth":100,"PixelHeight":50}]""")!;
        var nullValidation = PhotoLayoutBatchPlanner.Validate(mixedNulls);
        Check(!nullValidation.IsCompatible && nullValidation.IncompatiblePhotoIds.SequenceEqual([Guid.Empty]),
            "旧存档里空的单项标为损坏照片");
        PhotoLayoutBounds nullCanvas = PhotoLayoutBatchPlanner.ApplyLayout(mixedNulls, null);
        Check(nullCanvas == new PhotoLayoutBounds(0, 0, 150, 50) && mixedNulls[0] is null
            && mixedNulls[1] is { X: 50, Y: 0, Width: 100, Height: 50 },
            "空选项默认横拼，跳过空项写回并保留后续照片的下标与自然尺寸");
        foreach (var mode in Enum.GetValues<PhotoLayoutOrientation>())
        {
            var tiny = PhotoLayoutBatchPlanner.Plan([damaged, photos[0], photos[1]], new PhotoLayoutOptions(mode, 1, int.MaxValue));
            Check(tiny.Length == 3 && tiny.All(tile => tile.Width > 0 && tile.Height > 0
                && double.IsFinite(tile.Right) && double.IsFinite(tile.Bottom) && tile.Right <= 1.001),
                $"{mode} 在尺寸异常、宽度 1 和超大间距下仍给出有限正尺寸");
        }
    }
}
