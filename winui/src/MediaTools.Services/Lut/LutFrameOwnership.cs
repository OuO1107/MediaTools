#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Lut;

/// <summary>
/// 一次帧缓冲租约：初始持有 1 个引用；后台渲染/异步读取通过 <see cref="AcquireLoan"/> 临时加引用。
/// 只有最后一个引用释放时才把 RGBA 归还池，从而禁止消费者仍在使用时提前 Return。
/// 所有权规则：New →（AcquireLoan/DisposeLoan 可嵌套/交错，但 loan 必须在 Return 前释放）→ Returned 恰好一次。
/// 归还后再借出/读取由 AcquireLoan 抛出 ObjectDisposedException；重复 Release 抛出且不会再次池归还。
/// </summary>
public sealed class LutFrameLease : IDisposable
{
    private readonly object _gate = new();
    private readonly LutBufferPool? _pool;
    private int _references = 1;
    private bool _returned;
    private bool _ownerReleased;
    private int _ownerReleaseCount;
    private int _returnCount;
    private int _doubleReleaseCount;

    public LutVideoFrame Frame { get; }
    public LutBufferPool? Pool => _pool;
    public int ReferenceCount { get { lock (_gate) return _references; } }
    public bool IsReturned { get { lock (_gate) return _returned; } }
    public int ReturnCount => Volatile.Read(ref _returnCount);
    public int DoubleReleaseCount => Volatile.Read(ref _doubleReleaseCount);
    public int OwnerReleaseCount => Volatile.Read(ref _ownerReleaseCount);

    public LutFrameLease(LutVideoFrame frame, LutBufferPool? pool)
    {
        Frame = frame ?? throw new ArgumentNullException(nameof(frame));
        _pool = pool;
    }

    public LutFrameLoan AcquireLoan()
    {
        lock (_gate)
        {
            if (_returned || _references <= 0)
                throw new ObjectDisposedException(nameof(LutFrameLease), "帧缓冲已归还，禁止在消费者使用期间重新借出或读取。");
            _references++;
            return new LutFrameLoan(this, null);
        }
    }

    internal LutFrameLoan AcquireTrackedLoan(Action onDispose)
    {
        lock (_gate)
        {
            if (_returned || _references <= 0)
                throw new ObjectDisposedException(nameof(LutFrameLease), "帧缓冲已归还，禁止在消费者使用期间重新借出或读取。");
            _references++;
            return new LutFrameLoan(this, onDispose);
        }
    }

    internal void ReleaseReference()
    {
        bool finalize = false;
        lock (_gate)
        {
            if (_references <= 0 || (_returned && _references == 0))
            {
                Interlocked.Increment(ref _doubleReleaseCount);
                throw new InvalidOperationException("帧租约被重复释放。");
            }
            _references--;
            if (_references == 0)
            {
                if (_returned)
                {
                    Interlocked.Increment(ref _doubleReleaseCount);
                    throw new InvalidOperationException("帧租约被重复释放。");
                }
                _returned = true;
                finalize = true;
            }
        }
        if (finalize)
        {
            Interlocked.Increment(ref _returnCount);
            _pool?.Return(Frame.Rgba);
        }
    }

    /// <summary>
    /// 公开释放接口：仅 owner 或明确接收初始引用的一方调用恰好一次；loan 一律通过 LutFrameLoan.Dispose 释放。
    /// 第二次公开 Release 即使仍有后台 loan 也会被明确拒绝，不会误吞 loan 引用。
    /// </summary>
    public void Release()
    {
        lock (_gate)
        {
            if (_ownerReleased)
            {
                Interlocked.Increment(ref _doubleReleaseCount);
                throw new InvalidOperationException("帧租约 owner 被重复释放。");
            }
            _ownerReleased = true;
            Interlocked.Increment(ref _ownerReleaseCount);
        }
        ReleaseReference();
    }

    public void Dispose() => Release();
}

public sealed class LutFrameLoan : IDisposable
{
    private LutFrameLease? _owner;
    private Action? _onDispose;
    private int _disposed;

    internal LutFrameLoan(LutFrameLease owner, Action? onDispose) { _owner = owner; _onDispose = onDispose; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var owner = Interlocked.Exchange(ref _owner, null);
        var callback = Interlocked.Exchange(ref _onDispose, null);
        try { owner?.ReleaseReference(); }
        finally { callback?.Invoke(); }
    }
}

/// <summary>
/// 单槽帧缓存所有权容器。缓存 owner 是槽内唯一 lease；替换/清空返回旧 owner，由调用方在槽外恰好 Release 一次。
/// AcquireLoan(expected) 在锁内验证 owner 身份并加 loan 引用，避免与清空/替换交错导致借到已归还的缓冲。
/// </summary>
public sealed class LutFrameCacheSlot
{
    private readonly object _gate = new();
    private LutFrameLease? _owner;
    private int _replaceCount;
    private int _clearCount;
    private int _loanCount;

    public LutFrameLease? Owner { get { lock (_gate) return _owner; } }
    public bool IsEmpty { get { lock (_gate) return _owner is null; } }
    public int ReplaceCount => Volatile.Read(ref _replaceCount);
    public int ClearCount => Volatile.Read(ref _clearCount);
    public int LoanCount => Volatile.Read(ref _loanCount);

    public bool IsOwner(LutFrameLease? lease)
    {
        if (lease is null) return false;
        lock (_gate) return ReferenceEquals(_owner, lease);
    }

    /// <summary>把 next 装入槽并返回旧 owner（可能为 null）。此操作只转移所有权，不调用任何 Return。</summary>
    public LutFrameLease? Replace(LutFrameLease next)
    {
        if (next is null) throw new ArgumentNullException(nameof(next));
        lock (_gate)
        {
            if (next.IsReturned)
                throw new ObjectDisposedException(nameof(LutFrameLease), "已归还的帧租约不得装入缓存。");
            var old = _owner;
            _owner = next;
            Interlocked.Increment(ref _replaceCount);
            return ReferenceEquals(old, next) ? null : old;
        }
    }

    /// <summary>清空槽并返回旧 owner；调用方必须在槽外 Release 恰好一次。</summary>
    public LutFrameLease? Take()
    {
        lock (_gate)
        {
            var old = _owner;
            _owner = null;
            if (old is not null) Interlocked.Increment(ref _clearCount);
            return old;
        }
    }

    /// <summary>仅当槽内 owner 正是 expected 时加一个后台 loan；否则返回 null（不触碰任何帧缓冲）。</summary>
    public LutFrameLoan? AcquireLoan(LutFrameLease expected)
    {
        if (expected is null) return null;
        lock (_gate)
        {
            if (!ReferenceEquals(_owner, expected)) return null;
            var loan = expected.AcquireLoan();
            Interlocked.Increment(ref _loanCount);
            return loan;
        }
    }
}

/// <summary>
/// 单个 pooled frame 在呈现流水线中的显式所有权事务：
/// 初始由调用方持有 1 个引用；后台渲染通过 AcquireLoan 临时加引用；
/// 唯一转移点 TransferToCache 把初始引用交给 LutFrameCacheSlot（此后必须由缓存槽清空/替换负责 Release）；
/// Complete 在 finally 中恰好调用一次：未转移则释放初始引用，已转移则什么都不释放。
/// 任何异常/取消/drop/失败路径都通过 Complete 闭合，禁止 double-return。
/// </summary>
public sealed class LutFrameDelivery
{
    private readonly object _gate = new();
    private readonly LutFrameLease _lease;
    private bool _transferred;
    private bool _completed;
    private int _activeLoans;
    private int _completeCount;
    private int _transferAttemptCount;

    public LutFrameDelivery(LutFrameLease lease)
    {
        _lease = lease ?? throw new ArgumentNullException(nameof(lease));
    }

    public LutFrameLease Lease => _lease;
    public bool Transferred { get { lock (_gate) return _transferred; } }
    public bool Completed { get { lock (_gate) return _completed; } }
    public int ActiveLoans { get { lock (_gate) return _activeLoans; } }
    public int CompleteCount => Volatile.Read(ref _completeCount);

    public LutFrameLoan AcquireLoan()
    {
        lock (_gate)
        {
            if (_completed || _transferred)
                throw new InvalidOperationException("帧交付已转移或已结束，禁止继续借出后台使用。");
            _activeLoans++;
            try { return _lease.AcquireTrackedLoan(OnLoanDisposed); }
            catch { _activeLoans--; throw; }
        }
    }

    private void OnLoanDisposed()
    {
        lock (_gate) { if (_activeLoans > 0) _activeLoans--; }
    }

    /// <summary>
    /// 唯一缓存转移点：只在 UI 动作成功发布像素后调用。原子地装入缓存并标记已转移；返回旧缓存 owner（槽外 Release）。
    /// 转移前发生取消/异常时不会调用此方法，Complete 会释放初始 owner。
    /// </summary>
    public LutFrameLease? TransferToCache(LutFrameCacheSlot slot)
    {
        if (slot is null) throw new ArgumentNullException(nameof(slot));
        lock (_gate)
        {
            Interlocked.Increment(ref _transferAttemptCount);
            if (_completed) throw new InvalidOperationException("帧交付已结束，禁止转移。");
            if (_transferred) throw new InvalidOperationException("帧交付已转移，禁止重复转移。");
            var old = slot.Replace(_lease);
            _transferred = true;
            return old;
        }
    }

    /// <summary>恰好闭合一次：未转移则归还初始引用（最后一个 loan 释放后池才真正 Return）；已转移则只确认结束。</summary>
    public bool Complete()
    {
        bool release;
        lock (_gate)
        {
            if (_completed) return false;
            _completed = true;
            release = !_transferred;
            Interlocked.Increment(ref _completeCount);
        }
        if (release) _lease.Release();
        return true;
    }
}

/// <summary>
/// 可测试的 UI dispatcher 边界：把 UI 发布动作投递到目标队列；排队期间取消或 TryPost 失败时，
/// 排队的迟到回调不会执行任何 UI/帧访问。动作一旦在 UI 线程开始运行，取消不会中断它，
/// 调用方等待其完成（或异常）后再在 finally 中 Complete/释放。
/// </summary>
public static class LutUiDispatch
{
    private sealed class DispatchState
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource<bool> _tcs;
        private int _phase; // 0 queued, 1 running, 2 canceled/failed

        public DispatchState(TaskCompletionSource<bool> tcs) { _tcs = tcs; }

        public bool BeginRun()
        {
            lock (_gate)
            {
                if (_phase != 0) return false;
                _phase = 1;
                return true;
            }
        }

        public bool IsPending { get { lock (_gate) return _phase == 0; } }

        public void Cancel(CancellationToken token)
        {
            lock (_gate)
            {
                if (_phase != 0) return;
                _phase = 2;
            }
            _tcs.TrySetCanceled(token);
        }

        public void FailBeforePost(Exception error)
        {
            lock (_gate)
            {
                if (_phase != 0) return;
                _phase = 2;
            }
            _tcs.TrySetException(error);
        }
    }

    public static Task DispatchAsync(Func<Action, bool> tryPost, Action action, CancellationToken token)
    {
        if (tryPost is null) throw new ArgumentNullException(nameof(tryPost));
        if (action is null) throw new ArgumentNullException(nameof(action));
        if (token.IsCancellationRequested) return Task.FromCanceled(token);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new DispatchState(tcs);
        var registration = token.Register(() => state.Cancel(token));
        // 注册时若已同步触发取消，则不再入队；若取消发生在 BeginRun 之后，动作照常完成且由调用方接住。
        if (!state.IsPending || token.IsCancellationRequested)
        {
            state.Cancel(token);
            registration.Dispose();
            return tcs.Task;
        }
        bool posted;
        try
        {
            posted = tryPost(() =>
            {
                if (!state.BeginRun())
                {
                    registration.Dispose();
                    return;
                }
                registration.Dispose();
                try
                {
                    action();
                    tcs.TrySetResult(true);
                }
                catch (Exception error)
                {
                    tcs.TrySetException(error);
                }
            });
        }
        catch (Exception error)
        {
            registration.Dispose();
            state.FailBeforePost(error);
            return tcs.Task;
        }
        if (!posted)
        {
            registration.Dispose();
            // 若 tryPost 同步执行了动作，任务已经完成；此时不要再用失败覆盖结果。
            if (!tcs.Task.IsCompleted) state.FailBeforePost(new InvalidOperationException("UI dispatcher 拒绝接收帧更新（TryPost=false）。"));
        }
        return tcs.Task;
    }
}
