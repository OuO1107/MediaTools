using System;
using System.IO;
using System.Text;

namespace MediaTools.Core.Logging
{
    /// <summary>
    /// 全应用唯一的日志出口。三个模块都写这里，格式：时间 [级别] [模块] 消息
    /// </summary>
    public static class AppLog
    {
        private static readonly object Sync = new object();

        public static void Info(string module, string message)
        {
            Write("INFO", module, message);
        }

        public static void Warn(string module, string message)
        {
            Write("WARN", module, message);
        }

        public static void Error(string module, string message)
        {
            Write("ERROR", module, message);
        }

        public static void Error(string module, string message, Exception ex)
        {
            Write("ERROR", module, message + Environment.NewLine + FormatException(ex));
        }

        public static void Warn(string module, string message, Exception ex)
        {
            Write("WARN", module, message + Environment.NewLine + FormatException(ex));
        }

        // 兼容从老板键仓库整搬过来的调用方式（AppLog.Error(message, ex)）
        public static void Error(string message, Exception ex)
        {
            Write("ERROR", "BossKey", message + Environment.NewLine + FormatException(ex));
        }

        public static void Warn(string message, Exception ex)
        {
            Write("WARN", "BossKey", message + Environment.NewLine + FormatException(ex));
        }

        // 兼容从老板键仓库整搬过来的调用方式（AppLog.Info / Warn / Error 单参数）
        public static void Info(string message)
        {
            Write("INFO", "BossKey", message);
        }

        public static void Warn(string message)
        {
            Write("WARN", "BossKey", message);
        }

        public static void Error(string message)
        {
            Write("ERROR", "BossKey", message);
        }

        private static string FormatException(Exception ex)
        {
            if (ex == null) return string.Empty;
            StringBuilder sb = new StringBuilder();
            sb.Append(ex.GetType().FullName).Append(": ").AppendLine(ex.Message);
            sb.AppendLine(ex.StackTrace);
            if (ex.InnerException != null)
            {
                sb.Append("--> ").Append(FormatException(ex.InnerException));
            }
            return sb.ToString();
        }

        private static void Write(string level, string module, string message)
        {
            try
            {
                string line = DateTime.Now.ToString("HH:mm:ss.fff")
                    + " [" + level + "] [" + module + "] " + message;
                lock (Sync)
                {
                    File.AppendAllText(AppPaths.LogPath, line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
                // 日志写入失败绝不能影响主流程
            }
        }
    }
}
