#nullable enable
using System;
using System.IO;

namespace MediaTools.WinUI;

/// <summary>包内原版 HarmonyOS Sans SC 各字重的 Win2D / DirectWrite 本地路径引用（无打包 WinUI 3 下 Win2D 不接受 ms-appx:/// 字体 URI）。</summary>
internal static class StudioFontResources
{
    internal const string FamilyName = "HarmonyOS Sans SC";
    internal const string ThinFileName = "HarmonyOS_Sans_SC_Thin.ttf";
    internal const string LightFileName = "HarmonyOS_Sans_SC_Light.ttf";
    internal const string RegularFileName = "HarmonyOS_Sans_SC_Regular.ttf";
    internal const string MediumFileName = "HarmonyOS_Sans_SC_Medium.ttf";
    internal const string BoldFileName = "HarmonyOS_Sans_SC_Bold.ttf";
    internal const string BlackFileName = "HarmonyOS_Sans_SC_Black.ttf";

    internal static string Thin { get; } = Resolve(ThinFileName);
    internal static string Light { get; } = Resolve(LightFileName);
    internal static string Regular { get; } = Resolve(RegularFileName);
    internal static string Medium { get; } = Resolve(MediumFileName);
    internal static string Bold { get; } = Resolve(BoldFileName);
    internal static string Black { get; } = Resolve(BlackFileName);

    internal static string ResolveFilePath(string fileName)
    {
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", fileName));
        if (!File.Exists(path))
            throw new FileNotFoundException($"缺少内置字体文件：{path}。请按 Assets\\Fonts\\SHA256SUMS.txt 核对补齐。", path);
        return path;
    }

    private static string Resolve(string fileName) => $"{ResolveFilePath(fileName)}#{FamilyName}";
}
