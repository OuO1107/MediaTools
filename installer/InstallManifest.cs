using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace MediaTools.Installer
{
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
            ProductName = "MediaTools";
            Version = "";
            InstallDirectory = "";
            RegistryKeyName = InstallHelpers.DefaultRegistryKeyName;
            InstalledAt = "";
            Files = new List<string>();
            Directories = new List<string>();
            Shortcuts = new List<string>();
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
            string full = Path.GetFullPath(raw.Trim().Trim('"'));
            string root = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException("安装目录必须是完整的绝对路径。");
            string trimmedFull = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmedFull, trimmedRoot, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("安装目录不能是磁盘根目录。");
            string attrsPath = trimmedFull;
            uint attrs = GetFileAttributesW(attrsPath);
            if (attrs != InvalidFileAttributes && (attrs & FileAttributeDirectory) == 0 && (attrs & FileAttributeReparsePoint) == 0)
                throw new ArgumentException("安装路径已被文件占用，请选择文件夹。");
            AssertNoReparsePointInChain(trimmedFull);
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

        internal static string NormalizeRelativePathStrict(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new InvalidDataException("相对路径为空。");
            if (relativePath.IndexOf('\0') >= 0 || relativePath.IndexOf(':') >= 0 || Path.IsPathRooted(relativePath))
                throw new InvalidDataException("拒绝绝对路径、设备路径或路径别名：" + relativePath);
            string unified = relativePath.Replace('/', '\\');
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
                foreach (char ch in segment)
                {
                    if (ch < 32 || ch == '<' || ch == '>' || ch == '"' || ch == '|' || ch == '?' || ch == '*')
                        throw new InvalidDataException("相对路径包含非法字符：" + relativePath);
                }
                string baseName = segment;
                int dot = baseName.IndexOf('.');
                if (dot >= 0) baseName = baseName.Substring(0, dot);
                foreach (string reserved in ReservedDeviceNames)
                {
                    if (string.Equals(baseName, reserved, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("拒绝设备保留名路径：" + relativePath);
                }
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
            foreach (string name in ProtectedTopDirs)
            {
                if (string.Equals(top, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        internal static string NormalizeAbsolutePathStrict(string path, string label)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException(label + "路径为空。");
            foreach (char ch in path)
            {
                if (ch < 32) throw new InvalidDataException(label + "路径包含控制字符。");
            }
            if (!Path.IsPathRooted(path))
                throw new InvalidDataException(label + "必须为绝对路径：" + path);
            string root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root))
                throw new InvalidDataException(label + "缺少盘符或根：" + path);
            string remainder = path.Substring(root.Length).Replace('/', '\\');
            string[] segments = remainder.Split('\\');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (i == segments.Length - 1 && segment.Length == 0) continue;
                if (segment.Length == 0 || segment == "." || segment == "..")
                    throw new InvalidDataException(label + "包含空段或路径别名：" + path);
                if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
                    throw new InvalidDataException(label + "包含以点或空格结尾的别名：" + path);
            }
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            AssertNoReparsePointInChain(full);
            return full;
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
            string normalizedDir = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string targetExe = Path.Combine(normalizedDir, MainExeName);
            foreach (Process proc in Process.GetProcessesByName("MediaTools.WinUI"))
            {
                try
                {
                    string file = proc.MainModule != null ? proc.MainModule.FileName : null;
                    if (!string.IsNullOrEmpty(file)
                        && string.Equals(Path.GetFullPath(file), targetExe, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
                finally { proc.Dispose(); }
            }
            return false;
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
            InstallManifest manifest;
            try { manifest = serializer.Deserialize<InstallManifest>(json); }
            catch (Exception error) { throw new InvalidDataException("安装清单 JSON 格式无效：" + error.Message, error); }
            if (manifest == null)
                throw new InvalidDataException("安装清单为空或格式无效。");
            return manifest;
        }

        internal static void ValidateManifest(InstallManifest manifest, string expectedInstallDir)
        {
            if (manifest == null) throw new InvalidDataException("安装清单为空。");
            if (!string.Equals(manifest.ProductName, ProductName, StringComparison.Ordinal))
                throw new InvalidDataException("安装清单产品标识不匹配：" + (manifest.ProductName ?? "<null>"));
            if (string.IsNullOrWhiteSpace(manifest.Version) || manifest.Version.Length > 128)
                throw new InvalidDataException("安装清单版本无效。");
            foreach (char ch in manifest.Version)
                if (ch < 32) throw new InvalidDataException("安装清单版本包含控制字符。");
            string expected = NormalizeDirectoryPath(expectedInstallDir);
            if (string.IsNullOrWhiteSpace(manifest.InstallDirectory))
                throw new InvalidDataException("安装清单缺少安装根目录。");
            string manifestRoot = NormalizeDirectoryPath(manifest.InstallDirectory);
            if (!string.Equals(manifestRoot, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("安装清单安装根与当前目录不一致，已中止操作：" + manifestRoot);
            if (string.IsNullOrWhiteSpace(manifest.RegistryKeyName))
                throw new InvalidDataException("安装清单缺少卸载登记键名。");
            ValidateRegistryKeyName(manifest.RegistryKeyName);
            if (string.IsNullOrWhiteSpace(manifest.InstalledAt))
                throw new InvalidDataException("安装清单缺少安装时间（旧格式或格式不明）。");
            if (manifest.Files == null || manifest.Directories == null || manifest.Shortcuts == null)
                throw new InvalidDataException("安装清单缺少 Files/Directories/Shortcuts 字段（旧格式或格式不明）。");
            if (manifest.Files.Count == 0)
                throw new InvalidDataException("安装清单文件列表为空。");

            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hasMainExe = false;
            foreach (string relative in manifest.Files)
            {
                string normalized = NormalizeRelativePathStrict(relative);
                ResolveChildPath(expected, normalized);
                if (!seenFiles.Add(normalized))
                    throw new InvalidDataException("安装清单包含重复文件条目：" + relative);
                if (string.Equals(normalized, MainExeName, StringComparison.OrdinalIgnoreCase))
                    hasMainExe = true;
            }
            if (!hasMainExe)
                throw new InvalidDataException("安装清单缺少产品主程序条目，无法确认所有权。");

            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string relative in manifest.Directories)
            {
                string normalized = NormalizeRelativePathStrict(relative);
                ResolveChildPath(expected, normalized);
                if (!seenDirs.Add(normalized))
                    throw new InvalidDataException("安装清单包含重复目录条目：" + relative);
            }

            var seenShortcuts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string shortcut in manifest.Shortcuts)
            {
                string full = NormalizeAbsolutePathStrict(shortcut, "快捷方式");
                if (!full.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装清单快捷方式不是 .lnk 文件：" + shortcut);
                if (!seenShortcuts.Add(full))
                    throw new InvalidDataException("安装清单包含重复快捷方式条目：" + shortcut);
                if (!Directory.Exists(Path.GetDirectoryName(full) ?? string.Empty) && PathEntryExistsNoFollow(Path.GetDirectoryName(full) ?? string.Empty))
                    throw new InvalidDataException("安装清单快捷方式父路径无效：" + shortcut);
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
