#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Resolve;

/// <summary>
/// 短生命周期剪映解密子进程客户端：
/// 1) 主进程永不 LoadLibrary videoeditor.dll / cccreator.dll（省下 ~403.7 MB 模块映射与原生堆泄漏）；
/// 2) 批量扫描期间通过 <see cref="BeginBatch"/> 复用同一子进程高速解密，批次结束立刻发退出指令并等待进程退出，由 OS 一次性回收全部原生内存与线程；
/// 3) 批次外的零散单次解密在极短空闲超时后自动退出，不常驻后台。
/// </summary>
internal static class JianyingDecryptClient
{
    private const string WorkerExeName = "MediaTools.DecryptWorker.exe";
    private const int MaxRequestsPerWorker = 200;

    private static readonly object Gate = new();
    private static Process? _workerProcess;
    private static NamedPipeServerStream? _pipe;
    private static int _batchDepth;
    private static int _workerRequests;
    private static long _lastActivityTick;
    private static int _totalSpawns;
    private static Timer? _idleTimer;

    /// <summary>非批次单次解密的空闲自动退出时间（默认 2 秒，自测可改小加速验证）。</summary>
    internal static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>单次 Worker 请求从写入到完整响应的硬超时；超时即杀进程、清管道并允许下一次重建。</summary>
    internal static TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>测试/诊断：累计拉起解密子进程次数。</summary>
    internal static int TotalSpawns => Volatile.Read(ref _totalSpawns);

    /// <summary>测试/诊断：当前是否存在活跃解密子进程（0 表示无）。</summary>
    internal static int ActiveWorkerProcessId
    {
        get
        {
            lock (Gate)
            {
                if (_workerProcess is null) return 0;
                try { return _workerProcess.HasExited ? 0 : _workerProcess.Id; }
                catch (InvalidOperationException) { return 0; }
            }
        }
    }

    /// <summary>进入批量解密作用域：期间按需只启动一次子进程，最外层作用域退出时立刻关闭子进程释放内存。</summary>
    internal static IDisposable BeginBatch()
    {
        lock (Gate)
        {
            _batchDepth++;
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        return new BatchScope();
    }

    /// <summary>立即关闭当前解密子进程（应用退出或自测清理用）。</summary>
    internal static void ShutdownWorker()
    {
        lock (Gate)
        {
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            CloseWorkerLocked(graceful: true);
        }
    }

    internal static JianyingDecryptAttempt InvokeDecryptDetailed(string directory, byte[] payload, Func<bool>? isCancelled)
    {
        while (!Monitor.TryEnter(Gate, 100))
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
        try
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);

            // 单子进程处理过多密文后主动轮换，防止剪映 C++ std::string 堆在超大库冷扫期间在子进程内持续膨胀。
            if (_workerProcess is not null && _workerRequests >= MaxRequestsPerWorker)
                CloseWorkerLocked(graceful: true);

            EnsureWorkerLocked(isCancelled);
            NamedPipeServerStream pipe = _pipe ?? throw new IOException("剪映解密子进程通信管道未就绪。");

            using var cancelWatch = StartCancelWatcher(pipe, isCancelled, out Func<bool> wasCancelled);
            bool timedOut = false;
            try
            {
                Task<(byte Status, string Detail, byte[] Plaintext)> responseTask = Task.Run(() =>
                {
                    JianyingDecryptProtocol.WriteDecryptRequest(pipe, directory, payload);
                    return JianyingDecryptProtocol.ReadResponse(pipe);
                });
                var deadline = Stopwatch.StartNew();
                while (!responseTask.IsCompleted)
                {
                    if (wasCancelled() || isCancelled?.Invoke() == true)
                    {
                        ObserveQuietly(responseTask);
                        throw new OperationCanceledException();
                    }
                    if (deadline.Elapsed >= RequestTimeout)
                    {
                        timedOut = true;
                        ObserveQuietly(responseTask);
                        throw new IOException($"剪映解密子进程请求超时（{RequestTimeout.TotalSeconds:0.#} 秒），已终止并释放通信。");
                    }
                    ((IAsyncResult)responseTask).AsyncWaitHandle.WaitOne(50);
                }
                var (status, detail, plaintext) = responseTask.GetAwaiter().GetResult();
                _workerRequests++;
                _lastActivityTick = Stopwatch.GetTimestamp();
                if (wasCancelled()) throw new OperationCanceledException();
                if (status == JianyingDecryptProtocol.StatusException)
                    throw new InvalidOperationException(detail.Length > 0 ? detail : "剪映解密子进程返回未知异常");
                return new JianyingDecryptAttempt(status == JianyingDecryptProtocol.StatusOk, plaintext, detail);
            }
            catch (OperationCanceledException)
            {
                CloseWorkerLocked(graceful: false);
                throw;
            }
            catch (IOException) when (timedOut)
            {
                CloseWorkerLocked(graceful: false);
                throw;
            }
            catch (Exception error) when (error is IOException or EndOfStreamException or ObjectDisposedException)
            {
                bool cancelled = wasCancelled() || isCancelled?.Invoke() == true;
                CloseWorkerLocked(graceful: false);
                if (cancelled) throw new OperationCanceledException();
                throw new IOException("剪映解密子进程通信中断：" + error.Message, error);
            }
            finally
            {
                ScheduleIdleShutdownLocked();
            }
        }
        finally
        {
            Monitor.Exit(Gate);
        }
    }

    private static void ObserveQuietly(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }
        _ = task.ContinueWith(static completed => { _ = completed.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static IDisposable? StartCancelWatcher(NamedPipeServerStream pipe, Func<bool>? isCancelled, out Func<bool> wasCancelled)
    {
        int cancelledFlag = 0;
        wasCancelled = () => Volatile.Read(ref cancelledFlag) != 0;
        if (isCancelled is null) return null;
        var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    if (isCancelled())
                    {
                        Interlocked.Exchange(ref cancelledFlag, 1);
                        try { pipe.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
                        return;
                    }
                    await Task.Delay(50, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        });
        return new CallbackDisposable(() =>
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        });
    }

    private static void EnsureWorkerLocked(Func<bool>? isCancelled)
    {
        if (_workerProcess is not null && _pipe is { IsConnected: true })
        {
            try
            {
                if (!_workerProcess.HasExited) return;
            }
            catch (InvalidOperationException) { }
        }

        CloseWorkerLocked(graceful: false);

        string workerPath = LocateWorkerExecutable();
        string pipeName = "MediaTools.DecryptWorker." + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize: 1024 * 1024,
            outBufferSize: 1024 * 1024);

        Process? process = null;
        try
        {
            var start = new ProcessStartInfo(workerPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(workerPath) ?? AppContext.BaseDirectory
            };
            start.ArgumentList.Add("--pipe");
            start.ArgumentList.Add(pipeName);
            start.ArgumentList.Add("--parent-pid");
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

            process = Process.Start(start) ?? throw new IOException("无法启动剪映解密子进程：" + workerPath);
            // 必须持续排空 stdout/stderr：剪映 videoeditor.dll 会往标准输出打印 mobilecv2/bytenn 日志，
            // 不排空会导致子进程在 4KB 管道缓冲满后永久阻塞。
            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task connectTask = server.WaitForConnectionAsync(connectCts.Token);
            while (!connectTask.IsCompleted)
            {
                if (isCancelled?.Invoke() == true)
                {
                    connectCts.Cancel();
                    throw new OperationCanceledException();
                }
                if (process.HasExited)
                    throw new IOException($"剪映解密子进程启动后提前退出（退出码 {process.ExitCode}）。");
                connectTask.Wait(50);
            }
            connectTask.GetAwaiter().GetResult();

            _workerProcess = process;
            _pipe = server;
            _workerRequests = 0;
            _lastActivityTick = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _totalSpawns);
        }
        catch
        {
            try { server.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                process.Dispose();
            }
            throw;
        }
    }

    private static void ScheduleIdleShutdownLocked()
    {
        if (_batchDepth > 0 || _workerProcess is null) return;
        TimeSpan timeout = IdleTimeout;
        if (timeout <= TimeSpan.Zero)
        {
            CloseWorkerLocked(graceful: true);
            return;
        }
        _idleTimer ??= new Timer(OnIdleTimerTick, null, Timeout.Infinite, Timeout.Infinite);
        _idleTimer.Change(timeout, Timeout.InfiniteTimeSpan);
    }

    private static void OnIdleTimerTick(object? state)
    {
        lock (Gate)
        {
            if (_batchDepth > 0 || _workerProcess is null) return;
            if (Stopwatch.GetElapsedTime(_lastActivityTick) < IdleTimeout) return;
            CloseWorkerLocked(graceful: true);
        }
    }

    private static void CloseWorkerLocked(bool graceful)
    {
        NamedPipeServerStream? pipe = _pipe;
        Process? process = _workerProcess;
        _pipe = null;
        _workerProcess = null;
        _workerRequests = 0;

        if (pipe is not null)
        {
            if (graceful && pipe.IsConnected)
            {
                try { JianyingDecryptProtocol.WriteQuitRequest(pipe); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
            try { pipe.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    if (!graceful || !process.WaitForExit(1500))
                    {
                        try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                        process.WaitForExit(2000);
                    }
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            finally
            {
                process.Dispose();
            }
        }
    }

    internal static string LocateWorkerExecutable()
    {
        string baseDir = AppContext.BaseDirectory;
        string? asmDir = Path.GetDirectoryName(typeof(JianyingDecryptClient).Assembly.Location);
        string[] candidates =
        {
            Path.Combine(baseDir, WorkerExeName),
            Path.Combine(baseDir, "decrypt-worker", WorkerExeName),
            asmDir is not null ? Path.Combine(asmDir, WorkerExeName) : string.Empty,
            asmDir is not null ? Path.Combine(asmDir, "decrypt-worker", WorkerExeName) : string.Empty
        };
        foreach (string candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        throw new FileNotFoundException(
            $"缺少剪映解密独立子进程（{WorkerExeName}），无法安全隔离解密。请重新安装或完整构建 MediaTools。",
            Path.Combine(baseDir, WorkerExeName));
    }

    private sealed class BatchScope : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Gate)
            {
                if (_batchDepth > 0) _batchDepth--;
                if (_batchDepth == 0)
                {
                    _idleTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    CloseWorkerLocked(graceful: true);
                }
            }
        }
    }

    private sealed class CallbackDisposable : IDisposable
    {
        private Action? _onDispose;
        internal CallbackDisposable(Action onDispose) => _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
