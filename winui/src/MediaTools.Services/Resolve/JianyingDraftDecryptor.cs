using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MediaTools.Modules.Resolve
{
    internal static class JianyingDraftDecryptor
    {
        private const string DecryptExport = "?decrypt@EncryptUtils@lvve@@QEAA?AV?$basic_string@DU?$char_traits@D@std@@V?$allocator@D@2@@std@@AEBV34@0AEA_N@Z";
        private const long MaximumStringBytes = 256L * 1024 * 1024;
        private static readonly object NativeLock = new object();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DecryptFunction(IntPtr instance, IntPtr returnedString,
            IntPtr encryptedString, IntPtr parametersString, IntPtr succeeded);

        internal static void Decrypt(string encryptedPath, string outputPath, string appsDirectory,
            string bridgeRoot, Action<string> log, Func<bool> isCancelled)
        {
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("剪映私有解密组件只支持 Windows x64 进程。");
            while (!Monitor.TryEnter(NativeLock, 100)) ResolveJson.CheckCancelled(isCancelled);
            try
            {
                ResolveJson.CheckCancelled(isCancelled);
                string appDirectory = FindAppDirectory(appsDirectory);
                string bridge = PrepareBridge(appDirectory, bridgeRoot, isCancelled);
                log?.Invoke("使用剪映解密组件：" + appDirectory);
                log?.Invoke("警告：正在调用剪映私有 x64 解密 ABI，版本兼容性需独立验收；原生调用期间不能立即取消。");
                IntPtr cookie = AddDllDirectory(bridge);
                if (cookie == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法添加剪映 DLL 依赖目录。");
                IntPtr library = IntPtr.Zero;
                try
                {
                    library = LoadLibraryExW(Path.Combine(bridge, "videoeditor.dll"), IntPtr.Zero, 0x00000100 | 0x00001000);
                    if (library == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法加载剪映 videoeditor.dll。");
                    string component = DescribeLoadedComponent(library, appDirectory, log);
                    IntPtr address = NativeLibrary.GetExport(library, DecryptExport);
                    DecryptFunction decrypt = Marshal.GetDelegateForFunctionPointer<DecryptFunction>(address);
                    byte[] encrypted = File.ReadAllBytes(encryptedPath);
                    using var strings = new MsvcStrings();
                    IntPtr input = strings.Make(encrypted);
                    IntPtr parameters = strings.Make(Encoding.UTF8.GetBytes("{}"));
                    IntPtr returned = strings.Allocate(32);
                    IntPtr succeeded = strings.Allocate(1);
                    ResolveJson.CheckCancelled(isCancelled);
                    decrypt(IntPtr.Zero, returned, input, parameters, succeeded);
                    ResolveJson.CheckCancelled(isCancelled);
                    byte nativeSucceeded = Marshal.ReadByte(succeeded);
                    ulong size = unchecked((ulong)Marshal.ReadInt64(returned, 16));
                    ulong capacity = unchecked((ulong)Marshal.ReadInt64(returned, 24));
                    string status = $"native_success={nativeSucceeded}; string_size={size}; string_capacity={capacity}";
                    log?.Invoke("原生解密返回状态：" + status);
                    if (nativeSucceeded == 0)
                        throw DecryptFailure("原生函数未报告成功", component,
                            status + "; json_object_start=未检查（原生函数未报告成功）");
                    byte[] plain;
                    try { plain = ReadReturnedString(returned, size, capacity); }
                    catch (InvalidDataException exception)
                    {
                        throw DecryptFailure(exception.Message, component,
                            status + "; json_object_start=未检查（返回布局无效）", exception);
                    }
                    bool jsonObjectStart = plain.Length > 0 && plain[0] == (byte)'{';
                    status += "; json_object_start=" + (jsonObjectStart ? "true" : "false");
                    log?.Invoke("解密输出检查：json_object_start=" + (jsonObjectStart ? "true" : "false"));
                    if (!jsonObjectStart)
                        throw DecryptFailure(plain.Length == 0 ? "返回内容为空" : "返回内容未以 JSON 对象起始", component, status);
                    File.WriteAllBytes(outputPath, plain);
                }
                finally
                {
                    if (library != IntPtr.Zero) FreeLibrary(library);
                    RemoveDllDirectory(cookie);
                }
            }
            finally { Monitor.Exit(NativeLock); }
        }

        private static string FindAppDirectory(string appsDirectory)
        {
            string root = string.IsNullOrWhiteSpace(appsDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JianyingPro", "Apps")
                : Path.GetFullPath(appsDirectory);
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException("没有找到剪映安装目录：" + root);
            string latest = Directory.EnumerateDirectories(root)
                .Where(directory => Directory.EnumerateFiles(directory, "videoeditor.dll_d_*").Any())
                .OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
            return latest ?? throw new FileNotFoundException("剪映安装目录里没有找到 videoeditor.dll。");
        }

        private static string PrepareBridge(string appDirectory, string bridgeRoot, Func<bool> isCancelled)
        {
            string bridge = Path.GetFullPath(Path.Combine(bridgeRoot, "jy_dll_bridge_" + new DirectoryInfo(appDirectory).Name));
            Directory.CreateDirectory(bridge);
            foreach (string source in Directory.EnumerateFiles(appDirectory, "*.dll_d_*"))
            {
                ResolveJson.CheckCancelled(isCancelled);
                string sourceName = Path.GetFileName(source);
                string target = Path.Combine(bridge, sourceName.Substring(0, sourceName.IndexOf(".dll_d_", StringComparison.Ordinal)) + ".dll");
                if (File.Exists(target)) continue;
                if (!CreateHardLinkW(target, source, IntPtr.Zero)) File.Copy(source, target);
            }
            if (!File.Exists(Path.Combine(bridge, "videoeditor.dll"))) throw new FileNotFoundException("没有找到 videoeditor.dll。");
            return bridge;
        }

        private static string DescribeLoadedComponent(IntPtr library, string appDirectory, Action<string> log)
        {
            var modulePath = new StringBuilder(32768);
            uint pathLength = GetModuleFileNameW(library, modulePath, modulePath.Capacity);
            if (pathLength == 0 || pathLength >= modulePath.Capacity)
            {
                string unknown = "组件版本未知（无法读取实际加载 DLL 路径，Win32=" + Marshal.GetLastWin32Error() + "）";
                log?.Invoke(unknown);
                return unknown;
            }
            string actualPath = modulePath.ToString();
            log?.Invoke("实际加载剪映 DLL：" + actualPath);
            try
            {
                FileVersionInfo version = FileVersionInfo.GetVersionInfo(actualPath);
                string dllVersion = string.IsNullOrWhiteSpace(version.FileVersion) ? "未知（DLL 无版本资源）" : version.FileVersion;
                string actualHash = HashFile(actualPath);
                log?.Invoke("实际加载 DLL SHA256：" + actualHash);
                bool sourceMatches = Directory.EnumerateFiles(appDirectory, "videoeditor.dll_d_*")
                    .Any(source => string.Equals(HashFile(source), actualHash, StringComparison.Ordinal));
                string sourceVersion;
                if (sourceMatches)
                {
                    string executable = Path.Combine(appDirectory, "JianyingPro.exe");
                    string executableVersion = File.Exists(executable) ? FileVersionInfo.GetVersionInfo(executable).FileVersion : null;
                    sourceVersion = string.IsNullOrWhiteSpace(executableVersion)
                        ? "来源目录标识=" + new DirectoryInfo(appDirectory).Name + "（目录名，非 DLL 版本资源）"
                        : "来源 JianyingPro.exe FileVersion=" + executableVersion;
                    sourceVersion += "；加载 DLL 与来源 DLL 字节匹配";
                }
                else sourceVersion = "来源版本未知（加载 DLL 与当前来源不匹配，可能复用了旧桥接文件或已加载模块）";
                string component = "DLL FileVersion=" + dllVersion + "；" + sourceVersion;
                log?.Invoke("剪映组件版本：" + component);
                return component;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                || exception is Win32Exception || exception is CryptographicException)
            {
                string unknown = "组件版本未知（元信息读取失败：" + exception.Message + "）";
                log?.Invoke(unknown);
                return unknown;
            }
        }

        private static string HashFile(string path)
        {
            using FileStream stream = File.OpenRead(path);
            return System.Convert.ToHexString(SHA256.HashData(stream));
        }

        private static InvalidDataException DecryptFailure(string reason, string component, string status, Exception inner = null)
        {
            return new InvalidDataException("剪映草稿解密失败：" + reason + "。组件：" + component
                + "。返回状态：" + status + "。当前组件与草稿的解密兼容性未满足，具体原因未确定。", inner);
        }

        private static byte[] ReadReturnedString(IntPtr returned, ulong size, ulong capacity)
        {
            if (size == 0) return Array.Empty<byte>();
            if (size > MaximumStringBytes) throw new InvalidDataException("剪映返回内容超过解密 ABI 的 256 MiB 边界。");
            if (size > capacity) throw new InvalidDataException("剪映返回的 std::string 布局无效。");
            IntPtr data = capacity <= 15 ? returned : Marshal.ReadIntPtr(returned);
            if (data == IntPtr.Zero) throw new InvalidDataException("剪映返回了空字符串指针。");
            var bytes = new byte[checked((int)size)];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            return bytes;
        }

        private sealed class MsvcStrings : IDisposable
        {
            private readonly List<IntPtr> allocations = new List<IntPtr>();

            internal IntPtr Allocate(int size)
            {
                IntPtr pointer = Marshal.AllocHGlobal(size);
                allocations.Add(pointer);
                Marshal.Copy(new byte[size], 0, pointer, size);
                return pointer;
            }

            internal IntPtr Make(byte[] bytes)
            {
                if (bytes.LongLength > MaximumStringBytes) throw new InvalidDataException("草稿超过解密 ABI 的 256 MiB 边界。");
                IntPtr value = Allocate(32);
                if (bytes.Length <= 15)
                {
                    Marshal.Copy(bytes, 0, value, bytes.Length);
                    Marshal.WriteInt64(value, 24, 15);
                }
                else
                {
                    IntPtr data = Allocate(checked(bytes.Length + 1));
                    Marshal.Copy(bytes, 0, data, bytes.Length);
                    Marshal.WriteIntPtr(value, data);
                    Marshal.WriteInt64(value, 24, bytes.Length);
                }
                Marshal.WriteInt64(value, 16, bytes.Length);
                return value;
            }

            public void Dispose()
            {
                foreach (IntPtr pointer in allocations) Marshal.FreeHGlobal(pointer);
                allocations.Clear();
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr AddDllDirectory(string directory);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveDllDirectory(IntPtr cookie);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string fileName, IntPtr file, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileNameW(IntPtr module, StringBuilder fileName, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr library);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);
    }
}
