#nullable enable

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace MediaTools.WinUI;

internal static class StudioInteractionMotion
{
    private static readonly ConditionalWeakTable<DependencyObject, Storyboard> ForegroundAnimations = new();
    internal static readonly SpringProfile Selection = new(.80f, TimeSpan.FromMilliseconds(68));
    internal static readonly SpringProfile ButtonRelease = new(.72f, TimeSpan.FromMilliseconds(58));
    internal static readonly TimeSpan ButtonPress = TimeSpan.FromMilliseconds(26);
    internal const float PressDamping = .86f;
    internal const float PrimaryScale = .96f;
    internal const float ButtonScale = .98f;
    internal const float LabelRevealStart = .765f;
    internal const float LabelRevealEnd = .979f;
    internal const int ReselectMilliseconds = 30;
    internal const float PulseSigmaMilliseconds = 27f;
    internal const float DockBreathRatio = 37f / 351f;
    internal const float DockLandingRatio = 27f / 351f;
    internal static readonly TimeSpan PageSlide = TimeSpan.FromMilliseconds(92);
    internal static readonly TimeSpan PageFade = TimeSpan.FromMilliseconds(78);

    internal static TimeSpan DockDuration(double distance) => TimeSpan.FromMilliseconds(63 + 10.5 * distance);

    internal static CubicBezierEasingFunction SmoothStep(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(new(1f / 3f, 0), new(2f / 3f, 1));

    internal static double SmoothStep(double fraction)
    {
        double u = Math.Clamp(fraction, 0, 1);
        return u * u * (3 - 2 * u);
    }

    internal static void FadeForeground(DependencyObject element, Brush target, bool animate)
    {
        DependencyProperty property = element is Microsoft.UI.Xaml.Controls.TextBlock
            ? Microsoft.UI.Xaml.Controls.TextBlock.ForegroundProperty
            : Microsoft.UI.Xaml.Controls.ContentPresenter.ForegroundProperty;
        var previous = element.GetValue(property) as SolidColorBrush;
        if (previous is not null && ReferenceEquals(previous, target) && !ForegroundAnimations.TryGetValue(element, out _)) return;
        var currentColor = previous?.Color;
        if (ForegroundAnimations.TryGetValue(element, out var running))
        {
            running.Stop();
            ForegroundAnimations.Remove(element);
        }
        if (!animate || !StudioMotion.Enabled || target is not SolidColorBrush destination || currentColor is null || currentColor == destination.Color)
        {
            element.SetValue(property, target);
            return;
        }

        var brush = new SolidColorBrush(currentColor.Value);
        element.SetValue(property, brush);
        var track = new ColorAnimation { To = destination.Color, Duration = new Duration(Selection.Period) };
        var animation = new Storyboard();
        Storyboard.SetTarget(track, brush);
        Storyboard.SetTargetProperty(track, nameof(SolidColorBrush.Color));
        animation.Children.Add(track);
        ForegroundAnimations.Add(element, animation);
        animation.Completed += (_, _) =>
        {
            ForegroundAnimations.Remove(element);
            animation.Stop();
            element.SetValue(property, target);
        };
        animation.Begin();
    }

    internal static void SetTranslation(FrameworkElement element, Vector3 target, bool animate)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (animate && StudioMotion.Enabled)
            Selection.Move(visual, "Translation", target);
        else
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", target);
        }
    }

    internal readonly record struct SpringProfile(float DampingRatio, TimeSpan Period)
    {
        internal void Move(CompositionObject target, string property, Vector3 value)
        {
            UiPerfCounters.Count("spring");
            var spring = target.Compositor.CreateSpringVector3Animation();
            spring.DampingRatio = DampingRatio;
            spring.Period = Period;
            spring.FinalValue = value;
            target.StartAnimation(property, spring);
        }

        internal void Move(CompositionObject target, string property, Vector2 value)
        {
            UiPerfCounters.Count("spring");
            var spring = target.Compositor.CreateSpringVector2Animation();
            spring.DampingRatio = DampingRatio;
            spring.Period = Period;
            spring.FinalValue = value;
            target.StartAnimation(property, spring);
        }

        internal void Move(CompositionObject target, string property, float value)
        {
            UiPerfCounters.Count("spring");
            var spring = target.Compositor.CreateSpringScalarAnimation();
            spring.DampingRatio = DampingRatio;
            spring.Period = Period;
            spring.FinalValue = value;
            target.StartAnimation(property, spring);
        }

        internal double Ring(double seconds)
        {
            double frequency = Math.Tau / Period.TotalSeconds;
            return Math.Sin(seconds * frequency * Math.Sqrt(1 - DampingRatio * DampingRatio))
                * Math.Exp(-seconds * frequency * DampingRatio);
        }
    }
}
