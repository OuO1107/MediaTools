using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace MediaTools.Installer
{
    internal sealed class AppProcessInfo
    {
        public int Id { get; set; }
        public string ProcessName { get; set; }
        public string FilePath { get; set; }
        public bool IsMain { get; set; }
        public bool IsBossKeyAgent { get; set; }
    }

    internal sealed class InstallManifest
    {
        public string ProductName { get; set; }
        public string Version { get; set; }
        public string InstallDirectory { get; set; }
        public string RegistryKeyName { get; set; }
        public string InstalledAt { get; set; }
        public List<string> Files { get; set; }
        public List<string> Directories { get; set; }
        public List<string> Shortcuts { get; set; }

        public InstallManifest()
        {
            // 不使用默认值掩盖损坏或旧格式清单：所有必需字段必须由 JSON/调用方显式赋值。
            ProductName = null;
            Version = null;
            InstallDirectory = null;
            RegistryKeyName = null;
            InstalledAt = null;
            Files = null;
            Directories = null;
            Shortcuts = null;
        }
    }

    internal static class InstallHelpers
    {
        internal const string ProductName = "MediaTools";
        internal const string DefaultRegistryKeyName = "OuO1107.MediaTools";
        internal const string UninstallRegistryParent = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        internal const string UninstallRelativeDir = "uninstall";
        internal const string UninstallExeName = "MediaTools.Uninstall.exe";
        internal const string ManifestFileName = "install-manifest.json";
        internal const string MainExeName = "MediaTools.WinUI.exe";
        internal const string LauncherExeName = "素材工作台.exe";
        internal const string IconRelativePath = @"Assets\MediaTools.ico";

        private static readonly string[] ProtectedTopDirs = new[] { "data", "Dependencies", "logs" };

        internal static string DefaultInstallDirectory
        {
            get
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(local, "Programs", "MediaTools");
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributesW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

        private const uint InvalidFileAttributes = 0xFFFFFFFF;
        private const uint FileAttributeDirectory = 0x10;
        private const uint FileAttributeReparsePoint = 0x400;

        internal static uint GetAttributesNoFollow(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return InvalidFileAttributes;
            return GetFileAttributesW(Path.GetFullPath(path));
        }

        internal static bool PathEntryExistsNoFollow(string path)
        {
            return GetAttributesNoFollow(path) != InvalidFileAttributes;
        }

        internal static bool IsDirectoryNoFollow(string path)
        {
            uint attrs = GetAttributesNoFollow(path);
            return attrs != InvalidFileAttributes && (attrs & FileAttributeDirectory) != 0 && (attrs & FileAttributeReparsePoint) == 0;
        }

        internal static bool IsRegularFileNoFollow(string path)
        {
            uint attrs = GetAttributesNoFollow(path);
            return attrs != InvalidFileAttributes && (attrs & FileAttributeDirectory) == 0 && (attrs & FileAttributeReparsePoint) == 0;
        }

        internal static string NormalizeDirectoryPath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("安装目录不能为空。");
            string candidate = raw.Trim().Trim('"');
            if (candidate.IndexOf('/') >= 0)
                throw new ArgumentException("安装目录拒绝正斜线分隔符/路径别名：" + raw);
            if (candidate.Length < 3 || !char.IsLetter(candidate[0]) || candidate[1] != ':' || candidate[2] != '\\')
                throw new ArgumentException("安装目录必须是本地盘符绝对路径（拒绝 UNC/设备/盘符相对路径）：" + raw);
            if (candidate.IndexOf(':') != 1 || candidate.IndexOfAny(new[] { '<', '>', '"', '|', '?', '*' }) >= 0)
                throw new ArgumentException("安装目录包含非法字符或路径别名：" + raw);
            foreach (char ch in candidate)
                if (ch < 32) throw new ArgumentException("安装目录包含控制字符。");
            string[] rawSegments = candidate.Substring(3).Split('\\');
            for (int i = 0; i < rawSegments.Length; i++)
            {
                string segment = rawSegments[i];
                if (i == rawSegments.Length - 1 && segment.Length == 0) continue;
                if (segment.Length == 0 || segment == "." || segment == "..")
                    throw new ArgumentException("安装目录包含空段或路径别名：" + raw);
                if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
                    throw new ArgumentException("安装目录包含以点或空格结尾的别名：" + raw);
                ValidatePathSegmentCharsAndReserved(segment, raw, "安装目录");
            }
            string full = Path.GetFullPath(candidate);
            string root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException("安装目录必须是完整的绝对路径。");
            string trimmedFull = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmedFull, trimmedRoot, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("安装目录不能是磁盘根目录。");
            uint attrs = GetFileAttributesW(trimmedFull);
            if (attrs != InvalidFileAttributes && (attrs & FileAttributeDirectory) == 0 && (attrs & FileAttributeReparsePoint) == 0)
                throw new ArgumentException("安装路径已被文件占用，请选择文件夹。");
            AssertNoReparsePointInChain(trimmedFull);
            AssertNoAbsoluteSemanticAlias(trimmedFull, "安装目录");
            return trimmedFull;
        }

        internal static void AssertNoReparsePointInChain(string path)
        {
            string cursor = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(cursor))
            {
                uint attrs = GetFileAttributesW(cursor);
                if (attrs != InvalidFileAttributes && (attrs & FileAttributeReparsePoint) != 0)
                    throw new InvalidOperationException("路径包含符号链接或目录联接，已拒绝操作：" + cursor);
                string parent = Path.GetDirectoryName(cursor);
                if (string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase)) break;
                cursor = parent;
            }
        }

        internal static void ValidateDirectoryChain(string fullPath)
        {
            string normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            AssertNoReparsePointInChain(normalized);
            string root = Path.GetPathRoot(normalized);
            if (string.IsNullOrEmpty(root)) throw new InvalidOperationException("目录必须为完整绝对路径：" + fullPath);
            string rest = normalized.Substring(root.Length);
            string[] parts = rest.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            string cursor = root;
            foreach (string part in parts)
            {
                string next = Path.Combine(cursor, part);
                uint attrs = GetFileAttributesW(next);
                if (attrs != InvalidFileAttributes)
                {
                    if ((attrs & FileAttributeReparsePoint) != 0)
                        throw new InvalidOperationException("路径包含符号链接或目录联接，已拒绝操作：" + next);
                    if ((attrs & FileAttributeDirectory) == 0)
                        throw new IOException("目录路径被文件占用：" + next);
                }
                cursor = next;
            }
        }

        internal static string EnsureDirectoryPath(string fullPath, ICollection<string> createdDirectories)
        {
            string normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            AssertNoReparsePointInChain(normalized);
            string root = Path.GetPathRoot(normalized);
            if (string.IsNullOrEmpty(root)) throw new InvalidOperationException("目录必须为完整绝对路径：" + fullPath);
            string rest = normalized.Substring(root.Length);
            string[] parts = rest.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            string cursor = root;
            foreach (string part in parts)
            {
                string next = Path.Combine(cursor, part);
                uint attrs = GetFileAttributesW(next);
                if (attrs != InvalidFileAttributes)
                {
                    if ((attrs & FileAttributeReparsePoint) != 0)
                        throw new InvalidOperationException("路径包含符号链接或目录联接，已拒绝操作：" + next);
                    if ((attrs & FileAttributeDirectory) == 0)
                        throw new IOException("目录路径被文件占用：" + next);
                }
                else
                {
                    Directory.CreateDirectory(next);
                    uint createdAttrs = GetFileAttributesW(next);
                    if (createdAttrs == InvalidFileAttributes || (createdAttrs & FileAttributeReparsePoint) != 0 || (createdAttrs & FileAttributeDirectory) == 0)
                        throw new IOException("无法安全创建目录：" + next);
                    if (createdDirectories != null) createdDirectories.Add(next);
                }
                cursor = next;
            }
            return normalized;
        }

        private static readonly string[] ReservedDeviceNames = new[]
        {
            "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private static void ValidatePathSegmentCharsAndReserved(string segment, string rawPath, string label)
        {
            foreach (char ch in segment)
            {
                if (ch < 32 || ch == '<' || ch == '>' || ch == '"' || ch == '|' || ch == '?' || ch == '*' || ch == ':' || ch == '/')
                    throw new InvalidDataException(label + "包含非法字符或路径别名：" + rawPath);
            }
            string baseName = segment;
            int dot = baseName.IndexOf('.');
            if (dot >= 0) baseName = baseName.Substring(0, dot);
            foreach (string reserved in ReservedDeviceNames)
            {
                if (string.Equals(baseName, reserved, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(label + "包含设备保留名路径：" + rawPath);
            }
        }

        internal static string NormalizeRelativePathStrict(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new InvalidDataException("相对路径为空。");
            if (relativePath.IndexOf('/') >= 0)
                throw new InvalidDataException("拒绝正斜线分隔符/路径别名：" + relativePath);
            if (relativePath.IndexOf('\0') >= 0 || relativePath.IndexOf(':') >= 0 || Path.IsPathRooted(relativePath))
                throw new InvalidDataException("拒绝绝对路径、设备路径或路径别名：" + relativePath);
            string unified = relativePath;
            if (unified.StartsWith("\\", StringComparison.Ordinal))
                throw new InvalidDataException("拒绝根相对路径：" + relativePath);
            string[] segments = unified.Split('\\');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (segment.Length == 0)
                    throw new InvalidDataException("拒绝空路径段：" + relativePath);
                if (segment == "." || segment == "..")
                    throw new InvalidDataException("拒绝 . 或 .. 路径别名：" + relativePath);
                if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
                    throw new InvalidDataException("拒绝以点或空格结尾的路径别名：" + relativePath);
                ValidatePathSegmentCharsAndReserved(segment, relativePath, "相对路径");
            }
            return string.Join("\\", segments);
        }

        internal static string ResolveChildPath(string rootDir, string relativePath)
        {
            string normalized = NormalizeRelativePathStrict(relativePath);
            string baseDir = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            AssertNoReparsePointInChain(baseDir);
            string full = Path.GetFullPath(Path.Combine(baseDir, normalized));
            string prefix = baseDir + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || string.Equals(full, baseDir, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("拒绝越界路径：" + relativePath);
            AssertNoReparsePointInChain(full);
            return full;
        }

        internal static bool IsProtectedUserRelativePath(string relativePath)
        {
            string normalized = NormalizeRelativePathStrict(relativePath);
            int slash = normalized.IndexOf('\\');
            string top = slash < 0 ? normalized : normalized.Substring(0, slash);
            return IsProtectedTopName(top);
        }

        private static bool IsProtectedTopName(string top)
        {
            foreach (string name in ProtectedTopDirs)
            {
                if (string.Equals(top, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>先严格解析并限制在安装根内，再依据规范相对路径的首段判断用户数据保护。</summary>
        internal static bool IsProtectedUserFullPath(string installDir, string fullPath, out string normalizedRelative)
        {
            string root = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string prefix = root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("路径不在安装根内，拒绝判断保护目录：" + fullPath);
            string relative = full.Substring(prefix.Length);
            normalizedRelative = NormalizeRelativePathStrict(relative);
            int slash = normalizedRelative.IndexOf('\\');
            string top = slash < 0 ? normalizedRelative : normalizedRelative.Substring(0, slash);
            return IsProtectedTopName(top);
        }

        internal static string NormalizeAbsolutePathStrict(string path, string label)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException(label + "路径为空。");
            foreach (char ch in path)
            {
                if (ch < 32) throw new InvalidDataException(label + "路径包含控制字符。");
            }
            if (path.IndexOf('/') >= 0)
                throw new InvalidDataException(label + "包含正斜线分隔符/路径别名：" + path);
            // 只接受本地盘符绝对路径；拒绝 UNC、\?\、\.\、盘符相对与任何额外冒号（ADS/设备别名）。
            if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\')
                throw new InvalidDataException(label + "必须是本地盘符绝对路径（拒绝 UNC/设备/盘符相对路径）：" + path);
            if (path.IndexOf(':', 2) >= 0)
                throw new InvalidDataException(label + "包含额外冒号/ADS/设备别名：" + path);
            string remainder = path.Substring(3);
            string[] segments = remainder.Split('\\');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (i == segments.Length - 1 && segment.Length == 0) continue;
                if (segment.Length == 0 || segment == "." || segment == "..")
                    throw new InvalidDataException(label + "包含空段或路径别名：" + path);
                if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
                    throw new InvalidDataException(label + "包含以点或空格结尾的别名：" + path);
                ValidatePathSegmentCharsAndReserved(segment, path, label);
            }
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            AssertNoReparsePointInChain(full);
            AssertNoAbsoluteSemanticAlias(full, label);
            return full;
        }

        internal static string GetLongPathIfExisting(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            var buffer = new StringBuilder(1024);
            uint length = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
            if (length == 0) return path;
            if (length >= buffer.Capacity)
            {
                buffer = new StringBuilder((int)length + 1);
                length = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
                if (length == 0) return path;
            }
            return buffer.ToString();
        }

        /// <summary>把已存在的最长前缀展开为 Win32 长文件名（不跟随 reparse）。用于拒绝 8.3/语义路径别名。</summary>
        internal static string ExpandExistingLongPathPrefix(string fullPath)
        {
            string normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string existing = normalized;
            var tail = new Stack<string>();
            while (!string.IsNullOrEmpty(existing) && !PathEntryExistsNoFollow(existing))
            {
                string parent = Path.GetDirectoryName(existing);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, existing, StringComparison.OrdinalIgnoreCase)) break;
                string leaf = Path.GetFileName(existing);
                if (!string.IsNullOrEmpty(leaf)) tail.Push(leaf);
                existing = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            if (!PathEntryExistsNoFollow(existing)) return normalized;
            string longPrefix = GetLongPathIfExisting(existing).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(longPrefix)) return normalized;
            string combined = longPrefix;
            while (tail.Count > 0) combined = Path.Combine(combined, tail.Pop());
            return Path.GetFullPath(combined).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        internal static void AssertNoAbsoluteSemanticAlias(string fullPath, string label)
        {
            string normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string expanded = ExpandExistingLongPathPrefix(normalized);
            if (!string.Equals(expanded, normalized, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(label + "包含短文件名/语义路径别名：" + normalized + " -> " + expanded);
        }

        internal static void AssertNoSemanticPathAlias(string expectedRoot, string fullPath, string relative, string label)
        {
            string normalizedFull = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            AssertNoAbsoluteSemanticAlias(normalizedFull, label);
            string expandedRoot = ExpandExistingLongPathPrefix(expectedRoot);
            string expandedFull = ExpandExistingLongPathPrefix(normalizedFull);
            string prefix = expandedRoot + Path.DirectorySeparatorChar;
            if (!expandedFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(label + "长路径解析越界：" + relative);
            string actualRelative = expandedFull.Substring(prefix.Length);
            if (!string.Equals(actualRelative, relative, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(label + "包含短文件名/语义路径别名：" + relative + " -> " + actualRelative);
        }

        internal static string ValidateRegistryKeyName(string keyName)
        {
            string trimmed = string.IsNullOrWhiteSpace(keyName) ? DefaultRegistryKeyName : keyName.Trim();
            foreach (char ch in trimmed)
            {
                bool ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')
                    || (ch >= '0' && ch <= '9') || ch == '.' || ch == '-' || ch == '_';
                if (!ok) throw new ArgumentException("卸载注册键名包含非法字符：" + trimmed);
            }
            if (trimmed.Length > 96) throw new ArgumentException("卸载注册键名过长。");
            return trimmed;
        }

        internal static bool IsAppRunningInDirectory(string installDir)
        {
            return FindRunningAppProcesses(installDir).Count > 0;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr processHandle, int flags, StringBuilder exeName, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private static string TryGetProcessPath(Process process)
        {
            try
            {
                if (process.MainModule != null && !string.IsNullOrEmpty(process.MainModule.FileName))
                    return process.MainModule.FileName;
            }
            catch (Exception error)
            {
                if (!(error is Win32Exception || error is InvalidOperationException || error is NotSupportedException))
                    throw;
            }
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = OpenProcess(0x1000, false, process.Id);
                if (handle == IntPtr.Zero) return null;
                var buffer = new StringBuilder(1024);
                int size = buffer.Capacity;
                return QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? buffer.ToString() : null;
            }
            catch (Exception error)
            {
                if (!(error is Win32Exception || error is InvalidOperationException || error is NotSupportedException))
                    throw;
                return null;
            }
            finally
            {
                if (handle != IntPtr.Zero) CloseHandle(handle);
            }
        }

        internal static List<AppProcessInfo> FindRunningAppProcesses(string installDir)
        {
            if (string.IsNullOrWhiteSpace(installDir)) return new List<AppProcessInfo>();
            string normalizedDir = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string prefix = normalizedDir + Path.DirectorySeparatorChar;
            var found = new List<AppProcessInfo>();
            var unidentifiedAgents = new List<AppProcessInfo>();
            foreach (string name in new[] { "MediaTools.WinUI", "MediaTools.BossKeyAgent", "MediaTools.DecryptWorker" })
            {
                foreach (Process proc in Process.GetProcessesByName(name))
                {
                    try
                    {
                        bool isMain = string.Equals(name, "MediaTools.WinUI", StringComparison.OrdinalIgnoreCase);
                        bool isAgent = string.Equals(name, "MediaTools.BossKeyAgent", StringComparison.OrdinalIgnoreCase);
                        string file = TryGetProcessPath(proc);
                        if (string.IsNullOrEmpty(file))
                        {
                            if (isAgent)
                                unidentifiedAgents.Add(new AppProcessInfo { Id = proc.Id, ProcessName = name, FilePath = string.Empty, IsBossKeyAgent = true });
                            continue;
                        }
                        string full = Path.GetFullPath(file);
                        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        found.Add(new AppProcessInfo { Id = proc.Id, ProcessName = name, FilePath = full, IsMain = isMain, IsBossKeyAgent = isAgent });
                    }
                    catch (Exception error)
                    {
                        if (!(error is Win32Exception || error is InvalidOperationException || error is NotSupportedException || error is IOException || error is UnauthorizedAccessException))
                            throw;
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            if (found.Any(item => item.IsMain) && !found.Any(item => item.IsBossKeyAgent) && unidentifiedAgents.Count == 1)
                found.Add(unidentifiedAgents[0]);
            return found;
        }

        internal static InstallManifest ReadManifest(string path)
        {
            if (!PathEntryExistsNoFollow(path)) return null;
            uint attrs = GetAttributesNoFollow(path);
            if ((attrs & FileAttributeReparsePoint) != 0)
                throw new InvalidOperationException("安装清单路径包含符号链接或目录联接，已拒绝读取：" + path);
            if ((attrs & FileAttributeDirectory) != 0)
                throw new InvalidDataException("安装清单路径是目录，已拒绝读取：" + path);
            AssertNoReparsePointInChain(path);
            string json = File.ReadAllText(path, Encoding.UTF8);
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            object rawObject;
            try { rawObject = serializer.DeserializeObject(json); }
            catch (Exception error) { throw new InvalidDataException("安装清单 JSON 格式无效：" + error.Message, error); }
            var rawMap = rawObject as Dictionary<string, object>;
            if (rawMap == null)
                throw new InvalidDataException("安装清单根必须是 JSON 对象。");
            string[] requiredFields = { "ProductName", "Version", "InstallDirectory", "RegistryKeyName", "InstalledAt", "Files", "Directories", "Shortcuts" };
            foreach (string field in requiredFields)
            {
                if (!rawMap.ContainsKey(field))
                    throw new InvalidDataException("安装清单缺少必需字段：" + field + "（旧格式或格式不明）。");
                if (rawMap[field] == null)
                    throw new InvalidDataException("安装清单必需字段为 null：" + field);
            }
            foreach (string field in new[] { "ProductName", "Version", "InstallDirectory", "RegistryKeyName", "InstalledAt" })
            {
                if (!(rawMap[field] is string))
                    throw new InvalidDataException("安装清单字段类型无效（应为字符串）：" + field);
            }
            foreach (string field in new[] { "Files", "Directories", "Shortcuts" })
            {
                var array = rawMap[field] as object[];
                if (array == null)
                    throw new InvalidDataException("安装清单字段类型无效（应为数组）：" + field);
                foreach (object item in array)
                {
                    if (!(item is string) || string.IsNullOrWhiteSpace((string)item))
                        throw new InvalidDataException("安装清单数组包含非字符串或空项：" + field);
                }
            }
            InstallManifest manifest;
            try { manifest = serializer.Deserialize<InstallManifest>(json); }
            catch (Exception error) { throw new InvalidDataException("安装清单 JSON 反序列化失败：" + error.Message, error); }
            if (manifest == null)
                throw new InvalidDataException("安装清单为空或格式无效。");
            if (manifest.Files == null || manifest.Directories == null || manifest.Shortcuts == null)
                throw new InvalidDataException("安装清单字段缺失（旧格式或格式不明）。");
            return manifest;
        }

        internal static void ValidateManifest(InstallManifest manifest, string expectedInstallDir)
        {
            if (manifest == null) throw new InvalidDataException("安装清单为空。");
            if (!string.Equals(manifest.ProductName, ProductName, StringComparison.Ordinal))
                throw new InvalidDataException("安装清单产品标识不匹配：" + (manifest.ProductName ?? "<null>"));
            if (string.IsNullOrWhiteSpace(manifest.Version) || manifest.Version.Length > 128
                || !Regex.IsMatch(manifest.Version, "^[0-9]+\\.[0-9]+\\.[0-9]+(?:[+-][0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant))
                throw new InvalidDataException("安装清单版本无效：" + manifest.Version);
            string expected = NormalizeDirectoryPath(expectedInstallDir);
            if (string.IsNullOrWhiteSpace(manifest.InstallDirectory))
                throw new InvalidDataException("安装清单缺少安装根目录。");
            string manifestRoot = NormalizeDirectoryPath(manifest.InstallDirectory);
            if (!string.Equals(manifestRoot, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("安装清单安装根与当前目录不一致，已中止操作：" + manifestRoot);
            if (string.IsNullOrWhiteSpace(manifest.RegistryKeyName))
                throw new InvalidDataException("安装清单缺少卸载登记键名。");
            string canonicalRegistryKey = ValidateRegistryKeyName(manifest.RegistryKeyName);
            if (!string.Equals(manifest.RegistryKeyName, canonicalRegistryKey, StringComparison.Ordinal))
                throw new InvalidDataException("安装清单卸载登记键名包含空白或非规范字符：" + manifest.RegistryKeyName);
            DateTimeOffset installedAtParsed;
            if (string.IsNullOrWhiteSpace(manifest.InstalledAt)
                || !DateTimeOffset.TryParse(manifest.InstalledAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out installedAtParsed))
                throw new InvalidDataException("安装清单缺少安装时间或时间格式无效（旧格式或格式不明）：" + manifest.InstalledAt);
            if (manifest.Files == null || manifest.Directories == null || manifest.Shortcuts == null)
                throw new InvalidDataException("安装清单缺少 Files/Directories/Shortcuts 字段（旧格式或格式不明）。");
            if (manifest.Files.Count == 0)
                throw new InvalidDataException("安装清单文件列表为空。");

            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hasMainExe = false;
            foreach (string relative in manifest.Files)
            {
                if (string.IsNullOrWhiteSpace(relative))
                    throw new InvalidDataException("安装清单包含空文件条目。");
                string normalized = NormalizeRelativePathStrict(relative);
                string full = ResolveChildPath(expected, normalized);
                AssertNoSemanticPathAlias(expected, full, normalized, "安装清单文件项");
                int firstSlash = normalized.IndexOf('\\');
                string top = firstSlash < 0 ? normalized : normalized.Substring(0, firstSlash);
                if (string.Equals(top, UninstallRelativeDir, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装清单文件项占用保留卸载组件路径，已拒绝：" + relative);
                if (!seenFiles.Add(normalized))
                    throw new InvalidDataException("安装清单包含重复文件条目：" + relative);
                // 任何文件条目的父路径不能也是文件条目，避免目录/文件类型冲突清单。
                string parentRel = normalized;
                while (parentRel.IndexOf('\\') >= 0)
                {
                    parentRel = parentRel.Substring(0, parentRel.LastIndexOf('\\'));
                    if (seenFiles.Contains(parentRel))
                        throw new InvalidDataException("安装清单文件条目与父文件冲突：" + relative);
                }
                if (string.Equals(normalized, MainExeName, StringComparison.OrdinalIgnoreCase))
                    hasMainExe = true;
            }
            if (!hasMainExe)
                throw new InvalidDataException("安装清单缺少产品主程序条目，无法确认所有权。");
            foreach (string file in seenFiles)
            {
                string parentRel = file;
                while (parentRel.IndexOf('\\') >= 0)
                {
                    parentRel = parentRel.Substring(0, parentRel.LastIndexOf('\\'));
                    if (seenFiles.Contains(parentRel))
                        throw new InvalidDataException("安装清单文件条目与父文件冲突：" + file);
                }
            }

            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string relative in manifest.Directories)
            {
                if (string.IsNullOrWhiteSpace(relative))
                    throw new InvalidDataException("安装清单包含空目录条目。");
                string normalized = NormalizeRelativePathStrict(relative);
                string full = ResolveChildPath(expected, normalized);
                AssertNoSemanticPathAlias(expected, full, normalized, "安装清单目录项");
                if (!seenDirs.Add(normalized))
                    throw new InvalidDataException("安装清单包含重复目录条目：" + relative);
                if (seenFiles.Contains(normalized))
                    throw new InvalidDataException("安装清单目录条目与文件条目冲突：" + relative);
            }
            foreach (string dir in seenDirs)
            {
                if (seenFiles.Contains(dir))
                    throw new InvalidDataException("安装清单目录与文件条目冲突：" + dir);
                string current = dir;
                while (current.IndexOf('\\') >= 0)
                {
                    current = current.Substring(0, current.LastIndexOf('\\'));
                    if (seenFiles.Contains(current))
                        throw new InvalidDataException("安装清单目录条目位于文件条目之下：" + dir);
                }
            }

            var seenShortcuts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string shortcut in manifest.Shortcuts)
            {
                if (string.IsNullOrWhiteSpace(shortcut))
                    throw new InvalidDataException("安装清单包含空快捷方式条目。");
                string full = NormalizeAbsolutePathStrict(shortcut, "快捷方式");
                if (!full.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装清单快捷方式不是 .lnk 文件：" + shortcut);
                if (!seenShortcuts.Add(full))
                    throw new InvalidDataException("安装清单包含重复快捷方式条目：" + shortcut);
                string parentDir = Path.GetDirectoryName(full) ?? string.Empty;
                if (string.IsNullOrEmpty(parentDir) || (!Directory.Exists(parentDir) && PathEntryExistsNoFollow(parentDir)))
                    throw new InvalidDataException("安装清单快捷方式父路径无效：" + shortcut);
                string ignoredProtectedRelative = string.Empty;
                if (PathEntryExistsNoFollow(full))
                {
                    if (!IsRegularFileNoFollow(full))
                        throw new InvalidDataException("安装清单快捷方式既存项不是常规文件：" + shortcut);
                    string target = TryReadShortcutTarget(full);
                    if (string.IsNullOrWhiteSpace(target))
                        throw new InvalidDataException("安装清单快捷方式无法读取目标：" + shortcut);
                    string targetFull;
                    try { targetFull = NormalizeAbsolutePathStrict(target, "快捷方式目标"); }
                    catch (Exception error) { throw new InvalidDataException("安装清单快捷方式目标无效：" + shortcut + " -> " + target + " (" + error.Message + ")", error); }
                    string rootPrefix = expected + Path.DirectorySeparatorChar;
                    if (!targetFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("安装清单快捷方式目标越界，不属于本安装根：" + shortcut + " -> " + target);
                    AssertNoSemanticPathAlias(expected, targetFull, targetFull.Substring(rootPrefix.Length), "快捷方式目标");
                    if (!IsRegularFileNoFollow(targetFull) || IsProtectedUserFullPath(expected, targetFull, out ignoredProtectedRelative))
                        throw new InvalidDataException("安装清单快捷方式目标不存在、是链接或指向用户数据区：" + shortcut + " -> " + target);
                }
            }
        }

        internal static void WriteManifestAtomic(string path, InstallManifest manifest)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("清单路径为空。");
            if (manifest == null) throw new ArgumentNullException("manifest");
            string fullPath = Path.GetFullPath(path);
            string dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                throw new DirectoryNotFoundException("清单目录不存在：" + dir);
            AssertNoReparsePointInChain(dir);
            ValidateDirectoryChain(dir);
            if (PathEntryExistsNoFollow(fullPath))
            {
                uint existingAttrs = GetAttributesNoFollow(fullPath);
                if ((existingAttrs & FileAttributeReparsePoint) != 0)
                    throw new InvalidOperationException("清单目标包含符号链接或目录联接，已拒绝写入：" + fullPath);
                if ((existingAttrs & FileAttributeDirectory) != 0)
                    throw new IOException("清单目标被目录占用：" + fullPath);
            }
            AssertNoReparsePointInChain(fullPath);
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            string json = serializer.Serialize(manifest);
            byte[] bytes = new UTF8Encoding(false).GetBytes(json);
            string temp = Path.Combine(dir, "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            if (PathEntryExistsNoFollow(temp))
                throw new IOException("清单临时路径已存在，拒绝覆盖：" + temp);
            bool created = false;
            try
            {
                AssertNoReparsePointInChain(temp);
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                AssertNoReparsePointInChain(fullPath);
                if (PathEntryExistsNoFollow(fullPath))
                {
                    uint attrs = GetAttributesNoFollow(fullPath);
                    if ((attrs & FileAttributeReparsePoint) != 0 || (attrs & FileAttributeDirectory) != 0)
                        throw new InvalidOperationException("清单目标在写入前变成链接或目录：" + fullPath);
                    File.Replace(temp, fullPath, null, true);
                    created = false;
                }
                else
                {
                    File.Move(temp, fullPath);
                    created = false;
                }
            }
            finally
            {
                if (created && PathEntryExistsNoFollow(temp) && IsRegularFileNoFollow(temp))
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }

        internal static void CreateShortcut(string linkPath, string targetPath, string workingDir, string iconPath, string description)
        {
            AssertNoReparsePointInChain(linkPath);
            string parent = Path.GetDirectoryName(linkPath);
            if (string.IsNullOrEmpty(parent)) throw new IOException("快捷方式父目录为空。");
            ValidateDirectoryChain(parent);
            if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("快捷方式父目录不存在：" + parent);
            if (PathEntryExistsNoFollow(linkPath))
                throw new IOException("快捷方式路径已存在，拒绝覆盖：" + linkPath);
            Type shellType = Type.GetTypeFromProgID("WScript.Shell", true);
            object shell = Activator.CreateInstance(shellType);
            object shortcut = null;
            try
            {
                shortcut = ((dynamic)shell).CreateShortcut(linkPath);
                ((dynamic)shortcut).TargetPath = targetPath;
                ((dynamic)shortcut).WorkingDirectory = workingDir;
                if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
                    ((dynamic)shortcut).IconLocation = iconPath + ",0";
                ((dynamic)shortcut).Description = description;
                ((dynamic)shortcut).Save();
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }

        internal static string TryReadShortcutTarget(string linkPath)
        {
            if (!File.Exists(linkPath)) return null;
            Type shellType = Type.GetTypeFromProgID("WScript.Shell", false);
            if (shellType == null) return null;
            object shell = Activator.CreateInstance(shellType);
            object shortcut = null;
            try
            {
                shortcut = ((dynamic)shell).CreateShortcut(linkPath);
                return ((dynamic)shortcut).TargetPath as string;
            }
            catch { return null; }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }

        internal static void RegisterUninstallEntry(InstallManifest manifest, long totalBytes)
        {
            string keyPath = UninstallRegistryParent + "\\" + ValidateRegistryKeyName(manifest.RegistryKeyName);
            string uninstallExe = Path.Combine(manifest.InstallDirectory, UninstallRelativeDir, UninstallExeName);
            string iconPath = Path.Combine(manifest.InstallDirectory, IconRelativePath);
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath, true))
            {
                if (key == null) throw new InvalidOperationException("无法写入当前用户卸载登记项。");
                key.SetValue("DisplayName", ProductName, RegistryValueKind.String);
                key.SetValue("DisplayVersion", manifest.Version, RegistryValueKind.String);
                key.SetValue("Publisher", ProductName, RegistryValueKind.String);
                key.SetValue("InstallLocation", manifest.InstallDirectory, RegistryValueKind.String);
                key.SetValue("DisplayIcon", iconPath, RegistryValueKind.String);
                key.SetValue("UninstallString", "\"" + uninstallExe + "\"", RegistryValueKind.String);
                key.SetValue("QuietUninstallString", "\"" + uninstallExe + "\" --silent", RegistryValueKind.String);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                int estimatedKb = (int)Math.Min(int.MaxValue, Math.Max(1L, (totalBytes + 1023L) / 1024L));
                key.SetValue("EstimatedSize", estimatedKb, RegistryValueKind.DWord);
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
            }
        }

        internal static void VerifyUninstallEntryRegistered(InstallManifest manifest)
        {
            if (manifest == null) throw new ArgumentNullException("manifest");
            string keyPath = UninstallRegistryParent + "\\" + ValidateRegistryKeyName(manifest.RegistryKeyName);
            string uninstallExe = Path.Combine(manifest.InstallDirectory, UninstallRelativeDir, UninstallExeName);
            string iconPath = Path.Combine(manifest.InstallDirectory, IconRelativePath);
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, false))
            {
                if (key == null) throw new InvalidOperationException("卸载登记项缺失：" + keyPath);
                Func<string, string, bool> match = delegate(string name, string expected)
                {
                    object value = key.GetValue(name);
                    return value is string && string.Equals((string)value, expected, StringComparison.Ordinal);
                };
                if (!match("DisplayName", ProductName)) throw new InvalidOperationException("卸载登记 DisplayName 核验失败。");
                if (!match("DisplayVersion", manifest.Version)) throw new InvalidOperationException("卸载登记 DisplayVersion 核验失败。");
                if (!match("Publisher", ProductName)) throw new InvalidOperationException("卸载登记 Publisher 核验失败。");
                if (!match("InstallLocation", manifest.InstallDirectory)) throw new InvalidOperationException("卸载登记 InstallLocation 核验失败。");
                if (!match("DisplayIcon", iconPath)) throw new InvalidOperationException("卸载登记 DisplayIcon 核验失败。");
                if (!match("UninstallString", "\"" + uninstallExe + "\"")) throw new InvalidOperationException("卸载登记 UninstallString 核验失败。");
                if (!match("QuietUninstallString", "\"" + uninstallExe + "\" --silent")) throw new InvalidOperationException("卸载登记 QuietUninstallString 核验失败。");
                object noModify = key.GetValue("NoModify");
                object noRepair = key.GetValue("NoRepair");
                object estimated = key.GetValue("EstimatedSize");
                if (!(noModify is int) || (int)noModify != 1) throw new InvalidOperationException("卸载登记 NoModify 核验失败。");
                if (!(noRepair is int) || (int)noRepair != 1) throw new InvalidOperationException("卸载登记 NoRepair 核验失败。");
                if (!(estimated is int) || (int)estimated <= 0) throw new InvalidOperationException("卸载登记 EstimatedSize 核验失败。");
                object installDate = key.GetValue("InstallDate");
                if (!(installDate is string) || string.IsNullOrWhiteSpace((string)installDate))
                    throw new InvalidOperationException("卸载登记 InstallDate 核验失败。");
            }
        }

        internal static void RemoveUninstallEntryIfOwned(string registryKeyName, string installDir)
        {
            string keyPath = UninstallRegistryParent + "\\" + ValidateRegistryKeyName(registryKeyName);
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, false))
            {
                if (key == null) return;
                string displayName = key.GetValue("DisplayName") as string;
                if (!string.Equals(displayName, ProductName, StringComparison.Ordinal)) return;
                string registered = key.GetValue("InstallLocation") as string;
                if (string.IsNullOrWhiteSpace(registered)) return;
                string regNorm = Path.GetFullPath(registered).TrimEnd(Path.DirectorySeparatorChar);
                string instNorm = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar);
                if (!string.Equals(regNorm, instNorm, StringComparison.OrdinalIgnoreCase)) return;
            }
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }

        internal sealed class RegistryValueSnapshot
        {
            public string Name;
            public object Value;
            public RegistryValueKind Kind;
        }

        internal sealed class RegistryEntrySnapshot
        {
            public string KeyPath;
            public bool Existed;
            public List<RegistryValueSnapshot> Values = new List<RegistryValueSnapshot>();
        }

        internal static RegistryEntrySnapshot CaptureUninstallEntry(string registryKeyName)
        {
            string keyPath = UninstallRegistryParent + "\\" + ValidateRegistryKeyName(registryKeyName);
            var snapshot = new RegistryEntrySnapshot { KeyPath = keyPath };
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(keyPath, false))
            {
                if (key == null) return snapshot;
                snapshot.Existed = true;
                foreach (string name in key.GetValueNames())
                {
                    var item = new RegistryValueSnapshot { Name = name, Value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) };
                    try { item.Kind = key.GetValueKind(name); } catch { item.Kind = RegistryValueKind.String; }
                    snapshot.Values.Add(item);
                }
            }
            return snapshot;
        }

        internal static void RestoreUninstallEntry(RegistryEntrySnapshot snapshot)
        {
            if (snapshot == null) return;
            if (!snapshot.Existed)
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(snapshot.KeyPath, false); } catch { }
                return;
            }
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(snapshot.KeyPath, true))
            {
                if (key == null) throw new InvalidOperationException("无法恢复卸载登记键。");
                var expectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (RegistryValueSnapshot item in snapshot.Values)
                {
                    expectedNames.Add(item.Name);
                    key.SetValue(item.Name, item.Value ?? string.Empty, item.Kind);
                }
                foreach (string existingName in key.GetValueNames())
                {
                    if (!expectedNames.Contains(existingName)) key.DeleteValue(existingName, false);
                }
            }
        }

        internal static bool VerifyUninstallEntryMatches(RegistryEntrySnapshot snapshot)
        {
            if (snapshot == null) return false;
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(snapshot.KeyPath, false))
            {
                if (!snapshot.Existed) return key == null;
                if (key == null) return false;
                var names = new HashSet<string>(key.GetValueNames(), StringComparer.OrdinalIgnoreCase);
                if (names.Count != snapshot.Values.Count) return false;
                foreach (RegistryValueSnapshot item in snapshot.Values)
                {
                    if (!names.Contains(item.Name)) return false;
                    object actual = key.GetValue(item.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (!object.Equals(actual, item.Value)) return false;
                    try { if (key.GetValueKind(item.Name) != item.Kind) return false; } catch { return false; }
                }
            }
            return true;
        }

        internal static void WriteLog(string logPath, string message)
        {
            if (string.IsNullOrWhiteSpace(logPath)) return;
            try
            {
                AssertNoReparsePointInChain(logPath);
                string dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    AssertNoReparsePointInChain(dir);
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                }
                if (PathEntryExistsNoFollow(logPath) && !IsRegularFileNoFollow(logPath)) return;
                string line = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("o") + " " + message + Environment.NewLine;
                File.AppendAllText(logPath, line, new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
