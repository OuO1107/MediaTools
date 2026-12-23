#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace MediaTools.WinUI;

internal enum ToastSeverity { Success, Warning, Error, Info }
internal sealed record StudioToast(string Message, ToastSeverity Severity, string Subtitle = "")
{
    internal string BrushKey => Severity switch { ToastSeverity.Error => "StudioErrorBrush", ToastSeverity.Warning => "StudioWarningBrush", _ => "StudioAccentBrush" };
    internal string Glyph => Severity switch { ToastSeverity.Error => "\uE711", ToastSeverity.Warning => "\uE7BA", ToastSeverity.Success => "\uE73E", _ => "\uE946" };
    // 兼容旧页面的单参调用；明确错误词优先于含“已”的成功语句。
    internal static ToastSeverity Infer(string message) => new[] { "失败", "未保存", "无法", "错误", "不可用", "未完成" }.Any(message.Contains)
        ? ToastSeverity.Error : new[] { "请先", "请拖入", "请检查", "未找到", "未启动" }.Any(message.Contains)
        ? ToastSeverity.Warning : message.StartsWith("已", StringComparison.Ordinal) ? ToastSeverity.Success : ToastSeverity.Info;
}

internal static class StudioVersionLabel
{
    internal static string Compact(string value)
    {
        string core = value.Split('+')[0].TrimStart('v');
        // UI 标题只显示短版本，构建标识留给诊断记录。
        return "v" + core;
    }
}

/// <summary>外壳拥有任务快照，页面拥有句柄。允许后台线程上报，切页不消费页面自己的反馈缓冲。</summary>
internal sealed class StudioTaskHub
{
    private readonly object _gate = new();
    private readonly Dictionary<long, StudioTaskSnapshot> _tasks = new();
    private long _sequence;
    private bool _installReserved;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly System.Threading.Tasks.TaskCompletionSource _drained = new(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stopping;
    internal CancellationToken Shutdown => _shutdown.Token;

    internal System.Threading.Tasks.Task StopAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            if (_tasks.Count == 0) _drained.TrySetResult();
        }
        _shutdown.Cancel();
        return _drained.Task;
    }

    internal StudioTaskHandle Begin(string page, string title, bool showInTitleBar = true)
    {
        if (!StudioPages.IsKnown(page)) throw new ArgumentException("未知页面。", nameof(page));
        lock (_gate)
        {
            if (_stopping) throw new OperationCanceledException("程序正在安全退出。", Shutdown);
            if (_installReserved) throw new InvalidOperationException("正在准备安装更新，请稍后再开始任务。");
            long id = ++_sequence;
            _tasks.Add(id, new(id, page, title, null, string.Empty, showInTitleBar));
            return new StudioTaskHandle(this, id);
        }
    }

    internal StudioTaskSnapshot[] Snapshot { get { lock (_gate) return _tasks.Values.OrderBy(t => t.Id).ToArray(); } }
    // 与 Begin 共用锁，避免安装空闲检查和新任务创建之间的竞态。
    internal IDisposable? TryReserveInstallation()
    {
        lock (_gate)
        {
            if (_stopping || _installReserved || _tasks.Count != 0) return null;
            _installReserved = true;
            return new InstallReservation(this);
        }
    }
    private sealed class InstallReservation(StudioTaskHub hub) : IDisposable
    {
        private StudioTaskHub? _hub = hub;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _hub, null) is StudioTaskHub owner)
                lock (owner._gate) owner._installReserved = false;
        }
    }
    internal void Report(long id, double? percent, string? detail)
    {
        lock (_gate)
            if (_tasks.TryGetValue(id, out var task))
                _tasks[id] = task with { Percent = percent is double p && double.IsFinite(p) ? Math.Clamp(p, 0, 100) : null, Detail = detail ?? string.Empty };
    }
    internal void End(long id)
    {
        lock (_gate)
        {
            _tasks.Remove(id);
            if (_stopping && _tasks.Count == 0) _drained.TrySetResult();
        }
    }
}

internal sealed record StudioTaskSnapshot(long Id, string Page, string Title, double? Percent, string Detail, bool ShowInTitleBar = true);

internal sealed class StudioTaskHandle : IDisposable
{
    private StudioTaskHub? _owner;
    private readonly long _id;
    internal StudioTaskHandle(StudioTaskHub owner, long id) { _owner = owner; _id = id; }
    internal CancellationToken Shutdown => Volatile.Read(ref _owner)?.Shutdown ?? new CancellationToken(true);
    internal void Report(double? percent, string? detail = null) => Volatile.Read(ref _owner)?.Report(_id, percent, detail);
    public void Dispose() => Interlocked.Exchange(ref _owner, null)?.End(_id);
}

internal static class StudioPages
{
    internal static readonly string[] Order = { "home", "ingest", "sorter", "timeline", "lut", "watermark", "bosskey", "settings", "assetparser", "photolayout", "scenesplit" };
    internal static readonly string[] Titles = { "概览", "收卡台", "素材整理", "时间线转换", "分离 LUT", "批量水印", "老板键", "设置", "媒体解析", "照片拼版", "拆段学节奏" };
    internal static bool IsKnown(string page) => Array.IndexOf(Order, page) >= 0;
    internal static string Title(string page)
    {
        int index = Array.IndexOf(Order, page);
        return index >= 0 ? Titles[index] : "页面";
    }
}
