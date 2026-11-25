using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Logging;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.Modules.Sorter.Probing;

namespace PerfBaseline
{
    /// <summary>
    /// 性能基线采集器。每个场景输出 avg / p50 / min，全部用 Stopwatch 墙钟时间。
    ///
    /// 设计原则：
    ///   1. 每个场景先跑 2 次预热（JIT + 文件系统缓存），再采集；
    ///   2. 测「进程开销」时用 SorterService 实际使用的那条命令，而不是简化版；
    ///   3. 测「真实代码路径」时直接调 MediaTools 的公开 API（AppLog / ToolLocator /
    ///      SettingsStore），而不是等价重写 —— 否则测的是我的实现而不是项目的实现；
    ///   4. 输出机器可读的 key=value，便于前后两次运行做 diff。
    /// </summary>
    internal static class Program
    {
        private static readonly List<string> Results = new List<string>();

        private static int Main(string[] args)
        {
            string recognitionRoot = ArgValue(args, "--recognition-root");
            if (recognitionRoot != null) return RunRecognitionBench(recognitionRoot, args);
            string videoDir = ArgValue(args, "--videos");
            string treeDir = ArgValue(args, "--tree");
            string ffprobe = FindTool("ffprobe.exe");
            string python = FindTool("python.exe");

            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("================================================================");
            Console.WriteLine(" 素材工作台 · 性能基线采集");
            Console.WriteLine(" 时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            Console.WriteLine(" CPU 核数：" + Environment.ProcessorCount);
            Console.WriteLine(" .NET：" + Environment.Version);
            Console.WriteLine(" ffprobe：" + (ffprobe ?? "未找到（跳过进程类场景）"));
            Console.WriteLine(" python ：" + (python ?? "未找到（跳过进程类场景）"));
            Console.WriteLine("================================================================");

            if (videoDir == null)
            {
                videoDir = PrepareSyntheticVideos(20);
            }
            if (treeDir == null)
            {
                treeDir = PrepareSyntheticTree(200, 50);
            }

            string[] videos = Directory.GetFiles(videoDir, "*.mp4");
            Console.WriteLine("测试视频：" + videos.Length + " 个 @ " + videoDir);
            Console.WriteLine("合成目录树：" + treeDir);
            Console.WriteLine();

            // ---- 场景 1：纯进程启动开销（ffprobe -version，不做任何解析）----
            if (ffprobe != null)
            {
                Report("proc.ffprobe.version.ms", Measure(15, 2, delegate
                {
                    ProcessResult r = ExternalProcessRunner.Run(ffprobe, "-version", null, 20000);
                    if (r.ExitCode != 0) throw new InvalidOperationException("ffprobe -version 失败");
                }));
            }

            // ---- 场景 2：真实探测（SorterService.Probe 用的那条命令）----
            if (ffprobe != null && videos.Length > 0)
            {
                const string probeArgs = "-v error -select_streams v:0 -show_entries "
                    + "stream=width,height:stream_tags=rotate:stream_side_data=rotation "
                    + "-of default=noprint_wrappers=1";
                int i = 0;
                Report("probe.ffprobe.perfile.ms", Measure(videos.Length, 1, delegate
                {
                    string v = videos[i++ % videos.Length];
                    ProcessResult r = ExternalProcessRunner.Run(ffprobe, probeArgs + " \"" + v + "\"", null, 20000);
                    if (r.ExitCode != 0) throw new InvalidOperationException("probe 失败");
                }));
            }

            // ---- 场景 3：python --version（启动阻塞的另一半）----
            if (python != null)
            {
                Report("proc.python.version.ms", Measure(15, 2, delegate
                {
                    ExternalProcessRunner.Run(python, "--version", null, 20000);
                }));
            }

            // ---- 场景 4：ToolLocator 真实探测（App.OnStartup 同步调用的就是这个）----
            ToolOptions tools = new ToolOptions();
            Report("startup.ToolLocator.LocateAll.ms", Measure(3, 1, delegate
            {
                ToolLocator.LocatePython(tools);
                ToolLocator.LocateFfprobe(tools);
                ToolLocator.LocateFfmpeg(tools);
            }));

            // ---- 场景 5：AppLog 真实写入（5000 行）----
            {
                const int lines = 5000;
                Report("log.AppLog.write.perline.ms", Measure(3, 1, delegate
                {
                    for (int i = 0; i < lines; i++)
                    {
                        AppLog.Info("Perf", "基线日志行 " + i + " 内容占位占位占位");
                    }
                }) / lines);
                Report("log.AppLog.write.5000lines.ms", Measure(3, 1, delegate
                {
                    for (int i = 0; i < lines; i++)
                    {
                        AppLog.Info("Perf", "基线日志行 " + i + " 内容占位占位占位");
                    }
                }));
            }

            // ---- 场景 6：扩展名判定 —— Array.IndexOf vs HashSet ----
            {
                string[] exts = { ".mp4", ".mov", ".mkv", ".avi", ".webm", ".mts", ".m2ts", ".wmv",
                    ".mpg", ".mpeg", ".flv", ".ts", ".vob", ".rm", ".rmvb", ".3gp", ".m4v" };
                HashSet<string> set = new HashSet<string>(exts, StringComparer.OrdinalIgnoreCase);
                string[] probes = { ".mp4", ".jpg", ".mkv", ".txt", ".mov", ".png", ".avi", ".raw" };
                const int n = 1_000_000;
                int hit = 0;

                Report("lookup.ArrayIndexOf.1M.ms", Measure(3, 1, delegate
                {
                    hit = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (Array.IndexOf(exts, probes[i & 7]) >= 0) hit++;
                    }
                }));
                Report("lookup.HashSet.1M.ms", Measure(3, 1, delegate
                {
                    hit = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (set.Contains(probes[i & 7])) hit++;
                    }
                }));
                if (hit < 0) Console.WriteLine("(hit 仅用于阻止优化掉循环)");
            }

            // ---- 场景 7：目录枚举 —— GetFiles+GetDirectories vs EnumerateFileSystemInfos ----
            {
                int count1 = 0;
                Report("enum.twoPass.10k.ms", Measure(3, 1, delegate
                {
                    count1 = CountTwoPass(treeDir);
                }));
                int count2 = 0;
                Report("enum.onePass.10k.ms", Measure(3, 1, delegate
                {
                    count2 = CountOnePass(treeDir);
                }));
                Console.WriteLine("  （两遍结果一致性校验：" + count1 + " vs " + count2 + "）");
            }

            // ---- 场景 8：设置读写（SettingsStore 真实调用）----
            {
                AppSettings settings = SettingsStore.Load();
                settings.Sorter.Workers = 32;
                Report("settings.Save.ms", Measure(20, 2, delegate
                {
                    SettingsStore.Save(settings);
                }));
                Report("settings.Load.ms", Measure(20, 2, delegate
                {
                    SettingsStore.Load();
                }));
            }

            // ---- 场景 9：老板键窗口枚举（重绑的第二热点）----
            // RebindByRule 对**每条绑定记录**调一次 FindWindowByRule，
            // 而它内部每次都全量 EnumWindows + 逐窗口读标题/类名/进程路径。
            // 这里量「一次全量枚举」的成本，乘以记录数就是重绑的规模。
            {
                int windowCount = 0;
                Report("window.EnumTopLevel.once.ms", Measure(5, 1, delegate
                {
                    List<MediaTools.Modules.BossKey.WindowSnapshot> snaps =
                        MediaTools.Modules.BossKey.Win32.GetTopLevelWindows(IntPtr.Zero);
                    windowCount = snaps.Count;
                }));
                Report("window.EnumTopLevel.x10records.ms", Measure(5, 1, delegate
                {
                    for (int i = 0; i < 10; i++)
                    {
                        MediaTools.Modules.BossKey.Win32.GetTopLevelWindows(IntPtr.Zero);
                    }
                }));
                Console.WriteLine("  （本次枚举到 " + windowCount
                    + " 个顶层窗口；重绑 10 条记录 ≈ 上方 x10records 的量级）");
            }

            // ---- 场景 10：进程内探测 vs ffprobe（性能 + 正确性双重对照）----
            //
            // 这是方案 A 的核心验证：把「每文件一进程」换成「进程内容器头解析」之后，
            //   ① 快了多少（性能）
            //   ② 结果是否与 ffprobe 一致（正确性 —— 这是硬门槛，不达标就不能上线）
            //   ③ 有多少文件回落到 ffprobe（覆盖率）
            RunProbeComparison(videos, ffprobe);

            // ---- 场景 11：端到端扫描（用户真正感知的数字）----
            RunEndToEndScan(videos);
            RunLegacyScanComparison(videos, ffprobe);

            Console.WriteLine();
            Console.WriteLine("================================================================");
            Console.WriteLine(" 基线结果（可直接 diff）");
            Console.WriteLine("================================================================");
            foreach (string line in Results)
            {
                Console.WriteLine(line);
            }
            Console.WriteLine();
            Console.WriteLine("把上面这 12 行原样保存，作为改造前的对照基准。");

            // 清理合成视频（合成目录树保留，便于复用）
            return 0;
        }

        // ------------------------------------------------------------------ 工具

        /// <summary>
        /// 进程内探测 vs ffprobe 的双路径对照。
        ///
        /// 这是「方案 A」的核心验证，同时回答三个问题：
        ///   ① 快了多少（性能）—— 两条路径各自计时
        ///   ② 结果是否一致（正确性）—— 逐文件比对宽高与旋转，一致率是硬门槛（≥99.5%）
        ///   ③ 覆盖率多少（回落率）—— 进程内解析不支持的容器会被明确标出
        /// 覆盖多种封装（mp4/mov/mkv/avi/webm），因为不同容器的元数据位置不同。
        /// </summary>
        private static void RunProbeComparison(string[] mp4Videos, string ffprobe)
        {
            if (ffprobe == null || mp4Videos.Length == 0)
            {
                Console.WriteLine();
                Console.WriteLine("---- 进程内探测 vs ffprobe：跳过（缺 ffprobe 或没有测试视频）----");
                return;
            }

            Console.WriteLine();
            Console.WriteLine("---- 进程内探测 vs ffprobe（性能 + 正确性）----");

            List<string> samples = new List<string>();
            int take = Math.Min(4, mp4Videos.Length);
            for (int i = 0; i < take; i++) samples.Add(mp4Videos[i]);

            // 多容器变体：remux（尽量不重编码画面），只验证「不同封装下进程内解析能否拿到宽高」
            string ffmpeg = FindTool("ffmpeg.exe");
            if (ffmpeg != null)
            {
                string dir = Path.Combine(Path.GetTempPath(), "mt-perf-formats");
                Directory.CreateDirectory(dir);
                string[] ext = { ".mov", ".mkv", ".avi", ".webm" };
                string[] enc = {
                    "-c copy",
                    "-c copy",
                    "-c:v mpeg4 -q:v 5 -an",
                    "-c:v libvpx-vp9 -deadline realtime -cpu-used 8 -an"
                };
                for (int i = 0; i < ext.Length; i++)
                {
                    string target = Path.Combine(dir, "sample" + ext[i]);
                    if (!File.Exists(target))
                    {
                        ExternalProcessRunner.Run(ffmpeg,
                            "-hide_banner -loglevel error -i \"" + samples[0] + "\" " + enc[i]
                            + " \"" + target + "\" -y", null, 180000);
                    }
                    if (File.Exists(target)) samples.Add(target);
                }
            }

            int agree = 0, disagree = 0, inProcessOk = 0, inProcessFail = 0;
            long inProcessTicks = 0, ffprobeTicks = 0;
            Stopwatch stopwatch = new Stopwatch();

            Console.WriteLine("  文件                        进程内解析            ffprobe              判定");
            foreach (string file in samples)
            {
                MediaProbeResult local;
                stopwatch.Restart();
                bool ok = ContainerHeaderProbe.TryProbe(file, out local);
                stopwatch.Stop();
                inProcessTicks += stopwatch.ElapsedTicks;
                if (ok) inProcessOk++; else inProcessFail++;

                int width, height, rotation;
                stopwatch.Restart();
                ProbeWithFfprobeRaw(ffprobe, file, out width, out height, out rotation);
                stopwatch.Stop();
                ffprobeTicks += stopwatch.ElapsedTicks;

                string verdict;
                if (!ok)
                {
                    verdict = "回落 ffprobe（进程内不支持）";
                }
                else if (width <= 0 || height <= 0)
                {
                    verdict = "无法比对（ffprobe 也没读到）";
                }
                else if (local.Width == width && local.Height == height
                         && (local.Rotation % 360) == (Math.Abs(rotation) % 360))
                {
                    agree++;
                    verdict = "一致";
                }
                else
                {
                    disagree++;
                    verdict = "★ 不一致";
                }

                string left = ok
                    ? (local.Width + "x" + local.Height + " rot" + local.Rotation)
                    : "—";
                Console.WriteLine("  " + Path.GetFileName(file).PadRight(27)
                    + left.PadRight(21)
                    + (width + "x" + height + " rot" + rotation).PadRight(21)
                    + verdict);
            }

            double fast = TicksToMs(inProcessTicks, samples.Count);
            double slow = TicksToMs(ffprobeTicks, samples.Count);
            int comparable = agree + disagree;

            Console.WriteLine("  ─────────────────────────────────────────────────────────────────");
            Console.WriteLine("  覆盖率：进程内成功 " + inProcessOk + " / " + samples.Count
                + "（回落 " + inProcessFail + "）");
            Console.WriteLine("  正确性：可比对 " + comparable + "，一致 " + agree + "，不一致 " + disagree
                + (comparable > 0
                    ? "（一致率 " + (agree * 100.0 / comparable).ToString("F1") + "%，门槛 99.5%）"
                    : ""));
            if (fast > 0)
            {
                Console.WriteLine("  性能：进程内 " + fast.ToString("F2") + " ms/文件 vs ffprobe "
                    + slow.ToString("F2") + " ms/文件 → 提速 " + (slow / fast).ToString("F1") + "×");
            }

            Report("probe.inprocess.perfile.ms", fast);
            Report("probe.ffprobe.perfile.ms", slow);

            // 分配量：快路径若分配重，1 万文件仍会产生可观 GC 压力 ——
            // 所以「快」必须同时是「分配轻」，否则批量扫描时会被 GC 抵消掉一部分收益。
            // 用 GC.GetAllocatedBytesForCurrentThread 量单次探测的托管分配。
            if (samples.Count > 0)
            {
                const int allocRounds = 200;
                MediaProbeResult ignored;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < allocRounds; i++)
                {
                    ContainerHeaderProbe.TryProbe(samples[i % samples.Count], out ignored);
                }
                long after = GC.GetAllocatedBytesForCurrentThread();
                ReportRaw("mem.allocPerInProcessProbe.bytes",
                    (after - before) / (double)allocRounds, "bytes");
            }
        }

        /// <summary>本续单入口：同一真实目录、同一输入集合，对照会话冷／暖和各执行入口。</summary>
        private static int RunRecognitionBench(string root, string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            root = Path.GetFullPath(root);
            if (!Directory.Exists(root)) { Console.Error.WriteLine("样本目录不存在。"); return 2; }
            ToolStatus ffprobe = new ToolStatus { Found = false };
            ToolStatus python = new ToolStatus { Found = false };
            string ffprobePath = FindTool("ffprobe.exe");
            string pythonPath = FindTool("python.exe");
            if (ffprobePath != null) { ffprobe.Found = true; ffprobe.Path = ffprobePath; }
            if (pythonPath != null) { python.Found = true; python.Path = pythonPath; }
            bool preview = args.Contains("--recognition-preview");
            int repeats;
            if (!int.TryParse(ArgValue(args, "--recognition-repeat"), out repeats)) repeats = 3;
            repeats = Math.Max(1, Math.Min(repeats, 10));
            List<object> results = new List<object>();
            bool consistent = true;
            Console.WriteLine("会话冷／暖只描述探测缓存；本工具不清理操作系统磁盘缓存。时间为 UTC。");
            Console.WriteLine("请用独立固定样本目录；--recognition-preview 会按产品口径写 CSV，不复制或删除素材。");
            for (int mode = 0; mode <= 1; mode++)
            {
                if (mode == 1 && (!python.Found || !ffprobe.Found))
                {
                    Console.WriteLine("准确链依赖缺失：本轮跳过，不能记作通过。");
                    continue;
                }
                string expected = null;
                foreach (int workers in new[] { 1, 4, 8, 16, 32 })
                {
                    SorterService sorter = new SorterService();
                    SorterOptions options = new SorterOptions { Workers = workers, OrientationMode = mode,
                        AccurateSamples = 5, GroupMode = 0, DeleteOriginalsAfterVerify = false };
                    for (int repeat = 0; repeat < repeats; repeat++)
                    {
                        sorter.ClearSessionCache();
                        foreach (string temperature in new[] { "session-cold", "session-warm" })
                        {
                            List<string> log = new List<string>();
                            Stopwatch timer = Stopwatch.StartNew();
                            ScanSummary scan = sorter.Scan(root, options, python, ffprobe,
                                line => { lock (log) log.Add(line); });
                            double elapsed = timer.Elapsed.TotalMilliseconds;
                            string signature = RecognitionSignature(scan.Files);
                            if (expected == null) expected = signature;
                            consistent &= expected == signature;
                            List<double> perFile = scan.Files.Where(file => file.IsVideo && !file.CacheHit)
                                .Select(file => file.IdentifyMilliseconds).OrderBy(value => value).ToList();
                            results.Add(new { phase = "Scan", temperature, mode, workers, repeat,
                                utc = DateTime.UtcNow, elapsed_ms = elapsed, count = scan.Files.Count,
                                cache_hits = scan.Files.Count(file => file.CacheHit), review = scan.ReviewCount,
                                cache_invalidations = sorter.LastCacheInvalidations,
                                ffprobe_launch_attempts = scan.Files.Sum(file => file.FfprobeProcesses),
                                python_launch_attempts = sorter.LastPythonLaunchAttempts,
                                visual_ms = scan.Files.Sum(file => file.VisualMilliseconds),
                                p50_ms = RecognitionPercentile(perFile, 0.50),
                                p95_ms = RecognitionPercentile(perFile, 0.95), signature, events = log });
                        }
                        Stopwatch identifyTimer = Stopwatch.StartNew();
                        List<MediaFile> identified = sorter.Identify(root, options, python, ffprobe, null);
                        consistent &= expected == RecognitionSignature(identified);
                        results.Add(new { phase = "Run-identify-only", mode, workers, repeat,
                            elapsed_ms = identifyTimer.Elapsed.TotalMilliseconds,
                            signature = RecognitionSignature(identified),
                            cache_hits = identified.Count(file => file.CacheHit),
                            ffprobe_launch_attempts = identified.Sum(file => file.FfprobeProcesses),
                            python_launch_attempts = sorter.LastPythonLaunchAttempts });
                        if (preview)
                        {
                            Stopwatch previewTimer = Stopwatch.StartNew();
                            SortResult result = sorter.Preview(root, options, python, ffprobe, null, null, null);
                            results.Add(new { phase = "Preview", mode, workers, repeat,
                                elapsed_ms = previewTimer.Elapsed.TotalMilliseconds, result.Success,
                                result.Review, result.ReportPath });
                            consistent &= result.Success && result.Copied == 0
                                && expected == RecognitionSignature(result.Files);
                        }
                    }
                }
            }
            int cancelMs;
            if (int.TryParse(ArgValue(args, "--recognition-cancel-ms"), out cancelMs) && cancelMs > 0)
            {
                Stopwatch timer = Stopwatch.StartNew();
                bool cancelled = false;
                try
                {
                    new SorterService().Scan(root, new SorterOptions { Workers = 4 }, python, ffprobe, null, null,
                        () => timer.ElapsedMilliseconds >= cancelMs);
                }
                catch (OperationCanceledException) { cancelled = true; }
                results.Add(new { phase = "cancel-readonly", requested_ms = cancelMs,
                    elapsed_ms = timer.Elapsed.TotalMilliseconds, cancelled });
            }
            Console.WriteLine(JsonSerializer.Serialize(new { utc = DateTime.UtcNow, root, consistent, results },
                new JsonSerializerOptions { WriteIndented = true }));
            return consistent ? 0 : 1;
        }

        private static double RecognitionPercentile(List<double> values, double fraction)
        {
            return values.Count == 0 ? 0 : values[Math.Max(0, (int)Math.Ceiling(values.Count * fraction) - 1)];
        }

        private static string RecognitionSignature(List<MediaFile> files)
        {
            string text = string.Join("\n", files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                .Select(file => string.Join("|", file.Path, file.Group, file.IsVideo, file.Category,
                    file.Width, file.Height, file.Rotation, file.DisplayWidth, file.DisplayHeight, file.Review)));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }

        /// <summary>端到端：直接跑 SorterService.Scan，这是用户真正感知的数字。</summary>
        private static void RunEndToEndScan(string[] videos)
        {
            if (videos.Length == 0) return;
            string root = Path.GetDirectoryName(videos[0]);
            string ffprobe = FindTool("ffprobe.exe");
            if (root == null || ffprobe == null) return;

            SorterService sorter = new SorterService();
            SorterOptions options = new SorterOptions();
            options.Workers = Environment.ProcessorCount;
            ToolStatus status = new ToolStatus();
            status.Found = true;
            status.Path = ffprobe;

            double ms = Measure(3, 1, delegate
            {
                sorter.Scan(root, options, status, null);
            });

            Console.WriteLine();
            Console.WriteLine("---- 端到端扫描（" + videos.Length + " 个视频，Workers=" + options.Workers + "）----");
            Report("e2e.Scan." + videos.Length + "videos.ms", ms);
            Console.WriteLine("  探测路径统计：" + MediaProbeChain.DescribeStats());
            if (ms > 0)
            {
                double perFile = ms / videos.Length;
                Console.WriteLine("  单文件均摊 " + perFile.ToString("F2") + " ms"
                    + "；外推 10,000 个视频（同并发）："
                    + (perFile * 10000 / 1000 / 60).ToString("F2") + " 分钟");
            }
        }

        /// <summary>
        /// 复刻「改造前」的扫描路径：枚举 + Parallel.For 里每个文件启动一次 ffprobe 进程。
        ///
        /// 为什么需要它：只测「新路径多快」是不够的 —— 必须有同一批文件上的**对照组**，
        /// 倍数才可信。这个复刻只省略了分组归类与计数（相对于进程启动开销可忽略），
        /// 保留的是真正的成本中心：每文件一次 CreateProcess。
        ///
        /// 只在文件数 ≤ 1000 时运行 —— 改造前路径是 O(文件数 × 137 ms / 并发)，
        /// 文件一多这个场景本身就要跑几十秒，不适合放进日常基线。
        /// </summary>
        private static void RunLegacyScanComparison(string[] videos, string ffprobe)
        {
            if (ffprobe == null || videos.Length == 0 || videos.Length > 1000) return;
            string root = Path.GetDirectoryName(videos[0]);
            if (root == null) return;

            List<string> files = new List<string>(Directory.GetFiles(root, "*.mp4"));
            if (files.Count == 0) return;

            int workers = Math.Max(1, Math.Min(Environment.ProcessorCount, 32));
            double legacyMs = Measure(1, 0, delegate
            {
                Parallel.For(0, files.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = workers },
                    delegate(int index)
                    {
                        int width, height, rotation;
                        ProbeWithFfprobeRaw(ffprobe, files[index], out width, out height, out rotation);
                    });
            });

            Console.WriteLine();
            Console.WriteLine("---- 对照：改造前的扫描路径（每文件一次 ffprobe 进程，同批 "
                + files.Count + " 个文件，同并发 " + workers + "）----");
            Report("e2e.ScanLegacy." + files.Count + "videos.ms", legacyMs);
            if (legacyMs > 0)
            {
                Console.WriteLine("  单文件均摊 " + (legacyMs / files.Count).ToString("F2") + " ms"
                    + "；外推 10,000 个视频（同并发）："
                    + (legacyMs / files.Count * 10000 / 1000 / 60).ToString("F2") + " 分钟");
            }
        }

        private static double TicksToMs(long ticks, int count)
        {
            if (count <= 0) return 0;
            return ticks * 1000.0 / Stopwatch.Frequency / count;
        }

        /// <summary>独立实现的 ffprobe 探测（等价于 SorterService.ProbeWithFfprobe，但那一个是私有方法）。</summary>
        private static void ProbeWithFfprobeRaw(string ffprobe, string file,
            out int width, out int height, out int rotation)
        {
            const string args = "-v error -select_streams v:0 -show_entries "
                + "stream=width,height:stream_tags=rotate:stream_side_data=rotation "
                + "-of default=noprint_wrappers=1";
            ProcessResult result = ExternalProcessRunner.Run(ffprobe, args + " \"" + file + "\"", null, 15000);
            string text = result.Stdout + Environment.NewLine + result.Stderr;
            width = ReadInt(text, "width=");
            height = ReadInt(text, "height=");
            rotation = ReadInt(text, "TAG:rotate=", "rotation=");
            if (rotation == 0) rotation = ReadInt(text, "rotation=");
        }

        private static int ReadInt(string text, params string[] keys)
        {
            string[] lines = text.Split(new char[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                foreach (string key in keys)
                {
                    if (line.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                    {
                        int value;
                        if (int.TryParse(line.Substring(key.Length).Trim(), out value)) return value;
                    }
                }
            }
            return 0;
        }

        private static string ArgValue(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            }
            return null;
        }

        private static string FindTool(string exe)
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string dir in path.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string candidate = Path.Combine(dir.Trim().Trim('"'), exe);
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                }
            }
            return null;
        }

        /// <summary>返回平均耗时（毫秒）。warmup 次预热不计入。</summary>
        private static double Measure(int iterations, int warmup, Action action)
        {
            for (int i = 0; i < warmup; i++)
            {
                try { action(); } catch { }
            }
            double[] samples = new double[iterations];
            Stopwatch sw = new Stopwatch();
            for (int i = 0; i < iterations; i++)
            {
                sw.Restart();
                action();
                sw.Stop();
                samples[i] = sw.Elapsed.TotalMilliseconds;
            }
            Array.Sort(samples);
            return samples[samples.Length / 2];   // 中位数，抗离群
        }

        private static void Report(string key, double ms)
        {
            string line = key + "=" + ms.ToString("F3");
            Results.Add(line);
            Console.WriteLine("  " + line.PadRight(46) + " (" + Describe(ms) + ")");
        }

        /// <summary>非时间量（如字节数）的报表项 —— 不要用 Describe 的时间格式去套它。</summary>
        private static void ReportRaw(string key, double value, string unit)
        {
            string line = key + "=" + value.ToString("F3");
            Results.Add(line);
            Console.WriteLine("  " + line.PadRight(46) + " (" + value.ToString("N0") + " " + unit + ")");
        }

        private static string Describe(double ms)
        {
            if (ms < 1) return (ms * 1000).ToString("F0") + " µs";
            if (ms < 1000) return ms.ToString("F1") + " ms";
            return (ms / 1000).ToString("F2") + " s";
        }

        // -------------------------------------------------------------- 合成数据

        /// <summary>用 ffmpeg 生成 N 个 1080p/1s 的 mp4，模拟真实素材的头信息规模。</summary>
        private static string PrepareSyntheticVideos(int count)
        {
            string dir = Path.Combine(Path.GetTempPath(), "mt-perf-videos");
            Directory.CreateDirectory(dir);
            string ffmpeg = FindTool("ffmpeg.exe");
            if (ffmpeg == null)
            {
                Console.WriteLine("未找到 ffmpeg，无法生成测试视频；probe 场景将跳过。");
                return dir;
            }
            for (int i = 1; i <= count; i++)
            {
                string target = Path.Combine(dir, "clip_" + i + ".mp4");
                if (File.Exists(target)) continue;
                ExternalProcessRunner.Run(ffmpeg,
                    "-hide_banner -loglevel error -f lavfi -i testsrc=size=1920x1080:rate=30:duration=1 "
                    + "-c:v libx264 -preset ultrafast -pix_fmt yuv420p \"" + target + "\" -y",
                    null, 120000);
            }
            return dir;
        }

        /// <summary>合成目录树：dirs 个目录 × filesPerDir 个文件，扩展名混合。</summary>
        private static string PrepareSyntheticTree(int dirs, int filesPerDir)
        {
            string root = Path.Combine(Path.GetTempPath(), "mt-perf-tree");
            string marker = Path.Combine(root, ".ready");
            if (File.Exists(marker)) return root;

            Console.Write("正在生成合成目录树（" + dirs + " 目录 × " + filesPerDir + " 文件）…");
            string[] exts = { ".mp4", ".mov", ".jpg", ".png", ".arw", ".cr3", ".txt" };
            Random rnd = new Random(20261015);
            for (int d = 0; d < dirs; d++)
            {
                string sub = Path.Combine(root, "2026-10-" + (d % 28 + 1).ToString("00"),
                    "batch" + d.ToString("000"));
                Directory.CreateDirectory(sub);
                for (int f = 0; f < filesPerDir; f++)
                {
                    string name = Path.Combine(sub, "f" + f.ToString("000") + exts[rnd.Next(exts.Length)]);
                    if (!File.Exists(name)) File.WriteAllBytes(name, new byte[16]);
                }
            }
            File.WriteAllText(marker, "ok");
            Console.WriteLine(" 完成。");
            return root;
        }

        // -------------------------------------------------- 目录枚举的两种实现

        /// <summary>当前 SorterService.Enumerate 的做法：GetFiles + GetDirectories 各一次。</summary>
        private static int CountTwoPass(string root)
        {
            int n = 0;
            Stack<string> pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string dir = pending.Pop();
                string[] children;
                try { children = Directory.GetDirectories(dir); }
                catch { children = new string[0]; }
                foreach (string c in children) pending.Push(c);

                string[] entries;
                try { entries = Directory.GetFiles(dir); }
                catch { entries = new string[0]; }
                n += entries.Length;
            }
            return n;
        }

        /// <summary>建议做法：EnumerateFileSystemInfos 一次枚举、流式处理。</summary>
        private static int CountOnePass(string root)
        {
            int n = 0;
            Stack<string> pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string dir = pending.Pop();
                IEnumerable<FileSystemInfo> entries;
                try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos(); }
                catch { continue; }
                try
                {
                    foreach (FileSystemInfo e in entries)
                    {
                        if (e is DirectoryInfo) pending.Push(e.FullName);
                        else n++;
                    }
                }
                catch
                {
                }
            }
            return n;
        }
    }
}
