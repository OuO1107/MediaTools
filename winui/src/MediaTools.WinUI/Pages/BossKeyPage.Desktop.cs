#nullable enable

using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using global::Windows.Foundation;
using Microsoft.Graphics.DirectX;

namespace MediaTools.WinUI.Pages;

public sealed partial class BossKeyPage
{
    // 页面私有渲染器：用离屏图面绘制示意窗口，避免捕获真实桌面或隐藏中的源视觉。
    // 每个图面边缘留3σ透明区，标准高斯模糊从0到6 DIP，与其余三项一起在合成线程动画。
    private readonly List<IDisposable> _deskResources = new();
    private readonly List<SpriteVisual> _deskVisuals = new();

    private global::Windows.UI.Color ThemeColor(string resource)
    {
        if (StudioMotion.Brush(this, resource) is SolidColorBrush brush)
        {
            var color = brush.Color;
            color.A = (byte)Math.Round(color.A * brush.Opacity);
            return color;
        }
        if (!string.Equals(resource, "StudioTextTertiaryBrush", StringComparison.Ordinal)
            && StudioMotion.Brush(this, "StudioTextTertiaryBrush") is SolidColorBrush fallbackBrush)
            return fallbackBrush.Color;
        return Microsoft.UI.Colors.Gray;
    }

    private void ClearDeskVisuals()
    {
        foreach (SpriteVisual visual in _deskVisuals)
        {
            visual.StopAnimation("Opacity"); visual.StopAnimation("Scale"); visual.StopAnimation("Offset");
            visual.Brush?.StopAnimation("Blur.BlurAmount");
        }
        // 先解除XAML宿主引用，再按依赖反序释放；换页/主题/尺寸变化不会积累GPU图面。
        foreach (FrameworkElement host in DeskCanvas.Children) ElementCompositionPreview.SetElementChildVisual(host, null);
        for (int index = _deskResources.Count - 1; index >= 0; index--) _deskResources[index].Dispose();
        _deskResources.Clear(); _deskVisuals.Clear();
    }

    private void AddDeskWindow(string title, double left, double top, double width, double height, bool target, bool hidden, bool restoring)
    {
        const float blurPadding = 18;
        float windowWidth = (float)(DeskCanvas.ActualWidth * width);
        float windowHeight = (float)(DeskCanvas.ActualHeight * height);
        if (windowWidth <= 0 || windowHeight <= 0) return;
        var host = new Border { Width = windowWidth + 2 * blurPadding, Height = windowHeight + 2 * blurPadding, IsHitTestVisible = false };
        Canvas.SetLeft(host, DeskCanvas.ActualWidth * left - blurPadding);
        Canvas.SetTop(host, DeskCanvas.ActualHeight * top - blurPadding);
        DeskCanvas.Children.Add(host);
        Compositor compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        CompositionGraphicsDevice graphics = CanvasComposition.CreateCompositionGraphicsDevice(compositor, CanvasDevice.GetSharedDevice());
        _deskResources.Add(graphics);
        double dpiScale = Math.Clamp(XamlRoot?.RasterizationScale ?? 1.0, 1.0, 4.0);
        CompositionDrawingSurface surface = graphics.CreateDrawingSurface(
            new Size(Math.Ceiling(host.Width * dpiScale), Math.Ceiling(host.Height * dpiScale)),
            DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
        _deskResources.Add(surface);
        using (CanvasDrawingSession drawing = CanvasComposition.CreateDrawingSession(surface))
        {
            drawing.Clear(Microsoft.UI.Colors.Transparent);
            drawing.Transform = Matrix3x2.CreateScale((float)dpiScale);
            var bounds = new Rect(blurPadding, blurPadding, windowWidth, windowHeight);
            drawing.FillRoundedRectangle(bounds, 6, 6, ThemeColor("StudioSurfaceCardBrush"));
            drawing.DrawRoundedRectangle(bounds, 6, 6, ThemeColor(target ? "StudioAccentBorderBrush" : "StudioBorderStrongBrush"), 1);
            using var text = new CanvasTextFormat { FontSize = 9.5f, FontFamily = Settings.UiFontRuntime.CanvasFontFamily, FontWeight = Settings.UiFontRuntime.ResolveWeight(Microsoft.UI.Text.FontWeights.Normal), WordWrapping = CanvasWordWrapping.NoWrap, TrimmingGranularity = CanvasTextTrimmingGranularity.Character };
            drawing.DrawText(title, new Rect(blurPadding + 8, blurPadding + 4, Math.Max(1, windowWidth - 16), 16), ThemeColor("StudioTextSecondaryBrush"), text);
            if (target)
                drawing.FillRoundedRectangle(new Rect(blurPadding + 8, blurPadding + 24, Math.Max(1, windowWidth - 16), Math.Max(8, windowHeight - 32)), 4, 4, ThemeColor("StudioAccentSubtleBrush"));
        }
        CompositionSurfaceBrush source = compositor.CreateSurfaceBrush(surface);
        source.Stretch = CompositionStretch.Fill;
        _deskResources.Add(source);
        using var gaussian = new GaussianBlurEffect { Name = "Blur", BlurAmount = restoring ? 6 : 0, BorderMode = EffectBorderMode.Soft, Source = new CompositionEffectSourceParameter("Source") };
        CompositionEffectFactory factory = compositor.CreateEffectFactory(gaussian, new[] { "Blur.BlurAmount" });
        _deskResources.Add(factory);
        CompositionEffectBrush effect = factory.CreateBrush();
        effect.SetSourceParameter("Source", source);
        _deskResources.Add(effect);
        SpriteVisual visual = compositor.CreateSpriteVisual();
        _deskResources.Add(visual); _deskVisuals.Add(visual);
        visual.Size = new Vector2((float)host.Width, (float)host.Height);
        visual.CenterPoint = new Vector3(visual.Size / 2, 0);
        visual.Brush = effect;
        visual.Opacity = restoring ? 0 : 1;
        visual.Scale = restoring ? new Vector3(.84f, .84f, 1) : Vector3.One;
        visual.Offset = new Vector3(0, restoring ? 23.52f : 0, 0);
        ElementCompositionPreview.SetElementChildVisual(host, visual);
        if (!hidden && !restoring) return;
        if (!StudioMotion.Enabled)
        {
            visual.Opacity = hidden ? 0 : 1;
            visual.Scale = hidden ? new Vector3(.84f, .84f, 1) : Vector3.One;
            visual.Offset = new Vector3(0, hidden ? 23.52f : 0, 0);
            effect.Properties.InsertScalar("Blur.BlurAmount", hidden ? 6 : 0);
            return;
        }

        CubicBezierEasingFunction easing = compositor.CreateCubicBezierEasingFunction(new Vector2(.16f, 1), new Vector2(.3f, 1));
        _deskResources.Add(easing);
        TimeSpan duration = TimeSpan.FromMilliseconds(400);
        using ScalarKeyFrameAnimation blur = compositor.CreateScalarKeyFrameAnimation();
        blur.Duration = duration; blur.InsertKeyFrame(0, restoring ? 6 : 0); blur.InsertKeyFrame(1, hidden ? 6 : 0, easing);
        using ScalarKeyFrameAnimation opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = duration; opacity.InsertKeyFrame(0, restoring ? 0 : 1); opacity.InsertKeyFrame(1, hidden ? 0 : 1, easing);
        using Vector3KeyFrameAnimation scale = compositor.CreateVector3KeyFrameAnimation();
        scale.Duration = duration; scale.InsertKeyFrame(0, visual.Scale); scale.InsertKeyFrame(1, hidden ? new Vector3(.84f, .84f, 1) : Vector3.One, easing);
        using Vector3KeyFrameAnimation offset = compositor.CreateVector3KeyFrameAnimation();
        offset.Duration = duration; offset.InsertKeyFrame(0, visual.Offset); offset.InsertKeyFrame(1, new Vector3(0, hidden ? 23.52f : 0, 0), easing);
        using CompositionScopedBatch batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        effect.StartAnimation("Blur.BlurAmount", blur); visual.StartAnimation("Opacity", opacity);
        visual.StartAnimation("Scale", scale); visual.StartAnimation("Offset", offset);
        batch.End();
    }
}
