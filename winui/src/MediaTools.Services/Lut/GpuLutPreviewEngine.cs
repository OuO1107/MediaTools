#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

/// <summary>
/// 本文件承载「分离 LUT」服务层的全部无 UI 纯逻辑。
/// 之所以集中在一个文件：<c>MediaTools.Services.csproj</c> 用的是显式 &lt;Compile Include&gt; 清单
/// （本次返工明令禁止改该工程文件），新增的 .cs 文件不会被编译；因此
/// <see cref="CubeLut"/> / <see cref="LutPreviewMapper"/> / <see cref="LutDropClassifier"/> /
/// <see cref="LutFrameExtraction"/> / <see cref="GpuLutPreviewEngine"/> 必须留在这一份已入清单的文件里。
/// 以下按「数据 → 参数映射 → 拖放分派 → 抽帧容错 → 渲染引擎」分区排列。
/// </summary>
public sealed record CubeLut(int Size, Vector3[] Values, string Title, Vector3 DomainMin, Vector3 DomainMax)
{
    /// <summary>标准 CUBE 文本解析：TITLE / DOMAIN_MIN / DOMAIN_MAX / LUT_3D_SIZE / 三列采样（红最快）。</summary>
    public static CubeLut Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("CUBE 路径为空。", nameof(path));
        int size = 0;
        string title = string.Empty;
        Vector3 minimum = Vector3.Zero, maximum = Vector3.One;
        var values = new List<Vector3>();
        foreach (string source in File.ReadLines(path))
        {
            string line = source.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts[0] == "TITLE") { title = line.Length > 6 ? line[6..].Trim().Trim('"') : string.Empty; continue; }
            if (parts[0] == "DOMAIN_MIN") { minimum = Parse(parts); continue; }
            if (parts[0] == "DOMAIN_MAX") { maximum = Parse(parts); continue; }
            if (parts[0] == "LUT_3D_SIZE") { size = int.Parse(parts[1], CultureInfo.InvariantCulture); continue; }
            if (parts.Length == 3) values.Add(Parse(parts));
        }
        if (size < 2 || values.Count != size * size * size) throw new InvalidDataException("CUBE 网格尺寸或采样点数无效。");
        if (!Finite(minimum) || !Finite(maximum)
            || maximum.X <= minimum.X || maximum.Y <= minimum.Y || maximum.Z <= minimum.Z)
            throw new InvalidDataException("CUBE 定义域无效。");
        if (values.Any(value => !Finite(value))) throw new InvalidDataException("CUBE 采样值含非法数值。");
        return new CubeLut(size, values.ToArray(), title, minimum, maximum);
    }

    private static Vector3 Parse(string[] values) => new(
        float.Parse(values[^3], CultureInfo.InvariantCulture), float.Parse(values[^2], CultureInfo.InvariantCulture),
        float.Parse(values[^1], CultureInfo.InvariantCulture));

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    /// <summary>
    /// 相对「恒等 LUT」的最大偏离（0~1）。用来判断一张 LUT 是否真的会改像素：
    /// 恒等 LUT 时 GPU 输出等于输入是正确行为，不能当成失败；非恒等时输出还等于输入就必须报故障。
    /// </summary>
    public float MaxDeviationFromIdentity()
    {
        float worst = 0;
        foreach (float channel in new[] { 0f, .5f, 1f })
            foreach (float green in new[] { 0f, .5f, 1f })
                foreach (float red in new[] { 0f, 1f })
                {
                    var point = new Vector3(red, green, channel);
                    Vector3 mapped = GpuLutPreviewEngine.Sample(this, point);
                    worst = Math.Max(worst, Math.Abs(mapped.X - point.X));
                    worst = Math.Max(worst, Math.Abs(mapped.Y - point.Y));
                    worst = Math.Max(worst, Math.Abs(mapped.Z - point.Z));
                }
        return worst;
    }
}

/// <summary>预览参数快照：4 种模式 + 3 个滑杆 + S-Log 保守。</summary>
public readonly record struct LutPreviewSettings(
    string Mode, int ColorStrength, int LightStrength, int Protect, bool SlogConservative)
{
    public static LutPreviewSettings Default => new("color", 100, 100, 0, false);
}

/// <summary>
/// 4 种模式 × 3 个滑杆 → 3D LUT 采样值映射的<b>唯一实现</b>。
/// 之前这段逻辑写在 LutSplitPage.Gpu.cs 里，测试无法复用，也是「模式和滑杆看起来有用、像素却没变」
/// 无从证伪的结构性原因。现在页面只负责传参数。
/// </summary>
public static class LutPreviewMapper
{
    public static readonly string[] Modes = { "color", "light", "original", "rebuild" };

    public static string NormalizeMode(string? mode) =>
        mode is "color" or "light" or "original" or "rebuild" ? mode : "color";

    public static CubeLut Map(CubeLut source, LutPreviewSettings settings)
    {
        ArgumentNullException.ThrowIfNull(source);
        string mode = NormalizeMode(settings.Mode);
        float protect = Math.Clamp(settings.Protect, 0, 100) / 100f;
        float color = Math.Clamp(settings.ColorStrength / 100f * (1 - protect * .45f) * (settings.SlogConservative ? .85f : 1), 0, 2);
        float light = Math.Clamp(settings.LightStrength / 100f * (1 - protect * .35f), 0, 2);
        if (settings.SlogConservative && mode == "rebuild") light = Math.Min(light, .35f);
        var weights = new Vector3(.2126f, .7152f, .0722f);
        int size = source.Size;
        var values = new Vector3[source.Values.Length];
        for (int index = 0; index < values.Length; index++)
        {
            var input = new Vector3(index % size, index / size % size, index / (size * size)) / (size - 1);
            Vector3 output = Vector3.Clamp(source.Values[index], Vector3.Zero, Vector3.One);
            float before = Vector3.Dot(input, weights), after = Vector3.Dot(output, weights);
            Vector3 chroma = input + ((output - new Vector3(after)) - (input - new Vector3(before))) * color;
            chroma += new Vector3(before - Vector3.Dot(chroma, weights));
            float target = before + (after - before) * light;
            Vector3 rebuilt = chroma + new Vector3(target - before);
            rebuilt += new Vector3(target - Vector3.Dot(rebuilt, weights));
            values[index] = Vector3.Clamp(mode switch
            {
                "original" => output,
                "color" => chroma,
                "light" => input + new Vector3(target - before),
                _ => rebuilt
            }, Vector3.Zero, Vector3.One);
        }
        return source with { Values = values };
    }
}

/// <summary>拖放类型分派（#4：一个入口，页面拖放与文件选择器共用）。</summary>
public enum LutDropKind { Unsupported, Lut, Image, Video }

public sealed record LutDropPlan(string? LutPath, string? MediaPath, bool MediaIsVideo, int Ignored, int Rejected)
{
    public bool HasLut => LutPath is not null;
    public bool HasMedia => MediaPath is not null;
    public bool Usable => HasLut || HasMedia;
}

public static class LutDropClassifier
{
    public static readonly string[] CubeExtensions = { ".cube", ".3dl" };
    public static readonly string[] ImageExtensions =
        { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".gif", ".avif" };
    public static readonly string[] VideoExtensions =
        { ".mp4", ".mov", ".mkv", ".avi", ".mxf", ".mts", ".m2ts", ".webm", ".mpg", ".mpeg", ".ts", ".wmv", ".flv", ".m4v" };

    public const string Hint =
        "支持：.cube / mp4 mov mkv avi mxf mts webm / jpg png webp bmp tif 图片（可同时拖入 1 个 LUT + 1 个参考素材）";

    public static LutDropKind Classify(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return LutDropKind.Unsupported;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (CubeExtensions.Contains(extension)) return LutDropKind.Lut;
        if (ImageExtensions.Contains(extension)) return LutDropKind.Image;
        if (VideoExtensions.Contains(extension)) return LutDropKind.Video;
        return LutDropKind.Unsupported;
    }

    public static bool IsMedia(string? path) => Classify(path) is LutDropKind.Image or LutDropKind.Video;
    public static bool IsVideo(string? path) => Classify(path) == LutDropKind.Video;

    /// <summary>一次拖入多个文件时的分派：取第一个 .cube + 第一个视频/图片，其余计数不报错。</summary>
    public static LutDropPlan Plan(IEnumerable<string>? paths)
    {
        string? lut = null, media = null;
        bool mediaIsVideo = false;
        int ignored = 0, rejected = 0;
        foreach (string path in paths ?? Array.Empty<string>())
        {
            switch (Classify(path))
            {
                case LutDropKind.Lut when lut is null: lut = path; break;
                case LutDropKind.Image when media is null: media = path; mediaIsVideo = false; break;
                case LutDropKind.Video when media is null: media = path; mediaIsVideo = true; break;
                case LutDropKind.Unsupported: rejected++; break;
                default: ignored++; break;
            }
        }
        return new LutDropPlan(lut, media, mediaIsVideo, ignored, rejected);
    }
}

/// <summary>抽帧尝试：mode = preroll / input / output / tail，见 <see cref="LutFrameExtraction.BuildArguments"/>。</summary>
public sealed record LutFrameAttempt(string Mode, long SeekMilliseconds)
{
    public string Description => Mode switch
    {
        "preroll" => $"输入定位前滚 {Format(SeekMilliseconds)}",
        "input" => $"输入定位 {Format(SeekMilliseconds)}",
        "output" => $"输出精确定位 {Format(SeekMilliseconds)}",
        _ => "片尾 -sseof 兜底"
    };

    private static string Format(long milliseconds) => TimeSpan.FromMilliseconds(milliseconds).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
}

public sealed record LutFramePlan(long RequestedMilliseconds, long SafeMilliseconds, long DurationMilliseconds, IReadOnlyList<LutFrameAttempt> Attempts);

/// <summary>
/// #5 根治：视频抽帧的「安全时间戳 + 多级容错」阶梯。
/// 病根是把 -ss 放在 -i 之前做输入定位，且位置被夹到「时长 − 1 帧」（= 文件最后一帧），
/// 正好落进长视频（如 2h48m）尾部没有完整收尾的 GOP，于是 h264 报
/// <c>Invalid NAL unit size / missing picture in access unit</c> 整帧失败。
/// 这里：① 时间戳离片尾至少留 <see cref="TailMarginMilliseconds"/>；② 一次失败自动换 6 种定位方式重试；
/// ③ 全程 -err_detect ignore_err -fflags +discardcorrupt，坏包不再一票否决；④ 全失败给人话提示。
/// </summary>
public static class LutFrameExtraction
{
    public const long TailMarginMilliseconds = 500;
    public const int DefaultMaxWidth = 900;
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>离片尾至少留安全余量，避免戳进损坏的尾包；时长未知（≤0）时只夹下界，绝不退化成第 0 帧。</summary>
    public static long ClampToSafe(long position, long duration) => duration <= 0
        ? Math.Max(0, position)
        : Math.Max(0, Math.Min(position, Math.Max(0, duration - TailMarginMilliseconds)));

    /// <summary>六种定位方式的阶梯，去重后返回。duration&lt;=0（未知时长）时不做片尾夹紧。</summary>
    public static LutFramePlan Plan(long position, long duration)
    {
        long safe = ClampToSafe(position, duration);
        var attempts = new List<LutFrameAttempt>();
        void Add(string mode, long milliseconds)
        {
            long clamped = ClampToSafe(milliseconds, duration);
            if (attempts.Any(existing => existing.Mode == mode && existing.SeekMilliseconds == clamped)) return;
            attempts.Add(new LutFrameAttempt(mode, clamped));
        }
        Add("preroll", safe);
        Add("input", safe);
        Add("output", safe);
        Add("input", safe - 500);
        Add("input", safe - 1000);
        attempts.Add(new LutFrameAttempt("tail", 1500));
        return new LutFramePlan(position, safe, Math.Max(0, duration), attempts);
    }

    /// <summary>按尝试项拼 FFmpeg 参数；-ss 在 -i 之后即「输出精确定位」，可绕过坏索引。</summary>
    public static string BuildArguments(LutFrameAttempt attempt, string videoPath, string outputPath, int maxWidth, string? filter)
    {
        // preroll：先粗跳到目标前 2 秒（保证落在关键帧之前），再用输出定位精确推进到目标。
        long lead = Math.Max(0, attempt.SeekMilliseconds - 2000);
        string timeline = attempt.Mode switch
        {
            "preroll" => $"-ss {Seconds(lead)} -i {Quote(videoPath)} -ss {Seconds(attempt.SeekMilliseconds - lead)}",
            "output" => $"-i {Quote(videoPath)} -ss {Seconds(attempt.SeekMilliseconds)}",
            "tail" => $"-sseof -{Seconds(attempt.SeekMilliseconds)} -i {Quote(videoPath)}",
            _ => $"-ss {Seconds(attempt.SeekMilliseconds)} -i {Quote(videoPath)}"
        };
        return "-hide_banner -loglevel warning -nostdin -y -an -sn -dn -err_detect ignore_err"
            + " -fflags +discardcorrupt+genpts " + timeline
            + " -map 0:v:0 -frames:v 1 -vf " + Quote(filter ?? $"scale='min({maxWidth},iw)':-2")
            + " -threads 2 " + Quote(outputPath);
    }

    /// <summary>
    /// 执行抽帧阶梯，任何一级产出合法 PNG 就返回 true；全部失败返回 false 并给出人话 <paramref name="error"/>。
    /// </summary>
    public static bool TryExtract(string ffmpegPath, string videoPath, long position, long duration,
        string outputPath, int maxWidth, out string error, Action<string>? log = null,
        Func<bool>? cancelled = null, TimeSpan? perAttemptTimeout = null, Action<LutFrameAttempt>? onAttempt = null)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            error = "未找到 FFmpeg，请在「工具设置」里填写 ffmpeg.exe 路径（应用不会自动安装）。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
        {
            error = "参考视频不存在或已被移动：" + videoPath;
            return false;
        }
        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        LutFramePlan plan = Plan(position, duration);
        TimeSpan timeout = perAttemptTimeout ?? TimeSpan.FromSeconds(duration > 0 && duration < 60_000 ? 30 : 45);
        var failures = new List<string>();
        string tail = string.Empty;
        foreach (LutFrameAttempt attempt in plan.Attempts)
        {
            if (cancelled?.Invoke() == true) return false;
            onAttempt?.Invoke(attempt);
            DeleteQuietly(outputPath);
            string arguments = BuildArguments(attempt, videoPath, outputPath, maxWidth, null);
            if (Run(ffmpegPath, arguments, timeout, cancelled, out tail, log) && IsValidPng(outputPath))
            {
                log?.Invoke($"抽帧成功：{attempt.Description}（目标 {position}ms，安全值 {plan.SafeMilliseconds}ms）");
                return true;
            }
            failures.Add($"{attempt.Description} → {(tail.Length > 0 ? tail : "无有效输出")}");
            log?.Invoke($"抽帧重试：{attempt.Description} 未取到有效帧。{tail}");
            if (cancelled?.Invoke() == true) return false;
        }
        error = "视频当前帧提取失败：已按 " + plan.Attempts.Count + " 种安全定位全部重试，仍未取到有效画面。"
            + Environment.NewLine + "建议：把进度条往前拖一点（离片尾留 0.5 秒以上），或确认该视频尾部没有写坏。"
            + (tail.Length > 0 ? Environment.NewLine + "FFmpeg 最后提示：" + tail : string.Empty)
            + Environment.NewLine + "尝试记录：" + Environment.NewLine + string.Join(Environment.NewLine, failures);
        return false;
    }

    /// <summary>打开 PNG 校验签名与尺寸，挡住「ffmpeg 退出码 0 但写出半个文件」。</summary>
    public static bool IsValidPng(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            if (info.Length < 128) return false;
            using var stream = File.OpenRead(path);
            var head = new byte[PngSignature.Length];
            if (stream.Read(head, 0, head.Length) != head.Length) return false;
            return head.AsSpan().SequenceEqual(PngSignature);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Run(string ffmpegPath, string arguments, TimeSpan timeout, Func<bool>? cancelled,
        out string tail, Action<string>? log)
    {
        tail = string.Empty;
        var start = new ProcessStartInfo(ffmpegPath, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        using Process? process = Process.Start(start);
        if (process is null) { tail = "无法启动 ffmpeg 进程。"; return false; }
        Task<string> error = process.StandardError.ReadToEndAsync();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        var clock = Stopwatch.StartNew();
        bool killed = false;
        while (!process.HasExited)
        {
            if (cancelled?.Invoke() == true || clock.Elapsed > timeout)
            {
                try { process.Kill(true); } catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                killed = true;
                break;
            }
            Thread.Sleep(20);
        }
        if (!process.WaitForExit(5000)) { tail = "ffmpeg 未在 5 秒内退出。"; return false; }
        string lines = Tail(error.GetAwaiter().GetResult() + output.GetAwaiter().GetResult(), 6);
        if (killed)
        {
            tail = cancelled?.Invoke() == true ? "已取消。" : $"超过 {timeout.TotalSeconds:0} 秒未完成，已终止。";
            return false;
        }
        tail = lines;
        if (process.ExitCode != 0) return false;
        log?.Invoke("ffmpeg: " + lines.Replace('\r', ' ').Replace('\n', ' '));
        return true;
    }

    private static string Tail(string text, int count)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string[] lines = text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(Environment.NewLine, lines.TakeLast(count).Select(line => line.Trim())).Trim();
    }

    private static void DeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    private static string Seconds(long milliseconds) =>
        (milliseconds / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
}

/// <summary>低延迟 LUT 预览服务：D3D11-GPU 优先，CPU SIMD 作为确定性后备路径。</summary>
public sealed class GpuLutPreviewEngine : IDisposable
{
    private readonly object _gate = new();
    private readonly Action<string>? _log;
    private D3D11LutRenderer? _gpu;
    private bool _disposed;

    /// <summary>真实生效的后端：GPU 就绪时为「D3D11-GPU (适配器名 · FL 11.0)」，回退后如实回到「CPU-SIMD」，绝不假报。</summary>
    public string ActiveBackend { get; private set; } = "CPU-SIMD";
    public string? LastFallbackReason { get; private set; }

    /// <summary>给界面看的展示名：回退时补上「CPU 回退」与该原因；底层后端字段仍保持 CPU-SIMD 供金标自测判定。</summary>
    public string DisplayBackend => LastFallbackReason is null ? ActiveBackend : "CPU 回退（" + LastFallbackReason + "）";
    public bool GpuActive => _gpu is not null;
    public int GpuFrameCount { get; private set; }
    public int CpuFrameCount { get; private set; }

    public GpuLutPreviewEngine(Action<string>? log = null, bool enableGpu = true)
    {
        _log = log;
        if (!enableGpu) { FallBack("GPU 加速已在设置中关闭。"); return; }
        try
        {
            _gpu = new D3D11LutRenderer();
            _gpu.SelfTest();   // 构造期就证明「GPU 真的算了一帧」，杜绝静默不生效
            ActiveBackend = $"D3D11-GPU ({_gpu.AdapterName} · FL {_gpu.FeatureLevel})";
            // 正常 GPU 路径保持静默：日志只留给真实回退，便于在运行日志里一眼定位 CPU 兜底。
        }
        catch (Exception error) { FallBack(error.Message); }
    }

    public Task<byte[]> RenderAsync(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut,
        float strength = 1f) => Task.Run(() =>
    {
        if (width <= 0 || height <= 0 || rgba.Length != checked(width * height * 4))
            throw new ArgumentException("RGBA 缓冲区尺寸无效。", nameof(rgba));
        if (!float.IsFinite(strength) || strength is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(strength));
        ArgumentNullException.ThrowIfNull(lut);
        if (lut.Size < 2 || lut.Values is null || lut.Values.LongLength != (long)lut.Size * lut.Size * lut.Size
            || !Finite(lut.DomainMin) || !Finite(lut.DomainMax)
            || lut.DomainMax.X <= lut.DomainMin.X || lut.DomainMax.Y <= lut.DomainMin.Y || lut.DomainMax.Z <= lut.DomainMin.Z
            || lut.Values.Any(value => !Finite(value)))
            throw new ArgumentException("LUT 网格或定义域无效。", nameof(lut));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_gpu is not null)
            {
                try
                {
                    byte[] gpu = _gpu.Render(rgba, width, height, lut, strength);
                    string? invalid = Validate(gpu, rgba, width, height, lut, strength);
                    if (invalid is null) { GpuFrameCount++; return gpu; }
                    FallBack(invalid);
                }
                catch (Exception error) { FallBack(error.Message); }
            }
            CpuFrameCount++;
            return RenderCpu(rgba, width, height, lut, strength);
        }
    });

    /// <summary>结果自检：GPU 回读必须「有像素、与输入不同（非恒等 LUT 时）、不透明」，否则视为 GPU 路径失效。</summary>
    private static string? Validate(byte[] rendered, ReadOnlyMemory<byte> source, int width, int height,
        CubeLut lut, float strength)
    {
        if (rendered.Length != width * height * 4) return $"GPU 回读长度异常（{rendered.Length} ≠ {width * height * 4}）。";
        int pixels = width * height;
        bool allTransparent = true, allZero = true, identical = true, sourceOpaque = false;
        ReadOnlySpan<byte> input = source.Span;
        for (int index = 0; index < rendered.Length; index += 4)
        {
            if (rendered[index + 3] != 0) allTransparent = false;
            if (input[index + 3] != 0) sourceOpaque = true;
            if (rendered[index] != 0 || rendered[index + 1] != 0 || rendered[index + 2] != 0) allZero = false;
            if (rendered[index] != input[index] || rendered[index + 1] != input[index + 1] || rendered[index + 2] != input[index + 2])
                identical = false;
        }
        // alpha 由引擎原样透传：只有源帧本来就不透明、回读却全透明，才是读回纹理没写。
        if (allTransparent && sourceOpaque) return "GPU 回读整帧 alpha 全为 0（读回未初始化纹理），拒绝显示假结果。";
        if (allZero && pixels > 0 && strength > 0.001f)
        {
            // 全 0 输出本身可能是合法调色结果（例如把整段压成黑的 LUT），
            // 所以只在「CPU 同参数算出的画面并非全黑」时才判定 Dispatch 没写输出。
            byte[] expected = RenderCpu(source, width, height, lut, strength);
            for (int index = 0; index < expected.Length; index += 4)
                if (expected[index] != 0 || expected[index + 1] != 0 || expected[index + 2] != 0)
                    return "GPU 回读整帧为全 0（Dispatch 未写输出）。";
        }
        if (!identical) return null;
        // 输出与输入逐字节相同：只有「恒等 LUT」或「强度 0」才是正确的。
        if (strength <= 0.001f) return null;
        float deviation = lut.MaxDeviationFromIdentity();
        return deviation <= 1f / 255f
            ? null
            : $"GPU 输出与原图逐字节相同，但该 LUT 最大偏离 {deviation * 255:0.0}/255 —— 说明着色器没真正参与计算。";
    }

    private static byte[] RenderCpu(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut, float strength)
    {
        byte[] result = rgba.ToArray();
        Parallel.For(0, width * height, index =>
        {
            int offset = index * 4;
            Vector3 source = new(result[offset] / 255f, result[offset + 1] / 255f, result[offset + 2] / 255f);
            Vector3 mapped = Sample(lut, source);
            result[offset] = Mix(source.X, mapped.X, strength);
            result[offset + 1] = Mix(source.Y, mapped.Y, strength);
            result[offset + 2] = Mix(source.Z, mapped.Z, strength);
        });
        return result;
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private void FallBack(string reason)
    {
        string message = string.IsNullOrWhiteSpace(reason) ? "未知原因。" : reason.Trim();
        _gpu?.Dispose();
        _gpu = null;
        ActiveBackend = "CPU-SIMD";
        LastFallbackReason = message;
        Log("GPU LUT 回退 CPU-SIMD：" + message.Replace('\r', ' ').Replace('\n', ' '));
    }

    private void Log(string message)
    {
        try { _log?.Invoke(message); }
        catch (Exception) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _gpu?.Dispose();
            _gpu = null;
        }
    }

    private static byte Mix(float source, float mapped, float strength) =>
        (byte)Math.Clamp(MathF.Round((source + (mapped - source) * strength) * 255), 0, 255);

    /// <summary>三线性采样；GPU 着色器逐项对齐此实现（差值必须 ≤ 1 字节）。</summary>
    public static Vector3 Sample(CubeLut lut, Vector3 input)
    {
        Vector3 normalized = Vector3.Clamp((input - lut.DomainMin) / (lut.DomainMax - lut.DomainMin), Vector3.Zero, Vector3.One)
            * (lut.Size - 1);
        int x = (int)normalized.X, y = (int)normalized.Y, z = (int)normalized.Z;
        int x1 = Math.Min(x + 1, lut.Size - 1), y1 = Math.Min(y + 1, lut.Size - 1), z1 = Math.Min(z + 1, lut.Size - 1);
        Vector3 f = new(normalized.X - x, normalized.Y - y, normalized.Z - z);
        Vector3 a = Vector3.Lerp(Read(x, y, z), Read(x1, y, z), f.X);
        Vector3 b = Vector3.Lerp(Read(x, y1, z), Read(x1, y1, z), f.X);
        Vector3 c = Vector3.Lerp(Read(x, y, z1), Read(x1, y, z1), f.X);
        Vector3 d = Vector3.Lerp(Read(x, y1, z1), Read(x1, y1, z1), f.X);
        return Vector3.Clamp(Vector3.Lerp(Vector3.Lerp(a, b, f.Y), Vector3.Lerp(c, d, f.Y), f.Z), Vector3.Zero, Vector3.One);
        Vector3 Read(int r, int g, int bIndex) => lut.Values[(bIndex * lut.Size + g) * lut.Size + r];
    }
}
