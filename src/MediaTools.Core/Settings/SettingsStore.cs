using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using MediaTools.Core.Logging;

namespace MediaTools.Core.Settings
{
    /// <summary>
    /// 统一设置持久化。沿用老板键仓库里验证过的写入策略：
    /// 先写 tmp → 旧文件备份成 .bak → tmp 覆盖 → 删 tmp。
    /// 读取失败时隔离为 .corrupt 并回退默认值，绝不抛到 UI。
    /// </summary>
    public static class SettingsStore
    {
        private static readonly object Sync = new object();
        private const string ModuleName = "Settings";

        public static AppSettings Load()
        {
            lock (Sync)
            {
                string path = AppPaths.SettingsPath;
                if (!File.Exists(path)) return new AppSettings();
                try
                {
                    AppSettings settings = Read(path);
                    if (settings == null) return new AppSettings();
                    settings.EnsureDefaults();
                    return settings;
                }
                catch (Exception ex)
                {
                    AppLog.Error(ModuleName, "设置读取失败，已回退默认值。", ex);
                    TryIsolateCorrupt(path);
                    return new AppSettings();
                }
            }
        }

        public static void Save(AppSettings settings)
        {
            if (settings == null) return;
            lock (Sync)
            {
                string path = AppPaths.SettingsPath;
                string tmp = path + ".tmp";
                try
                {
                    Directory.CreateDirectory(AppPaths.AppFolder);
                    Write(tmp, settings);
                    if (File.Exists(path))
                    {
                        File.Copy(path, AppPaths.SettingsBackupPath, true);
                    }
                    File.Copy(tmp, path, true);
                    File.Delete(tmp);
                }
                catch (Exception ex)
                {
                    AppLog.Error(ModuleName, "设置写入失败。", ex);
                }
            }
        }

        private static AppSettings Read(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            using (MemoryStream ms = new MemoryStream(bytes))
            {
                // 跳过 UTF-8 BOM，DataContractJsonSerializer 不接受
                if (bytes.Length > 2 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                {
                    ms.Position = 3;
                }
                DataContractJsonSerializer serializer =
                    new DataContractJsonSerializer(typeof(AppSettings));
                return (AppSettings)serializer.ReadObject(ms);
            }
        }

        private static void Write(string path, AppSettings settings)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                DataContractJsonSerializer serializer =
                    new DataContractJsonSerializer(typeof(AppSettings));
                serializer.WriteObject(ms, settings);
                File.WriteAllBytes(path, ms.ToArray());
            }
        }

        private static void TryIsolateCorrupt(string path)
        {
            try
            {
                string target = Path.Combine(
                    AppPaths.AppFolder,
                    "settings.corrupt." + DateTime.Now.ToString("yyyyMMddHHmmss") + ".json");
                File.Copy(path, target, true);
                AppLog.Warn(ModuleName, "已隔离损坏的设置文件：" + target);
            }
            catch
            {
            }
        }

        public static string ToJson(object value)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                DataContractJsonSerializer serializer =
                    new DataContractJsonSerializer(value.GetType());
                serializer.WriteObject(ms, value);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static T FromJson<T>(string json) where T : class
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    DataContractJsonSerializer serializer =
                        new DataContractJsonSerializer(typeof(T));
                    return (T)serializer.ReadObject(ms);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error(ModuleName, "模块配置反序列化失败。", ex);
                return null;
            }
        }
    }
}
