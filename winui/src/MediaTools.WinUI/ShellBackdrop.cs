#nullable enable

using System;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MediaTools.WinUI;

/// <summary>
/// Mica 随主题实时同步；原来只在构造时 new 一次 MicaBackdrop，主题永远停在启动值。
/// 独立成文件的原因：它是 <see cref="SystemBackdrop"/> 子类（宿主窗口背景机制），
/// 不是「小窗视觉工具函数」，与 MainWindow.Visuals.cs 里的动效/噪点工具无关。
/// </summary>
internal sealed class ShellBackdrop : SystemBackdrop
{
    private readonly MicaKind _kind;
    private MicaController? _controller;
    private SystemBackdropConfiguration? _configuration;
    private ElementTheme _theme = ElementTheme.Default;

    internal ShellBackdrop(MicaKind kind) => _kind = kind;

    /// <summary>控制器挂载失败过；窗口只需保留纯色表面，不能把异常抛回框架回调。</summary>
    internal bool Failed { get; private set; }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        try
        {
            _configuration = new() { IsInputActive = true };
            _controller = new MicaController { Kind = _kind };
            _controller.AddSystemBackdropTarget(target);
            _controller.SetSystemBackdropConfiguration(_configuration);
            ApplyTheme(_theme);
        }
        catch (Exception error)
        {
            Failed = true;
            try { _controller?.Dispose(); } catch (Exception disposeError) when (disposeError is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            _controller = null;
            _configuration = null;
            StartupTrace.Failure("Studio.Backdrop.attach", error);
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        base.OnTargetDisconnected(target);
        try { _controller?.Dispose(); }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        _controller = null; _configuration = null;
    }

    /// <summary>主题切换时实时改写 SystemBackdropConfiguration.Theme，不重建整个窗口。</summary>
    internal void ApplyTheme(ElementTheme theme)
    {
        _theme = theme;
        if (_configuration is null) return;
        _configuration.IsHighContrast = StudioAccessibility.HighContrast;
        _configuration.Theme = theme switch
        {
            ElementTheme.Light => SystemBackdropTheme.Light,
            ElementTheme.Dark => SystemBackdropTheme.Dark,
            _ => SystemBackdropTheme.Default
        };
    }
}
