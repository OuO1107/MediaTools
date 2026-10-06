using System;
using System.IO;

namespace MediaTools.Core
{
    /// <summary>
    /// 全局路径。合并后三个模块共用同一个配置目录，不再各自占用 %APPDATA% 子目录。
    /// </summary>
    public static class AppPaths
    {
        private static readonly object Sync = new object();
        private static string _appFolder;

        public const string AppName = "MediaTools";
        public const string DisplayName = "素材工作台";

        /// <summary>%APPDATA%\MediaTools</summary>
        public static string AppFolder
        {
            get
            {
                lock (Sync)
                {
                    if (string.IsNullOrEmpty(_appFolder))
                    {
                        _appFolder = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            AppName);
                        Directory.CreateDirectory(_appFolder);
                    }
                    return _appFolder;
                }
            }
        }

        public static string SettingsPath
        {
            get { return Path.Combine(AppFolder, "settings.json"); }
        }

        public static string SettingsBackupPath
        {
            get { return Path.Combine(AppFolder, "settings.json.bak"); }
        }

        public static string LogFolder
        {
            get
            {
                string path = Path.Combine(AppFolder, "logs");
                Directory.CreateDirectory(path);
                return path;
            }
        }

        public static string LogPath
        {
            get { return Path.Combine(LogFolder, DateTime.Now.ToString("yyyy-MM-dd") + ".log"); }
        }

        /// <summary>程序所在目录（Python 脚本与 ffprobe 的默认查找位置）。</summary>
        public static string BaseDirectory
        {
            get { return AppDomain.CurrentDomain.BaseDirectory; }
        }

        /// <summary>随程序一起分发的 Python 脚本目录：程序目录\scripts</summary>
        public static string ScriptsFolder
        {
            get { return Path.Combine(BaseDirectory, "scripts"); }
        }

        /// <summary>随程序一起分发的外部工具目录：程序目录\tools</summary>
        public static string ToolsFolder
        {
            get { return Path.Combine(BaseDirectory, "tools"); }
        }

        public static string FindScript(string fileName)
        {
            string bundled = Path.Combine(ScriptsFolder, fileName);
            if (File.Exists(bundled)) return bundled;

            // 开发态回退：源码树里的脚本
            string dev = Path.Combine(BaseDirectory, "..", "MediaTools.Modules", "Scripts", fileName);
            if (File.Exists(dev)) return Path.GetFullPath(dev);
            return null;
        }
    }
}
