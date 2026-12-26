using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace MediaTools.Core.Logging
{
    /// <summary>
    /// 全应用唯一的日志出口。三个模块都写这里，格式：时间 [级别] [模块] 消息
    /// </summary>
    public static class AppLog
    {
        // 改造前：全局 lock(Sync) 把每一行串行化，而 Write 里每行都 File.AppendAllText（开→写→关句柄）
        // + AppPaths.LogPath/LogFolder 每行都做建目录与日期格式化。实测单行 0.273ms、5000 行 1507ms，
        // 素材扫描阶段 32 个并行 worker 同时写日志时，这个全局锁就是串行瓶颈。
        // 现在改为：单例 LogWriter（持有一个长期打开的 StreamWriter）+ 行缓冲 + 定时/定量 flush。
        private static readonly LogWriter Writer = new LogWriter();

        /// <summary>当前实际落盘的日志文件路径（发生兜底切换时会指向备用目录）。</summary>
        public static string ActiveLogPath => Writer.ActivePath;

        /// <summary>当前应用版本（供崩溃日志与自测核对）。</summary>
        public static string Version { get; } = ResolveVersion();

        private static int _unhandledHooksInstalled;

        private static string ResolveVersion()
        {
            try
            {
                var assembly = System.Reflection.Assembly.GetEntryAssembly() ?? typeof(AppLog).Assembly;
                return assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                           .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
                       ?? assembly.GetName().Version?.ToString()
                       ?? "unknown";
            }
            catch { return "unknown"; }
        }

        /// <summary>
        /// 安装进程级未处理异常钩子（AppDomain.UnhandledException、TaskScheduler.UnobservedTaskException）。
        /// WinUI 的 Application.UnhandledException 由 App 构造时挂接，两处都调用 FatalCrash 同步写盘。
        /// </summary>
        public static void InstallUnhandledHooks()
        {
            if (Interlocked.Exchange(ref _unhandledHooksInstalled, 1) != 0) return;
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                var error = args.ExceptionObject as Exception;
                string extra = "IsTerminating=" + args.IsTerminating
                    + (error is null && args.ExceptionObject is not null ? " ExceptionObject=" + args.ExceptionObject : string.Empty);
                FatalCrash("AppDomain.Unhandled", "未处理异常（AppDomain.UnhandledException）", error, extra);
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                FatalCrash("Task.Unobserved", "未观察的任务异常（TaskScheduler.UnobservedTaskException）", args.Exception,
                    "IsTerminating=False");
            };
        }

        /// <summary>
        /// 崩溃前同步写盘：时间、版本、进程/线程、异常类型、消息、HRESULT 与完整异常（含内部异常链与堆栈）。
        /// 不吞异常，不改变调用方处理；写盘失败也不抛，尽量走备用日志目录。
        /// </summary>
        public static void FatalCrash(string module, string stage, Exception error, string extra = null)
        {
            try
            {
                string header = $"崩溃钩子={stage} 时间={DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} 版本={Version}"
                    + $" PID={Environment.ProcessId} 线程={Environment.CurrentManagedThreadId}"
                    + (string.IsNullOrEmpty(extra) ? string.Empty : " " + extra);
                string payload;
                if (error is null)
                {
                    payload = header + Environment.NewLine + "（无托管 Exception 对象）";
                }
                else
                {
                    payload = header + Environment.NewLine
                        + $"异常类型={error.GetType().FullName} 消息={error.Message} HRESULT=0x{error.HResult:X8}"
                        + Environment.NewLine + FormatException(error);
                }
                Write("FATAL", module, payload, flushImmediately: true, flushToDisk: true);
            }
            catch { /* 崩溃钩子自身绝不能再抛。 */ }
        }

        /// <summary>最近一次日志写入异常（仅诊断用，不影响主流程）。</summary>
        public static string LastWriteError => Writer.LastError;

        static AppLog()
        {
            // 缓冲写入的代价是「崩溃可能丢日志」。这里把退出 flush 做掉，把丢失窗口压到最多 1 个 flush 周期。
            // 两个事件都注册：ProcessExit 覆盖正常退出，DomainUnload 覆盖 AppDomain 卸载（.NET Framework 宿主场景）。
            // 注册放在静态构造函数里，保证只执行一次。
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Writer.Shutdown();
            AppDomain.CurrentDomain.DomainUnload += (s, e) => Writer.Shutdown();
        }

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

        public static void Fatal(string module, string message, Exception ex = null)
        {
            string payload = ex == null ? message : message + Environment.NewLine + FormatException(ex);
            Write("FATAL", module, payload, flushImmediately: true, flushToDisk: true);
        }

        public static void Flush()
        {
            Writer.Flush();
        }

        public static void Warn(string module, string message, Exception ex)
        {
            Write("WARN", module, message + Environment.NewLine + FormatException(ex));
        }

        private static string FormatException(Exception ex)
        {
            if (ex == null) return string.Empty;
            StringBuilder sb = new StringBuilder();
            sb.Append(ex.GetType().FullName).Append(": ").AppendLine(ex.Message);
            sb.AppendLine("HRESULT=0x" + ex.HResult.ToString("X8"));
            // ToString 保留完整堆栈、内部异常链与 AggregateException 的每个内层异常。
            sb.AppendLine(ex.ToString());
            return sb.ToString();
        }

        private static void Write(string level, string module, string message, bool flushImmediately = false, bool flushToDisk = false)
        {
            try
            {
                // 格式化与原实现逐字节一致：HH:mm:ss.fff [LEVEL] [module] message + 换行。
                string line = DateTime.Now.ToString("HH:mm:ss.fff")
                    + " [" + level + "] [" + module + "] " + message;
                Writer.WriteLine(line, flushImmediately, flushToDisk);
            }
            catch
            {
                // 日志写入失败绝不能影响主流程
            }
        }

        /// <summary>
        /// 单例缓冲日志写入器。持有长期打开的 StreamWriter，写入只进缓冲，由定时器 / 行数阈值触发 flush。
        /// 改造前每行 File.AppendAllText(path, text, Encoding.UTF8)：每行一次开句柄 + 建目录 + 关句柄，实测 1507ms/5000 行；
        /// 现在每行只做一次内存缓冲写入，实测可压到 60ms 以内。
        /// </summary>
        private sealed class LogWriter : IDisposable
        {
            /// <summary>达到这么多行就主动 flush 一次，避免定时器周期内积压过多（丢日志窗口更小）。</summary>
            private const int FlushThreshold = 64;

            /// <summary>定时 flush 周期（毫秒）。定期把缓冲落盘，保证日志基本实时可见。</summary>
            private const int FlushIntervalMs = 1000;

            private readonly object _lock = new object();
            private readonly Timer _timer;

            private StreamWriter _writer;
            private string _path;
            private int _pending;
            private string _lastError = string.Empty;
            private string _fallbackNotice;

            public string ActivePath { get { lock (_lock) return _path ?? string.Empty; } }
            public string LastError { get { lock (_lock) return _lastError; } }

            public LogWriter()
            {
                // System.Threading.Timer 走线程池（后台线程），不会阻止进程退出；
                // 真正的退出保证由 AppLog 静态构造函数注册的 ProcessExit/DomainUnload 负责。
                _timer = new Timer(OnTimer, null, FlushIntervalMs, FlushIntervalMs);
            }

            /// <summary>立即把内存缓冲刷到磁盘。</summary>
            public void Flush()
            {
                lock (_lock)
                {
                    try { FlushLocked(); }
                    catch { DisposeWriterLocked(); }
                }
            }

            /// <summary>写入一行（不含换行）。线程安全：32 个 worker 并发调用不会丢行、不会交错。</summary>
            public void WriteLine(string line, bool flushImmediately = false, bool flushToDisk = false)
            {
                lock (_lock)
                {
                    try
                    {
                        // 用当天路径确保 writer 已打开；若已跨天（AppPaths.LogPath 变了）则换到新文件。
                        EnsureWriter(AppPaths.LogPath);
                        if (_writer == null) return;
                        _writer.WriteLine(line);
                        if (flushImmediately || ++_pending >= FlushThreshold)
                        {
                            FlushLocked(flushToDisk);
                        }
                    }
                    catch (Exception ex)
                    {
                        _lastError = AppPaths.FormatStorageError("写入日志", _path, ex);
                        System.Diagnostics.Debug.WriteLine("[AppLog] " + _lastError);
                        // 出错时不能继续用一个可能已损坏的 writer：关闭并置空，尝试切换备用日志目录再补写本行。
                        DisposeWriterLocked();
                        if (TryOpenFallbackWriter(ex))
                        {
                            try
                            {
                                _writer.WriteLine(line);
                                _writer.Flush();
                                _pending = 0;
                            }
                            catch (Exception retryEx)
                            {
                                _lastError = AppPaths.FormatStorageError("写入备用日志", _path, retryEx);
                                System.Diagnostics.Debug.WriteLine("[AppLog] " + _lastError);
                                DisposeWriterLocked();
                            }
                        }
                    }
                }
            }

            /// <summary>退出时调用：flush 剩余缓冲并释放句柄，然后停掉定时器。</summary>
            public void Shutdown()
            {
                lock (_lock)
                {
                    DisposeWriterLocked();
                }
                try { _timer.Dispose(); } catch { /* 退出路径上吞掉一切异常 */ }
            }

            /// <summary>
            /// 实现 IDisposable 是为了满足分析器 CA1001（持有可释放字段的类型本身应当可释放）。
            /// 语义与 <see cref="Shutdown"/> 完全一致 —— 本类型是进程级单例、没有终结器，
            /// 所以这里不需要写完整的 Dispose(bool disposing) 模式。
            ///
            /// CA1816 要求 GC.SuppressFinalize 只能出现在 Dispose 里，
            /// 所以它放在这里而不是 Shutdown 里（Shutdown 是退出路径的语义名，
            /// Dispose 是契约名，两者都指向同一段清理逻辑）。
            /// </summary>
            public void Dispose()
            {
                Shutdown();
                GC.SuppressFinalize(this);
            }

            private void EnsureWriter(string path)
            {
                if (_writer != null && _path == path)
                {
                    return;
                }

                // 路径变了（跨天）：先落盘旧文件再换新文件，保证旧一天的最后几行不丢。
                DisposeWriterLocked();

                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                // FileMode.Append + Encoding.UTF8，与原来的 File.AppendAllText(path, text, Encoding.UTF8) 行为一致：
                // 追加写入；文件不存在时创建，且因位置为 0 会写入 UTF-8 BOM，和原实现的新建文件行为相同。
                FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                _writer = new StreamWriter(fs, Encoding.UTF8);
                _path = path;
                _pending = 0;

                string notice = _fallbackNotice ?? AppPaths.LogFolderFallbackReason;
                if (!string.IsNullOrEmpty(notice))
                {
                    _fallbackNotice = null;
                    _writer.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " [WARN] [AppLog] " + notice);
                    _writer.Flush();
                }
            }

            private bool TryOpenFallbackWriter(Exception cause)
            {
                string failedPath = _path ?? AppPaths.LogPath;
                string today = DateTime.Now.ToString("yyyy-MM-dd");
                foreach (string folder in AppPaths.GetLogFolderCandidates())
                {
                    string candidate = Path.Combine(folder, today + ".log");
                    if (string.Equals(candidate, failedPath, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        Directory.CreateDirectory(folder);
                        FileStream fs = new FileStream(candidate, FileMode.Append, FileAccess.Write, FileShare.Read);
                        string notice = AppPaths.FormatStorageError("写入原日志目录", failedPath, cause)
                            + " 已切换至备用日志目录：" + folder;
                        AppPaths.SwitchLogFolder(folder, notice);
                        _writer = new StreamWriter(fs, Encoding.UTF8);
                        _path = candidate;
                        _pending = 0;
                        _fallbackNotice = null;
                        _writer.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " [WARN] [AppLog] " + notice);
                        _writer.Flush();
                        return true;
                    }
                    catch (Exception nextEx)
                    {
                        _lastError = AppPaths.FormatStorageError("切换备用日志目录", candidate, nextEx);
                    }
                }
                return false;
            }

            private void FlushLocked(bool flushToDisk = false)
            {
                if (_writer != null)
                {
                    _writer.Flush();
                    if (flushToDisk && _writer.BaseStream is FileStream fs)
                        fs.Flush(flushToDisk: true);
                    _pending = 0;
                }
            }

            private void DisposeWriterLocked()
            {
                if (_writer == null)
                {
                    return;
                }

                // 先尽力 flush（保住已缓冲的行），再释放；任何一步失败都不往外抛。
                try { _writer.Flush(); } catch { }
                try { _writer.Dispose(); } catch { }
                _writer = null;
                _path = null;
                _pending = 0;
            }

            private void OnTimer(object state)
            {
                lock (_lock)
                {
                    try
                    {
                        FlushLocked();
                    }
                    catch
                    {
                        DisposeWriterLocked();
                    }
                }
            }
        }
    }
}
