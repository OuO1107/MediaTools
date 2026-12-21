#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MediaTools.Core.Settings;
using MediaTools.WinUI.Settings;

internal static class SettingsPersistenceSelfTest
{
    private static int _checks;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        _checks++;
        Console.WriteLine("PASS " + message);
    }

    private static void Reject<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, message); return; }
        throw new Exception("未拒绝：" + message);
    }

    private static WinUiSettings Example()
    {
        return new WinUiSettings
        {
            ThemeMode = "Dark",
            SorterOpenOutputFolder = false,
            IngestOpenOutputFolder = false,
            Sorter = new SorterOptions
            {
                OrientationMode = 1, GroupMode = 2, Workers = 7, AccurateSamples = 8,
                DeleteOriginalsAfterVerify = true
            }
        };
    }

    private static void VerifyExample(WinUiSettings value)
    {
        Check(value.ThemeMode == "Dark", "重启后保留深色");
        Check(!value.SorterOpenOutputFolder, "重启后保留整理不自动打开");
        Check(!value.IngestOpenOutputFolder, "重启后保留收卡不自动打开");
        Check(value.Sorter.OrientationMode == 1, "重启后保留准确模式");
        Check(value.Sorter.GroupMode == 2, "重启后保留分组");
        Check(value.Sorter.Workers == 7, "重启后保留并发");
        Check(value.Sorter.AccurateSamples == 8, "重启后保留抽帧");
        Check(value.Sorter.DeleteOriginalsAfterVerify, "重启后保留核验后删除开关");
    }

    private static void Test(string root)
    {
        var store = new JsonSettingsStore(Path.Combine(root, "defaults"));
        var service = new SettingsService(store);
        var original = new SorterOptions();
        var initial = service.Snapshot;
        Check(initial.ThemeMode == "System", "缺文件默认系统主题");
        Check(initial.Sorter.OrientationMode == original.OrientationMode
            && initial.Sorter.GroupMode == original.GroupMode
            && initial.Sorter.Workers == original.Workers
            && initial.Sorter.AccurateSamples == original.AccurateSamples
            && initial.Sorter.DeleteOriginalsAfterVerify == original.DeleteOriginalsAfterVerify,
            "整理默认值与真实旧模型一致");
        Check(!File.Exists(store.FilePath), "读取缺文件不偷偷写盘");
        Check(initial.SorterOpenOutputFolder && initial.IngestOpenOutputFolder, "整理与收卡完成后打开默认勾选");
        var openOptions = service.Snapshot;
        openOptions.SorterOpenOutputFolder = false;
        service.Save(openOptions);
        var openReload = new SettingsService(store).Snapshot;
        Check(!openReload.SorterOpenOutputFolder && openReload.IngestOpenOutputFolder, "两个打开选项独立持久化且副本不丢值");
        openOptions = service.Snapshot;
        openOptions.IngestOpenOutputFolder = false;
        service.Save(openOptions);
        Check(!new SettingsService(store).Snapshot.IngestOpenOutputFolder, "收卡关闭选项持久化");
        service.Save(Example());
        VerifyExample(new SettingsService(store).Snapshot);
        Check(Directory.GetFiles(Path.GetDirectoryName(store.FilePath)!, "*.tmp").Length == 0,
            "成功保存后无临时文件");

        var detached = service.Snapshot;
        detached.ThemeMode = "Light";
        detached.Sorter.Workers = 1;
        Check(service.Snapshot.ThemeMode == "Dark" && service.Snapshot.Sorter.Workers == 7,
            "页面快照与已保存状态隔离");
        var options = service.CreateSorterOptions();
        options.Workers = 32;
        Check(service.CreateSorterOptions().Workers == 7, "服务参数副本与设置隔离");
        var input = Example();
        service.Save(input);
        input.Sorter.Workers = 2;
        Check(service.Snapshot.Sorter.Workers == 7, "保存后不持有调用者可变引用");

        foreach (var theme in new[] { "System", "Light", "Dark" })
        {
            var next = service.Snapshot;
            next.ThemeMode = theme;
            service.Save(next);
            Check(new SettingsService(store).Snapshot.ThemeMode == theme, "主题往返：" + theme);
        }
        var quick = new WinUiSettings();
        service.Save(quick);
        var reopened = new SettingsService(store).Snapshot;
        Check(reopened.Sorter.OrientationMode == 0 && !reopened.Sorter.DeleteOriginalsAfterVerify,
            "准确和开启状态可改回快速和关闭并持久化");
        Check(File.ReadAllText(store.FilePath).Contains("\"OrientationMode\": 0"),
            "真实 JSON 文件保存整数模式，不复刻另一份存储算法");

        foreach (var samples in new[] { 3, 5, 8, 10 })
        {
            var next = service.Snapshot;
            next.Sorter.AccurateSamples = samples;
            service.Save(next);
            Check(new SettingsService(store).CreateSorterOptions().AccurateSamples == samples,
                "抽帧白名单往返：" + samples);
        }
        foreach (var group in new[] { 0, 1, 2 })
        {
            var next = service.Snapshot;
            next.Sorter.GroupMode = group;
            service.Save(next);
            Check(new SettingsService(store).CreateSorterOptions().GroupMode == group,
                "分组字段映射：" + group);
        }

        File.WriteAllText(store.FilePath,
            "{\"ThemeMode\":\"bad\",\"Sorter\":{\"OrientationMode\":9,\"GroupMode\":-1,\"Workers\":99,\"AccurateSamples\":4}}");
        var normalized = store.Load();
        Check(normalized.ThemeMode == "System" && normalized.Sorter.OrientationMode == 0
            && normalized.Sorter.GroupMode == 0 && normalized.Sorter.Workers == 32
            && normalized.Sorter.AccurateSamples == 5, "越界字段恢复合法范围和真实默认值");
        normalized.Sorter.Workers = -1;
        store.Save(normalized);
        Check(store.Load().Sorter.Workers == 1, "并发下限为一");
        File.WriteAllText(store.FilePath, "{\"Sorter\":null}");
        Check(store.Load().Sorter.Workers == original.Workers, "空整理对象恢复真实默认值");
        File.WriteAllText(store.FilePath, "{}");
        Check(store.Load().ThemeMode == "System" && store.Load().Sorter.Workers == original.Workers,
            "缺字段用默认值");

        foreach (var malformed in new[] { "{", "null", "[]", "{\"Sorter\":{\"Workers\":\"bad\"}}" })
        {
            File.WriteAllText(store.FilePath, malformed);
            Reject<JsonException>(() => store.Load(), "拒绝坏 JSON／类型：" + malformed);
            Check(File.ReadAllText(store.FilePath) == malformed, "坏文件原样保留");
        }
        File.WriteAllText(store.FilePath, "{\"Version\":2}");
        Reject<InvalidDataException>(() => store.Load(), "未来版本不被旧宿主覆盖");
        Check(File.ReadAllText(store.FilePath) == "{\"Version\":2}", "未来版本原样保留");
        File.WriteAllText(store.FilePath, "{}" + new string(' ', 4 * 1024 * 1024 - 2));
        Check(store.Load().Version == 1, "允许达到 4 MiB 上限的有效配置");
        File.AppendAllText(store.FilePath, " ");
        Reject<InvalidDataException>(() => store.Load(), "拒绝超过 4 MiB 的设置文件");
        foreach (string bindings in new[] { "null", "[null]", "[{},null]" })
        {
            string json = "{\"Version\":1,\"LegacyMigration\":{\"PendingBindings\":" + bindings + "}}";
            File.WriteAllText(store.FilePath, json);
            SettingsService loaded;
            try { loaded = new SettingsService(store); }
            catch (InvalidDataException error) { loaded = SettingsService.ReadOnly(error.Message); }
            Check(!loaded.CanSave && loaded.Snapshot.ThemeMode == "System", "损坏迁移记录在读取期转只读，首次快照安全");
            Reject<InvalidOperationException>(() => loaded.SaveDeferred(Example()), "拒绝延迟覆盖旧绑定");
            Check(File.ReadAllText(store.FilePath) == json, "损坏绑定原文件不变");
        }
        File.WriteAllText(store.FilePath, "{\"LegacyMigration\":{}}");
        var compatible = new SettingsService(store);
        var legacy = compatible.Snapshot;
        legacy.ThemeMode = "Light";
        compatible.Save(legacy);
        Check(store.Load().LegacyMigration!.PendingBindings.Length == 0, "缺少迁移字段兼容保存并可重读");

        var blocked = new SettingsService(new JsonSettingsStore(Path.Combine(root, "blocked", "child")));
        File.WriteAllText(Path.Combine(root, "blocked"), "原有障碍物");
        Reject<IOException>(() => blocked.Save(Example()), "目录不可写时保存失败明确上抛");
        Check(blocked.Snapshot.ThemeMode == "System", "失败不污染内存快照");
        Check(File.ReadAllText(Path.Combine(root, "blocked")) == "原有障碍物", "失败不改现有文件");

        var replaceStore = new JsonSettingsStore(Path.Combine(root, "replace-failure"));
        var replaceService = new SettingsService(replaceStore);
        replaceService.Save(Example());
        var previous = File.ReadAllText(replaceStore.FilePath);
        File.Move(replaceStore.FilePath, replaceStore.FilePath + ".previous");
        Directory.CreateDirectory(replaceStore.FilePath);
        Reject<IOException>(() => replaceService.Save(new WinUiSettings()), "原子替换失败明确上抛");
        Check(replaceService.Snapshot.ThemeMode == "Dark", "替换失败保留内存旧值");
        Check(File.ReadAllText(replaceStore.FilePath + ".previous") == previous, "替换失败未动先前设置");
        Check(Directory.GetFiles(Path.GetDirectoryName(replaceStore.FilePath)!, "*.tmp").Length == 0,
            "替换失败清理本次临时文件");

        var shared = new JsonSettingsStore(Path.Combine(root, "shared"));
        var left = new SettingsService(shared);
        var right = new SettingsService(new JsonSettingsStore(Path.Combine(root, "shared")));
        var leftEdit = left.Snapshot;
        var rightEdit = right.Snapshot;
        leftEdit.Workspace.LutPath = "A.cube";
        rightEdit.Workspace.ReferencePath = "B.mp4";
        System.Threading.Tasks.Parallel.Invoke(() => left.Save(leftEdit), () => right.Save(rightEdit));
        var saved = shared.Load();
        Check(saved.Workspace.LutPath == "A.cube" && saved.Workspace.ReferencePath == "B.mp4", "并发改同段的两个字段，重启都在");
        var concurrent = new SettingsService(shared);
        var stale = concurrent.Snapshot;
        saved.ThemeMode = "Dark";
        shared.Save(saved);
        stale.ThemeMode = "Light";
        Reject<IOException>(() => concurrent.Save(stale), "同字段并发冲突明确提示");
        Check(shared.Load().ThemeMode == "Dark", "冲突不能覆盖他人更改");

        var preferences = new SettingsService(shared);
        for (int i = 0; i < 50; i++)
        {
            var next = preferences.Snapshot;
            next.Workspace.LastSelectedDraft = i.ToString();
            preferences.SaveDeferred(next);
            next.Workspace.LastSelectedDraft = "不可污染会话";
        }
        Check(preferences.Snapshot.Workspace.LastSelectedDraft == "49", "延迟写的会话快照立即可见且与调用者隔离");
        preferences.FlushAsync().GetAwaiter().GetResult();
        Check(shared.Load().Workspace.LastSelectedDraft == "49", "退出等待最后一次偏好变更");
        int failures = 0;
        preferences.DeferredSaveFailed += _ => failures++;
        using (File.Open(shared.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var badWrite = preferences.Snapshot;
            badWrite.Workspace.LastSelectedDraft = "失败";
            preferences.SaveDeferred(badWrite);
            try
            {
                preferences.FlushAsync().GetAwaiter().GetResult();
                throw new Exception("占用目标时延迟保存意外成功。");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Check(true, "延迟写失败由退出等待者观测");
            }
        }
        Check(failures == 1 && preferences.Snapshot.Workspace.LastSelectedDraft == "49"
            && shared.Load().Workspace.LastSelectedDraft == "49", "失败只通知一次，内存与原文件回到已提交版");
        var retry = preferences.Snapshot;
        retry.IngestCopyXml = true;
        preferences.SaveDeferred(retry);
        var immediate = preferences.Snapshot;
        immediate.Startup.StartMinimized = true;
        preferences.Save(immediate);
        preferences.FlushAsync().GetAwaiter().GetResult();
        Check(shared.Load().Startup.StartMinimized && shared.Load().IngestCopyXml, "同步保存携带未提交偏好，旧写者不能覆盖新版本");

        string mpvPath = Path.Combine(root, "mpv", "libmpv-2.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(mpvPath)!);
        File.WriteAllBytes(mpvPath, new byte[] { 1, 2, 3 });
        var legacyMpvStore = new JsonSettingsStore(Path.Combine(root, "legacy-mpv"));
        Directory.CreateDirectory(Path.GetDirectoryName(legacyMpvStore.FilePath)!);
        File.WriteAllText(legacyMpvStore.FilePath, JsonSerializer.Serialize(new
        {
            Version = 1,
            ToolInstallations = new Dictionary<string, object>
            {
                ["mpv"] = new { Path = mpvPath, Version = "legacy", VerifiedAt = DateTimeOffset.Now }
            },
            Tools = new { MpvPath = "" }
        }));
        var legacyMpv = new SettingsService(legacyMpvStore).Snapshot;
        Check(legacyMpv.Tools.MpvPath == mpvPath && ToolPathSettings.ResolveMpvPath(legacyMpv) == mpvPath,
            "旧设置仅有工具安装路径时自动补齐统一 MPV 路径");
        var legacyShell = new SettingsService(legacyMpvStore).Snapshot;
        legacyShell.Shell.Width = 1360;
        legacyShell.Normalize();
        new SettingsService(legacyMpvStore).Save(legacyShell);
        var reloadedMpv = legacyMpvStore.Load();
        Check(reloadedMpv.Tools.MpvPath == mpvPath && reloadedMpv.ToolInstallations["mpv"].Path == mpvPath,
            "统一 MPV 路径保存后两份记录一致");

        var firstInstance = new SettingsService(shared);
        var staleExitSnapshot = firstInstance.Snapshot;
        var secondInstance = new SettingsService(shared);
        var secondEditSnapshot = secondInstance.Snapshot;
        ToolPathSettings.SaveMpvInstallation(secondEditSnapshot, mpvPath, "second", DateTimeOffset.Now);
        secondInstance.Save(secondEditSnapshot);
        staleExitSnapshot.Shell.Width = 1320;
        firstInstance.SaveDeferred(staleExitSnapshot);
        firstInstance.FlushAsync().GetAwaiter().GetResult();
        var afterStaleExit = shared.Load();
        Check(afterStaleExit.Tools.MpvPath == mpvPath
            && afterStaleExit.ToolInstallations["mpv"].Path == mpvPath
            && afterStaleExit.Shell.Width == 1320,
            "旧实例退出回写外壳不覆盖新实例保存的 MPV 路径");

        var readOnly = SettingsService.ReadOnly("合成的读取错误");
        Check(!readOnly.CanSave && readOnly.LoadError is not null, "读取失败显式暴露只读状态");
        Reject<InvalidOperationException>(() => readOnly.Save(Example()), "只读状态禁止写盘");
        Console.WriteLine($"PASS 非 UI 持久化断言 {_checks} 项");
    }

    internal static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2) throw new ArgumentException("用法：selftest|write|read <隔离目录>");
            Directory.CreateDirectory(args[1]);
            switch (args[0])
            {
                case "write":
                    new SettingsService(new JsonSettingsStore(args[1])).Save(Example());
                    Console.WriteLine("PASS 写进程已落盘并退出");
                    break;
                case "read":
                    VerifyExample(new SettingsService(new JsonSettingsStore(args[1])).Snapshot);
                    Console.WriteLine("PASS 新进程读回；不是内存缓存");
                    break;
                case "selftest":
                    Test(args[1]);
                    break;
                default:
                    throw new ArgumentException("未知自测模式");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL " + error);
            return 1;
        }
    }
}
