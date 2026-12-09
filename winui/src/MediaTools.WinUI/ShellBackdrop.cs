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

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        _configuration = new() { IsInputActive = true };
        _controller = new MicaController { Kind = _kind };
        _controller.AddSystemBackdropTarget(target);
        _controller.SetSystemBackdropConfiguration(_configuration);
        ApplyTheme(_theme);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        base.OnTargetDisconnected(target);
        _controller?.Dispose(); _controller = null; _configuration = null;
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
