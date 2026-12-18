#nullable enable

using System;
using System.IO;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace MediaTools.WinUI;

/// <summary>所有未处理异常的非阻塞本地留档。</summary>
internal static class UiErrorBlackBox
{
    private static readonly object Gate = new();
    private static string _lastPointerPage = string.Empty;
    private static string _lastPointerControl = string.Empty;

    internal static void Attach(Page page, string pageName)
    {
        page.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            for (DependencyObject? current = args.OriginalSource as DependencyObject;
                current is not null && !ReferenceEquals(current, page);
                current = VisualTreeHelper.GetParent(current))
            {
                if (current is not FrameworkElement control || !IsInteractive(control)) continue;
                CapturePointer(pageName, control);
                return;
            }
        }), handledEventsToo: true);
    }

    private static bool IsInteractive(FrameworkElement control) => control is ButtonBase or TextBox
        or PasswordBox or ComboBox or Slider or NumberBox or ListView or GridView or RadioButtons
        or ToggleSwitch or SelectorItem;

    private static void CapturePointer(string page, FrameworkElement control)
    {
        string id = AutomationProperties.GetAutomationId(control);
        if (string.IsNullOrWhiteSpace(id)) id = control.Name;
        if (string.IsNullOrWhiteSpace(id)) id = control.GetType().Name;
        System.Threading.Volatile.Write(ref _lastPointerControl, id);
        System.Threading.Volatile.Write(ref _lastPointerPage, page);
    }

    internal static void Record(string page, string control, Exception error)
        => Record(page, error, "控件=" + control);

    internal static void RecordUnhandled(Exception? error, string? detail = null)
    {
        string page = System.Threading.Volatile.Read(ref _lastPointerPage);
        string control = System.Threading.Volatile.Read(ref _lastPointerControl);
        if (page.Length == 0) page = "应用";
        if (control.Length == 0) control = "未知";
        string pointerHint = page == "应用" && control == "未知" ? string.Empty
            : Environment.NewLine + "最近指针目标（仅供排查线索，不能归因为异常来源）=" + page + "/" + control;
        Record("应用", error ?? new InvalidOperationException(detail ?? "未知异常"),
            (string.IsNullOrWhiteSpace(detail) ? string.Empty : detail) + pointerHint);
    }

    internal static void Record(string page, Exception? error, string? detail = null)
    {
        try
        {
            var text = new StringBuilder()
                .AppendLine(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"))
                .Append("页面=").AppendLine(string.IsNullOrWhiteSpace(page) ? "未知" : page);
            if (!string.IsNullOrWhiteSpace(detail)) text.AppendLine(detail);
            if (error is not null) text.AppendLine(error.ToString());
            text.AppendLine(new string('-', 72));
            string[] directories = MediaTools.Core.AppPaths.IsTestIsolationEnabled
                ? new[] { MediaTools.Core.AppPaths.TestRoot }
                : new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaTools.WinUI", "Logs"),
                    MediaTools.Core.AppPaths.LogFolder,
                    Path.Combine(Path.GetTempPath(), "MediaTools", "logs")
                };
            lock (Gate)
            {
                Exception? lastError = null;
                foreach (string directory in directories)
                {
                    if (string.IsNullOrWhiteSpace(directory)) continue;
                    try
                    {
                        Directory.CreateDirectory(directory);
                        File.AppendAllText(Path.Combine(directory, "ui_error_log.txt"), text.ToString(), Encoding.UTF8);
                        return;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                    }
                }
                if (lastError is not null)
                    System.Diagnostics.Debug.WriteLine("[UI BlackBox] 所有日志目录均写入失败：" + lastError);
            }
        }
        catch (Exception loggingError)
        {
            System.Diagnostics.Debug.WriteLine("[UI BlackBox] 日志写入失败：" + loggingError);
        }
    }
}
