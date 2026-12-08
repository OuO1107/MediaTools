// 平台替身只隔离系统色读取与资源容器；颜色算法、任务与设置使用真实生产源码。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaTools.WinUI;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

internal static class StudioShellSelfTest
{
    private static int _checks;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        _checks++;
    }

    public static int Main(string[] args)
    {
        var root = new ResourceDictionary(); var studio = new ResourceDictionary();
        var light = new ResourceDictionary(); var dark = new ResourceDictionary(); var hc = new ResourceDictionary();
        root.MergedDictionaries.Add(studio);
        light["StudioAccentBrush"] = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        studio.ThemeDictionaries["Light"] = light; studio.ThemeDictionaries["Default"] = dark;
        studio.ThemeDictionaries["HighContrast"] = hc; hc["sentinel"] = "系统高对比";
        var accent = new AccentResources(root);
        var settings = new WinUiSettings { FollowAccentColor = false, CustomAccentColor = "#EAB308" };
        UISettings.Accent = Color.FromArgb(255, 255, 235, 0); accent.Apply(settings);
        var brush = (SolidColorBrush)light["StudioAccentBrush"];
        Check(brush.Color == Color.FromArgb(255, 234, 179, 8), "自定义强调色覆盖系统色");
        Check(accent.CurrentColor == "#EAB308", "当前颜色使用已选自定义色");
        Check(((SolidColorBrush)light["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.Black, "明黄自动黑字");
        Check(((SolidColorBrush)light["TextOnAccentFillColorPrimaryBrush"]).Color == Microsoft.UI.Colors.Black, "WinUI 主按钮文字明黄自动黑字");
        Check(((SolidColorBrush)dark["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.Black, "深主题明黄自动黑字");
        Check(((SolidColorBrush)light["StudioAccentSubtleBrush"]).Opacity == .08, "柔和底 8%");
        Check(((SolidColorBrush)light["StudioAccentBorderBrush"]).Opacity == .45, "描边 45%");
        Check(((Color)light["StudioAccentGlowColor"]).A == 97, "光晕 38%");
        settings.FollowAccentColor = true;
        UISettings.Accent = Color.FromArgb(255, 0, 30, 90); accent.Apply(settings);
        Check(ReferenceEquals(brush, light["StudioAccentBrush"]), "更新复用画刷实例");
        Check(brush.Color == UISettings.Accent && accent.CurrentColor == "#001E5A", "跟随系统色实时变色");
        Check(((SolidColorBrush)light["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.White, "深蓝自动白字");
        UISettings.Accent = Color.FromArgb(255, 117, 117, 117); accent.Apply(settings);
        Check(((SolidColorBrush)light["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.White, "0.179 阈值下沿");
        Check(((SolidColorBrush)light["TextOnAccentFillColorPrimaryBrush"]).Color == Microsoft.UI.Colors.White, "WinUI 主按钮文字阈值下沿自动白字");
        UISettings.Accent = Color.FromArgb(255, 118, 118, 118); accent.Apply(settings);
        Check(((SolidColorBrush)light["StudioTextOnAccentBrush"]).Color == Microsoft.UI.Colors.Black, "0.179 阈值上沿");
        Check(((SolidColorBrush)light["TextOnAccentFillColorPrimaryBrush"]).Color == Microsoft.UI.Colors.Black, "WinUI 主按钮文字阈值上沿自动黑字");
        Check(hc.Count == 1 && (string)hc["sentinel"] == "系统高对比", "高对比字典完全未写入");
        Check(StudioToast.Infer("设置未保存：请检查权限") == ToastSeverity.Error, "保存错误不能画成成功");
        Check(StudioToast.Infer("已完成") == ToastSeverity.Success, "完成语义");
        Check(StudioToast.Infer("请先选择目录") == ToastSeverity.Warning, "缺少前提语义");
        Check(new StudioToast("错误", ToastSeverity.Error).Glyph != new StudioToast("成功", ToastSeverity.Success).Glyph, "错误与成功图标不同");
        Check(new StudioToast("警告", ToastSeverity.Warning).BrushKey == "StudioWarningBrush", "警告语义颜色");
        Check(StudioVersionLabel.Compact("1.0.0+1234567890123456789012345678901234567890") == "v1.0.0", "版本胶囊移除完整提交号");

        var hub = new StudioTaskHub();
        using (var task = hub.Begin("sorter", "素材整理"))
        {
            task.Report(140, "分类"); Check(hub.Snapshot.Single().Percent == 100, "上限钳制");
            task.Report(double.NaN); Check(hub.Snapshot.Single().Percent is null, "未知进度安全处理");
            Parallel.For(0, 100, i => task.Report(i));
            Check(hub.Snapshot.Length == 1, "并发上报不增加任务");
            using (hub.Begin("timeline", "转换")) Check(hub.Snapshot.Length == 2, "并行任务独立");
            Check(hub.Snapshot.Length == 1, "关闭单个任务不影响其他任务");
            task.Dispose(); task.Report(50); Check(hub.Snapshot.Length == 0, "关闭后迟到进度不复活");
        }
        var store = new JsonSettingsStore(args[0]); var service = new SettingsService(store);
        var candidate = service.Snapshot;
        candidate.Shell.LastPage = "lut"; candidate.Shell.Width = 700; candidate.ThemeMode = "Light";
        service.Save(candidate);
        var restored = new SettingsService(store).Snapshot;
        Check(restored.Shell.LastPage == "lut" && restored.Shell.Width == 700 && restored.ThemeMode == "Light", "外壳偏好重启往返");
        byte[] before = File.ReadAllBytes(store.FilePath); bool refused = false;
        using (var locked = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            candidate.Shell.LastPage = "home";
            try { service.Save(candidate); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused = true; }
        }
        Check(refused && service.Snapshot.Shell.LastPage == "lut", "保存失败保留会话快照");
        Check(before.SequenceEqual(File.ReadAllBytes(store.FilePath)), "保存失败保留原文件");
        Check(!Directory.EnumerateFiles(args[0], ".settings-*").Any(), "失败临时文件清理");
        Console.WriteLine($"PASS_STUDIO_SHELL checks={_checks}; 平台资源替身不代替 WinUI 真机验收");
        return 0;
    }
}

namespace Windows.UI
{
    public readonly record struct Color(byte A, byte R, byte G, byte B)
    {
        public static Color FromArgb(byte a, byte r, byte g, byte b) => new(a, r, g, b);
    }
}
namespace Windows.UI.ViewManagement
{
    public enum UIColorType { Accent, AccentLight1, AccentLight2, AccentLight3, AccentDark1, AccentDark2, AccentDark3 }
    public sealed class UISettings
    {
        public static Color Accent;
        public Color GetColorValue(UIColorType type) => Accent;
    }
}
namespace Microsoft.UI
{
    public static class Colors
    {
        public static Color Black => Color.FromArgb(255, 0, 0, 0);
        public static Color White => Color.FromArgb(255, 255, 255, 255);
    }
}
namespace Microsoft.UI.Xaml
{
    public sealed class ResourceDictionary : Dictionary<string, object>
    {
        public List<ResourceDictionary> MergedDictionaries { get; } = new();
        public Dictionary<string, object> ThemeDictionaries { get; } = new();
    }
}
namespace Microsoft.UI.Xaml.Media
{
    public sealed class SolidColorBrush
    {
        public Color Color { get; set; }
        public double Opacity { get; set; } = 1;
        public SolidColorBrush(Color color) => Color = color;
    }
}
