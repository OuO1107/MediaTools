#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace MediaTools.WinUI.Pages;

internal static class Stage4Interaction
{
    internal static double Percent(double position, double width, double inset = 0) => width <= inset || !double.IsFinite(position) ? 0 : Math.Clamp((position - inset) / (width - inset) * 100, 0, 100);
    internal static double Wheel(double value, int delta, bool shift, double maximum) => Math.Clamp(value + Math.Sign(delta) * (shift ? 10 : 1), 0, maximum);
    internal static double Scrub(double value, double distance, double maximum) => Math.Clamp(Math.Round(value + distance), 0, maximum);
    internal static long FramePosition(long position, int frames, double fps, long duration) => Math.Clamp(position + (long)Math.Round(frames * 1000 / fps), 0, Math.Max(0, duration - (long)Math.Ceiling(1000 / fps)));
    internal static bool TryValue(string text, double maximum, out double value)
    {
        bool valid = double.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        if (valid) value = Math.Clamp(Math.Round(value), 0, maximum);
        return valid;
    }
}

internal sealed class Stage4CompareState
{
    internal string Mode { get; private set; } = "wipe";
    internal double Split { get; private set; } = 50;
    internal bool OriginalHeld { get; private set; }
    internal bool Active { get; private set; }
    internal string VisibleMode => OriginalHeld ? "original" : Mode;
    internal void Select(string mode) { if (mode is "wipe" or "original" or "result") Mode = mode; }
    internal void Move(double percent) => Split = Math.Clamp(percent, 5, 95);
    internal void Center() => Split = 50;
    internal void Hold(bool held) => OriginalHeld = Active && held;
    internal void Enter() => Active = true;
    internal void Leave() { Active = false; OriginalHeld = false; }
}

internal sealed record Stage4Clip(string Lane, double Start, double Duration, string Name, IReadOnlyList<double> Waveform, string SourcePath = "", double SourceStart = 0);
internal sealed record Stage4Flag(double Start, string Label);
internal sealed class Stage4Timeline
{
    /// <summary>预览读取上限：超过这个体积的草稿不做整文件解析，交给转换服务。</summary>
    private const long ReadLimit = 64L * 1024 * 1024;

    internal double Duration { get; private set; }
    internal double Fps { get; private set; }
    internal string Resolution { get; private set; } = "未知";
    internal string Error { get; private set; } = "";
    /// <summary>加密草稿自动解密成功后的说明（展示用，不含路径）。</summary>
    internal string Note { get; private set; } = "";
    internal List<Stage4Clip> Clips { get; } = new();
    internal List<Stage4Flag> Flags { get; } = new();
    internal string DurationText => TimeSpan.FromSeconds(Duration).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// 读取一条时间线。剪映 11.x 的 draft_content.json 可能是加密的（base64 密文，
    /// 首字节不是 '{'），直接交给 JsonDocument 只会得到
    /// "'g' is an invalid start of a value" —— 所以这里必须先过解密读取链。
    /// </summary>
    internal static Stage4Timeline Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return new() { Error = "草稿文件不存在：" + path };
            if (info.Length > ReadLimit) return new() { Error = "草稿超过预览读取上限，仍可使用原转换服务。" };

            Stage4DraftText draft = Stage4DraftReader.Read(path);
            using var document = JsonDocument.Parse(draft.Text);
            Stage4Timeline timeline = Parse(document.RootElement, path);
            if (draft.Decrypted) timeline.Note = "加密草稿已用剪映 " + draft.Component + " 自动解密预览";
            return timeline;
        }
        catch (Stage4DraftReadException error) { return new() { Error = error.Message }; }
        catch (JsonException error) { return new() { Error = "草稿 JSON 解析失败：" + error.Message }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return new() { Error = "草稿读取失败：" + error.Message }; }
    }

    internal static Stage4Timeline Parse(JsonElement root) => Parse(root, null);

    internal static Stage4Timeline Parse(JsonElement root, string? path)
    {
        if (root.ValueKind != JsonValueKind.Object) return new() { Error="草稿结构不是对象，预览不可读。" };
        var result = new Stage4Timeline
        {
            Duration = Number(root, "duration") / 1000000,
            Fps = FirstPositive(Number(root, "fps"), Number(root, "frame_rate"), Nested(root, "config", "fps")),
            Resolution = ResolveResolution(root, path)
        };
        var materials = new Dictionary<string, (JsonElement Value, string Category)>();
        if (root.TryGetProperty("materials", out var all) && all.ValueKind == JsonValueKind.Object)
            foreach (var category in all.EnumerateObject())
                if (category.Value.ValueKind == JsonValueKind.Array)
                    foreach (var material in category.Value.EnumerateArray())
                    { string id = Text(material, "id"); if (id.Length > 0) materials[id] = (material, category.Name); }
        int videos = 0, audios = 0;
        if (root.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
            foreach (var track in tracks.EnumerateArray())
            {
                string type = Text(track, "type");
                string lane = type == "video" ? (++videos == 1 ? "V1" : "V2") : type == "audio" ? (++audios == 1 ? "A1" : "A2") : "T1";
                if (!track.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array) continue;
                foreach (var segment in segments.EnumerateArray())
                {
                    if (!segment.TryGetProperty("target_timerange", out var range)) continue;
                    double start = Number(range, "start") / 1000000, duration = Number(range, "duration") / 1000000;
                    if (duration <= 0) continue;
                    materials.TryGetValue(Text(segment, "material_id"), out var material);
                    string name = Text(material.Value, "name");
                    if (name.Length == 0) name = Path.GetFileName(Text(material.Value, "path"));
                    if (name.Length == 0) name = type == "text" ? "字幕" : type == "audio" ? "音频" : "片段";
                    var waveform = new List<double>();
                    if (material.Value.ValueKind == JsonValueKind.Object && material.Value.TryGetProperty("waveform", out var samples) && samples.ValueKind == JsonValueKind.Array)
                        foreach (var sample in samples.EnumerateArray()) if (sample.ValueKind == JsonValueKind.Number && sample.TryGetDouble(out double amplitude)) waveform.Add(Math.Clamp(Math.Abs(amplitude), 0, 1));
                    double sourceStart=segment.TryGetProperty("source_timerange",out var sourceRange) ? Number(sourceRange,"start")/1000000 : 0;
                    result.Clips.Add(new(lane, start, duration, name, waveform, Text(material.Value,"path"), sourceStart));
                    result.Duration = Math.Max(result.Duration, start + duration);
                    var labels = new HashSet<string>();
                    double speed = Number(segment, "speed");
                    if (speed > 0 && Math.Abs(speed - 1) > .0001) labels.Add($"变速 {speed:0.##}x");
                    if (type == "text") labels.Add("文字样式");
                    if (type is "sticker" or "effect") labels.Add(type == "sticker" ? "贴纸" : "效果");
                    if (segment.TryGetProperty("extra_material_refs", out var refs) && refs.ValueKind == JsonValueKind.Array)
                        foreach (var reference in refs.EnumerateArray())
                            if (reference.ValueKind == JsonValueKind.String && materials.TryGetValue(reference.GetString()!, out var extra))
                            {
                                string label = extra.Category switch { "transitions" => "转场", "masks" => "蒙版", "effects" or "filters" => "滤镜", "stickers" => "贴纸", "templates" => "剪映模板", "speeds" => "变速", _ => "" };
                                if (label.Length > 0) labels.Add(label);
                            }
                    foreach (string label in labels) result.Flags.Add(new(start, label));
                }
            }
        return result;
    }

    /// <summary>
    /// 画布尺寸回退链：本稿 canvas_config → 本稿 draft_canvas_config → 工程
    /// draft_meta_info.json → 父工程 draft_content.json → 主视频素材自身宽高 → 「未知」。
    /// 新版剪映把子时间线（subdraft/、Timelines/）的 canvas_config 写成 width=0 height=0
    /// 占位，画布尺寸属于父工程 —— 这是历史上显示「0×0」的根因。
    /// 硬原则：取不到就显示「未知」，绝不再显示「0×0」。
    /// </summary>
    private static string ResolveResolution(JsonElement root, string? path)
    {
        if (TryCanvas(root, "canvas_config", out string canvas)) return canvas;
        if (TryCanvas(root, "draft_canvas_config", out canvas)) return canvas;

        string? project = ProjectRootOf(path);
        if (project is not null)
        {
            string meta = Path.Combine(project, "draft_meta_info.json");
            if (TryCanvasFromFile(meta, "draft_canvas_config", out canvas)) return canvas;
            if (TryCanvasFromFile(meta, "canvas_config", out canvas)) return canvas;
            string parentDraft = Path.Combine(project, "draft_content.json");
            if (path is null || !string.Equals(Path.GetFullPath(parentDraft), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                if (TryCanvasFromFile(parentDraft, "canvas_config", out canvas)) return canvas;
        }
        if (TryVideoMaterialSize(root, out canvas)) return canvas;
        return "未知";
    }

    /// <summary>从草稿路径反推工程根目录：subdraft/&lt;guid&gt; 与 Timelines/&lt;guid&gt; 都回退一级以上。</summary>
    private static string? ProjectRootOf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string full;
        try { full = Path.GetFullPath(path); } catch { return null; }
        string normalized = full.Replace('\\', '/');
        foreach (string marker in new[] { "/subdraft/", "/timelines/" })
        {
            int index = normalized.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                string root = normalized.Substring(0, index);
                return root.Length == 0 ? null : root.Replace('/', '\\');
            }
        }
        return Path.GetDirectoryName(full);
    }

    private static bool TryCanvasFromFile(string file, string key, out string text)
    {
        text = "";
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > ReadLimit) return false;
            using var document = JsonDocument.Parse(Stage4DraftReader.Read(file).Text);
            return TryCanvas(document.RootElement, key, out text);
        }
        catch (Exception) { return false; }
    }

    /// <summary>取画布宽高；宽高可能是数字也可能是数字字符串，还可能是嵌套结构。</summary>
    private static bool TryCanvas(JsonElement root, string key, out string text)
    {
        text = "";
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out var canvas)) return false;
        if (canvas.ValueKind != JsonValueKind.Object) return false;
        double width = Number(canvas, "width"), height = Number(canvas, "height");
        if ((width <= 0 || height <= 0) && canvas.TryGetProperty("draft_canvas_config", out var nested))
        { width = Number(nested, "width"); height = Number(nested, "height"); }
        if (width <= 0 || height <= 0) return false;
        text = width.ToString("0", CultureInfo.InvariantCulture) + "×" + height.ToString("0", CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>兜底：主视频素材自带 width/height（子时间线没有画布时的最后一档）。</summary>
    private static bool TryVideoMaterialSize(JsonElement root, out string text)
    {
        text = "";
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("materials", out var materials)
            || materials.ValueKind != JsonValueKind.Object || !materials.TryGetProperty("videos", out var videos)
            || videos.ValueKind != JsonValueKind.Array) return false;
        foreach (var video in videos.EnumerateArray())
        {
            if (video.ValueKind != JsonValueKind.Object) continue;
            double width = Number(video, "width"), height = Number(video, "height");
            if (width <= 0 || height <= 0) continue;
            text = width.ToString("0", CultureInfo.InvariantCulture) + "×" + height.ToString("0", CultureInfo.InvariantCulture);
            return true;
        }
        return false;
    }

    private static double FirstPositive(params double[] values)
    {
        foreach (double value in values) if (double.IsFinite(value) && value > 0) return value;
        return 0;
    }

    private static double Nested(JsonElement element, string outer, string inner) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(outer, out var parent) ? Number(parent, inner) : 0;

    /// <summary>
    /// 剪映不同版本会把同一个数值写成数字或数字字符串（"1920"），旧实现只认
    /// JsonValueKind.Number，字符串一律当 0 —— 这是分辨率退化成 0 的直接原因之一。
    /// </summary>
    private static double Number(JsonElement element, string key)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out var value)) return 0;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                return value.TryGetDouble(out double number) && double.IsFinite(number) ? number : 0;
            case JsonValueKind.String:
                return double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed) ? parsed : 0;
            default:
                return 0;
        }
    }

    private static string Text(JsonElement element, string key) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}

/// <summary>草稿读取失败。消息必须具体到「为什么解不开 + 该怎么办」，不许只吐一句异常。</summary>
internal sealed class Stage4DraftReadException : Exception
{
    /// <summary>给首页卡片这类窄位置用的短摘要（完整原因仍在 Message 里）。</summary>
    internal string Summary { get; }

    internal Stage4DraftReadException(string message) : this(message, "草稿预览暂不可读") { }

    internal Stage4DraftReadException(string message, string summary) : base(message) { Summary = summary; }
}

internal sealed record Stage4DraftText(string Text, bool Decrypted, string Component);

/// <summary>
/// 剪映草稿的「自动解密读取」通道：预览与列表元信息共用一条链路。
///
/// 为什么需要它：剪映把 draft_content.json / draft_meta_info.json 写成了
/// base64 密文（首字节是 base64 字符而不是 '{'），WinUI 预览过去直接把原始文件
/// 丢给 JsonDocument，必然得到 "'g' is an invalid start of a value"。
///
/// 解密怎么做：调用剪映自己安装的 videoeditor.dll 里的
/// lvve::EncryptUtils::decrypt(std::string const&, std::string const&, bool&)。
/// 关键坑：剪映从 11.7/11.8 起给解密接口加了宿主进程白名单
/// （IsCryptoKeyStoreHostProcessAuthorized / isDecryptAuthorized，只放行
/// JianyingPro.exe、CapCut.exe、vebun.exe 等自家已签名进程），外部进程调用
/// 拿不到明文（可能 ok=true 但返回空串）。较早版本（实测 11.6.0.14508）没有这道
/// 闸门，而且同样支持 v2 密文格式，所以这里按「旧版优先、逐个回退」的顺序试。
///
/// 三个硬约束：
/// 1) 只读用户草稿，明文只进内存缓存，绝不改写加密原件、绝不在草稿目录里落文件；
/// 2) 任何异常都收敛成 Stage4DraftReadException，不许把 UI 线程带崩；
/// 3) 组件加载失败/拒绝时继续试下一个版本，最后给出具体原因清单。
/// </summary>
internal static class Stage4DraftReader
{
    private const string DecryptSymbol =
        "?decrypt@EncryptUtils@lvve@@QEAA?AV?$basic_string@DU?$char_traits@D@std@@V?$allocator@D@2@@std@@AEBV34@0AEA_N@Z";
    /// <summary>单个草稿的明文缓存条数上限（每条通常一两百 KB）。</summary>
    private const int CacheLimit = 32;
    private const long ReadLimit = 64L * 1024 * 1024;
    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadLibrarySearchUserDirs = 0x00000400;
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;
    /// <summary>
    /// 显式指定解密组件目录（分号分隔），与 Python 管线同名同语义。
    /// 用于剪映装在非常规位置、同时装了多个版本想固定用某一个，以及自动化验证
    /// 「本机只装了 11.7/11.8」这类场景——不必去改动用户机器上的安装。
    /// </summary>
    private const string ComponentEnvironment = "MEDIATOOLS_JIANYING_COMPONENTS";

    private static readonly object CacheGate = new();
    private static readonly List<CacheEntry> Cache = new();
    private static readonly object NativeGate = new();
    private static readonly object LocateGate = new();
    private static readonly Dictionary<string, IntPtr> Modules = new(StringComparer.OrdinalIgnoreCase);
    private static string[]? _components;
    private static string _preferred = "";

    private sealed record CacheEntry(string Key, long Length, DateTime Modified, Stage4DraftText Value);

    /// <summary>本机可用的剪映解密组件数量（0 表示没装剪映或组件不可用）。</summary>
    internal static int ComponentCount => LocateComponents().Length;

    /// <summary>本机全部候选组件目录（已按版本从新到旧排序），供自测构造「只装某版本」场景。</summary>
    internal static string[] AllComponents => DiscoverComponents();

    /// <summary>读草稿明文。加密草稿会自动解密；结果按「路径+长度+修改时间」在内存里缓存。</summary>
    internal static Stage4DraftText Read(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new Stage4DraftReadException("草稿文件不存在：" + path);
        if (info.Length == 0) throw new Stage4DraftReadException("草稿文件是空的：" + path);
        if (info.Length > ReadLimit) throw new Stage4DraftReadException("草稿超过预览读取上限，仍可使用原转换服务。");

        string key = path.ToLowerInvariant();
        lock (CacheGate)
            foreach (var entry in Cache)
                if (entry.Key == key && entry.Length == info.Length && entry.Modified == info.LastWriteTimeUtc)
                    return entry.Value;

        byte[] payload = File.ReadAllBytes(path);
        Stage4DraftText value;
        if (LooksLikeJson(payload))
        {
            value = new Stage4DraftText(Decode(payload), false, "");
        }
        else
        {
            string text = Decrypt(payload, out string component);
            value = new Stage4DraftText(text, true, component);
        }

        lock (CacheGate)
        {
            Cache.RemoveAll(entry => entry.Key == key);
            Cache.Insert(0, new CacheEntry(key, info.Length, info.LastWriteTimeUtc, value));
            while (Cache.Count > CacheLimit) Cache.RemoveAt(Cache.Count - 1);
        }
        return value;
    }

    /// <summary>草稿是否加密（首字节不是 '{' / '['，也不是带 BOM 的这两种）。</summary>
    internal static bool LooksLikeJson(ReadOnlySpan<byte> payload)
    {
        int index = 0;
        if (payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF) index = 3;
        while (index < payload.Length && (payload[index] == (byte)' ' || payload[index] == (byte)'\t'
            || payload[index] == (byte)'\r' || payload[index] == (byte)'\n')) index++;
        return index < payload.Length && (payload[index] == (byte)'{' || payload[index] == (byte)'[');
    }

    private static string Decode(byte[] payload)
    {
        int start = payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(payload, start, payload.Length - start);
    }

    private static string Decrypt(byte[] payload, out string component)
    {
        string[] candidates = LocateComponents();
        if (candidates.Length == 0)
            throw new Stage4DraftReadException(
                "草稿是加密的，本机没找到剪映解密组件（videoeditor.dll），所以解不开。"
                + "加密草稿只能用剪映自己安装的解密组件来解，本工具不会、也不该自己实现这套密钥。"
                + "请先安装剪映专业版；注意新版剪映（11.7 及以后）已经禁止别的程序调用它的解密组件，"
                + "所以要预览现有的加密草稿，需要装一份 11.6 或更早版本的剪映，"
                + "或者用剪映把该草稿另存成不加密的草稿。",
                "加密草稿 · 本机缺剪映解密组件");

        var reasons = new List<string>();
        foreach (string directory in OrderCandidates(candidates))
        {
            string name = new DirectoryInfo(directory).Name;
            lock (NativeGate)
            {
                // 注意：这里刻意不做「失败即永久拉黑」的负缓存。
                // 某个组件在本次输入上解不出来，不代表它在另一份草稿上也解不出来
                // （例如先把一段无效密文喂进来、后面才是真正的草稿）。加速靠
                // OrderCandidates 的「已确认可用优先 + 旧版优先」，不靠拉黑。
                try
                {
                    byte[] plain = InvokeDecrypt(directory, payload);
                    if (plain.Length > 0 && LooksLikeJson(plain))
                    {
                        _preferred = directory;
                        component = name;
                        return Decode(plain);
                    }
                    reasons.Add(name + "：" + (plain.Length == 0 ? "返回空结果（解密接口拒绝了外部进程）" : "返回内容不是 JSON（" + plain.Length + " 字节）"));
                }
                catch (Exception error)
                {
                    reasons.Add(name + "：" + error.Message);
                }
            }
        }

        throw new Stage4DraftReadException(
            "草稿是加密的，本机找到了剪映解密组件，但它拒绝把明文交给别的程序。"
            + "原因是大白话——剪映从 11.7 起给解密接口加了「宿主进程白名单」"
            + "（IsCryptoKeyStoreHostProcessAuthorized / isDecryptAuthorized，只放行 "
            + "JianyingPro.exe、CapCut.exe、vebun.exe 这些剪映自家的已签名进程），"
            + "外部程序调用只会拿到空结果，所以这不是草稿坏了、也不是本工具没装好。"
            + "解决办法：装一份 11.6 或更早版本的剪映（它对任何程序都照常解密，"
            + "而且能解 11.7/11.8 写出的密文），或者用剪映打开该草稿另存成不加密草稿。"
            + "逐个组件的结果：" + string.Join("；", reasons),
            "加密草稿 · 剪映拒绝外部解密");
    }

    /// <summary>已确认可用的组件优先；其次旧版优先（11.7 起有宿主进程白名单）；同组内版本从新到旧。</summary>
    private static IEnumerable<string> OrderCandidates(string[] candidates)
    {
        // 只对传进来的候选排序，绝不额外塞入 _preferred：
        // 否则 MEDIATOOLS_JIANYING_COMPONENTS 指定的「只装 11.8」场景会被缓存里的
        // 11.6 偷偷绕过，测出来的结论就是假的。
        var ordered = new List<string>(candidates);
        ordered.Sort((left, right) =>
        {
            if (left == _preferred) return -1;
            if (right == _preferred) return 1;
            bool leftOld = IsLegacyComponent(left), rightOld = IsLegacyComponent(right);
            if (leftOld != rightOld) return leftOld ? -1 : 1;
            return CompareVersion(right, left);
        });
        return ordered;
    }

    private static bool IsLegacyComponent(string directory)
    {
        int[] version = ParseVersion(new DirectoryInfo(directory).Name);
        if (version.Length >= 2) return version[0] < 11 || (version[0] == 11 && version[1] < 7);
        return false;
    }

    private static int CompareVersion(string left, string right)
    {
        int[] a = ParseVersion(new DirectoryInfo(left).Name), b = ParseVersion(new DirectoryInfo(right).Name);
        for (int index = 0; index < Math.Max(a.Length, b.Length); index++)
        {
            int x = index < a.Length ? a[index] : 0, y = index < b.Length ? b[index] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    private static int[] ParseVersion(string name)
    {
        var parts = new List<int>();
        foreach (string chunk in name.Split('.', '_'))
        {
            var digits = new StringBuilder();
            foreach (char character in chunk) if (char.IsDigit(character)) digits.Append(character);
            if (digits.Length > 0 && int.TryParse(digits.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)) parts.Add(value);
        }
        return parts.ToArray();
    }

    // ---------------- 组件发现 ----------------

    private static string[] LocateComponents()
    {
        string[]? overridden = ComponentOverride();
        if (overridden is not null) return overridden;
        lock (LocateGate)
        {
            if (_components is not null) return _components;
            _components = DiscoverComponents();
            return _components;
        }
    }

    /// <summary>MEDIATOOLS_JIANYING_COMPONENTS 显式指定的组件目录；未设置返回 null。</summary>
    private static string[]? ComponentOverride()
    {
        string raw = Environment.GetEnvironmentVariable(ComponentEnvironment) ?? string.Empty;
        if (raw.Trim().Length == 0) return null;
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string item in raw.Replace('\r', ';').Replace('\n', ';').Split(';'))
        {
            string path = item.Trim().Trim('"');
            if (path.Length == 0) continue;
            // 覆盖项可能是组件目录本身，也可能是「安装根 + 版本子目录」的上一层。
            foreach (string directory in ExpandDirectories(path, 0))
                if (seen.Add(directory) && HasComponent(directory)) found.Add(directory);
        }
        found.Sort((left, right) => CompareVersion(right, left));
        return found.ToArray();
    }

    private static string[] DiscoverComponents()
    {
        lock (LocateGate)
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in CandidateRoots())
                foreach (string directory in ExpandDirectories(root, 0))
                    if (seen.Add(directory) && HasComponent(directory)) found.Add(directory);
            found.Sort((left, right) => CompareVersion(right, left));
            return found.ToArray();
        }
    }

    private static IEnumerable<string> CandidateRoots()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length > 0)
        {
            yield return Path.Combine(local, "JianyingPro", "Apps");
            yield return Path.Combine(local, "JianyingPro");
            yield return Path.Combine(local, "Programs", "JianyingPro");
        }
        foreach (string variable in new[] { "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432" })
        {
            string? programFiles = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrEmpty(programFiles)) yield return Path.Combine(programFiles, "JianyingPro");
        }
        foreach (string directory in RegistryInstallRoots()) yield return directory;
    }

    /// <summary>把 root 自身与两层子目录都当候选，兼容 Apps\&lt;版本&gt; 与「安装目录\&lt;版本&gt;」两种布局。</summary>
    private static IEnumerable<string> ExpandDirectories(string root, int depth)
    {
        if (!Directory.Exists(root)) yield break;
        yield return root;
        if (depth >= 2) yield break;
        string[] children;
        try { children = Directory.GetDirectories(root); } catch (IOException) { yield break; } catch (UnauthorizedAccessException) { yield break; }
        foreach (string child in children)
            foreach (string nested in ExpandDirectories(child, depth + 1)) yield return nested;
    }

    private static bool HasComponent(string directory)
    {
        try
        {
            if (File.Exists(Path.Combine(directory, "videoeditor.dll"))) return true;
            return Directory.GetFiles(directory, "videoeditor.dll_d_*").Length > 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>常规安装把 DLL 藏成 videoeditor.dll_d_&lt;hash&gt;，要还原名字才能加载；便携版本来就是 .dll。</summary>
    private static string EnsureLoadable(string directory)
    {
        string[] disguised;
        try { disguised = Directory.GetFiles(directory, "*.dll_d_*"); } catch (IOException) { disguised = Array.Empty<string>(); }
        if (disguised.Length == 0) return directory;

        string bridge = Path.Combine(Path.GetTempPath(), "MediaTools", "jianying-bridge", new DirectoryInfo(directory).Name);
        Directory.CreateDirectory(bridge);
        foreach (string source in disguised)
        {
            string? targetName = Path.GetFileName(source).Split(".dll_d_", 2)[0] + ".dll";
            string target = Path.Combine(bridge, targetName);
            if (File.Exists(target)) continue;
            try { File.Copy(source, target, false); } catch (IOException) { }
        }
        return bridge;
    }

    // ---------------- 原生解密调用 ----------------

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DecryptDelegate(IntPtr self, IntPtr result, IntPtr encrypted, IntPtr parameters, IntPtr ok);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string path);

    [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    private static IntPtr LoadModule(string directory)
    {
        string loadable = EnsureLoadable(directory);
        string library = Path.Combine(loadable, "videoeditor.dll");
        if (!File.Exists(library)) throw new InvalidOperationException("组件目录里没有 videoeditor.dll");
        if (Modules.TryGetValue(library, out IntPtr cached)) return cached;

        AddDllDirectory(loadable);
        IntPtr module = LoadLibraryExW(library, IntPtr.Zero,
            LoadLibrarySearchDllLoadDir | LoadLibrarySearchUserDirs | LoadLibrarySearchDefaultDirs);
        if (module == IntPtr.Zero)
            throw new InvalidOperationException("加载 videoeditor.dll 失败（Win32 " + Marshal.GetLastWin32Error() + "）");
        Modules[library] = module;
        return module;
    }

    private static byte[] InvokeDecrypt(string directory, byte[] payload)
    {
        IntPtr module = LoadModule(directory);
        IntPtr entry = GetProcAddress(module, DecryptSymbol);
        if (entry == IntPtr.Zero) throw new InvalidOperationException("该版本没有 decrypt 导出符号，解密接口与工具不匹配");

        IntPtr result = Marshal.AllocHGlobal(32);
        IntPtr encrypted = Marshal.AllocHGlobal(32);
        IntPtr parameters = Marshal.AllocHGlobal(32);
        IntPtr encryptedBuffer = IntPtr.Zero, parametersBuffer = IntPtr.Zero;
        IntPtr ok = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.Copy(new byte[32], 0, result, 32);
            encryptedBuffer = WriteMsvcString(encrypted, payload);
            parametersBuffer = WriteMsvcString(parameters, Encoding.UTF8.GetBytes("{}"));
            Marshal.WriteByte(ok, 0);
            var decrypt = Marshal.GetDelegateForFunctionPointer<DecryptDelegate>(entry);
            decrypt(IntPtr.Zero, result, encrypted, parameters, ok);
            if (Marshal.ReadByte(ok) == 0) return Array.Empty<byte>();
            return ReadMsvcString(result);
        }
        finally
        {
            Marshal.FreeHGlobal(result);
            Marshal.FreeHGlobal(encrypted);
            Marshal.FreeHGlobal(parameters);
            Marshal.FreeHGlobal(ok);
            if (encryptedBuffer != IntPtr.Zero) Marshal.FreeHGlobal(encryptedBuffer);
            if (parametersBuffer != IntPtr.Zero) Marshal.FreeHGlobal(parametersBuffer);
        }
    }

    /// <summary>按 MSVC x64 std::string 的布局（buf[16] + size@16 + capacity@24，SSO 阈值 15）写实参。</summary>
    private static IntPtr WriteMsvcString(IntPtr target, byte[] data)
    {
        IntPtr heapBuffer = IntPtr.Zero;
        if (data.Length <= 15)
        {
            if (data.Length > 0) Marshal.Copy(data, 0, target, data.Length);
            Marshal.WriteInt64(target, 16, data.Length);
            Marshal.WriteInt64(target, 24, 15);
        }
        else
        {
            heapBuffer = Marshal.AllocHGlobal(data.Length + 1);
            Marshal.Copy(data, 0, heapBuffer, data.Length);
            Marshal.WriteByte(heapBuffer, data.Length, 0);
            Marshal.WriteInt64(target, 0, heapBuffer.ToInt64());
            Marshal.WriteInt64(target, 16, data.Length);
            Marshal.WriteInt64(target, 24, data.Length);
        }
        return heapBuffer;
    }

    private static byte[] ReadMsvcString(IntPtr source)
    {
        long size = Marshal.ReadInt64(source, 16);
        long capacity = Marshal.ReadInt64(source, 24);
        if (size <= 0 || size > 256L * 1024 * 1024) return Array.Empty<byte>();
        IntPtr pointer = capacity <= 15 ? source : new IntPtr(Marshal.ReadInt64(source, 0));
        var buffer = new byte[size];
        Marshal.Copy(pointer, buffer, 0, (int)size);
        return buffer;
    }

    // ---------------- 注册表发现（自定义/便携安装路径） ----------------

    private const int HkeyCurrentUser = unchecked((int)0x80000001);
    private const int HkeyLocalMachine = unchecked((int)0x80000002);
    private const int KeyRead = 0x20019;

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyExW(IntPtr root, string subKey, uint options, int desired, out IntPtr handle);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegEnumKeyExW(IntPtr key, uint index, StringBuilder name, ref uint length,
        IntPtr reserved, IntPtr className, IntPtr classLength, IntPtr lastWrite);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueExW(IntPtr key, string valueName, IntPtr reserved, out uint type, byte[]? data, ref uint length);

    [DllImport("advapi32")]
    private static extern int RegCloseKey(IntPtr key);

    /// <summary>
    /// 从卸载表读剪映的安装位置。装到 D 盘/便携版（本机就是 D:\HRSoftstore）只靠
    /// %LOCALAPPDATA%\JianyingPro\Apps 是找不到的，这一条是必需的回退。
    /// </summary>
    private static IEnumerable<string> RegistryInstallRoots()
    {
        var roots = new List<string>();
        var parents = new (IntPtr Hive, string Path)[]
        {
            (new IntPtr(HkeyLocalMachine), @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (new IntPtr(HkeyLocalMachine), @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (new IntPtr(HkeyCurrentUser), @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        };
        foreach (var (hive, path) in parents)
        {
            IntPtr parent;
            if (RegOpenKeyExW(hive, path, 0, KeyRead, out parent) != 0) continue;
            try
            {
                for (uint index = 0; ; index++)
                {
                    var name = new StringBuilder(256);
                    uint length = 256;
                    if (RegEnumKeyExW(parent, index, name, ref length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0) break;
                    IntPtr item;
                    if (RegOpenKeyExW(parent, name.ToString(), 0, KeyRead, out item) != 0) continue;
                    try
                    {
                        string display = ReadString(item, "DisplayName");
                        if (display.Length == 0) continue;
                        string lower = display.ToLowerInvariant();
                        if (!display.Contains("剪映") && !lower.Contains("jianying") && !lower.Contains("capcut")) continue;
                        string icon = ReadString(item, "DisplayIcon").Trim('"');
                        if (icon.Length > 0) roots.Add(Path.GetDirectoryName(icon) ?? "");
                        string install = ReadString(item, "InstallLocation").Trim().TrimEnd('\\');
                        if (install.Length > 0) roots.Add(install);
                    }
                    finally { RegCloseKey(item); }
                }
            }
            finally { RegCloseKey(parent); }
        }
        return roots.Where(root => !string.IsNullOrEmpty(root) && Directory.Exists(root)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static string ReadString(IntPtr key, string name)
    {
        uint length = 0;
        if (RegQueryValueExW(key, name, IntPtr.Zero, out _, null, ref length) != 0 || length == 0 || length > 8192) return "";
        var data = new byte[length];
        if (RegQueryValueExW(key, name, IntPtr.Zero, out _, data, ref length) != 0) return "";
        string value = Encoding.Unicode.GetString(data, 0, (int)Math.Min(length, (uint)data.Length));
        int terminator = value.IndexOf('\0');
        return (terminator >= 0 ? value.Substring(0, terminator) : value).Trim();
    }
}
