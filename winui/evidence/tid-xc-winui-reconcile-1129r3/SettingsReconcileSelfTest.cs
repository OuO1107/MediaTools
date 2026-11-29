#nullable enable
using System;
using System.IO;
using System.Text.Json;
using MediaTools.WinUI.Settings;

internal static class SettingsReconcileSelfTest
{
    private static int _checks;
    private static void Check(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
        _checks++;
        Console.WriteLine("PASS " + label);
    }

    public static void Main(string[] args)
    {
        var directory = Path.GetFullPath(args[0]);
        var store = new JsonSettingsStore(directory);
        var service = new SettingsService(store);
        var initial = service.Snapshot;
        Check(!initial.IngestCopyXml && initial.IngestCopyAndSort, "收卡两字段默认值保留");
        Check(initial.FollowAccentColor && initial.Startup.MinimizeToTrayOnClose, "设置恢复默认值同在");
        initial.IngestCopyXml = true;
        initial.IngestCopyAndSort = false;
        initial.FollowAccentColor = false;
        initial.CustomAccentColor = "#aabbcc";
        initial.Startup.StartWithWindows = true;
        initial.Tools.PythonPath = "  custom-python  ";
        service.Save(initial);
        var reopened = new SettingsService(new JsonSettingsStore(directory));
        var saved = reopened.Snapshot;
        Check(saved.IngestCopyXml && !saved.IngestCopyAndSort, "两收卡值跨服务实例重读不丢");
        Check(!saved.FollowAccentColor && saved.CustomAccentColor == "#AABBCC", "颜色设置归一化并持久化");
        Check(saved.Startup.StartWithWindows && saved.Tools.PythonPath == "custom-python", "启动与工具字段并存且归一化");
        var copy = saved.Copy();
        copy.Startup.StartWithWindows = false;
        copy.Tools.PythonPath = "changed";
        Check(saved.Startup.StartWithWindows && saved.Tools.PythonPath == "custom-python", "设置恢复的嵌套副本独立");
        Check(copy.IngestCopyXml && !copy.IngestCopyAndSort, "Copy 保留收卡两字段");
        saved.ThemeMode = "Dark";
        reopened.Save(saved);
        var themed = store.Load();
        Check(themed.IngestCopyXml && !themed.IngestCopyAndSort, "主题写回不冲掉收卡配置");
        Check(themed.ThemeMode == "Dark" && themed.Startup.StartWithWindows, "主题与启动行为同次保存");
        using var document = JsonDocument.Parse("{\"FuturePage\":{\"enabled\":true}}");
        themed.AdditionalSettings = new() { ["FuturePage"] = document.RootElement.GetProperty("FuturePage").Clone() };
        themed.IngestCopyXml = false;
        themed.IngestCopyAndSort = true;
        store.Save(themed);
        var final = store.Load();
        Check(!final.IngestCopyXml && final.IngestCopyAndSort, "收卡反向切换写回有效");
        Check(final.AdditionalSettings!["FuturePage"].GetProperty("enabled").GetBoolean(), "未知页面扩展段保留");
        Check(!final.FollowAccentColor && final.Tools.PythonPath == "custom-python", "收卡写回不冲掉设置恢复字段");
        using var json = JsonDocument.Parse(File.ReadAllText(store.FilePath));
        Check(json.RootElement.GetProperty("IngestCopyXml").ValueKind == JsonValueKind.False
            && json.RootElement.GetProperty("IngestCopyAndSort").ValueKind == JsonValueKind.True, "两收卡字段以原名称原生布尔值存储");
        Check(json.RootElement.GetProperty("FuturePage").GetProperty("enabled").GetBoolean(), "扩展段未被套进新对象");
        Console.WriteLine("PASS_SETTINGS_RECONCILE checks=" + _checks);
    }
}
