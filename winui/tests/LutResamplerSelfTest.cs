#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MediaTools.Modules.Lut;
using MediaTools.Services.Lut;

/// <summary>
/// LUT 高精度重采样导出 + LUT 列表尺寸与标签修复自测。
/// 参数：0=仓库根、1=证据输出目录（新建目录）。
/// </summary>
internal static class LutResamplerSelfTest
{
    private static int _checks;
    private static readonly List<ReportRow> ReportRows = new();

    private sealed record ReportRow(
        string CaseName,
        string LutType,
        string DomainText,
        LutResampleVerification Verification,
        double? AnalyticMaxError = null,
        double? AnalyticRmse = null,
        string Note = "");

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + label);
        _checks++;
        Console.WriteLine("PASS " + label);
    }

    public static int Main(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("参数：仓库根、证据目录");
        string root = Path.GetFullPath(args[0]);
        string evidence = Path.GetFullPath(args[1]);
        if (Directory.Exists(evidence)) Directory.Delete(evidence, recursive: true);
        Directory.CreateDirectory(evidence);

        Console.WriteLine($"LutResamplerSelfTest 开始 {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}");
        StaticUiAndPipelineChecks(root);
        HeaderGridSizeChecks(evidence);
        ValidationChecks(evidence);
        CoreResampleMatrixChecks(evidence);
        ExtendedRangeAndDomainChecks(evidence);
        PipelineOrderChecks(evidence);
        LegacyBatchCancelDeterminismChecks(evidence);

        string reportPath = Path.Combine(evidence, "lut-resample-error-report.md");
        WriteErrorReport(reportPath);
        Check(File.Exists(reportPath) && new FileInfo(reportPath).Length > 1000, "误差报告已生成：" + reportPath);

        Console.WriteLine($"LutResamplerSelfTest: {_checks} checks PASS at {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}");
        return 0;
    }

    private static void StaticUiAndPipelineChecks(string root)
    {
        static string Read(string p) => File.ReadAllText(p).Replace("\r\n", "\n");
        string pages = Path.Combine(root, "winui/src/MediaTools.WinUI/Pages");
        string xaml = Read(Path.Combine(pages, "LutSplitPage.xaml"));
        string code = Read(Path.Combine(pages, "LutSplitPage.xaml.cs"));
        string studio = Read(Path.Combine(pages, "LutSplitPage.Studio.cs"));
        string service = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/LutSplitService.cs"));
        string resampler = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/LutResampler.cs"));
        string engine = Read(Path.Combine(root, "winui/src/MediaTools.Services/Lut/GpuLutPreviewEngine.cs"));
        string props = Read(Path.Combine(root, "winui/Directory.Build.props"));

        // 版本号检查
        Check(props.Contains("<VersionPrefix>1.0.121</VersionPrefix>"), "版本号已递增至 1.0.121");

        // 独立模块 & 不替换预览采样
        Check(resampler.Contains("public static class LutResampler") && !engine.Contains("LutResampler"),
            "LutResampler 为独立导出模块，不替换 GpuLutPreviewEngine 预览采样");

        // 源码管线顺序：先现有拆分 MapCube，再重采样 Resample，再按精度输出 WriteCube，再校验 Verify
        int saveIdx = service.IndexOf("private static LutResampleVerification SaveCube", StringComparison.Ordinal);
        int mapIdx = service.IndexOf("MapCube(", saveIdx, StringComparison.Ordinal);
        int resampleIdx = service.IndexOf("LutResampler.Resample(", saveIdx, StringComparison.Ordinal);
        int writeIdx = service.IndexOf("LutResampler.WriteCube(", saveIdx, StringComparison.Ordinal);
        int verifyIdx = service.IndexOf("LutResampler.Verify(", saveIdx, StringComparison.Ordinal);
        Check(saveIdx > 0 && mapIdx > saveIdx && resampleIdx > mapIdx && writeIdx > resampleIdx && verifyIdx > writeIdx,
            "LutSplitService 严格按 读原始→现有拆分→重采样→按精度输出→验证 顺序执行");

        // XAML 合法性 + 无 Expander + 无悬空 Studio Token（核对 StudioTokens.xaml 与 App.xaml 全部资源键）
        XDocument.Parse(xaml);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (string resFile in new[] { "winui/src/MediaTools.WinUI/Themes/StudioTokens.xaml", "winui/src/MediaTools.WinUI/App.xaml" })
            foreach (var attr in XDocument.Load(Path.Combine(root, resFile)).Descendants().Attributes(x + "Key"))
                tokens.Add(attr.Value);
        Check(Regex.Matches(xaml, @"\{(?:ThemeResource|StaticResource)\s+(Studio\w+)").All(m => tokens.Contains(m.Groups[1].Value)),
            "LutSplitPage.xaml 无悬空 Studio Token");
        Check(!xaml.Contains("<Expander"), "LutSplitPage.xaml 未使用 Expander");
        Check(!xaml.Contains("无损提升") && xaml.Contains("不新增源 LUT 之外的色彩信息"),
            "界面文案如实说明重采样语义，不宣传无损提升");

        // 列表右侧「内置/当前」截断修复 + 尺寸标签展示（内置与导入）
        Check(xaml.Contains("Flyout.FlyoutPresenterStyle") && xaml.Contains("MaxWidth\" Value=\"520\"")
            && xaml.Contains("Padding=\"0,0,12,0\"") && xaml.Contains("ScrollViewer.HorizontalScrollBarVisibility=\"Disabled\"")
            && xaml.Contains("Width=\"*\" MinWidth=\"0\""),
            "LUT 列表弹窗放宽宽度、禁横向滚动并预留滚动条边距，避免右侧标签被挤压/遮挡");
        Check(xaml.Contains("Text=\"{Binding SizeBadge}\"") && xaml.Contains("Text=\"{Binding Tag}\"")
            && xaml.Contains("FontFamily=\"{StaticResource StudioTextFontFamily}\""),
            "LUT 列表每行显示尺寸徽章（SizeBadge）并使用中文字体渲染右侧状态标签");
        int tagLine = xaml.IndexOf("Text=\"{Binding Tag}\"", StringComparison.Ordinal);
        string tagSnippet = xaml.Substring(tagLine, Math.Min(220, xaml.Length - tagLine));
        Check(!tagSnippet.Contains("TextLineBounds=\"Tight\""), "右侧标签移除 Tight 裁剪，防止「内置/当前」字形被裁");
        Check(studio.Contains("CubeLut.TryReadGridSize") && studio.Contains("BuiltInLuts.DefaultGridSize")
            && studio.Contains("SizeBadge => GridSize >= 2 ? $\"{GridSize}³\" : \"未知\""),
            "内置与导入 LUT 均读取并展示网格尺寸（如 33³/65³）");

        // 导出规格控件接线
        foreach (string id in new[]
        {
            "ExportSizeBox", "ExportCustomSizeBox", "ExportInterpolationBox",
            "ExportPrecision6Button", "ExportPrecision9Button", "ExportPrecision15Button", "ExportSpecSummaryText"
        })
            Check(xaml.Contains($"x:Name=\"{id}\""), "导出规格控件存在：" + id);
        Check(code.Contains("ExportOptions: action == \"export\"") && code.Contains("LutResampler.TryParseCustomGridSize"),
            "页面导出逻辑正确传递 LutExportOptions 并校验自定义尺寸");
    }

    private static void HeaderGridSizeChecks(string evidence)
    {
        string dir = Path.Combine(evidence, "header-probe");
        Directory.CreateDirectory(dir);
        foreach (int n in new[] { 17, 33, 49, 65 })
        {
            string file = Path.Combine(dir, $"probe_{n}.cube");
            File.WriteAllText(file, $"# comment header\nTITLE \"测试 {n} # tag\"\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1 1 1\nLUT_3D_SIZE {n}\n0 0 0\n");
            Check(CubeLut.TryReadGridSize(file, out int parsed) && parsed == n, $"TryReadGridSize 快速读取头尺寸 {n}³");
        }
        string bad1 = Path.Combine(dir, "bad_range.cube");
        File.WriteAllText(bad1, "LUT_3D_SIZE 1\n0 0 0\n");
        Check(!CubeLut.TryReadGridSize(bad1, out _), "TryReadGridSize 拒绝非法尺寸 1");
        string bad2 = Path.Combine(dir, "bad_oversize.cube");
        File.WriteAllText(bad2, "LUT_3D_SIZE 257\n0 0 0\n");
        Check(!CubeLut.TryReadGridSize(bad2, out _), "TryReadGridSize 拒绝超限尺寸 257");
        string bad3 = Path.Combine(dir, "bad_body_first.cube");
        File.WriteAllText(bad3, "0.0 0.0 0.0\nLUT_3D_SIZE 33\n");
        Check(!CubeLut.TryReadGridSize(bad3, out _), "TryReadGridSize 拒绝采样体先于 LUT_3D_SIZE 的文件");
        Check(!CubeLut.TryReadGridSize(Path.Combine(dir, "missing.cube"), out _), "TryReadGridSize 安全处理不存在文件");

        string builtInCache = Path.Combine(dir, "builtin");
        foreach (var preset in BuiltInLuts.All)
        {
            string p = BuiltInLuts.EnsureCubeFile(preset.Id, builtInCache);
            Check(CubeLut.TryReadGridSize(p, out int s) && s == BuiltInLuts.DefaultGridSize && s == 33,
                $"内置 LUT {preset.Id} 落盘尺寸为 33³");
        }
    }

    private static void ValidationChecks(string evidence)
    {
        foreach (string bad in new[] { "", "   ", "0", "1", "-17", "257", "999", "33.5", "abc" })
            Check(!LutResampler.TryParseCustomGridSize(bad, out _, out string err) && err.Length > 0,
                $"拒绝非法自定义尺寸 \"{bad}\"");
        foreach (var (text, expected) in new[] { ("2", 2), ("17", 17), ("33", 33), ("49", 49), ("65", 65), ("129", 129), ("256", 256) })
            Check(LutResampler.TryParseCustomGridSize(text, out int got, out _) && got == expected,
                $"接受合法自定义尺寸 {expected}");

        CheckThrows<ArgumentOutOfRangeException>(() => LutResampler.ValidateOptions(new LutExportOptions(TargetSize: 1)), "拒绝 TargetSize=1");
        CheckThrows<ArgumentOutOfRangeException>(() => LutResampler.ValidateOptions(new LutExportOptions(TargetSize: 257)), "拒绝 TargetSize=257");
        CheckThrows<ArgumentOutOfRangeException>(() => LutResampler.ValidateOptions(new LutExportOptions(DecimalPlaces: 8)), "拒绝不支持小数位 8");
        CheckThrows<ArgumentException>(() => LutResampler.ValidateOptions(new LutExportOptions(65, LutInterpolationMethod.None, 9), sourceSize: 33),
            "拒绝「不重采样 + 33→65」矛盾组合");

        // 不重采样 + 保持原始尺寸合法
        LutResampler.ValidateOptions(new LutExportOptions(null, LutInterpolationMethod.None, 9), sourceSize: 33);
        LutResampler.ValidateOptions(new LutExportOptions(33, LutInterpolationMethod.None, 9), sourceSize: 33);
        Check(true, "允许「不重采样 + 保持原始尺寸」");

        // 含 NaN / Infinity 的 LUT 拒绝重采样
        var nanLut = new HighPrecisionCubeLut(2, Enumerable.Repeat(new RgbDouble(double.NaN, 0, 0), 8).ToArray(),
            "nan", RgbDouble.Zero, RgbDouble.One);
        CheckThrows<InvalidDataException>(() => LutResampler.Resample(nanLut, new LutExportOptions(5, LutInterpolationMethod.Tetrahedral, 9)),
            "拒绝含 NaN 的源 LUT");
        var infLut = new HighPrecisionCubeLut(2, Enumerable.Repeat(new RgbDouble(double.PositiveInfinity, 0, 0), 8).ToArray(),
            "inf", RgbDouble.Zero, RgbDouble.One);
        CheckThrows<InvalidDataException>(() => LutResampler.Resample(infLut, new LutExportOptions(5, LutInterpolationMethod.Tetrahedral, 9)),
            "拒绝含 Infinity 的源 LUT");

        // 服务层拒绝无效自定义尺寸与矛盾组合
        string valid33 = WriteSyntheticCube(Path.Combine(evidence, "valid33.cube"), 33, "Valid 33", RgbDouble.Zero, RgbDouble.One, IdentityFunc, 9);
        var svc = new LutSplitService();
        var badNone = svc.Run(new LutSplitRequest("export", valid33, Path.Combine(evidence, "bad_none.cube"), "original",
            ExportOptions: new LutExportOptions(65, LutInterpolationMethod.None, 9)));
        Check(!badNone.Success && !File.Exists(Path.Combine(evidence, "bad_none.cube")), "服务层拒绝「不重采样 + 33→65」且不留产物");
    }

    private static void CoreResampleMatrixChecks(string evidence)
    {
        string dir = Path.Combine(evidence, "matrix");
        Directory.CreateDirectory(dir);
        var svc = new LutSplitService();

        // 1. 恒等 LUT（33→65 四面体/三线性、17→65、65 保持原始、33→49 自定义）
        string id33 = WriteSyntheticCube(Path.Combine(dir, "identity_33.cube"), 33, "Identity 33", RgbDouble.Zero, RgbDouble.One, IdentityFunc, 15);
        string id17 = WriteSyntheticCube(Path.Combine(dir, "identity_17.cube"), 17, "Identity 17", RgbDouble.Zero, RgbDouble.One, IdentityFunc, 15);
        string id65 = WriteSyntheticCube(Path.Combine(dir, "identity_65.cube"), 65, "Identity 65", RgbDouble.Zero, RgbDouble.One, IdentityFunc, 15);

        RunExportCase(svc, "恒等 33→65（四面体 9位）", "恒等 LUT", id33, Path.Combine(dir, "id_33_to_65_tet_9.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9), 65, 1e-8, IdentityFunc);
        RunExportCase(svc, "恒等 33→65（三线性 9位）", "恒等 LUT", id33, Path.Combine(dir, "id_33_to_65_tri_9.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Trilinear, 9), 65, 1e-8, IdentityFunc);
        RunExportCase(svc, "恒等 17→65（四面体 15位）", "恒等 LUT", id17, Path.Combine(dir, "id_17_to_65_tet_15.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 15), 65, 1e-13, IdentityFunc);
        RunExportCase(svc, "恒等 65 保持原始（不重采样 9位）", "恒等 LUT", id65, Path.Combine(dir, "id_65_keep_9.cube"),
            new LutExportOptions(null, LutInterpolationMethod.None, 9), 65, 1e-8, IdentityFunc);
        RunExportCase(svc, "恒等 33→49 自定义（四面体 15位）", "恒等 LUT", id33, Path.Combine(dir, "id_33_to_49_tet_15.cube"),
            new LutExportOptions(49, LutInterpolationMethod.Tetrahedral, 15), 49, 1e-13, IdentityFunc);

        // 2. 非线性电影曲线 LUT（33→65、17→65、65 保持原始、65→33 降采样、33→49 自定义，6/9/15 位精度）
        string nl17 = WriteSyntheticCube(Path.Combine(dir, "nonlinear_17.cube"), 17, "Nonlinear S-Curve 17", RgbDouble.Zero, RgbDouble.One, NonlinearFunc, 15);
        string nl33 = WriteSyntheticCube(Path.Combine(dir, "nonlinear_33.cube"), 33, "Nonlinear S-Curve 33", RgbDouble.Zero, RgbDouble.One, NonlinearFunc, 15);
        string nl65 = WriteSyntheticCube(Path.Combine(dir, "nonlinear_65.cube"), 65, "Nonlinear S-Curve 65", RgbDouble.Zero, RgbDouble.One, NonlinearFunc, 15);

        var v6 = RunExportCase(svc, "非线性 33→65（四面体 6位）", "非线性曲线", nl33, Path.Combine(dir, "nl_33_to_65_tet_6.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 6), 65, 1e-5, NonlinearFunc);
        var v9 = RunExportCase(svc, "非线性 33→65（四面体 9位）", "非线性曲线", nl33, Path.Combine(dir, "nl_33_to_65_tet_9.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9), 65, 1e-8, NonlinearFunc);
        var v15 = RunExportCase(svc, "非线性 33→65（四面体 15位）", "非线性曲线", nl33, Path.Combine(dir, "nl_33_to_65_tet_15.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 15), 65, 1e-13, NonlinearFunc);
        Check(v15.MaxChannelError < v9.MaxChannelError && v9.MaxChannelError < v6.MaxChannelError,
            $"精度单调收敛：15位({v15.MaxChannelError:E2}) < 9位({v9.MaxChannelError:E2}) < 6位({v6.MaxChannelError:E2})");

        RunExportCase(svc, "非线性 33→65（三线性 9位）", "非线性曲线", nl33, Path.Combine(dir, "nl_33_to_65_tri_9.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Trilinear, 9), 65, 2e-3, NonlinearFunc);
        RunExportCase(svc, "非线性 17→65（四面体 9位）", "非线性曲线", nl17, Path.Combine(dir, "nl_17_to_65_tet_9.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9), 65, 1e-8, NonlinearFunc);
        RunExportCase(svc, "非线性 17→65（三线性 9位）", "非线性曲线", nl17, Path.Combine(dir, "nl_17_to_65_tri_9.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Trilinear, 9), 65, 5e-3, NonlinearFunc);
        RunExportCase(svc, "非线性 65 保持原始（不重采样 9位）", "非线性曲线", nl65, Path.Combine(dir, "nl_65_keep_9.cube"),
            new LutExportOptions(null, LutInterpolationMethod.None, 9), 65, 1e-8, NonlinearFunc);
        RunExportCase(svc, "非线性 65→33 降采样（四面体 9位）", "非线性曲线", nl65, Path.Combine(dir, "nl_65_to_33_tet_9.cube"),
            new LutExportOptions(33, LutInterpolationMethod.Tetrahedral, 9), 33, 5e-3, NonlinearFunc);
        RunExportCase(svc, "非线性 33→49 自定义（四面体 9位）", "非线性曲线", nl33, Path.Combine(dir, "nl_33_to_49_tet_9.cube"),
            new LutExportOptions(49, LutInterpolationMethod.Tetrahedral, 9), 49, 2e-3, NonlinearFunc);

        // 3. 通道交叉 LUT：验证四面体与三线性行为确有差异且都正确，同时验证中性灰对角线精确性
        string cc17 = WriteSyntheticCube(Path.Combine(dir, "cross_17.cube"), 17, "Cross-Channel Twist 17", RgbDouble.Zero, RgbDouble.One, CrossChannelFunc, 15);
        string cc33 = WriteSyntheticCube(Path.Combine(dir, "cross_33.cube"), 33, "Cross-Channel Twist 33", RgbDouble.Zero, RgbDouble.One, CrossChannelFunc, 15);

        string ccTetPath = Path.Combine(dir, "cc_33_to_65_tet_9.cube");
        string ccTriPath = Path.Combine(dir, "cc_33_to_65_tri_9.cube");
        RunExportCase(svc, "通道交叉 33→65（四面体 9位）", "通道交叉", cc33, ccTetPath,
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9), 65, 1e-8, CrossChannelFunc);
        RunExportCase(svc, "通道交叉 33→65（三线性 9位）", "通道交叉", cc33, ccTriPath,
            new LutExportOptions(65, LutInterpolationMethod.Trilinear, 9), 65, 3e-3, CrossChannelFunc);
        RunExportCase(svc, "通道交叉 17→65（四面体 9位）", "通道交叉", cc17, Path.Combine(dir, "cc_17_to_65_tet_9.cube"),
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9), 65, 1e-8, CrossChannelFunc);

        // 证明四面体与三线性对非线性通道交叉 LUT 产出真实不同的中间点（非同一算法伪装）
        var loadedTet = CubeLut.LoadHighPrecision(ccTetPath);
        var loadedTri = CubeLut.LoadHighPrecision(ccTriPath);
        double maxTetVsTri = 0;
        for (int i = 0; i < loadedTet.Values.Length; i++)
        {
            maxTetVsTri = Math.Max(maxTetVsTri, Math.Abs(loadedTet.Values[i].R - loadedTri.Values[i].R));
            maxTetVsTri = Math.Max(maxTetVsTri, Math.Abs(loadedTet.Values[i].G - loadedTri.Values[i].G));
            maxTetVsTri = Math.Max(maxTetVsTri, Math.Abs(loadedTet.Values[i].B - loadedTri.Values[i].B));
        }
        Check(maxTetVsTri > 1e-5, $"四面体与三线性在非线性通道交叉 LUT 上产生真实可区分结果（最大差 {maxTetVsTri:E3}）");

        // 验证中性灰轴：R=G=B 时四面体严格沿 C000→C111 主对角线插值
        var ccSrc = CubeLut.LoadHighPrecision(cc17);
        var graySample = LutResampler.Sample(ccSrc, new RgbDouble(0.375, 0.375, 0.375), LutInterpolationMethod.Tetrahedral);
        // 0.375 * 16 = 6.0，精确落在节点 6；再测非节点 0.34375 * 16 = 5.5（节点 5 与 6 中点）
        var midGray = LutResampler.Sample(ccSrc, new RgbDouble(5.5 / 16.0, 5.5 / 16.0, 5.5 / 16.0), LutInterpolationMethod.Tetrahedral);
        var g5 = ccSrc.Values[(5 * 17 + 5) * 17 + 5];
        var g6 = ccSrc.Values[(6 * 17 + 6) * 17 + 6];
        var expectedMid = new RgbDouble((g5.R + g6.R) * 0.5, (g5.G + g6.G) * 0.5, (g5.B + g6.B) * 0.5);
        Check(Math.Abs(midGray.R - expectedMid.R) < 1e-14 && Math.Abs(midGray.G - expectedMid.G) < 1e-14
            && Math.Abs(midGray.B - expectedMid.B) < 1e-14 && graySample.IsFinite,
            "四面体沿中性灰对角线精确线性插值（误差 < 1e-14）");

        // 4. 真实内置 Sony S-Log3 官方还原 LUT（33→65 四面体 / 三线性 & 33 保持原始）
        string builtInCache = Path.Combine(dir, "builtin");
        string slog709 = BuiltInLuts.EnsureCubeFile(BuiltInLuts.Slog3ToRec709Id, builtInCache);
        RunExportCase(svc, "内置 Sony S-Log3→Rec.709 33→65（四面体 9位）", "真实 Sony S-Log3 LUT", slog709,
            Path.Combine(dir, "slog709_33_to_65_tet_9.cube"), new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9), 65, 1e-8);
        RunExportCase(svc, "内置 Sony S-Log3→Rec.709 33→65（三线性 9位）", "真实 Sony S-Log3 LUT", slog709,
            Path.Combine(dir, "slog709_33_to_65_tri_9.cube"), new LutExportOptions(65, LutInterpolationMethod.Trilinear, 9), 65, 5e-3);
        RunExportCase(svc, "内置 Sony S-Log3→Rec.709 33 保持原始（9位）", "真实 Sony S-Log3 LUT", slog709,
            Path.Combine(dir, "slog709_33_keep_9.cube"), new LutExportOptions(null, LutInterpolationMethod.None, 9), 33, 1e-8);
    }

    private static void ExtendedRangeAndDomainChecks(string evidence)
    {
        string dir = Path.Combine(evidence, "domain-hdr");
        Directory.CreateDirectory(dir);
        var svc = new LutSplitService();

        // 1. 扩展定义域 [-0.1, 1.5] + 超出 [0,1] 的合法输出值（负值到 -0.18，高光到 +1.42）不随意 Clamp
        var dMin1 = new RgbDouble(-0.1, -0.1, -0.1);
        var dMax1 = new RgbDouble(1.5, 1.5, 1.5);
        RgbDouble HdrFunc(double r, double g, double b) => new(
            -0.18 + 1.60 * Math.Pow(r, 0.92) + 0.04 * (g - b),
            -0.12 + 1.52 * Math.Pow(g, 1.05) - 0.03 * (r - b),
            -0.15 + 1.55 * Math.Pow(b, 0.96) + 0.02 * (r - g));

        string hdr33 = WriteSyntheticCube(Path.Combine(dir, "hdr_ext_33.cube"), 33, "HDR Extended Domain", dMin1, dMax1, HdrFunc, 15);
        string hdrOut = Path.Combine(dir, "hdr_ext_33_to_65_tet_15.cube");
        var hdrVer = RunExportCase(svc, "超域 HDR [-0.1,1.5] 33→65（四面体 15位）", "超域/非 [0,1]", hdr33, hdrOut,
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 15), 65, 1e-13, note: "输出含负值与 >1.0 均未 Clamp");

        var hdrReloaded = CubeLut.LoadHighPrecision(hdrOut);
        double minVal = hdrReloaded.Values.Min(v => Math.Min(v.R, Math.Min(v.G, v.B)));
        double maxVal = hdrReloaded.Values.Max(v => Math.Max(v.R, Math.Max(v.G, v.B)));
        Check(minVal < -0.15 && maxVal > 1.38, $"超 [0,1] 合法值未随意 Clamp（导出范围 [{minVal:F4}, {maxVal:F4}]）");
        Check(Math.Abs(hdrReloaded.DomainMin.R - (-0.1)) < 1e-12 && Math.Abs(hdrReloaded.DomainMax.R - 1.5) < 1e-12,
            "扩展 DOMAIN_MIN / DOMAIN_MAX 精确保留");
        Check(hdrReloaded.Title.Contains("HDR Extended Domain"), "原始 TITLE 保留完整");
        Check(hdrVer.DomainPreserved && hdrVer.AllFinite, "超域导出校验通过");

        // 2. 窄视频范围 + 非对称三通道定义域
        var dMin2 = new RgbDouble(-0.05, 0.0625, 0.02);
        var dMax2 = new RgbDouble(1.2, 0.91796875, 2.0);
        string asym33 = WriteSyntheticCube(Path.Combine(dir, "asym_domain_33.cube"), 33, "Asymmetric Video Domain", dMin2, dMax2, CrossChannelFunc, 15);
        string asymOut = Path.Combine(dir, "asym_domain_33_to_65_tet_9.cube");
        RunExportCase(svc, "非对称定义域 33→65（四面体 9位）", "非对称 Domain", asym33, asymOut,
            new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9), 65, 1e-8);
        var asymReloaded = CubeLut.LoadHighPrecision(asymOut);
        Check(Math.Abs(asymReloaded.DomainMin.G - 0.0625) < 1e-12 && Math.Abs(asymReloaded.DomainMax.G - 0.91796875) < 1e-12
            && Math.Abs(asymReloaded.DomainMax.B - 2.0) < 1e-12,
            "非对称与窄视频定义域边界无损保留");
    }

    private static void PipelineOrderChecks(string evidence)
    {
        string dir = Path.Combine(evidence, "pipeline-order");
        Directory.CreateDirectory(dir);
        // 构造强非线性 17³ LUT，放大「先拆分再重采样」vs「先升 65 再拆分」的数学差异
        string srcPath = WriteSyntheticCube(Path.Combine(dir, "order_17.cube"), 17, "Order Proof 17", RgbDouble.Zero, RgbDouble.One,
            (r, g, b) => new RgbDouble(
                Math.Clamp(Math.Pow(r, 0.55) * 1.15 - 0.12 * b, 0, 1),
                Math.Clamp(Math.Pow(g, 1.65) * 0.85 + 0.15 * r, 0, 1),
                Math.Clamp(Math.Pow(b, 0.75) * 0.95 + 0.10 * g, 0, 1)), 15);

        string svcOut = Path.Combine(dir, "svc_color_17_to_65.cube");
        var options = new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9);
        var res = new LutSplitService().Run(new LutSplitRequest("export", srcPath, svcOut, "color",
            ColorStrength: 150, LightStrength: 100, Protect: 10, SlogConservative: false, ExportOptions: options));
        Check(res.Success && res.Size == 65 && res.SourceSize == 17, "拆分+重采样组合导出成功（17³→65³）");

        var loadedSrc = CubeLut.LoadHighPrecision(srcPath);
        var settings = new LutPreviewSettings("color", 150, 100, 10, false);

        // 正确顺序：先在 17³ 上执行现有拆分，再重采样至 65³
        var splitFirst = HighPrecisionCubeLut.FromCubeLut(LutPreviewMapper.Map(loadedSrc.ToCubeLut(), settings));
        var expectedGood = LutResampler.Resample(splitFirst, options);

        // 禁止顺序：先升 65³ 再拆分
        var upsampledFirst = LutResampler.Resample(loadedSrc, options);
        var forbiddenOrder = HighPrecisionCubeLut.FromCubeLut(LutPreviewMapper.Map(upsampledFirst.ToCubeLut(), settings));

        var actual = CubeLut.LoadHighPrecision(svcOut);
        double diffVsGood = MaxGridDiff(actual, expectedGood);
        double diffVsForbidden = MaxGridDiff(actual, forbiddenOrder);
        Check(diffVsGood < 1e-8, $"服务导出严格匹配「先拆分再重采样」顺序（最大差 {diffVsGood:E3}）");
        Check(diffVsForbidden > 1e-3, $"明确区别于禁止的「先升65再拆分」顺序（差异 {diffVsForbidden:E3}）");
        ReportRows.Add(new ReportRow("拆分后重采样顺序验证 17→65（color C150 P10）", "管线顺序验证", "[0,1]³",
            res.Verifications[0], Note: $"vs 先拆后升={diffVsGood:E2}；vs 禁止先升后拆={diffVsForbidden:E2}"));
    }

    private static void LegacyBatchCancelDeterminismChecks(string evidence)
    {
        string dir = Path.Combine(evidence, "regression");
        Directory.CreateDirectory(dir);
        var svc = new LutSplitService();

        string src33 = WriteSyntheticCube(Path.Combine(dir, "sample33.cube"), 33, "Regression Sample", RgbDouble.Zero, RgbDouble.One, NonlinearFunc, 9);

        // 1. 兼容旧调用（ExportOptions == null）：原始尺寸 33³ + 6 位小数 + 原文件名格式
        string legacyDir = Path.Combine(dir, "legacy");
        var legacyRes = svc.Run(new LutSplitRequest("export", src33, legacyDir, "all"));
        Check(legacyRes.Success && legacyRes.Outputs.Count == 4 && legacyRes.Size == 33, "旧默认批量导出兼容（33³，4 份）");
        foreach (string p in legacyRes.Outputs)
        {
            Check(!Path.GetFileName(p).Contains("_33.cube") && !Path.GetFileName(p).Contains("_65.cube"),
                "旧默认文件名保持原规范：" + Path.GetFileName(p));
            VerifyDecimalFormat(p, 6, 33);
        }

        // 2. 批量 4 模式 33→65 + 进度上报
        string batchDir = Path.Combine(dir, "batch65");
        var percents = new List<int>();
        var batchRes = svc.Run(new LutSplitRequest("export", src33, batchDir, "all",
            ExportOptions: new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9)),
            progress: p => percents.Add(p.Percent));
        Check(batchRes.Success && batchRes.Outputs.Count == 4 && batchRes.Size == 65 && batchRes.Verifications.Count == 4,
            "批量 4 模式 33→65 全部成功并附 4 份校验报告");
        Check(percents.Count >= 5 && percents[^1] == 100 && percents.SequenceEqual(percents.OrderBy(v => v)),
            "批量导出进度单调递增并到达 100%");
        foreach (string p in batchRes.Outputs)
        {
            Check(Path.GetFileName(p).EndsWith("_65.cube", StringComparison.Ordinal), "批量重采样文件名含 _65 后缀：" + Path.GetFileName(p));
            VerifyDecimalFormat(p, 9, 65);
        }

        // 3. 文件安全：默认不覆盖已有输出
        byte[] beforeHash = SHA256.HashData(File.ReadAllBytes(batchRes.Outputs[0]));
        var dupRes = svc.Run(new LutSplitRequest("export", src33, batchDir, "all",
            ExportOptions: new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9)));
        Check(!dupRes.Success && dupRes.Message.Contains("输出已存在"), "批量重采样同样拒绝静默覆盖已有文件");
        Check(SHA256.HashData(File.ReadAllBytes(batchRes.Outputs[0])).SequenceEqual(beforeHash), "拒绝覆盖后原文件字节不变");

        // 4. 取消支持：中途取消不残留产物
        string cancelOut = Path.Combine(dir, "cancelled_65.cube");
        int ticks = 0;
        var cancelRes = svc.Run(new LutSplitRequest("export", src33, cancelOut, "original",
            ExportOptions: new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9)),
            isCancelled: () => ++ticks > 15);
        Check(!cancelRes.Success && cancelRes.Cancelled && !File.Exists(cancelOut), "重采样中途取消正常中止且无残留文件");

        // 5. 确定性输出：两次相同导出字节完全一致（SHA-256 相等）
        string det1 = Path.Combine(dir, "det1.cube");
        string det2 = Path.Combine(dir, "det2.cube");
        var detOpt = new LutExportOptions(65, LutInterpolationMethod.Tetrahedral, 9);
        var r1 = svc.Run(new LutSplitRequest("export", src33, det1, "rebuild", 110, 90, 15, ExportOptions: detOpt));
        var r2 = svc.Run(new LutSplitRequest("export", src33, det2, "rebuild", 110, 90, 15, ExportOptions: detOpt));
        Check(r1.Success && r2.Success && SHA256.HashData(File.ReadAllBytes(det1)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(det2))),
            "重复执行相同拆分+重采样导出字节完全确定一致（SHA-256 相等）");
    }

    private static LutResampleVerification RunExportCase(
        LutSplitService svc,
        string caseName,
        string lutType,
        string inputPath,
        string outputPath,
        LutExportOptions options,
        int expectedSize,
        double maxAllowedChannelErr,
        Func<double, double, double, RgbDouble>? analyticGroundTruth = null,
        string note = "")
    {
        var result = svc.Run(new LutSplitRequest("export", inputPath, outputPath, "original", ExportOptions: options));
        Check(result.Success, $"导出成功：{caseName}（{result.Message}）");
        Check(result.Size == expectedSize && result.Verifications.Count == 1, $"尺寸与校验记录齐备：{caseName}");
        var v = result.Verifications[0];
        Check(v.Passed && v.GridCountValid && v.AllFinite && v.DomainPreserved && v.PointCount == (long)expectedSize * expectedSize * expectedSize,
            $"结构与 Domain 校验通过：{caseName}（{v.PointCount} 点）");
        Check(v.MaxChannelError <= maxAllowedChannelErr,
            $"重采样误差达标：{caseName}（Max={v.MaxChannelError:E3} <= {maxAllowedChannelErr:E3}，Mean={v.MeanChannelError:E3}，RMSE={v.RmseChannel:E3}）");
        VerifyDecimalFormat(outputPath, options.DecimalPlaces, expectedSize);

        var reloaded = CubeLut.LoadHighPrecision(outputPath);
        double? analyticMax = null;
        double? analyticRmse = null;
        if (analyticGroundTruth is not null)
        {
            var evalMethod = options.Interpolation == LutInterpolationMethod.None
                ? LutInterpolationMethod.Tetrahedral
                : options.Interpolation;
            const int probe = 25;
            double maxErr = 0, sumSq = 0;
            for (int b = 0; b < probe; b++)
                for (int g = 0; g < probe; g++)
                    for (int r = 0; r < probe; r++)
                    {
                        double ur = r / (probe - 1.0), ug = g / (probe - 1.0), ub = b / (probe - 1.0);
                        var gt = analyticGroundTruth(ur, ug, ub);
                        var got = LutResampler.SampleNormalized(reloaded, ur, ug, ub, evalMethod);
                        double dr = Math.Abs(got.R - gt.R), dg = Math.Abs(got.G - gt.G), db = Math.Abs(got.B - gt.B);
                        maxErr = Math.Max(maxErr, Math.Max(dr, Math.Max(dg, db)));
                        sumSq += dr * dr + dg * dg + db * db;
                    }
            analyticMax = maxErr;
            analyticRmse = Math.Sqrt(sumSq / (probe * probe * probe * 3.0));
        }

        string domText = FormattableString.Invariant(
            $"[{reloaded.DomainMin.R:G5},{reloaded.DomainMin.G:G5},{reloaded.DomainMin.B:G5}]→[{reloaded.DomainMax.R:G5},{reloaded.DomainMax.G:G5},{reloaded.DomainMax.B:G5}]");
        ReportRows.Add(new ReportRow(caseName, lutType, domText, v, analyticMax, analyticRmse, note));
        return v;
    }

    private static void VerifyDecimalFormat(string path, int decimals, int expectedSize)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Check(!bytes.Take(3).SequenceEqual(new byte[] { 239, 187, 191 }), "UTF-8 无 BOM：" + Path.GetFileName(path));
        string[] lines = new UTF8Encoding(false, true).GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var regex = new Regex($@"^-?\d+\.\d{{{decimals}}} -?\d+\.\d{{{decimals}}} -?\d+\.\d{{{decimals}}}$", RegexOptions.Compiled);
        string negZero = "-0." + new string('0', decimals);
        int sampleCount = 0;
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("DOMAIN_MIN", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("DOMAIN_MAX", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("#", StringComparison.Ordinal))
                continue;
            if (!regex.IsMatch(line))
                throw new InvalidOperationException($"小数精度不符（期望 {decimals} 位）：{Path.GetFileName(path)} -> {line}");
            if (line.Contains(negZero, StringComparison.Ordinal))
                throw new InvalidOperationException($"出现负零文本 {negZero}：{Path.GetFileName(path)} -> {line}");
            sampleCount++;
        }
        long expected = (long)expectedSize * expectedSize * expectedSize;
        Check(sampleCount == expected, $"精确 {decimals} 位小数且采样行数={expected}：{Path.GetFileName(path)}");
    }

    private static double MaxGridDiff(HighPrecisionCubeLut a, HighPrecisionCubeLut b)
    {
        Check(a.Size == b.Size && a.Values.Length == b.Values.Length, "网格尺寸一致");
        double max = 0;
        for (int i = 0; i < a.Values.Length; i++)
        {
            max = Math.Max(max, Math.Abs(a.Values[i].R - b.Values[i].R));
            max = Math.Max(max, Math.Abs(a.Values[i].G - b.Values[i].G));
            max = Math.Max(max, Math.Abs(a.Values[i].B - b.Values[i].B));
        }
        return max;
    }

    private static string WriteSyntheticCube(
        string path,
        int size,
        string title,
        RgbDouble domainMin,
        RgbDouble domainMax,
        Func<double, double, double, RgbDouble> fn,
        int decimalPlaces)
    {
        var values = new RgbDouble[size * size * size];
        double denom = size - 1.0;
        int idx = 0;
        for (int b = 0; b < size; b++)
            for (int g = 0; g < size; g++)
                for (int r = 0; r < size; r++)
                    values[idx++] = fn(r / denom, g / denom, b / denom);

        var lut = new HighPrecisionCubeLut(size, values, title, domainMin, domainMax);
        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(false)) { NewLine = "\n" };
        LutResampler.WriteCube(writer, lut, decimalPlaces);
        return path;
    }

    private static RgbDouble IdentityFunc(double r, double g, double b) => new(r, g, b);

    private static RgbDouble NonlinearFunc(double r, double g, double b)
    {
        static double SCurve(double x, double p) => Math.Pow(x, p) / (Math.Pow(x, p) + Math.Pow(1.0 - x, p) + 1e-12);
        return new RgbDouble(
            0.03 + 0.94 * SCurve(r, 1.35),
            0.02 + 0.95 * Math.Pow(g, 1.18),
            0.04 + 0.91 * SCurve(b, 0.88));
    }

    private static RgbDouble CrossChannelFunc(double r, double g, double b)
    {
        // 非线性 + 强三通道交叉耦合，放大四面体与三线性差异
        double nr = Math.Clamp(0.78 * Math.Pow(r, 0.85) + 0.16 * g * g + 0.06 * Math.Sin(b * Math.PI * 0.5), 0.0, 1.0);
        double ng = Math.Clamp(0.12 * r * (1.0 - b) + 0.76 * Math.Pow(g, 1.25) + 0.12 * b, 0.0, 1.0);
        double nb = Math.Clamp(0.08 * r * g + 0.14 * Math.Pow(g, 0.9) + 0.78 * Math.Pow(b, 1.15), 0.0, 1.0);
        return new RgbDouble(nr, ng, nb);
    }

    private static void CheckThrows<TException>(Action action, string label) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            Check(true, label);
            return;
        }
        throw new InvalidOperationException("FAIL 未抛出预期异常 " + typeof(TException).Name + "：" + label);
    }

    private static void WriteErrorReport(string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# MediaTools v1.0.96 LUT 高精度重采样验证与误差报告");
        sb.AppendLine();
        sb.AppendLine($"- 生成时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"- 验证模块：`MediaTools.Services.Lut.LutResampler` + `MediaTools.Modules.Lut.LutSplitService`");
        sb.AppendLine($"- 独立高密度测试抽样：默认 38³ = 54,872 个 RGB 测试点（步长分母 37 与 16/32/64 互质，覆盖顶点、棱、面与体心非对齐点）");
        sb.AppendLine("- 技术口径说明：**33³→65³ / 17³→65³ 属于高精度网格重采样（四面体/三线性插值重建），不新增源 LUT 之外的色彩信息，不宣传“无损提升”。**");
        sb.AppendLine("- 管线顺序保证：读原始 → 解析尺寸/Domain → 现有拆分（原始网格） → 重采样 → 按精度输出 → 重读验证（严禁先升 65 再拆分）。");
        sb.AppendLine();
        sb.AppendLine("| 用例 | LUT 类型 | 网格变换 | 插值 | 精度 | 点数 | Domain/有限值 | 独立抽样最大通道误差 | 平均通道误差 | 通道 RMSE | 欧氏 RMSE | 备注 |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var row in ReportRows)
        {
            var v = row.Verification;
            string extra = row.Note;
            if (row.AnalyticMaxError is double am && row.AnalyticRmse is double ar)
            {
                string analyticText = FormattableString.Invariant($"vs解析真值 Max={am:E2} RMSE={ar:E2}");
                extra = string.IsNullOrEmpty(extra) ? analyticText : extra + "；" + analyticText;
            }
            sb.AppendLine(FormattableString.Invariant(
                $"| {row.CaseName} | {row.LutType} | {v.SourceSize}³→{v.TargetSize}³ | {LutResampler.FormatInterpolationName(v.Interpolation)} | {v.DecimalPlaces}位 | {v.PointCount} | {(v.DomainPreserved ? "保留" : "异常")}/{(v.AllFinite ? "有限" : "异常")} | {v.MaxChannelError:E3} | {v.MeanChannelError:E3} | {v.RmseChannel:E3} | {v.RmseEuclidean:E3} | {extra} |"));
        }
        sb.AppendLine();
        sb.AppendLine($"合计：{_checks} 项断言全部 PASS。");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }
}
