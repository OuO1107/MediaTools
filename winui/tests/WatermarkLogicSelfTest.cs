#nullable enable
using MediaTools.Services.Watermark;
using MediaTools.WinUI.Settings;

internal static class WatermarkLogicSelfTest
{
    private static int _checks;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS {++_checks} {name}");
    }

    public static async Task Main()
    {
        string root = Path.GetFullPath(Path.Combine("evidence", "watermark-1215", "logic-" + Guid.NewGuid().ToString("N")));
        Environment.SetEnvironmentVariable("MEDIATOOLS_TEST_ROOT", root);
        string source = Path.Combine(root, "相机", "第一天");
        Directory.CreateDirectory(Path.Combine(source, "已加水印"));
        var photo = new WatermarkQueueItem(Path.Combine(source, "A.JPG"), Path.GetDirectoryName(source), 1000, 500);
        var portrait = photo with { DisplayHeight = 1200, SourcePath = Path.Combine(source, "B.HEIC") };
        var square = photo with { DisplayHeight = 1000 };
        Check(!square.Portrait && !photo.Portrait && portrait.Portrait, "横竖与正方形判定");
        Check((square with { OverrideMode = OrientationChoice.Portrait }).Portrait && !(portrait with { OverrideMode = OrientationChoice.Landscape }).Portrait, "手动方向覆盖");
        var options = new WatermarkOptions();
        var preset = options.ActivePreset;
        Check(options.JpegQuality == 95 && !options.KeepMetadata && preset.Name == "默认水印", "默认预设和输出设置");
        preset.LandscapeSlot = new() { Width = 400, Height = 400 };
        Check(WatermarkLayoutCalculator.Calculate(photo, preset) == (250, 0, 500, 500), "Contain 居中");
        preset.FullFrameFit = FullFrameFit.Cover;
        Check(WatermarkLayoutCalculator.Calculate(photo, preset) == (0, -250, 1000, 1000), "Cover 裁切");
        preset.OverlayMode = OverlayMode.Local;
        var placement = preset.LandscapeSlot.LocalPlacement;
        for (int anchor = 0; anchor < 9; anchor++)
        {
            placement.Anchor = anchor;
            var rect = WatermarkLayoutCalculator.Calculate(photo, preset);
            Check(rect == (30 + anchor % 3 * 370, 15 + anchor / 3 * 135, 200, 200), $"九宫格 {anchor}");
        }
        WatermarkLayoutCalculator.ApplyDragDelta(placement, -50, -25, 500, 250);
        Check(WatermarkLayoutCalculator.Calculate(photo, preset) == (670, 235, 200, 200), "缩放后拖动保持百分比");
        Check(preset.PortraitSlot.LocalPlacement.OffsetXPercent == 0, "横竖参数隔离");
        var copy = options.Copy();
        copy.ActivePreset.LandscapeSlot.LocalPlacement.Anchor = 0;
        Check(placement.Anchor == 8, "预设深拷贝");
        File.WriteAllText(photo.SourcePath, "原片");
        File.WriteAllText(portrait.SourcePath, "竖片");
        File.WriteAllText(Path.Combine(source, "RAW.DNG"), "RAW");
        File.WriteAllText(Path.Combine(source, "已加水印", "A.JPG"), "已有");
        var entries = WatermarkOutputPlanner.Expand([photo.SourceRoot!, source, photo.SourcePath], default).ToArray();
        Check(entries.Length == 2 && entries.All(entry => entry.Root == photo.SourceRoot), "文件夹递归、去重、跳过已加水印和 RAW");
        string destination = WatermarkOutputPlanner.Destination(photo, options);
        Check(destination == Path.Combine(source, "已加水印", "A.JPG"), "默认目录保持文件名");
        options.UseCustomOutputDirectory = true;
        options.CustomOutputDirectory = Path.Combine(root, "输出");
        Check(WatermarkOutputPlanner.Destination(portrait, options) == Path.Combine(root, "输出", "第一天", "B.png"), "自定义目录保留结构且 HEIC 转 PNG");
        options.OutputFormat = OutputFormat.Jpeg;
        Check(WatermarkOutputPlanner.Destination(portrait, options).EndsWith("B.jpg"), "统一 JPG");
        options.OutputFormat = OutputFormat.Auto;
        options.UseCustomOutputDirectory = false;
        string logo = Path.Combine(root, "水印.png");
        File.WriteAllText(logo, "测试缓存");
        preset.LandscapeSlot = await WatermarkPresetStore.ImportAsync(preset, false, logo, (path, token) => Task.FromResult((400, 400)), default);
        File.Delete(logo);
        string cached = WatermarkPresetStore.FilePath(preset, false);
        Check(File.ReadAllText(cached) == "测试缓存", "移除原水印后缓存可用");
        var store = new JsonSettingsStore(Path.Combine(root, "settings"));
        var settings = new SettingsService(store);
        var snapshot = settings.Snapshot;
        var second = new WatermarkPreset { Name = "第二套" };
        options.Presets.Add(second);
        options.ActivePresetId = second.Id;
        snapshot.Watermark = options;
        snapshot.Shell.LastPage = "watermark";
        settings.Save(snapshot);
        var restored = new SettingsService(store).Snapshot;
        Check(restored.Shell.LastPage == "watermark" && restored.Watermark.ActivePreset.Name == "第二套", "重启恢复页面和选中预设");
        restored.Watermark.ActivePresetId = preset.Id;
        Check(WatermarkPresetStore.IsReady(restored.Watermark.ActivePreset, false), "切回原预设后能找到缓存");
        options.ActivePresetId = preset.Id;
        Task Render(WatermarkQueueItem item, string temp, string extension, CancellationToken token) => File.WriteAllTextAsync(temp, "成片", token);
        Task<Dictionary<string, string>> Export(WatermarkQueueItem[] items, CancellationToken token = default, Action<int, string>? progress = null) =>
            WatermarkOutputPlanner.ExportAsync(items, options, Render, progress ?? ((count, name) => { }), () => Task.CompletedTask, token);
        try { await Export([photo, portrait]); throw new Exception("竖图缺水印时错误放行"); }
        catch (InvalidOperationException error) { Check(error.Message.Contains("缺少"), "缺单侧水印拒绝导出"); }
        using var cancel = new CancellationTokenSource();
        try { await Export([photo, square], cancel.Token, (count, name) => cancel.Cancel()); throw new Exception("取消未生效"); }
        catch (OperationCanceledException) { Check(Directory.GetFiles(Path.GetDirectoryName(destination)!).Length == 1, "处理一张后取消无成片无临时文件"); }
        var outputs = await Export([photo, portrait with { OverrideMode = OrientationChoice.Skip }]);
        Check(outputs.Count == 1 && Path.GetFileName(outputs[photo.SourcePath]) == "A_1.JPG" && File.ReadAllText(destination) == "已有" && File.ReadAllText(photo.SourcePath) == "原片", "跳过、保留原片和历史输出、序号自增");
        WatermarkPresetStore.RemoveCache(preset.Id, preset.LandscapeSlot);
        Check(!Directory.Exists(Path.GetDirectoryName(cached)), "预设删除清理缓存");
        Check(SettingsPersistenceSelfTest.Main(["selftest", Path.Combine(root, "persistence")]) == 0, "既有设置持久化回归");
        Console.WriteLine($"PASS_WATERMARK_LOGIC checks={_checks}");
    }
}
