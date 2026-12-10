#nullable enable

using System;
using System.IO;
using System.Threading;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Minimal.WinUI;

public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        string? engine = Environment.GetEnvironmentVariable("MINIMAL_COMPOSITION_ENGINE");
        string log = Path.Combine(AppContext.BaseDirectory, "minimal-engine.log");
        try
        {
            if (string.Equals(engine, "System", StringComparison.OrdinalIgnoreCase))
            {
                bool set = CompositionEngine.TrySetProcessEngine(CompositionEngineType.System);
                File.AppendAllText(log, $"{DateTimeOffset.Now:O} engine=System set={set}{Environment.NewLine}");
            }
            else
            {
                File.AppendAllText(log, $"{DateTimeOffset.Now:O} engine=default{Environment.NewLine}");
            }
        }
        catch (Exception error)
        {
            File.AppendAllText(log, $"{DateTimeOffset.Now:O} engine={engine} error={error.GetType().Name} 0x{error.HResult:X8} {error.Message}{Environment.NewLine}");
        }

        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }
}
