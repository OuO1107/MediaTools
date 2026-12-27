#nullable enable
using System;
using System.Collections.Generic;

namespace MediaTools.WinUI.Pages;

/// <summary>设置页左侧快捷跳转导航的纯算法辅助（不依赖 XAML 树，便于单元测试）。</summary>
internal static class SettingsSectionNavSupport
{
    public const string KeyAppearance = "appearance";
    public const string KeyTools = "tools";
    public const string KeyUpdate = "update";
    public const string KeyWorkspace = "workspace";
    public const string KeyBackup = "backup";
    public const string KeyAiAccess = "ai-access";
    public const string KeyAbout = "about";

    public static readonly IReadOnlyList<string> OrderedKeys = new[]
    {
        KeyUpdate,
        KeyAppearance,
        KeyTools,
        KeyWorkspace,
        KeyBackup,
        KeyAiAccess,
        KeyAbout
    };

    /// <summary>
    /// 根据当前 ScrollViewer 滚动偏移与各分区标题顶部坐标，计算应高亮的分区下标。
    /// 滚到接近底部时自动高亮最后一个分区（避免“关于”等较短尾分区永远无法触发高亮）。
    /// </summary>
    public static int ResolveActiveSectionIndex(
        double scrollOffset,
        double scrollableHeight,
        IReadOnlyList<double> sectionTops,
        double threshold = 88)
    {
        if (sectionTops is null || sectionTops.Count == 0) return -1;
        if (sectionTops.Count == 1) return 0;

        if (scrollableHeight > 0 && scrollOffset >= scrollableHeight - 16)
            return sectionTops.Count - 1;

        double probe = Math.Max(0, scrollOffset) + Math.Max(0, threshold);
        int active = 0;
        for (int i = 0; i < sectionTops.Count; i++)
        {
            if (sectionTops[i] <= probe) active = i;
            else break;
        }
        return active;
    }
}
