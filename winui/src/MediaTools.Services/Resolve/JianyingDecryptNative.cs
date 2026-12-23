#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace MediaTools.Services.Resolve;

/// <summary>
/// 剪映解密组件的本机互操作层（Win32 + MSVC <c>std::string</c> 内存布局）。
///
/// <para>为什么单独一个文件：这段代码直接操作 <c>videoeditor.dll</c> 的导出符号、
/// <c>std::string</c>（SSO 阈值 15）与注册表卸载表，属于<b>平台互操作</b>，
/// 与「先试哪个版本、失败怎么换」的业务编排无关。混在一起时，任何一次界面重构都可能碰断解密。</para>
///
/// <para>不改写用户草稿：这里只加载 DLL、调用解密函数、读返回的明文到内存，不落任何文件。</para>
/// </summary>
/// <summary>单次原生解密尝试的结果（保留双导出入口与输出长度诊断）。</summary>
internal sealed record JianyingDecryptAttempt(
    bool Succeeded,
    byte[] Plaintext,
    string Detail);

public static class JianyingDecryptNative
{
    private const string DecryptSymbol =
        "?decrypt@EncryptUtils@lvve@@QEAA?AV?$basic_string@DU?$char_traits@D@std@@V?$allocator@D@2@@std@@AEBV34@0AEA_N@Z";
    // 对齐 aoguai/pyJianYingDraft：部分剪映构建导出无 bool& 标志的 4 参重载，主入口缺失或返回空时回退尝试。
    private const string DecryptPlainSymbol =
        "?decrypt@EncryptUtils@lvve@@QEAA?AV?$basic_string@DU?$char_traits@D@std@@V?$allocator@D@2@@std@@AEBV34@0@Z";
    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadLibrarySearchUserDirs = 0x00000400;
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;

    private const int HkeyCurrentUser = unchecked((int)0x80000001);
    private const int HkeyLocalMachine = unchecked((int)0x80000002);
    private const int KeyRead = 0x20019;

    private static readonly object NativeGate = new();
    private static readonly Dictionary<string, IntPtr> Modules = new(StringComparer.OrdinalIgnoreCase);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DecryptDelegate(IntPtr self, IntPtr result, IntPtr encrypted, IntPtr parameters, IntPtr ok);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DecryptPlainDelegate(IntPtr self, IntPtr result, IntPtr encrypted, IntPtr parameters);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AddDllDirectory(string path);

    [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyExW(IntPtr root, string subKey, uint options, int desired, out IntPtr handle);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegEnumKeyExW(IntPtr key, uint index, StringBuilder name, ref uint length,
        IntPtr reserved, IntPtr className, IntPtr classLength, IntPtr lastWrite);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueExW(IntPtr key, string valueName, IntPtr reserved, out uint type, byte[]? data, ref uint length);

    [DllImport("advapi32")]
    private static extern int RegCloseKey(IntPtr key);

    /// <summary>互斥：同一时刻只允许一个线程进原生调用（解密接口本身不是线程安全的）。</summary>
    internal static object SyncRoot => NativeGate;

    /// <summary>
    /// 调用某个组件目录里的解密函数；返回明文（可能为空，代表剪映拒绝外部进程）。
    /// 抛出的异常由调用方收集成「逐组件结果」。
    /// </summary>
    internal static byte[] InvokeDecrypt(string directory, byte[] payload)
    {
        JianyingDecryptAttempt attempt = InvokeDecryptDetailed(directory, payload);
        if (attempt.Succeeded) return attempt.Plaintext;
        if (attempt.Plaintext.Length > 0) return attempt.Plaintext;
        return Array.Empty<byte>();
    }

    /// <summary>
    /// 双入口调用 videoeditor.dll 解密：优先带 bool& 标志的 5 参入口，缺失或返回空时自动回退 4 参入口，
    /// 并保留每个入口的真实结果明细（便于诊断 11.7/11.8/12.0 白名单拦截）。
    /// </summary>
    internal static JianyingDecryptAttempt InvokeDecryptDetailed(string directory, byte[] payload)
    {
        IntPtr module = LoadModule(directory);
        IntPtr flagEntry = GetProcAddress(module, DecryptSymbol);
        IntPtr plainEntry = GetProcAddress(module, DecryptPlainSymbol);
        if (flagEntry == IntPtr.Zero && plainEntry == IntPtr.Zero)
            throw new InvalidOperationException("该版本没有受支持的 decrypt 导出符号，解密接口与工具不匹配");

        var details = new List<string>(2);
        byte[] lastNonEmpty = Array.Empty<byte>();

        if (flagEntry != IntPtr.Zero)
        {
            try
            {
                byte[] plain = CallDecryptFlag(flagEntry, payload, out bool okFlag);
                if (okFlag && plain.Length > 0 && Stage4DraftReader.LooksLikeJson(plain))
                    return new JianyingDecryptAttempt(true, plain, $"decrypt(flag) ok=True len={plain.Length}");
                if (plain.Length > 0) lastNonEmpty = plain;
                details.Add(plain.Length > 0
                    ? $"decrypt(flag) ok={okFlag} len={plain.Length} non-json"
                    : $"decrypt(flag) ok={okFlag} len={plain.Length}");
            }
            catch (InvalidDataException error)
            {
                details.Add($"decrypt(flag) 异常：{error.Message}");
            }
        }
        else
        {
            details.Add("decrypt(flag) 未导出");
        }

        if (plainEntry != IntPtr.Zero)
        {
            try
            {
                byte[] plain = CallDecryptPlain(plainEntry, payload);
                if (plain.Length > 0 && Stage4DraftReader.LooksLikeJson(plain))
                    return new JianyingDecryptAttempt(true, plain, $"decrypt(plain) len={plain.Length}");
                if (plain.Length > 0) lastNonEmpty = plain;
                details.Add(plain.Length > 0
                    ? $"decrypt(plain) len={plain.Length} non-json"
                    : $"decrypt(plain) len={plain.Length}");
            }
            catch (InvalidDataException error)
            {
                details.Add($"decrypt(plain) 异常：{error.Message}");
            }
        }
        else
        {
            details.Add("decrypt(plain) 未导出");
        }

        return new JianyingDecryptAttempt(false, lastNonEmpty, string.Join("，", details));
    }

    private static byte[] CallDecryptFlag(IntPtr entry, byte[] payload, out bool okFlag)
    {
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
            okFlag = Marshal.ReadByte(ok) != 0;
            return okFlag ? ReadMsvcString(result) : Array.Empty<byte>();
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

    private static byte[] CallDecryptPlain(IntPtr entry, byte[] payload)
    {
        IntPtr result = Marshal.AllocHGlobal(32);
        IntPtr encrypted = Marshal.AllocHGlobal(32);
        IntPtr parameters = Marshal.AllocHGlobal(32);
        IntPtr encryptedBuffer = IntPtr.Zero, parametersBuffer = IntPtr.Zero;
        try
        {
            Marshal.Copy(new byte[32], 0, result, 32);
            encryptedBuffer = WriteMsvcString(encrypted, payload);
            parametersBuffer = WriteMsvcString(parameters, Encoding.UTF8.GetBytes("{}"));
            var decrypt = Marshal.GetDelegateForFunctionPointer<DecryptPlainDelegate>(entry);
            decrypt(IntPtr.Zero, result, encrypted, parameters);
            return ReadMsvcString(result);
        }
        finally
        {
            Marshal.FreeHGlobal(result);
            Marshal.FreeHGlobal(encrypted);
            Marshal.FreeHGlobal(parameters);
            if (encryptedBuffer != IntPtr.Zero) Marshal.FreeHGlobal(encryptedBuffer);
            if (parametersBuffer != IntPtr.Zero) Marshal.FreeHGlobal(parametersBuffer);
        }
    }

    /// <summary>组件目录里是否有 videoeditor.dll（常规安装会藏成 <c>videoeditor.dll_d_&lt;hash&gt;</c>）。</summary>
    internal static bool HasComponent(string directory)
    {
        try
        {
            if (File.Exists(Path.Combine(directory, "videoeditor.dll"))) return true;
            return Directory.GetFiles(directory, "videoeditor.dll_d_*").Length > 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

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
            // 拷贝失败必须留痕：后面 LoadLibraryEx 会报「加载失败(Win32 126)」，
            // 那个错误码与实际原因（磁盘满/杀软拦截）完全对不上，是典型吞错掩盖真 Bug。
            try { File.Copy(source, target, false); }
            catch (IOException error)
            {
                throw new IOException("把组件 DLL 复制到临时桥目录失败：" + source + " → " + target + "：" + error.Message, error);
            }
        }
        return bridge;
    }

    /// <summary>按 MSVC x64 std::string 的布局（buf[16] + size@16 + capacity@24，SSO 阈值 15）写实参。</summary>
    private static IntPtr WriteMsvcString(IntPtr target, byte[] data)
    {
        if (data.LongLength > 256L * 1024 * 1024)
            throw new InvalidDataException("剪映解密输入超过 256 MiB ABI 安全边界。");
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
        if (size == 0) return Array.Empty<byte>();
        if (size < 0 || size > 256L * 1024 * 1024)
            throw new InvalidDataException("剪映返回内容超过 256 MiB 解密 ABI 安全边界。");
        if (capacity < size || capacity < 0)
            throw new InvalidDataException("剪映返回的 std::string 容量小于内容长度。");
        if (capacity > 15 && Marshal.ReadIntPtr(source) == IntPtr.Zero)
            throw new InvalidDataException("剪映返回的 std::string 堆地址为空。");
        IntPtr pointer = capacity <= 15 ? source : new IntPtr(Marshal.ReadInt64(source, 0));
        var buffer = new byte[size];
        Marshal.Copy(pointer, buffer, 0, (int)size);
        return buffer;
    }

    /// <summary>
    /// 从注册表卸载表读剪映的安装位置。装到其他盘或便携版目录时只靠
    /// %LOCALAPPDATA%\JianyingPro\Apps 是找不到的，这一条是必需的回退。
    /// </summary>
    internal static IEnumerable<string> RegistryInstallRoots()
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
