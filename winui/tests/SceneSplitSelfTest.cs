#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.SceneSplit;

internal static class SceneSplitSelfTest
{
    private static int _assertions;
    private static readonly List<string> Failures = new();

    private static void Check(bool condition, string message)
    {
        _assertions++;
        if (!condition)
        {
            Failures.Add(message);
            Console.Error.WriteLine("FAIL: " + message);
        }
    }

    public static async Task<int> Main()
    {
        TestNamingAndEditor();
        TestGeometryAndSampling();
        TestFfprobeJsonParsing();
        TestUiAndVersionInvariants();
        TestSyntheticAntiStrobeAndClubScenarios();
        await TestEndToEndFfmpegPipelineAsync();

        if (Failures.Count > 0)
        {
            Console.Error.WriteLine($"FAIL SceneSplitSelfTest: {Failures.Count} failures / {_assertions} assertions");
            return 1;
        }

        Console.WriteLine($"PASS SceneSplitSelfTest: {_assertions} assertions ({DateTimeOffset.Now:O})");
        return 0;
    }

    private static void TestNamingAndEditor()
    {
        Check(SceneSplitNaming.FormatSegmentFileName(1, 0.5, 12) == "001_0.50s.mp4", "首段规范命名 001_0.50s.mp4");
        Check(SceneSplitNaming.FormatSegmentFileName(12, 0.15, 12) == "012_0.15s.mp4", "0.15 秒短段规范命名 012_0.15s.mp4");
        Check(SceneSplitNaming.FormatSegmentFileName(999, 12.346, 999) == "999_12.35s.mp4", "三位数序号与四舍五入时长");
        Check(SceneSplitNaming.FormatSegmentFileName(1000, 1.0, 1005) == "1000_1.00s.mp4", "超千段自动扩位至 4 位");
        Check(!SceneSplitNaming.FormatSegmentFileName(1, 0.5, 5).Contains("source", StringComparison.OrdinalIgnoreCase), "视频命名不带源文件名");
        Check(SceneSplitNaming.AudioFileName == "audio.m4a", "整段音频独立命名为 audio.m4a");
        Check(SceneSplitNaming.IsGeneratedSegmentFileName("001_0.50s.mp4"), "识别生成的分段文件名");
        Check(!SceneSplitNaming.IsGeneratedSegmentFileName("custom_note.mp4"), "不误识别用户自有文件");

        string folder = SceneSplitNaming.ResolveOutputFolder(@"C:\clips\NightClub_Mix_01.mp4", @"D:\Exports");
        Check(folder == Path.GetFullPath(@"D:\Exports\NightClub_Mix_01"), "输出文件夹名=原文件名去扩展名");

        string defaultFolder = SceneSplitNaming.ResolveOutputFolder(@"C:\clips\SetA.mov", null);
        Check(defaultFolder == Path.GetFullPath(@"C:\clips\SetA"), "未指定导出路径时默认源视频同级目录");

        Check(SceneSplitNaming.SanitizeFolderName("CON") == "CON_clips", "规避 Windows 保留设备名");
        Check(SceneSplitNaming.SanitizeFolderName("bar:01*?.") == "bar_01__", "清洗非法路径字符与尾点");

        // 手动编辑：仅支持合并相邻段 / 删除切点，不提供新增切点
        var segs = new List<SceneSegment>
        {
            new(1, 0.0, 0.5, "t1.jpg"),
            new(2, 0.5, 0.65, "t2.jpg"),
            new(3, 0.65, 1.8, "t3.jpg")
        };
        var merged = SceneSegmentEditor.MergeWithNext(segs, 0);
        Check(merged.Count == 2, "合并第 1、2 段后剩 2 段");
        Check(merged[0].Index == 1 && Math.Abs(merged[0].StartSeconds - 0.0) < 1e-6 && Math.Abs(merged[0].EndSeconds - 0.65) < 1e-6, "合并后起止时间准确");
        Check(merged[0].ThumbnailPath == "t1.jpg", "合并保留前段封面");
        Check(merged[1].Index == 2 && Math.Abs(merged[1].StartSeconds - 0.65) < 1e-6 && Math.Abs(merged[1].EndSeconds - 1.8) < 1e-6, "后续段重新顺序编号");

        var delCut = SceneSegmentEditor.DeleteCutBefore(segs, 2);
        Check(delCut.Count == 2 && Math.Abs(delCut[1].StartSeconds - 0.5) < 1e-6 && Math.Abs(delCut[1].EndSeconds - 1.8) < 1e-6, "删除第 3 段前切点等价于合并第 2、3 段");

        var editorMethods = typeof(SceneSegmentEditor).GetMethods().Select(m => m.Name).ToArray();
        Check(!editorMethods.Any(n => n.Contains("AddCut", StringComparison.OrdinalIgnoreCase) || n.Contains("Split", StringComparison.OrdinalIgnoreCase)),
            "SceneSegmentEditor 不存在补刀/新增切点接口");
    }

    private static void TestGeometryAndSampling()
    {
        var land = SceneCutAnalysisEngine.ResolveAnalysisGeometry(1920, 1080);
        Check(land.Width == 64 && land.Height == 36, "横屏分析分辨率 64x36");
        var port = SceneCutAnalysisEngine.ResolveAnalysisGeometry(1080, 1920);
        Check(port.Width == 36 && port.Height == 64, "竖屏分析分辨率 36x64");
        var sq = SceneCutAnalysisEngine.ResolveAnalysisGeometry(1080, 1080);
        Check(sq.Width == 48 && sq.Height == 48, "方屏分析分辨率 48x48");

        Check(Math.Abs(SceneCutAnalysisEngine.ResolveAnalysisFps(60, 45) - 30.0) < 1e-6, "短视频 60fps 降至 30fps");
        Check(Math.Abs(SceneCutAnalysisEngine.ResolveAnalysisFps(24, 45) - 24.0) < 1e-6, "短视频 24fps 保持原生帧率");
        Check(Math.Abs(SceneCutAnalysisEngine.ResolveAnalysisFps(60, 300) - 20.0) < 1e-6, "中等长视频 5 分钟降至 20fps");
        Check(Math.Abs(SceneCutAnalysisEngine.ResolveAnalysisFps(60, 1800) - 15.0) < 1e-6, "超长视频 30 分钟抽帧加速至 15fps");
    }

    private static void TestFfprobeJsonParsing()
    {
        const string sampleJson = """
        {
          "streams": [
            {
              "codec_type": "video",
              "codec_name": "h264",
              "width": 1920,
              "height": 1080,
              "avg_frame_rate": "30000/1001",
              "side_data_list": [{ "rotation": -90 }]
            },
            {
              "codec_type": "audio",
              "codec_name": "aac"
            }
          ],
          "format": {
            "duration": "12.500000"
          }
        }
        """;

        var info = SceneSplitService.ParseFfprobeJson(@"C:\test\bar.mp4", sampleJson);
        Check(info is not null, "解析 ffprobe JSON 成功");
        Check(info!.Width == 1080 && info.Height == 1920, "带 -90 旋转元数据自动交换宽高为竖屏 1080x1920");
        Check(Math.Abs(info.Fps - 29.97003) < 0.01, "有理数帧率 30000/1001 正确解析");
        Check(Math.Abs(info.DurationSeconds - 12.5) < 1e-6, "时长 12.5s 正确解析");
        Check(info.HasAudio && info.AudioCodec == "aac", "正确识别音轨存在");
    }

    private static void TestUiAndVersionInvariants()
    {
        string? repoRoot = FindRepoRoot();
        Check(repoRoot is not null, "定位仓库根目录成功");
        if (repoRoot is null) return;

        string props = File.ReadAllText(Path.Combine(repoRoot, "winui", "Directory.Build.props"));
        Check(props.Contains("<VersionPrefix>1.0.97</VersionPrefix>", StringComparison.Ordinal), "版本号已递增至 1.0.97");

        string xaml = File.ReadAllText(Path.Combine(repoRoot, "winui", "src", "MediaTools.WinUI", "Pages", "SceneSplitPage.xaml"));
        var xdoc = System.Xml.Linq.XDocument.Parse(xaml);
        string visibleAttrs = string.Join(" ", xdoc.Descendants().SelectMany(e => e.Attributes()).Select(a => a.Value));
        Check(xaml.Contains("Title=\"拆段学节奏\"", StringComparison.Ordinal), "页面标题为「拆段学节奏」");
        Check(xaml.Contains("Content=\"钝\"", StringComparison.Ordinal)
            && xaml.Contains("Content=\"中\"", StringComparison.Ordinal)
            && xaml.Contains("Content=\"锐\"", StringComparison.Ordinal), "提供灵敏度三档（钝/中/锐）");
        Check(xaml.Contains("Content=\"合并下段\"", StringComparison.Ordinal), "段表提供合并相邻段/删除切点按钮");
        Check(xaml.Contains("Content=\"输出后打开文件夹\"", StringComparison.Ordinal), "提供「输出后打开文件夹」复选框");
        Check(xaml.Contains("Content=\"选择路径\"", StringComparison.Ordinal), "提供可选导出路径按钮");
        Check(xaml.Contains("Content=\"取消\"", StringComparison.Ordinal), "提供任务取消按钮");
        Check(!visibleAttrs.Contains("补刀", StringComparison.Ordinal)
            && !visibleAttrs.Contains("新增切点", StringComparison.Ordinal)
            && !visibleAttrs.Contains("添加切点", StringComparison.Ordinal), "UI 元素属性中不存在补刀/新增切点入口");
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "winui", "MediaTools.WinUI.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private static void TestSyntheticAntiStrobeAndClubScenarios()
    {
        const int w = 64;
        const int h = 36;
        const double fps = 30.0;

        // 场景 A：同机位剧烈爆闪（纯白过曝 1/2/3 帧 + 高亮非饱和爆闪 + 瞬态黑闪）-> 0 切点
        {
            var frames = new List<SceneFrameFeature>();
            for (int f = 0; f < 90; f++)
            {
                byte[] rgb = RenderScene(sceneId: 0, w, h, zoom: 1.0, panX: 0, panY: 0, gain: 1.0, tintR: 1.0, tintG: 1.0, tintB: 1.0, haze: 0.0, laserPhase: -1);
                if (f is 15 or 30 or 31 or 52 or 53 or 54) // 1/2/3 帧纯白爆闪
                    ApplyWhiteout(rgb, 0.96);
                else if (f is 42 or 66 or 67) // 非饱和强打亮爆闪（亮度暴涨 +120）
                    rgb = RenderScene(sceneId: 0, w, h, zoom: 1.0, panX: 0, panY: 0, gain: 2.8, tintR: 1.0, tintG: 1.0, tintB: 1.0, haze: 0.25, laserPhase: -1);
                else if (f is 76 or 77) // 2 帧黑闪
                    ApplyBlackout(rgb);

                frames.Add(SceneCutAnalysisEngine.ExtractFeature(rgb, w, h, f / fps));
            }

            foreach (var sens in new[] { SceneSplitSensitivity.Dull, SceneSplitSensitivity.Medium, SceneSplitSensitivity.Sharp })
            {
                var res = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 90 / fps, fps, sens);
                Check(res.CutTimestamps.Count == 0 && res.Segments.Count == 1,
                    $"场景A(剧烈白闪/亮闪/黑闪) [{sens}] 不误切：实得切点 {res.CutTimestamps.Count}");
            }
        }

        // 场景 B：同机位酒吧彩灯切换（深蓝 ↔ 洋红 ↔ 鲜红 ↔ 青色）-> 0 切点
        {
            var frames = new List<SceneFrameFeature>();
            (double r, double g, double b)[] washes =
            {
                (0.25, 0.45, 1.90), // 深蓝
                (1.80, 0.25, 1.65), // 洋红
                (1.95, 0.25, 0.25), // 鲜红
                (0.25, 1.70, 1.80), // 青光
            };
            for (int f = 0; f < 90; f++)
            {
                var wash = washes[(f / 8) % washes.Length];
                byte[] rgb = RenderScene(sceneId: 1, w, h, zoom: 1.0, panX: 0, panY: 0, gain: 1.0, wash.r, wash.g, wash.b, haze: 0.0, laserPhase: -1);
                frames.Add(SceneCutAnalysisEngine.ExtractFeature(rgb, w, h, f / fps));
            }
            var res = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 90 / fps, fps, SceneSplitSensitivity.Medium);
            Check(res.CutTimestamps.Count == 0, $"场景B(彩灯切换) 中档不误切：实得切点 {res.CutTimestamps.Count}");
        }

        // 场景 C：同机位激光束扫射 -> 0 切点
        {
            var frames = new List<SceneFrameFeature>();
            for (int f = 0; f < 90; f++)
            {
                double laserPhase = (f % 15 < 9) ? (f % 15) / 8.0 : -1.0;
                byte[] rgb = RenderScene(sceneId: 2, w, h, zoom: 1.0, panX: 0, panY: 0, gain: 0.8, 0.7, 0.9, 1.2, haze: 0.0, laserPhase: laserPhase);
                frames.Add(SceneCutAnalysisEngine.ExtractFeature(rgb, w, h, f / fps));
            }
            var res = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 90 / fps, fps, SceneSplitSensitivity.Medium);
            Check(res.CutTimestamps.Count == 0, $"场景C(激光扫射) 中档不误切：实得切点 {res.CutTimestamps.Count}");
        }

        // 场景 D：同机位烟雾弥漫 -> 0 切点
        {
            var frames = new List<SceneFrameFeature>();
            for (int f = 0; f < 90; f++)
            {
                double haze = 0.05 + 0.55 * Math.Sin(f / 90.0 * Math.PI);
                byte[] rgb = RenderScene(sceneId: 0, w, h, zoom: 1.0, panX: 0, panY: 0, gain: 1.0, 1.0, 1.0, 1.0, haze: haze, laserPhase: -1);
                frames.Add(SceneCutAnalysisEngine.ExtractFeature(rgb, w, h, f / fps));
            }
            var res = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 90 / fps, fps, SceneSplitSensitivity.Medium);
            Check(res.CutTimestamps.Count == 0, $"场景D(烟雾弥漫) 中档不误切：实得切点 {res.CutTimestamps.Count}");
        }

        // 场景 E：同机位快速推拉变焦与摇镜 -> 0 切点
        {
            var frames = new List<SceneFrameFeature>();
            for (int f = 0; f < 90; f++)
            {
                double zoom = 1.0 + 0.45 * (f / 89.0);
                double panX = 4.0 * Math.Sin(f / 14.0);
                byte[] rgb = RenderScene(sceneId: 1, w, h, zoom: zoom, panX: panX, panY: 0, gain: 1.0, 1.0, 1.0, 1.0, haze: 0.0, laserPhase: -1);
                frames.Add(SceneCutAnalysisEngine.ExtractFeature(rgb, w, h, f / fps));
            }
            var res = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 90 / fps, fps, SceneSplitSensitivity.Medium);
            Check(res.CutTimestamps.Count == 0, $"场景E(快速推拉摇镜) 中档不误切：实得切点 {res.CutTimestamps.Count}");
        }

        // 场景 F：连续真切 + 保留 0.16s / 0.17s 超短镜头（5 段，4 切点）
        {
            // 段1: 0..17 (0.60s), 段2: 18..22 (0.167s), 段3: 23..35 (0.433s), 段4: 36..40 (0.167s), 段5: 41..65 (0.833s)
            int[] cutFrames = { 18, 23, 36, 41 };
            var frames = new List<SceneFrameFeature>();
            for (int f = 0; f < 66; f++)
            {
                int sid = f < 18 ? 0 : f < 23 ? 1 : f < 36 ? 2 : f < 41 ? 3 : 4;
                byte[] rgb = RenderScene(sceneId: sid, w, h, zoom: 1.0, panX: 0, panY: 0, gain: 1.0, 1.0, 1.0, 1.0, haze: 0.0, laserPhase: -1);
                frames.Add(SceneCutAnalysisEngine.ExtractFeature(rgb, w, h, f / fps));
            }
            var res = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 66 / fps, fps, SceneSplitSensitivity.Medium);
            Check(res.Segments.Count == 5 && res.CutTimestamps.Count == 4,
                $"场景F(含 0.17s 超短镜头) 准确拆出 5 段：实得 {res.Segments.Count} 段");
            if (res.CutTimestamps.Count == 4)
            {
                for (int i = 0; i < 4; i++)
                {
                    double expected = cutFrames[i] / fps;
                    Check(Math.Abs(res.CutTimestamps[i] - expected) <= 0.04,
                        $"场景F 切点 #{i + 1} 误差 <=0.04s（期望 {expected:0.00}s，实测 {res.CutTimestamps[i]:0.00}s）");
                }
                Check(res.Segments[1].DurationSeconds >= 0.15 && res.Segments[1].DurationSeconds <= 0.21,
                    $"场景F 第 2 段 0.17s 完整保留（实测 {res.Segments[1].DurationSeconds:0.00}s）");
                Check(res.Segments[3].DurationSeconds >= 0.15 && res.Segments[3].DurationSeconds <= 0.21,
                    $"场景F 第 4 段 0.17s 完整保留（实测 {res.Segments[3].DurationSeconds:0.00}s）");
            }
        }

        // 场景 G：闪白转场（镜头 A -> 2 帧纯白 -> 镜头 B）必须只切 1 刀（2 段），绝不切出纯白碎段
        {
            var frames = new List<SceneFrameFeature>();
            for (int f = 0; f < 60; f++)
            {
                byte[] rgb;
                if (f < 28)
                    rgb = RenderScene(sceneId: 0, w, h, 1.0, 0, 0, 1.0, 1.0, 1.0, 1.0, 0.0, -1);
                else if (f is 28 or 29)
                {
                    rgb = new byte[w * h * 3];
                    Array.Fill(rgb, (byte)255);
                }
                else
                    rgb = RenderScene(sceneId: 2, w, h, 1.0, 0, 0, 1.0, 1.0, 1.0, 1.0, 0.0, -1);

                frames.Add(SceneCutAnalysisEngine.ExtractFeature(rgb, w, h, f / fps));
            }
            var res = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 60 / fps, fps, SceneSplitSensitivity.Medium);
            Check(res.CutTimestamps.Count == 1 && res.Segments.Count == 2,
                $"场景G(闪白转场) 仅切 1 刀得 2 段不产纯白碎片：实得切点 {res.CutTimestamps.Count}");
        }

        // 场景 H：高频连续频闪 + 手持晃动同时发生（每 5 帧闪 1~2 帧，持续 3 秒）-> 0 误切
        {
            var frames = new List<SceneFrameFeature>();
            for (int f = 0; f < 90; f++)
            {
                double panX = 1.5 * Math.Sin(f / 7.0);
                bool flash = (f % 6 == 2) || (f % 12 == 3);
                byte[] rgb = RenderScene(sceneId: 0, w, h, zoom: 1.0, panX: panX, panY: 0, gain: flash ? 3.2 : 1.0,
                    tintR: 1.0, tintG: 1.0, tintB: 1.0, haze: flash ? 0.35 : 0.0, laserPhase: -1);
                if (f % 12 == 2) ApplyWhiteout(rgb, 0.92);
                frames.Add(SceneCutAnalysisEngine.ExtractFeature(rgb, w, h, f / fps));
            }
            var resMed = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 90 / fps, fps, SceneSplitSensitivity.Medium);
            var resDull = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 90 / fps, fps, SceneSplitSensitivity.Dull);
            Check(resMed.CutTimestamps.Count == 0 && resDull.CutTimestamps.Count == 0,
                $"场景H(高频频闪+晃动) 中/钝两档零误切：中={resMed.CutTimestamps.Count}，钝={resDull.CutTimestamps.Count}");
        }

        // 场景 I：精确 0.15s 镜头在 15fps 长视频抽帧模式下仍被保留（不因量化丢失）
        {
            const double subFps = 15.0; // 长视频抽帧步长 66.7ms
            var frames = new List<SceneFrameFeature>();
            // 0..14 (1.0s) 场景0, 15..16 (0.133s 量化代表 0.15s 真镜头) 场景1, 17..35 (1.27s) 场景2
            for (int f = 0; f < 36; f++)
            {
                int sid = f < 15 ? 0 : f < 17 ? 1 : 2;
                byte[] rgb = RenderScene(sid, w, h, 1.0, 0, 0, 1.0, 1.0, 1.0, 1.0, 0.0, -1);
                frames.Add(SceneCutAnalysisEngine.ExtractFeature(rgb, w, h, f / subFps));
            }
            var res = SceneCutAnalysisEngine.AnalyzeTimeline(frames, 36 / subFps, 30.0, SceneSplitSensitivity.Medium);
            Check(res.Segments.Count == 3 && res.CutTimestamps.Count == 2,
                $"场景I(长视频 15fps 抽帧下 0.15s 短镜头仍完整保留)：实得 {res.Segments.Count} 段");
        }
    }

    private static async Task TestEndToEndFfmpegPipelineAsync()
    {
        string? ffmpeg = FindExecutableOnPath("ffmpeg.exe");
        string? ffprobe = FindExecutableOnPath("ffprobe.exe");
        Check(ffmpeg is not null && ffprobe is not null, "测试环境存在 ffmpeg 与 ffprobe");
        if (ffmpeg is null || ffprobe is null) return;

        string workDir = Path.Combine(Path.GetTempPath(), "mediatools-scenesplit-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workDir);

        try
        {
            // 生成真实 H.264 + AAC 酒吧爆闪综合样本（320x180, 30fps, 3.20s = 96 帧，4 个真实镜头）：
            // Shot 1 (0.00..1.00s, f 0..29): 场景0 + 2次爆闪(f=10,11; f=20) + 激光扫射
            // Shot 2 (1.00..1.20s, f 30..35): 场景1（0.20s 短镜头，必须保留）
            // Shot 3 (1.20..2.20s, f 36..65): 场景2 + 蓝红彩灯切换 + 烟雾
            // 闪白转场 (f 66..67)
            // Shot 4 (2.27..3.20s, f 68..95): 场景3 + 快速推镜
            string sampleMp4 = Path.Combine(workDir, "club_bar_test.mp4");
            await GenerateSyntheticBarVideoAsync(ffmpeg, sampleMp4);
            Check(File.Exists(sampleMp4) && new FileInfo(sampleMp4).Length > 10_000, "成功生成真实 H.264+AAC 酒吧爆闪测试成片");

            // 1. 探测
            var info = await SceneSplitService.ProbeVideoAsync(ffprobe, ffmpeg, sampleMp4);
            Check(info.Width == 320 && info.Height == 180, $"探测尺寸正确：{info.Width}x{info.Height}");
            Check(Math.Abs(info.DurationSeconds - 3.20) <= 0.15, $"探测时长正确：{info.DurationSeconds:0.00}s");
            Check(info.HasAudio, "探测到音频轨");

            // 2. 防爆闪检测 + 进度回调
            double maxPct = 0.0;
            var progress = new Progress<SceneDetectionProgress>(p => { if (p.Percent > maxPct) maxPct = p.Percent; });
            var detection = await SceneSplitService.DetectScenesAsync(ffmpeg, info, SceneSplitSensitivity.Medium, progress);
            await Task.Delay(50);
            Check(maxPct >= 95.0, $"检测进度正常推进至 {maxPct:0}%");
            Check(detection.Segments.Count == 4,
                $"真实 H.264 酒吧爆闪成片准确拆为 4 段（无爆闪/激光/彩灯/推镜误切，保留 0.20s 短段）：实得 {detection.Segments.Count} 段");

            if (detection.Segments.Count == 4)
            {
                Check(Math.Abs(detection.Segments[0].EndSeconds - 1.00) <= 0.08, $"切点1 ~1.00s（实测 {detection.Segments[0].EndSeconds:0.00}s）");
                Check(Math.Abs(detection.Segments[1].DurationSeconds - 0.20) <= 0.08, $"第2段 ~0.20s 完整保留（实测 {detection.Segments[1].DurationSeconds:0.00}s）");
                Check(Math.Abs(detection.Segments[2].EndSeconds - 2.27) <= 0.10, $"切点3(闪白转场) ~2.20..2.27s（实测 {detection.Segments[2].EndSeconds:0.00}s）");
            }

            // 3. 封面抽帧
            string thumbDir = Path.Combine(workDir, "thumbs");
            int readyThumbs = 0;
            await SceneSplitService.ExtractThumbnailsAsync(
                ffmpeg, info, detection.Segments, thumbDir,
                onThumbnailReady: (_, path) => { if (File.Exists(path)) Interlocked.Increment(ref readyThumbs); });
            Check(readyThumbs == detection.Segments.Count, $"所有分段封面均成功生成（{readyThumbs}/{detection.Segments.Count}）");

            // 4. 逐帧重编码导出 + 整段音频独立导出
            string exportRoot = Path.Combine(workDir, "exports");
            var exportRes = await SceneSplitService.ExportAsync(
                ffmpeg, info, detection.Segments,
                new SceneExportOptions(exportRoot, OpenFolderAfterExport: false));

            string expectedFolder = Path.Combine(exportRoot, "club_bar_test");
            Check(string.Equals(exportRes.OutputFolder, expectedFolder, StringComparison.OrdinalIgnoreCase),
                "导出文件夹名严格等于原文件名（去扩展名）");
            Check(exportRes.VideoFiles.Count == detection.Segments.Count, "导出视频段数一致");

            for (int i = 0; i < exportRes.VideoFiles.Count; i++)
            {
                string vf = exportRes.VideoFiles[i];
                string fname = Path.GetFileName(vf);
                Check(SceneSplitNaming.IsGeneratedSegmentFileName(fname), $"片段文件名规范：{fname}");
                Check(!fname.Contains("club_bar_test", StringComparison.OrdinalIgnoreCase), $"片段名不含源文件名：{fname}");

                var segProbe = await SceneSplitService.ProbeVideoAsync(ffprobe, ffmpeg, vf);
                Check(!segProbe.HasAudio, $"片段 {fname} 音频不跟段（无音轨）");
                Check(string.Equals(segProbe.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase), $"片段 {fname} 为重编码 H.264");
                Check(Math.Abs(segProbe.DurationSeconds - detection.Segments[i].DurationSeconds) <= 0.08,
                    $"片段 {fname} 逐帧准切时长准确（目标 {detection.Segments[i].DurationSeconds:0.00}s，实测 {segProbe.DurationSeconds:0.00}s）");
            }

            Check(exportRes.AudioFile is not null && File.Exists(exportRes.AudioFile), "整段音频文件独立导出在同目录");
            Check(Path.GetFileName(exportRes.AudioFile!) == "audio.m4a", "整段音频文件名为 audio.m4a");
            var audioDuration = await ProbeDurationOnlyAsync(ffprobe, exportRes.AudioFile!);
            Check(Math.Abs(audioDuration - info.DurationSeconds) <= 0.15,
                $"整段音频时长匹配原片（原片 {info.DurationSeconds:0.00}s，音频 {audioDuration:0.00}s）");

            // 5. 手动合并一段后重导：清理旧尾段，不残留多余 mp4
            var mergedSegments = SceneSegmentEditor.MergeWithNext(detection.Segments, 0);
            var reExport = await SceneSplitService.ExportAsync(
                ffmpeg, info, mergedSegments,
                new SceneExportOptions(exportRoot, OpenFolderAfterExport: false));
            var mp4sInFolder = Directory.GetFiles(expectedFolder, "*.mp4");
            Check(reExport.VideoFiles.Count == mergedSegments.Count && mp4sInFolder.Length == mergedSegments.Count,
                $"手动合并后重导无残留旧尾段（目录内 mp4={mp4sInFolder.Length}，预期={mergedSegments.Count}）");

            // 6. 无音轨 + 竖屏 9:16 视频端到端校验
            string portraitNoAudio = Path.Combine(workDir, "vertical_reel.mp4");
            await GeneratePortraitNoAudioVideoAsync(ffmpeg, portraitNoAudio);
            var pInfo = await SceneSplitService.ProbeVideoAsync(ffprobe, ffmpeg, portraitNoAudio);
            Check(pInfo.Width == 180 && pInfo.Height == 320 && !pInfo.HasAudio, "竖屏无音轨样本探测正确");
            var pDet = await SceneSplitService.DetectScenesAsync(ffmpeg, pInfo, SceneSplitSensitivity.Medium);
            Check(pDet.Segments.Count == 2, $"竖屏 9:16 样本准确拆为 2 段：实得 {pDet.Segments.Count} 段");
            var pExp = await SceneSplitService.ExportAsync(ffmpeg, pInfo, pDet.Segments,
                new SceneExportOptions(exportRoot, OpenFolderAfterExport: false));
            Check(!pExp.HasAudio && pExp.AudioFile is null && !File.Exists(Path.Combine(pExp.OutputFolder, "audio.m4a")),
                "无音轨视频不报错且不生成空音频文件");
            Check(pExp.VideoFiles.Count == 2, "竖屏样本正常导出 2 段视频");

            // 7. 取消测试
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            bool canceled = false;
            try
            {
                await SceneSplitService.DetectScenesAsync(ffmpeg, info, SceneSplitSensitivity.Medium, null, cts.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            Check(canceled, "检测任务支持即时取消");
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static async Task GenerateSyntheticBarVideoAsync(string ffmpegPath, string outputMp4)
    {
        const int w = 320;
        const int h = 180;
        const int totalFrames = 96; // 3.20s @ 30fps

        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("rawvideo");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("rgb24");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add($"{w}x{h}");
        psi.ArgumentList.Add("-r");
        psi.ArgumentList.Add("30");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("pipe:0");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("lavfi");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("sine=frequency=220:duration=3.2");
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("libx264");
        psi.ArgumentList.Add("-preset");
        psi.ArgumentList.Add("ultrafast");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("yuv420p");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("aac");
        psi.ArgumentList.Add("-shortest");
        psi.ArgumentList.Add(outputMp4);

        using var proc = Process.Start(psi) ?? throw new IOException("无法启动 ffmpeg 生成测试样本。");
        Task<string> errTask = proc.StandardError.ReadToEndAsync();

        await using (Stream stdin = proc.StandardInput.BaseStream)
        {
            for (int f = 0; f < totalFrames; f++)
            {
                byte[] rgb;
                if (f < 30)
                {
                    double laser = (f % 10 < 6) ? (f % 10) / 5.0 : -1.0;
                    rgb = RenderScene(0, w, h, 1.0, 0, 0, f == 20 ? 2.5 : 1.0, 0.9, 1.0, 1.15, f == 20 ? 0.2 : 0.0, laser);
                    if (f is 10 or 11) ApplyWhiteout(rgb, 0.95);
                }
                else if (f < 36)
                {
                    // 0.20s 短镜头
                    rgb = RenderScene(1, w, h, 1.0, 0, 0, 1.0, 1.1, 0.9, 0.8, 0.0, -1);
                }
                else if (f < 66)
                {
                    bool bluePhase = ((f - 36) / 6) % 2 == 0;
                    double haze = 0.05 + 0.35 * ((f - 36) / 30.0);
                    rgb = RenderScene(2, w, h, 1.0, 0, 0, 1.0,
                        bluePhase ? 0.3 : 1.85,
                        bluePhase ? 0.5 : 0.3,
                        bluePhase ? 1.9 : 0.35,
                        haze, -1);
                }
                else if (f is 66 or 67)
                {
                    rgb = new byte[w * h * 3];
                    Array.Fill(rgb, (byte)255);
                }
                else
                {
                    double zoom = 1.0 + 0.35 * ((f - 68) / 27.0);
                    rgb = RenderScene(3, w, h, zoom, 0, 0, 1.0, 1.0, 1.0, 1.0, 0.0, -1);
                }

                await stdin.WriteAsync(rgb);
            }
        }

        await proc.WaitForExitAsync();
        string err = await errTask;
        if (proc.ExitCode != 0)
            throw new IOException("生成合成视频失败：" + err);
    }

    private static async Task GeneratePortraitNoAudioVideoAsync(string ffmpegPath, string outputMp4)
    {
        const int w = 180;
        const int h = 320;
        const int totalFrames = 48; // 1.60s @ 30fps

        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("rawvideo");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("rgb24");
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add($"{w}x{h}");
        psi.ArgumentList.Add("-r");
        psi.ArgumentList.Add("30");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("pipe:0");
        psi.ArgumentList.Add("-an");
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("libx264");
        psi.ArgumentList.Add("-preset");
        psi.ArgumentList.Add("ultrafast");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("yuv420p");
        psi.ArgumentList.Add(outputMp4);

        using var proc = Process.Start(psi) ?? throw new IOException("无法启动 ffmpeg 生成竖屏样本。");
        Task<string> errTask = proc.StandardError.ReadToEndAsync();
        await using (Stream stdin = proc.StandardInput.BaseStream)
        {
            for (int f = 0; f < totalFrames; f++)
            {
                byte[] rgb = RenderScene(f < 24 ? 0 : 2, w, h, 1.0, 0, 0, 1.0, 1.0, 1.0, 1.0, 0.0, -1);
                if (f is 10 or 11) ApplyWhiteout(rgb, 0.94);
                await stdin.WriteAsync(rgb);
            }
        }
        await proc.WaitForExitAsync();
        string err = await errTask;
        if (proc.ExitCode != 0)
            throw new IOException("生成竖屏样本失败：" + err);
    }

    private static async Task<double> ProbeDurationOnlyAsync(string ffprobePath, string mediaPath)
    {
        var psi = new ProcessStartInfo(ffprobePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_entries");
        psi.ArgumentList.Add("format=duration");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        psi.ArgumentList.Add(mediaPath);

        using var proc = Process.Start(psi) ?? throw new IOException("无法启动 ffprobe。");
        string output = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0;
    }

    private static string? FindExecutableOnPath(string exeName)
    {
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar)) return null;
        foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    /// <summary>生成具有明显几何结构差异的 5 类合成场景（模拟 DJ 台、舞池特写、吧台、人群远景、舞台横梁）。</summary>
    private static byte[] RenderScene(
        int sceneId,
        int w,
        int h,
        double zoom,
        double panX,
        double panY,
        double gain,
        double tintR,
        double tintG,
        double tintB,
        double haze,
        double laserPhase)
    {
        byte[] rgb = new byte[w * h * 3];
        double cx = w * 0.5;
        double cy = h * 0.5;

        for (int y = 0; y < h; y++)
        {
            double ny = ((y - cy) / zoom + cy + panY) / h;
            for (int x = 0; x < w; x++)
            {
                double nx = ((x - cx) / zoom + cx + panX) / w;
                (double r, double g, double b) = EvaluateScenePixel(sceneId, nx, ny);

                // 光照增益 + 彩灯染色 + 烟雾叠加
                r = r * gain * tintR * (1.0 - haze) + 175.0 * haze;
                g = g * gain * tintG * (1.0 - haze) + 175.0 * haze;
                b = b * gain * tintB * (1.0 - haze) + 185.0 * haze;

                // 可选激光束（仅占画面极窄的斜向亮线）
                if (laserPhase >= 0.0)
                {
                    double beamX = 0.15 + 0.7 * laserPhase + (ny - 0.1) * (0.45 - 0.9 * laserPhase);
                    double dist = Math.Abs(nx - beamX);
                    if (dist < 0.022)
                    {
                        r = 40;
                        g = 255;
                        b = 140;
                    }
                }

                int idx = (y * w + x) * 3;
                rgb[idx] = (byte)Math.Clamp((int)Math.Round(r), 0, 255);
                rgb[idx + 1] = (byte)Math.Clamp((int)Math.Round(g), 0, 255);
                rgb[idx + 2] = (byte)Math.Clamp((int)Math.Round(b), 0, 255);
            }
        }
        return rgb;
    }

    private static (double R, double G, double B) EvaluateScenePixel(int sceneId, double nx, double ny)
    {
        return sceneId switch
        {
            // 场景 0：DJ 控台（下半横台 + 左侧竖屏 + 右侧两个圆盘）
            0 => EvaluateDjBooth(nx, ny),
            // 场景 1：舞池大特写（居中大型斜向人物轮廓 + 左上聚光三角）
            1 => EvaluateDanceCloseup(nx, ny),
            // 场景 2：吧台酒架（密集垂直瓶架格栅 + 右下反光吧台）
            2 => EvaluateBarCounter(nx, ny),
            // 场景 3：人群广角（上下双带 + 波浪状剪影 + 顶部菱形灯阵）
            3 => EvaluateCrowdWide(nx, ny),
            // 场景 4：斜向舞台桁架（强烈 45 度交叉网格）
            _ => EvaluateStageTruss(nx, ny)
        };
    }

    private static (double, double, double) EvaluateDjBooth(double nx, double ny)
    {
        double r = 20, g = 24, b = 34;
        if (ny > 0.62) { r = 68; g = 74; b = 92; } // DJ 台面
        if (nx > 0.08 && nx < 0.34 && ny > 0.12 && ny < 0.56) { r = 130; g = 140; b = 165; } // 左侧大屏
        double d1 = MathCompat.hypot(nx - 0.56, (ny - 0.78) * 0.56);
        double d2 = MathCompat.hypot(nx - 0.80, (ny - 0.78) * 0.56);
        if (d1 < 0.08 || d2 < 0.08) { r = 175; g = 180; b = 195; } // 双打碟盘
        if (ny > 0.10 && ny < 0.18 && nx > 0.45 && nx < 0.92) { r = 155; g = 120; b = 170; } // 顶部灯条
        return (r, g, b);
    }

    private static (double, double, double) EvaluateDanceCloseup(double nx, double ny)
    {
        double r = 24, g = 20, b = 26;
        double head = MathCompat.hypot((nx - 0.52) * 1.4, (ny - 0.34));
        if (head < 0.22) { r = 185; g = 148; b = 125; } // 居中大特写头部
        if (ny > 0.54 && Math.Abs(nx - 0.52) < 0.28 + (ny - 0.54) * 0.4) { r = 95; g = 55; b = 135; } // 肩部
        if (nx + ny < 0.52) { r = 160; g = 175; b = 210; } // 左上大三角光区
        if (nx > 0.80 && ny > 0.20 && ny < 0.82) { r = 145; g = 90; b = 60; } // 右侧立柱
        return (r, g, b);
    }

    private static (double, double, double) EvaluateBarCounter(double nx, double ny)
    {
        double r = 22, g = 22, b = 28;
        // 垂直酒架隔板与瓶身
        if (ny > 0.12 && ny < 0.70)
        {
            double stripe = Math.Sin(nx * 36.0);
            double shelf = Math.Abs(ny - 0.35) < 0.035 || Math.Abs(ny - 0.58) < 0.035 ? 1.0 : 0.0;
            if (shelf > 0.5) { r = 170; g = 145; b = 105; }
            else if (stripe > 0.35) { r = 120; g = 135; b = 150; }
        }
        if (ny >= 0.74 && nx > 0.22) { r = 155; g = 120; b = 95; }
        return (r, g, b);
    }

    private static (double, double, double) EvaluateCrowdWide(double nx, double ny)
    {
        double r = 18, g = 22, b = 30;
        // 顶部菱形灯阵
        if (ny < 0.42)
        {
            double grid = Math.Sin((nx + ny) * 28.0) * Math.Cos((nx - ny) * 28.0);
            if (grid > 0.35) { r = 165; g = 175; b = 195; }
        }
        // 中部亮墙 + 下部波浪人头剪影
        double wave = 0.62 + 0.07 * Math.Sin(nx * 24.0) + 0.04 * Math.Cos(nx * 52.0);
        if (ny >= 0.42 && ny < wave) { r = 130; g = 115; b = 145; }
        else if (ny >= wave) { r = 32; g = 34; b = 42; }
        return (r, g, b);
    }

    private static (double, double, double) EvaluateStageTruss(double nx, double ny)
    {
        double r = 20, g = 25, b = 22;
        double d1 = Math.Abs(((nx * 6.0 + ny * 3.5) % 1.0 + 1.0) % 1.0 - 0.5);
        double d2 = Math.Abs(((nx * 6.0 - ny * 3.5) % 1.0 + 1.0) % 1.0 - 0.5);
        if (d1 < 0.11 || d2 < 0.11) { r = 175; g = 185; b = 165; }
        if (MathCompat.hypot(nx - 0.25, ny - 0.25) < 0.14) { r = 210; g = 160; b = 90; }
        return (r, g, b);
    }

    private static void ApplyWhiteout(byte[] rgb, double strength)
    {
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)Math.Clamp((int)Math.Round(rgb[i] * (1.0 - strength) + 255.0 * strength), 0, 255);
    }

    private static void ApplyBlackout(byte[] rgb)
    {
        for (int i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)(rgb[i] / 20);
    }
}

internal static class MathCompat
{
    public static double hypot(double x, double y) => Math.Sqrt(x * x + y * y);
}
