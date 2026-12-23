#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace MediaTools.Services.Resolve;

/// <summary>草稿读取失败。消息必须具体到「为什么解不开 + 该怎么办」，不许只吐一句异常。</summary>
public sealed class Stage4DraftReadException : Exception
{
    /// <summary>给首页卡片这类窄位置用的短摘要（完整原因仍在 Message 里）。</summary>
    public string Summary { get; }

    public Stage4DraftReadException(string message) : this(message, "草稿预览暂不可读") { }

    public Stage4DraftReadException(string message, string summary) : base(message) { Summary = summary; }
}

/// <summary>草稿明文 + 是否走过解密 + 用的是哪个版本的组件。</summary>
public sealed record Stage4DraftText(string Text, bool Decrypted, string Component);

/// <summary>
/// 剪映草稿的「自动解密读取」通道：预览与列表元信息共用一条链路。
///
/// 为什么需要它：剪映把 draft_content.json / draft_meta_info.json 写成了
/// base64 密文（首字节是 base64 字符而不是 '{'），WinUI 预览过去直接把原始文件
/// 丢给 JsonDocument，必然得到 "'g' is an invalid start of a value"。
///
/// 解密怎么做：调用剪映自己安装的 videoeditor.dll 里的
/// lvve::EncryptUtils::decrypt(std::string const&, std::string const&, bool&)，
/// 原生细节在 <see cref="JianyingDecryptNative"/>。
/// 关键坑：剪映从 11.7/11.8 起给解密接口加了宿主进程白名单
/// （IsCryptoKeyStoreHostProcessAuthorized / isDecryptAuthorized，只放行
/// JianyingPro.exe、CapCut.exe、vebun.exe 等自家已签名进程），外部进程调用
/// 拿不到明文（可能 ok=true 但返回空串）。较早版本（实测 11.6.0.14508）没有这道
/// 闸门，而且同样支持 v2 密文格式，所以这里按「旧版优先、逐个回退」的顺序试。
///
/// 三个硬约束：
/// 1) 只读用户草稿，明文只进内存缓存，绝不改写加密原件、绝不在草稿目录里落文件；
/// 2) 任何异常都收敛成 <see cref="Stage4DraftReadException"/>，不许把 UI 线程带崩；
/// 3) 组件加载失败/拒绝时继续试下一个版本，最后给出具体原因清单。
/// </summary>
public static class Stage4DraftReader
{
    /// <summary>单个草稿的明文缓存条数上限（每条通常一两百 KB）。</summary>
    private const int CacheLimit = 32;

    /// <summary>明文内存缓存总字节预算上限（16 MiB UTF-16），防止超大草稿把内存撑到上百 MB。</summary>
    public const long CacheMaxTotalBytes = 16L * 1024 * 1024;

    /// <summary>
    /// 草稿读取体积上限——<b>全应用唯一常量</b>。首页卡片、时间线预览、解密读取都走这一条，
    /// 原来 32MB / 64MB 两套上限让同一份草稿在两个页面得到不同结论。
    /// </summary>
    public const long DraftReadLimit = 64L * 1024 * 1024;

    /// <summary>
    /// 显式指定解密组件目录（分号分隔），与 Python 管线同名同语义。
    /// 用于剪映装在非常规位置、同时装了多个版本想固定用某一个，以及自动化验证
    /// 「本机只装了 11.7/11.8」这类场景——不必去改动用户机器上的安装。
    /// </summary>
    public const string ComponentEnvironment = "MEDIATOOLS_JIANYING_COMPONENTS";

    private static readonly object CacheGate = new();
    private static readonly List<CacheEntry> Cache = new();
    private static long _cacheTotalBytes;
    private static long _cacheGeneration;

    // 手动重扫只清该根下的预览，正在读的旧快照不得再写回。
    internal static void Invalidate(string root)
    {
        string key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string prefix = Path.EndsInDirectorySeparator(key) ? key : key + Path.DirectorySeparatorChar;
        lock (CacheGate)
        {
            _cacheGeneration++;
            for (int i = Cache.Count - 1; i >= 0; i--)
            {
                if (Cache[i].Key.Equals(key, StringComparison.OrdinalIgnoreCase)
                    || Cache[i].Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    _cacheTotalBytes = Math.Max(0, _cacheTotalBytes - Cache[i].ByteSize);
                    Cache.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>清空草稿明文内存缓存（最小化到托盘内存修剪或自测隔离使用）。</summary>
    public static void ClearCache()
    {
        lock (CacheGate)
        {
            _cacheGeneration++;
            Cache.Clear();
            _cacheTotalBytes = 0;
        }
    }

    /// <summary>进入批量解密作用域：同一批共享短生命周期解密子进程，离开即刻退出回收原生内存。</summary>
    public static IDisposable BeginDecryptBatch() => JianyingDecryptClient.BeginBatch();

    /// <summary>立即关闭当前剪映解密子进程（应用退出或托盘内存修剪调用）。</summary>
    public static void ShutdownDecryptWorker() => JianyingDecryptClient.ShutdownWorker();

    [EditorBrowsable(EditorBrowsableState.Never)]
    internal static (int Count, long TotalBytes) CacheStats
    {
        get
        {
            lock (CacheGate) return (Cache.Count, _cacheTotalBytes);
        }
    }

    private static readonly object LocateGate = new();
    private static string[]? _components;
    private static string _preferred = "";

    private sealed record CacheEntry(string Key, long Length, DateTime Modified, long ByteSize, Stage4DraftText Value);

    /// <summary>本机可用的剪映解密组件数量（0 表示没装剪映或组件不可用）。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]   // 测试接缝：自测用它构造「本机没有解密组件」场景
    public static int ComponentCount => LocateComponents().Length;

    /// <summary>本机全部候选组件目录（已按版本从新到旧排序），供自测构造「只装某版本」场景。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]   // 测试接缝：不是生产 API
    public static string[] AllComponents => DiscoverComponents();

    /// <summary>读草稿明文。加密草稿会自动解密；结果按「路径+长度+修改时间」在内存里缓存。</summary>
    public static Stage4DraftText Read(string path)
    {
        bool testIsolation = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"));
        if (testIsolation)
        {
            if (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(path))
                throw new Stage4DraftReadException("隔离模式只允许读取 TestRoot 内的草稿。", "草稿不在测试隔离区");
            if (!LooksLikePlainJson(path))
                throw new Stage4DraftReadException("隔离模式只允许读取测试目录中的明文 JSON；不会加载剪映安装组件。", "隔离测试期间不读取加密草稿");
        }

        // 唯一的文件级校验（存在/空/超限）都在这里；上层不要再各判一次，
        // 否则同一份草稿会在首页与时间线页得到两个结论。
        var info = new FileInfo(path);
        if (!info.Exists) throw new Stage4DraftReadException("草稿文件不存在：" + path, "草稿已不在磁盘上");
        if (info.Length == 0) throw new Stage4DraftReadException("草稿文件是空的：" + path, "草稿是空的");
        if (info.Length > DraftReadLimit) throw new Stage4DraftReadException(
            "草稿超过预览读取上限（" + DraftReadLimit / (1024 * 1024) + " MB），仍可使用原转换服务。", "草稿较大");

        string key = info.FullName.ToLowerInvariant();
        long generation;
        lock (CacheGate)
        {
            generation = _cacheGeneration;
            for (int i = 0; i < Cache.Count; i++)
            {
                CacheEntry entry = Cache[i];
                if (entry.Key == key && entry.Length == info.Length && entry.Modified == info.LastWriteTimeUtc)
                {
                    if (i > 0)
                    {
                        Cache.RemoveAt(i);
                        Cache.Insert(0, entry);
                    }
                    return entry.Value;
                }
            }
        }

        byte[] payload = File.ReadAllBytes(path);
        Stage4DraftText value;
        if (LooksLikeJson(payload))
        {
            value = new Stage4DraftText(Decode(payload), false, "");
        }
        else
        {
            if (testIsolation) throw new Stage4DraftReadException("隔离模式只允许读取明文 JSON，不加载剪映组件。");
            string text = Decrypt(payload, out string component);
            value = new Stage4DraftText(text, true, component);
        }

        long entryBytes = (long)value.Text.Length * sizeof(char);
        if (entryBytes <= CacheMaxTotalBytes)
        {
            lock (CacheGate)
            {
                if (generation != _cacheGeneration) return value;
                for (int i = Cache.Count - 1; i >= 0; i--)
                {
                    if (Cache[i].Key == key)
                    {
                        _cacheTotalBytes = Math.Max(0, _cacheTotalBytes - Cache[i].ByteSize);
                        Cache.RemoveAt(i);
                    }
                }
                Cache.Insert(0, new CacheEntry(key, info.Length, info.LastWriteTimeUtc, entryBytes, value));
                _cacheTotalBytes += entryBytes;
                while (Cache.Count > CacheLimit || (_cacheTotalBytes > CacheMaxTotalBytes && Cache.Count > 1))
                {
                    CacheEntry evicted = Cache[Cache.Count - 1];
                    _cacheTotalBytes = Math.Max(0, _cacheTotalBytes - evicted.ByteSize);
                    Cache.RemoveAt(Cache.Count - 1);
                }
            }
        }
        return value;
    }

    private static bool LooksLikePlainJson(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> prefix = stackalloc byte[256];
            int read = stream.Read(prefix);
            return read > 0 && LooksLikeJson(prefix[..read]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>草稿是否加密（首字节不是 '{' / '['，也不是带 BOM 的这两种）。</summary>
    public static bool LooksLikeJson(ReadOnlySpan<byte> payload) => JianyingDecryptProtocol.LooksLikeJson(payload);

    internal static void DecryptToFile(string encryptedPath, string outputPath, string appsDirectory,
        Action<string>? log, Func<bool>? isCancelled)
    {
        FileInfo encrypted = new FileInfo(encryptedPath);
        if (!encrypted.Exists) throw new FileNotFoundException("草稿文件不存在。", encryptedPath);
        if (encrypted.Length == 0) throw new InvalidDataException("加密草稿文件为空。");
        if (encrypted.Length > 256L * 1024 * 1024)
            throw new InvalidDataException("草稿超过解密 ABI 的 256 MiB 边界。");
        byte[] payload = File.ReadAllBytes(encryptedPath);
        if (payload.LongLength > 256L * 1024 * 1024)
            throw new InvalidDataException("草稿超过解密 ABI 的 256 MiB 边界。");
        string[] candidates = string.IsNullOrWhiteSpace(appsDirectory)
            ? LocateComponents()
            : FindComponents(appsDirectory);
        string plain = Decrypt(payload, out string component, candidates, isCancelled);
        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
        File.WriteAllText(outputPath, plain, new UTF8Encoding(false));
        log?.Invoke("使用剪映解密组件：" + component);
    }

    private static string[] FindComponents(string appsDirectory)
    {
        string root = Path.GetFullPath(appsDirectory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("没有找到剪映安装目录：" + root);
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (JianyingDecryptNative.HasComponent(root) && seen.Add(root)) found.Add(root);
        foreach (string child in Directory.EnumerateDirectories(root)
            .Where(JianyingDecryptNative.HasComponent)
            .OrderByDescending(Directory.GetLastWriteTimeUtc))
        {
            if (seen.Add(child)) found.Add(child);
        }
        return found.ToArray();
    }

    private static string Decode(byte[] payload)
    {
        int start = payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(payload, start, payload.Length - start);
    }

    private static string Decrypt(byte[] payload, out string component, string[]? candidates = null,
        Func<bool>? isCancelled = null)
    {
        candidates ??= LocateComponents();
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
            // 始终经短生命周期独立子进程（MediaTools.DecryptWorker.exe）调用 videoeditor.dll，
            // 主进程永不加载剪映原生 DLL，彻底避免 400MB 模块常驻与 C++ std::string 堆泄漏。
            try
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
                JianyingDecryptAttempt attempt = JianyingDecryptClient.InvokeDecryptDetailed(directory, payload, isCancelled);
                byte[] plain = attempt.Plaintext;
                if (plain.Length > 0 && LooksLikeJson(plain))
                {
                    System.Threading.Volatile.Write(ref _preferred, directory);
                    component = name;
                    return Decode(plain);
                }
                reasons.Add(name + "：" + (plain.Length == 0
                    ? $"返回空结果（双解密入口均拒绝外部进程：{attempt.Detail}）"
                    : $"返回内容不是 JSON（{plain.Length} 字节，{attempt.Detail}）"));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                reasons.Add(name + "：" + error.Message);
            }
        }

        throw new Stage4DraftReadException(
            "草稿是加密的，本机找到了剪映解密组件，但它拒绝把明文交给别的程序。"
            + "原因是大白话——剪映从 11.7 起（含 11.8、12.0）给解密接口加了「宿主进程白名单」"
            + "（IsCryptoKeyStoreHostProcessAuthorized / isDecryptAuthorized，只放行 "
            + "JianyingPro.exe、CapCut.exe、vebun.exe 这些剪映自家的已签名进程），"
            + "外部程序调用带标志与 4 参双解密入口均只会拿到空结果，所以这不是草稿坏了、也不是本工具没装好。"
            + "解决办法：保留或安装一份 11.6 或更早版本的剪映（如 11.1/10.9，对外部程序照常解密，"
            + "而且能解 11.8/12.0 写出的密文），或者用剪映打开该草稿另存成不加密草稿。"
            + "逐个组件的结果：" + string.Join("；", reasons),
            "加密草稿 · 剪映拒绝外部解密");
    }

    /// <summary>已确认可用的组件优先；其次旧版优先（11.7 起有宿主进程白名单）；同组内版本从新到旧。</summary>
    private static IEnumerable<string> OrderCandidates(string[] candidates)
    {
        // 只对传进来的候选排序，绝不额外塞入 _preferred：
        // 否则 MEDIATOOLS_JIANYING_COMPONENTS 指定的「只装 11.8」场景会被缓存里的
        // 11.6 偷偷绕过，测出来的结论就是假的。
        string preferred = System.Threading.Volatile.Read(ref _preferred);
        var ordered = new List<string>(candidates);
        ordered.Sort((left, right) =>
        {
            if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return 0;
            bool leftPreferred = preferred.Length > 0 && string.Equals(left, preferred, StringComparison.OrdinalIgnoreCase);
            bool rightPreferred = preferred.Length > 0 && string.Equals(right, preferred, StringComparison.OrdinalIgnoreCase);
            if (leftPreferred != rightPreferred) return leftPreferred ? -1 : 1;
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
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"))) return Array.Empty<string>();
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
                if (seen.Add(directory) && JianyingDecryptNative.HasComponent(directory)) found.Add(directory);
        }
        found.Sort((left, right) => CompareVersion(right, left));
        return found.ToArray();
    }

    private static string[] DiscoverComponents()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"))) return Array.Empty<string>();
        lock (LocateGate)
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in CandidateRoots())
                foreach (string directory in ExpandDirectories(root, 0))
                    if (seen.Add(directory) && JianyingDecryptNative.HasComponent(directory)) found.Add(directory);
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
        foreach (string directory in JianyingDecryptNative.RegistryInstallRoots()) yield return directory;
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
}
