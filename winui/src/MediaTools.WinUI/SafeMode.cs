#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace MediaTools.WinUI;

/// <summary>
/// 净机对照用的最小开关；只从应用目录的 safe-mode.ini 读取，便于同一包做多组单变量验证。
/// 正式交付前应删除该文件或清空开关。
/// </summary>
internal static class SafeMode
{
    private static readonly HashSet<string> Flags = Load();

    internal static string Describe => Flags.Count == 0 ? "无" : string.Join(",", Flags);
    internal static bool Has(string flag) => Flags.Contains(flag);

    private static HashSet<string> Load()
    {
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "safe-mode.ini");
            if (!File.Exists(path)) return flags;
            foreach (string line in File.ReadAllLines(path))
            {
                string value = line.Trim();
                if (value.Length == 0 || value.StartsWith("#", StringComparison.Ordinal)) continue;
                flags.Add(value);
            }
        }
        catch (Exception error)
        {
            StartupTrace.Failure("Studio.SafeMode.load", error);
        }
        return flags;
    }
}
