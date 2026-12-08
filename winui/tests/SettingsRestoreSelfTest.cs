#nullable enable

using System;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.WinUI.Settings;

internal static class SettingsRestoreSelfTest
{
    private static int _checks;
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception(label);
        Console.WriteLine("PASS " + label);
        _checks++;
    }

    private static WinUiSettings Example(string root) => new WinUiSettings
    {
        ThemeMode = "Dark", FollowAccentColor = false, CustomAccentColor = "#0f7b6c",
        GpuAccelerationEnabled = false,
        Startup = new StartupOptions { StartWithWindows = true, StartMinimized = true, MinimizeToTrayOnClose = false },
        Tools = new ToolOptions
        {
            PythonPath = Path.Combine(root, "自定义 Python", "python.exe"),
            FfprobePath = Path.Combine(root, "ffprobe.exe"), FfmpegPath = Path.Combine(root, "ffmpeg.exe")
        },
        Sorter = new SorterOptions { OrientationMode = 1, GroupMode = 2, Workers = 7, AccurateSamples = 8, DeleteOriginalsAfterVerify = true },
        SorterOpenOutputFolder = false, IngestOpenOutputFolder = false
    };

    private static void VerifyExample(WinUiSettings value, string root)
    {
        Check(value.ThemeMode == "Dark" && !value.FollowAccentColor && value.CustomAccentColor == "#0F7B6C", "外观跨进程回读");
        Check(!value.GpuAccelerationEnabled, "GPU 硬件加速跨进程回读");
        Check(value.Startup.StartWithWindows && value.Startup.StartMinimized && !value.Startup.MinimizeToTrayOnClose, "启动三项跨进程回读");
        var expected = Example(root).Tools;
        Check(value.Tools.PythonPath == expected.PythonPath && value.Tools.FfprobePath == expected.FfprobePath
            && value.Tools.FfmpegPath == expected.FfmpegPath, "Tools 三路径跨进程回读");
        Check(value.Sorter.OrientationMode == 1 && value.Sorter.GroupMode == 2 && value.Sorter.Workers == 7
            && value.Sorter.AccurateSamples == 8 && value.Sorter.DeleteOriginalsAfterVerify
            && !value.SorterOpenOutputFolder && !value.IngestOpenOutputFolder, "新设置保存未冲掉整理及其他页面值");
    }

    private static void Test(string root)
    {
        var store = new JsonSettingsStore(root);
        var service = new SettingsService(store);
        var defaults = service.Snapshot;
        Check(defaults.FollowAccentColor && defaults.GpuAccelerationEnabled && !defaults.Startup.StartWithWindows && !defaults.Startup.StartMinimized
            && defaults.Startup.MinimizeToTrayOnClose, "缺字段沿用老版启动默认值");
        Check(defaults.Tools.PythonPath == "" && defaults.Tools.FfprobePath == "" && defaults.Tools.FfmpegPath == "", "工具默认自动探测");
        service.Save(Example(root));
        VerifyExample(new SettingsService(store).Snapshot, root);
        var copy = service.Snapshot;
        copy.Tools.PythonPath = "changed"; copy.Startup.StartWithWindows = false; copy.Sorter.Workers = 1;
        Check(service.Snapshot.Tools.PythonPath != "changed" && service.Snapshot.Startup.StartWithWindows
            && service.Snapshot.Sorter.Workers == 7, "Tools、Startup、Sorter 都是隔离副本");

        foreach (bool enabled in new[] { false, true })
        {
            var next = service.Snapshot;
            next.Startup.StartWithWindows = enabled;
            next.Startup.StartMinimized = enabled;
            next.Startup.MinimizeToTrayOnClose = enabled;
            next.FollowAccentColor = enabled;
            next.GpuAccelerationEnabled = enabled;
            service.Save(next);
            var saved = new SettingsService(store).Snapshot;
            Check(saved.Startup.StartWithWindows == enabled && saved.Startup.StartMinimized == enabled
                && saved.Startup.MinimizeToTrayOnClose == enabled && saved.FollowAccentColor == enabled
                && saved.GpuAccelerationEnabled == enabled,
                "五开关真实保存/回读 " + enabled);
        }
        foreach (string color in new[] { "#0078D4", "#0F7B6C", "#FF6B35", "#8B5CF6", "#E11D48", "#EAB308", "#8E562E", "#abcdef", " #123456 " })
        {
            string normalized = AccentColorSettings.Normalize(color, "#0067C0");
            Check(normalized == color.Trim().ToUpperInvariant(), "合法强调色规范化 " + color);
            var next = service.Snapshot; next.CustomAccentColor = normalized; next.FollowAccentColor = false;
            service.Save(next);
            Check(store.Load().CustomAccentColor == normalized, "强调色持久化 " + color);
        }
        foreach (string? invalid in new[] { null, "", "red", "123456", "#12345", "#GGGGGG", "#FF123456", "#123456\nX", "#１２３４５６" })
        {
            Check(!AccentColorSettings.TryNormalize(invalid, out _), "拒绝非法色 " + (invalid ?? "null"));
            Check(AccentColorSettings.Normalize(invalid, "#0F7B6C") == "#0F7B6C", "非法色回落当前色");
        }
        Check(AccentColorSettings.Rgb("#123456") == 0x123456, "RGB 精确映射");

        File.WriteAllText(store.FilePath, "{\"Tools\":null,\"Startup\":null,\"CustomAccentColor\":\"bad\",\"OtherPage\":{\"value\":42},\"BossKeyGuard\":{\"RestoreOnExit\":false}}");
        service = new SettingsService(store);
        var themeOnly = service.Snapshot; themeOnly.ThemeMode = "Light";
        service.Save(themeOnly);
        using (var json = JsonDocument.Parse(File.ReadAllText(store.FilePath)))
        {
            Check(json.RootElement.GetProperty("OtherPage").GetProperty("value").GetInt32() == 42, "主题写回保留未知页面段");
            Check(!json.RootElement.GetProperty("BossKeyGuard").GetProperty("RestoreOnExit").GetBoolean(), "主题写回保留并行老板键段");
        }
        Check(store.Load().Tools is not null && store.Load().Startup.MinimizeToTrayOnClose
            && store.Load().CustomAccentColor == "#0067C0", "空段/非法存档恢复安全默认");

        var example = Example(root);
        Directory.CreateDirectory(Path.GetDirectoryName(example.Tools.PythonPath)!);
        File.WriteAllText(example.Tools.PythonPath, "只做定位，不执行");
        File.WriteAllText(example.Tools.FfprobePath, "只做定位，不执行");
        File.WriteAllText(example.Tools.FfmpegPath, "只做定位，不执行");
        service.Save(example);
        var consumed = new SettingsService(store).Snapshot.Tools;
        Check(ToolLocator.LocatePython(consumed, false).Path == example.Tools.PythonPath, "转换共用定位器消费保存后的 PythonPath");
        Check(ToolLocator.LocateFfprobe(consumed, false).Path == example.Tools.FfprobePath, "共用定位器消费 FfprobePath");
        Check(ToolLocator.LocateFfmpeg(consumed, false).Path == example.Tools.FfmpegPath, "共用定位器消费 FfmpegPath");
        File.Delete(example.Tools.PythonPath); File.Delete(example.Tools.FfprobePath); File.Delete(example.Tools.FfmpegPath);
        string? previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", "");
            Check(!ToolLocator.LocatePython(consumed, false).Found && !ToolLocator.LocateFfprobe(consumed, false).Found
                && !ToolLocator.LocateFfmpeg(consumed, false).Found, "三工具缺失不启动程序、不抛异常");
        }
        finally { Environment.SetEnvironmentVariable("PATH", previousPath); }

        foreach (bool start in new[] { false, true })
        foreach (bool close in new[] { false, true })
        foreach (bool tray in new[] { false, true })
        foreach (bool exit in new[] { false, true })
        {
            var options = new StartupOptions { StartMinimized = start, MinimizeToTrayOnClose = close };
            Check(ShellBehavior.StartHidden(options, tray, Array.Empty<string>()) == (start && tray), "启动最小化策略");
            Check(ShellBehavior.CloseToTray(options, tray, exit) == (close && tray && !exit), "关窗/托盘退出策略");
            Check(ShellBehavior.StartHidden(options, tray, new[] { "--startup" }) == (start && tray), "自启与最小化开关联动守卫");
            Check(ShellBehavior.StartHidden(options, tray, new[] { "--minimized" }) == tray, "显式最小化参数策略");
        }
        string executable = Path.Combine(root, "有空格 & 特殊字符", "MediaTools.exe");
        const string userId = @"OFFICE\alice";
        string xml = StartupRegistration.CreateTaskXml(executable, userId);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var task = XDocument.Parse(xml);
        Check(task.Root!.Element(ns + "Principals")!.Element(ns + "Principal")!.Element(ns + "RunLevel")!.Value == "LeastPrivilege", "登录任务普通权限而非管理员");
        Check(task.Root!.Element(ns + "Principals")!.Element(ns + "Principal")!.Element(ns + "LogonType")!.Value == "InteractiveToken", "登录任务不存密码、只用交互会话");
        Check(StartupRegistration.MatchesTask(xml, executable, userId), "带空格/特殊字符任务匹配当前应用");
        Check(!StartupRegistration.MatchesTask(xml, executable + ".other", userId), "不修改其他程序任务");
        Check(!StartupRegistration.MatchesTask(xml, executable, userId + "4"), "不修改其他用户任务");
        const string userSid = "S-1-5-21-111111111-222222222-333333333-1001";
        const string otherSid = "S-1-5-21-111111111-222222222-333333333-1002";
        string sidXml = StartupRegistration.CreateTaskXml(executable, userSid);
        Check(StartupRegistration.MatchesTask(sidXml, executable, userId, userSid), "同一账户 SID 任务匹配当前名称账户");
        Check(StartupRegistration.MatchesTask(xml, executable, userId, userSid), "补 SID 后原名称任务仍匹配");
        Check(StartupRegistration.MatchesTask(sidXml, executable, userSid), "同一 SID 原样匹配");
        Check(StartupRegistration.MatchesTask(xml, executable, userId.ToUpperInvariant(), userSid), "账户名大小写仍等价");
        Check(!StartupRegistration.MatchesTask(sidXml, executable + ".other", userId, userSid), "同一 SID 不放宽程序路径");
        Check(!StartupRegistration.MatchesTask(StartupRegistration.CreateTaskXml(executable, otherSid), executable, userId, userSid), "相同 SID 前缀的其他账户不匹配");
        Check(!StartupRegistration.MatchesTask(StartupRegistration.CreateTaskXml(executable, userSid + "0"), executable, userId, userSid), "SID 后缀不同不匹配");
        Check(!StartupRegistration.MatchesTask(StartupRegistration.CreateTaskXml(executable, @"OTHER\alice"), executable, userId, userSid), "相同用户名的其他域不匹配");
        Check(!StartupRegistration.MatchesTask(StartupRegistration.CreateTaskXml(executable, userId + "4"), executable, userId, userSid), "有当前 SID 也不放宽其他用户名");
        Check(!StartupRegistration.MatchesTask(sidXml, executable, userId, otherSid), "当前令牌 SID 不同不匹配");
        Check(!StartupRegistration.MatchesTask(sidXml, executable, userId), "未提供当前 SID 不猜账户映射");
        string emptyUserXml = StartupRegistration.CreateTaskXml(executable, "");
        Check(!StartupRegistration.MatchesTask(emptyUserXml, executable, userId), "缺账户和缺 SID 不误匹配");
        Check(!StartupRegistration.MatchesTask(emptyUserXml, executable, userId, ""), "空 SID 不使空账户误匹配");
        Console.WriteLine($"PASS 设置恢复生产逻辑 {_checks} 断言；Windows COM/托盘/UI 尚未实跑");
    }

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2) throw new ArgumentException("用法：selftest|write|read <隔离目录>");
            Directory.CreateDirectory(args[1]);
            if (args[0] == "selftest") Test(args[1]);
            else if (args[0] == "write") new SettingsService(new JsonSettingsStore(args[1])).Save(Example(args[1]));
            else if (args[0] == "read") VerifyExample(new SettingsService(new JsonSettingsStore(args[1])).Snapshot, args[1]);
            else throw new ArgumentException("未知模式");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL " + error); return 1; }
    }
}
