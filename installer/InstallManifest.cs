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
            if (File.Exists(trimmedFull))
                throw new ArgumentException("安装路径已被文件占用，请选择文件夹。");
            AssertNoReparsePointInChain(trimmedFull);
            return trimmedFull;
        }

        internal static void AssertNoReparsePointInChain(string path)
        {
            string cursor = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(cursor))
            {
                if (Directory.Exists(cursor) || File.Exists(cursor))
                {
                    FileAttributes attrs = File.GetAttributes(cursor);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException("路径包含符号链接或目录联接，已拒绝操作：" + cursor);
                }
                string parent = Path.GetDirectoryName(cursor);
                if (string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase)) break;
                cursor = parent;
            }
        }

        internal static string ResolveChildPath(string rootDir, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new InvalidDataException("相对路径为空。");
            string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalized) || normalized.IndexOf(':') >= 0)
                throw new InvalidDataException("拒绝越界路径：" + relativePath);
            string baseDir = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(baseDir, normalized));
            if (!full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("拒绝越界路径：" + relativePath);
            return full;
        }

        internal static bool IsProtectedUserRelativePath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return false;
            string normalized = relativePath.Replace('/', '\\').TrimStart('\\');
            int slash = normalized.IndexOf('\\');
            string top = slash < 0 ? normalized : normalized.Substring(0, slash);
            foreach (string name in ProtectedTopDirs)
            {
                if (string.Equals(top, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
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
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path, Encoding.UTF8);
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            var manifest = serializer.Deserialize<InstallManifest>(json);
            if (manifest != null)
            {
                if (manifest.Files == null) manifest.Files = new List<string>();
                if (manifest.Directories == null) manifest.Directories = new List<string>();
                if (manifest.Shortcuts == null) manifest.Shortcuts = new List<string>();
                if (string.IsNullOrWhiteSpace(manifest.RegistryKeyName))
                    manifest.RegistryKeyName = DefaultRegistryKeyName;
            }
            return manifest;
        }

        internal static void WriteManifestAtomic(string path, InstallManifest manifest)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            string json = serializer.Serialize(manifest);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        internal static void CreateShortcut(string linkPath, string targetPath, string workingDir, string iconPath, string description)
        {
            string parent = Path.GetDirectoryName(linkPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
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
                string registered = key.GetValue("InstallLocation") as string;
                if (string.IsNullOrWhiteSpace(registered)) return;
                string regNorm = Path.GetFullPath(registered).TrimEnd(Path.DirectorySeparatorChar);
                string instNorm = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar);
                if (!string.Equals(regNorm, instNorm, StringComparison.OrdinalIgnoreCase)) return;
            }
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
        }

        internal static void WriteLog(string logPath, string message)
        {
            if (string.IsNullOrWhiteSpace(logPath)) return;
            try
            {
                string dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string line = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("o") + " " + message + Environment.NewLine;
                File.AppendAllText(logPath, line, new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
