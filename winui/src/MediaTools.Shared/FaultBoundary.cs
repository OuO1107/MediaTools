#nullable enable
using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace MediaTools.Core;

public sealed class FaultBoundary
{
    private readonly Action<string, Exception> _log;
    private readonly Action<string, Exception> _notify;
    private readonly Func<Action, bool>? _dispatch;

    public FaultBoundary(Action<string, Exception> log, Action<string, Exception> notify,
        Func<Action, bool>? dispatch = null)
    {
        _log = log;
        _notify = notify;
        _dispatch = dispatch;
    }

    public void Run(string operation, Action action)
    {
        try { action(); }
        catch (Exception error) { Report(operation, error); }
    }

    public async Task RunAsync(string operation, Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { Report(operation, error); }
    }

    private void Report(string operation, Exception error)
    {
        Log(operation, error);

        void Deliver()
        {
            try { _notify(operation, error); }
            catch (Exception notifyError) { Log(operation + "（提示失败）", notifyError); }
        }

        if (_dispatch is null)
        {
            Deliver();
            return;
        }

        try
        {
            if (!_dispatch(Deliver))
                Log(operation + "（提示派发失败）", new InvalidOperationException("故障提示未能派发到界面线程。"));
        }
        catch (Exception dispatchError) { Log(operation + "（提示派发失败）", dispatchError); }
    }

    private void Log(string operation, Exception error)
    {
        try { _log(operation, error); }
        catch (Exception logError) { Debug.WriteLine($"无法记录异常：{operation} {logError}"); }
    }
}
