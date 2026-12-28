#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Watermark;
using MediaTools.Windows.Watermark;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace MediaTools.WinUI.Pages;

public sealed partial class WatermarkPage
{
    private CancellationTokenSource? _preview;
    private double _zoom = 1;
    private Point? _drag;
    private Point? _panStart;
    private Point _panOffset;

    private async void OnSelected(object sender, SelectionChangedEventArgs args)
    {
        if (_syncing) return;
        try
        {
            UpdatePaths();
            if (Selected is { } item) LoadPlacement(item.Portrait);
            await PreviewAsync();
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Error("水印", "切换选中图片失败 选中=" + (Selected?.SourcePath ?? "(无)"), error);
            Warn(error.Message);
        }
    }

    private async Task PreviewAsync()
    {
        _preview?.Cancel();
        CanvasView.ReleasePointerCaptures();
        _zoom = 1;
        Viewport.ChangeView(0, 0, null, true);
        Photo.Source = null;
        LayoutPreview();
        if (Selected is not { } item) return;
        using var current = CancellationTokenSource.CreateLinkedTokenSource(Shutdown);
        _preview = current;
        PreviewBusy.IsActive = true;
        try
        {
            using var bitmap = await Task.Run(() => WicWatermarkProcessor.PreviewAsync(item.SourcePath, 2048, current.Token));
            current.Token.ThrowIfCancellationRequested();
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);
            current.Token.ThrowIfCancellationRequested();
            Photo.Source = source;
            LayoutPreview();
        }
        catch (OperationCanceledException error)
        {
            MediaTools.Core.Logging.AppLog.Info("水印", "预览已取消（非故障） 文件=" + item.SourcePath + " " + error.Message);
        }
        catch (Exception error)
        {
            if (!current.IsCancellationRequested)
            {
                MediaTools.Core.Logging.AppLog.Error("水印", "预览生成失败 文件=" + item.SourcePath, error);
                Warn(error.Message);
            }
        }
        finally
        {
            if (_preview == current) { _preview = null; PreviewBusy.IsActive = false; }
        }
    }

    private void LayoutPreview()
    {
        if (_syncing) return;
        var item = Selected;
        Empty.Visibility = Show(item == null);
        Zoom.Content = $"{_zoom * 100:0}%";
        Zoom.IsEnabled = Original.IsEnabled = item != null;
        if (item == null || Photo.Source == null || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0)
        {
            MarkFrame.Visibility = Visibility.Collapsed;
            PhotoRim.Visibility = Visibility.Collapsed;
            return;
        }
        double factor = _zoom * Math.Min(Viewport.ActualWidth / item.DisplayWidth, Viewport.ActualHeight / item.DisplayHeight);
        CanvasView.Width = Photo.Width = item.DisplayWidth * factor;
        CanvasView.Height = Photo.Height = item.DisplayHeight * factor;
        CanvasView.Clip = new RectangleGeometry { Rect = new Rect(0, 0, Photo.Width, Photo.Height) };
        PhotoRim.Width = Photo.Width;
        PhotoRim.Height = Photo.Height;
        PhotoRim.Visibility = Visibility.Visible;
        Mark.Source = item.Portrait ? PortraitThumb.Source : LandscapeThumb.Source;
        if (Original.IsChecked == true || item.Skipped || Mark.Source == null)
        {
            MarkFrame.Visibility = Visibility.Collapsed;
            return;
        }
        var rect = WatermarkLayoutCalculator.Calculate(item, Preset);
        Canvas.SetLeft(MarkFrame, rect.X * factor);
        Canvas.SetTop(MarkFrame, rect.Y * factor);
        MarkFrame.Width = rect.Width * factor;
        MarkFrame.Height = rect.Height * factor;
        Mark.Opacity = Preset.Opacity;
        MarkFrame.Visibility = Visibility.Visible;
        MarkFrame.IsHitTestVisible = !_busy && Preset.OverlayMode == OverlayMode.Local;
        Outline.Visibility = Show(MarkFrame.IsHitTestVisible);
    }

    private void LayoutDraggedMark()
    {
        if (Selected is not { } item || Photo.Source == null || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0)
        {
            LayoutPreview();
            return;
        }
        double factor = _zoom * Math.Min(Viewport.ActualWidth / item.DisplayWidth, Viewport.ActualHeight / item.DisplayHeight);
        var rect = WatermarkLayoutCalculator.Calculate(item, Preset);
        double left = rect.X * factor, top = rect.Y * factor, width = rect.Width * factor, height = rect.Height * factor;
        if (!Equals(Canvas.GetLeft(MarkFrame), left)) Canvas.SetLeft(MarkFrame, left);
        if (!Equals(Canvas.GetTop(MarkFrame), top)) Canvas.SetTop(MarkFrame, top);
        if (!Equals(MarkFrame.Width, width)) MarkFrame.Width = width;
        if (!Equals(MarkFrame.Height, height)) MarkFrame.Height = height;
    }

    private void OnViewportSize(object sender, SizeChangedEventArgs args) => LayoutPreview();
    private void OnOriginal(object sender, RoutedEventArgs args) => LayoutPreview();
    private void OnResetZoom(object sender, RoutedEventArgs args)
    {
        _zoom = 1;
        LayoutPreview();
        Viewport.ChangeView(0, 0, null, true);
    }

    private void OnWheel(object sender, PointerRoutedEventArgs args)
    {
        if (Photo.Source == null || _drag != null || _panStart != null) return;
        var point = args.GetCurrentPoint(CanvasView);
        ZoomAt(point.Position, args.GetCurrentPoint(Viewport).Position, Math.Pow(1.15, point.Properties.MouseWheelDelta / 120.0));
        args.Handled = true;
    }

    private void ZoomAt(Point position, Point cursor, double multiplier)
    {
        double previous = _zoom;
        _zoom = Math.Clamp(_zoom * multiplier, 0.25, 8);
        LayoutPreview();
        double ratio = _zoom / previous;
        Viewport.UpdateLayout();
        Viewport.ChangeView(Math.Max(0, position.X * ratio - cursor.X), Math.Max(0, position.Y * ratio - cursor.Y), null, true);
    }

    private void OnPanPressed(object sender, PointerRoutedEventArgs args)
    {
        if (Photo.Source == null || _zoom <= 1 || _drag != null || _panStart != null) return;
        var point = args.GetCurrentPoint(Viewport);
        if (!point.Properties.IsLeftButtonPressed || !CanvasView.CapturePointer(args.Pointer)) return;
        _panStart = point.Position;
        _panOffset = new Point(Viewport.HorizontalOffset, Viewport.VerticalOffset);
        args.Handled = true;
    }

    private void OnPanMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_panStart is not Point start) return;
        var point = args.GetCurrentPoint(Viewport);
        if (!point.Properties.IsLeftButtonPressed) { OnPanReleased(sender, args); return; }
        PanPhoto(_panOffset, start, point.Position);
        args.Handled = true;
    }

    private void PanPhoto(Point offset, Point start, Point current)
    {
        Viewport.ChangeView(Math.Clamp(offset.X + start.X - current.X, 0, Viewport.ScrollableWidth),
            Math.Clamp(offset.Y + start.Y - current.Y, 0, Viewport.ScrollableHeight), null, true);
    }

    private void OnPanReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_panStart == null) return;
        _panStart = null;
        CanvasView.ReleasePointerCapture(args.Pointer);
        args.Handled = true;
    }

    private void OnPanLost(object sender, PointerRoutedEventArgs args) => _panStart = null;

    private void OnMarkPressed(object sender, PointerRoutedEventArgs args)
    {
        if (Selected == null || _busy || Preset.OverlayMode != OverlayMode.Local || !args.GetCurrentPoint(CanvasView).Properties.IsLeftButtonPressed) return;
        LoadPlacement(Selected.Portrait);
        if (MarkFrame.CapturePointer(args.Pointer)) _drag = args.GetCurrentPoint(CanvasView).Position;
        args.Handled = true;
    }

    private void OnMarkMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_drag is not Point last || _busy) return;
        var next = args.GetCurrentPoint(CanvasView).Position;
        double left = Canvas.GetLeft(MarkFrame), top = Canvas.GetTop(MarkFrame);
        double horizontal = Math.Clamp(next.X - last.X, -left, Math.Max(0, CanvasView.Width - MarkFrame.Width - left));
        double vertical = Math.Clamp(next.Y - last.Y, -top, Math.Max(0, CanvasView.Height - MarkFrame.Height - top));
        WatermarkLayoutCalculator.ApplyDragDelta(Placement, horizontal, vertical, CanvasView.Width, CanvasView.Height);
        _drag = next;
        LayoutDraggedMark();
        args.Handled = true;
    }

    private void OnMarkReleased(object sender, PointerRoutedEventArgs args) => MarkFrame.ReleasePointerCapture(args.Pointer);
    private void OnCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        if (_drag == null) return;
        _drag = null;
        LoadPlacement(Direction.SelectedIndex == 1);
        Changed();
    }
    private void OnMarkReset(object sender, DoubleTappedRoutedEventArgs args) => ResetOffsets();
}
