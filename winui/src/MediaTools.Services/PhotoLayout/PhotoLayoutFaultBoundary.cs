#nullable enable
using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace MediaTools.Services.PhotoLayout;

public sealed class PhotoLayoutFaultBoundary(Action<string, Exception> log, Action<string, Exception> notify)
{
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
        try { log(operation, error); }
        catch (Exception logError) { Debug.WriteLine($"无法记录拼版异常：{operation} {logError}"); }

        try { notify(operation, error); }
        catch (Exception notifyError)
        {
            try { log(operation + "（提示失败）", notifyError); }
            catch (Exception logError) { Debug.WriteLine($"无法记录拼版提示异常：{logError}"); }
        }
    }
}
