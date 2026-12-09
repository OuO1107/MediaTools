#nullable enable

using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace MediaTools.WinUI;

internal static class Stage3Motion
{
    public static void Enter(UIElement element, int milliseconds)
    {
        if (element is FrameworkElement framework)
            StudioMotion.Reveal(framework, 0, milliseconds);
    }
}
