#nullable enable
using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace MediaTools.WinUI.Pages;

public sealed partial class LutSplitPage
{
    private readonly Stage4CompareState _compare = new();
    private const VirtualKey BackslashKey = (VirtualKey)220;
    private bool _wipeDragging;
    private TextBlock? _valueDragging;
    private double _valueOrigin;
    private double _valueStart;
    private bool _valueMoved;
    private bool _editorClosing;
    private long _valueClickVersion;
    private readonly HashSet<ToggleButton> _hoveredModes = new();
    private static bool ShiftHeld => (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != 0;
    private void ConfigureStudioInteractions()
    {
        // 构造阶段页面尚未继承窗口主题，挂入可视树后再取实际色值。
        Loaded += (_, _) => UpdateModeBrushes(animate: false);
        ActualThemeChanged += (_, _) => UpdateModeBrushes(animate: false);
        foreach (var mode in new[] { ColorModeButton, LightModeButton, OriginalModeButton, RebuildModeButton })
        {
            mode.PointerEntered += (_, _) => { _hoveredModes.Add(mode); UpdateModeBrushes(); };
            mode.PointerExited += (_, _) => { _hoveredModes.Remove(mode); UpdateModeBrushes(); };
        }
        foreach (var capsule in new[] { ColorValueCapsule, LightValueCapsule, ProtectValueCapsule })
        {
            var local = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            capsule.Background = local;
            capsule.PointerEntered += (_, _) => { var color = ((SolidColorBrush)StudioMotion.Brush(capsule, "StudioAccentBrush")).Color; color.A = 38; StudioMotion.ColorTo(local, color, 150); };
            capsule.PointerExited += (_, _) => StudioMotion.ColorTo(local, Microsoft.UI.Colors.Transparent, 150);
        }
        LightSlider.Margin = ColorSlider.Margin = new Thickness(0, 0, 0, 6);
        KeyDown += OnStudioKeyDown; KeyUp += OnStudioKeyUp;
        Unloaded += OnStudioUnloaded;
        LostFocus += (_, _) => { if (_compare.OriginalHeld && (InputKeyboardSource.GetKeyStateForCurrentThread(BackslashKey) & CoreVirtualKeyStates.Down) == 0) { _compare.Hold(false); UpdatePreviewVisibility(); } };
    }
    private void OnStudioUnloaded(object sender, RoutedEventArgs args) => LeaveStudioPage();
    private void LeaveStudioPage()
    {
        _active=false; _compare.Leave(); _wipeDragging=false; _valueDragging=null; _valueClickVersion++;
        _previewDebounce?.Cancel(); _previewDebounce = null;
        _navigationVersion++;
        if (_probeOperation is not null) _selecting = false;
        _lutLoad?.Cancel();
        _operation?.Cancel(); InvalidatePreview(); CloseVideo();
        _cachedFrame = null;
        _cachedCube = null;
        _lutReady = false;
        if (_frameRenderer is { } renderer && !Shutdown.IsCancellationRequested)
        {
            // 页面由导航缓存持有。离页归还帧与色表纹理，退出令牌负责销毁共用设备。
            if (Shutdown.CanBeCanceled) _ = Task.Run(renderer.ReleaseMediaAsync);
            else { _frameRenderer = null; _ = renderer.DisposeAsync(); }
        }
        OriginalImage.Source=null; ResultImage.Source=null;
    }
    private bool InputFocused() => FocusManager.GetFocusedElement(XamlRoot) is TextBox or NumberBox or PasswordBox;
    private void OnStudioKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!_active || InputFocused()) return;
        if (args.Key == BackslashKey) { _compare.Hold(true); UpdatePreviewVisibility(); args.Handled=true; }
        else if (args.Key == VirtualKey.Space) { OnPlayPause(sender, args); args.Handled=true; }
        else if (args.Key is VirtualKey.Left or VirtualKey.Right) { StepVideo((args.Key == VirtualKey.Left ? -1 : 1) * (ShiftHeld ? 10 : 1)); args.Handled=true; }
    }
    private void OnStudioKeyUp(object sender, KeyRoutedEventArgs args)
    { if (args.Key == BackslashKey) { _compare.Hold(false); UpdatePreviewVisibility(); args.Handled=true; } }
    private void OnComparisonMode(object sender, RoutedEventArgs args)
    {
        if (!_ready || sender is not ToggleButton button) return;
        _compare.Select((string)button.Tag);
        WipeButton.IsChecked=_compare.Mode=="wipe"; ResultButton.IsChecked=_compare.Mode=="result"; CompareButton.IsChecked=_compare.Mode=="original";
        UpdatePreviewVisibility();
    }
    private void OnStageSizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width=args.NewSize.Width; bool stacked=width<=1080;
        PageRoot.Padding=width<=760 ? new Thickness(14,14,14,24) : stacked ? new Thickness(20,16,20,28) : new Thickness(28,16,28,32);
        ControlsColumn.Width=stacked ? new GridLength(0) : new GridLength(330);
        Grid.SetColumn(ControlsPanel,stacked?0:1); Grid.SetRow(ControlsPanel,stacked?1:0);
        bool narrow=width<=760;
        Grid.SetColumn(HeaderActions,narrow?0:1); Grid.SetRow(HeaderActions,narrow?1:0);
        Grid.SetColumnSpan(ReferenceNameText,narrow?3:1);
        Grid.SetRow(PickImageButton,narrow?1:0); Grid.SetColumn(PickImageButton,narrow?0:1);
        Grid.SetRow(ComparisonPanel,narrow?1:0); Grid.SetColumn(ComparisonPanel,narrow?1:2); Grid.SetColumnSpan(ComparisonPanel,narrow?2:1);
    }
    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs args)
    { if (Viewport.ActualWidth>0) Viewport.Height=Viewport.ActualWidth*9/16; UpdateWipe(); }
    private void UpdateWipe()
    {
        if (Viewport is null) return;
        double width=Viewport.ActualWidth, height=Viewport.ActualHeight, split=width*_compare.Split/100;
        bool wipe=_compare.VisibleMode=="wipe";
        ResultImage.Clip=wipe ? new RectangleGeometry { Rect=new Rect(split,0,Math.Max(0,width-split),height) } : null;
        WipeOverlay.Visibility=wipe && HasReference ? Visibility.Visible:Visibility.Collapsed;
        WipeLine.Height=height; Canvas.SetLeft(WipeLine,split-1); Canvas.SetLeft(WipeKnob,split-14); Canvas.SetTop(WipeKnob,height/2-14);
        OriginalPill.Visibility=HasReference && _compare.VisibleMode!="result" ? Visibility.Visible : Visibility.Collapsed;
        EffectPill.Visibility=HasReference && _compare.VisibleMode!="original" ? Visibility.Visible : Visibility.Collapsed;
    }
    private void OnWipePressed(object sender, PointerRoutedEventArgs args)
    { if (_compare.VisibleMode!="wipe") return; _wipeDragging=true; Viewport.CapturePointer(args.Pointer); MoveWipe(args); }
    private void OnWipeMoved(object sender, PointerRoutedEventArgs args) { if (_wipeDragging) MoveWipe(args); }
    private void OnWipeReleased(object sender, PointerRoutedEventArgs args) { _wipeDragging=false; Viewport.ReleasePointerCaptures(); }
    private void MoveWipe(PointerRoutedEventArgs args) { _compare.Move(Stage4Interaction.Percent(args.GetCurrentPoint(Viewport).Position.X,Viewport.ActualWidth)); UpdateWipe(); args.Handled=true; }
    private void OnViewportDoubleTapped(object sender, DoubleTappedRoutedEventArgs args) { _compare.Center(); UpdateWipe(); MainWindow.ActiveShell?.ShowToast("分屏已归中 50%"); args.Handled=true; }
    private Slider ParameterSlider(object tag) => (tag as string) switch { "light" => LightSlider, "protect" => ProtectSlider, _ => ColorSlider };
    private TextBlock ParameterLabel(object tag) => (tag as string) switch { "light" => LightValueText, "protect" => ProtectValueText, _ => ColorValueText };
    private TextBox ParameterEditor(object tag) => (tag as string) switch { "light" => LightEditor, "protect" => ProtectEditor, _ => ColorEditor };
    private void OnSliderWheel(object sender, PointerRoutedEventArgs args)
    { if (IsLocked || sender is not Slider slider) return; slider.Value=Stage4Interaction.Wheel(slider.Value,args.GetCurrentPoint(slider).Properties.MouseWheelDelta,ShiftHeld,slider.Maximum); args.Handled=true; }
    private void OnValueWheel(object sender, PointerRoutedEventArgs args)
    { if (sender is FrameworkElement element) OnSliderWheel(ParameterSlider(element.Tag),args); }
    private void OnSliderDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    { if (IsLocked || sender is not Slider slider) return; slider.Value=slider==ProtectSlider?0:100; args.Handled=true; }
    private void OnValueDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    { _valueClickVersion++; if (sender is FrameworkElement element) { CloseEditor(ParameterEditor(element.Tag),false); OnSliderDoubleTapped(ParameterSlider(element.Tag),args); } }
    private void OnValuePressed(object sender, PointerRoutedEventArgs args)
    {
        if (IsLocked || sender is not TextBlock label) return;
        _valueClickVersion++;
        _valueDragging=label; _valueOrigin=args.GetCurrentPoint(this).Position.X; _valueStart=ParameterSlider(label.Tag).Value; _valueMoved=false; label.CapturePointer(args.Pointer); args.Handled=true;
    }
    private void OnValueMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_valueDragging is null) return;
        double distance=args.GetCurrentPoint(this).Position.X-_valueOrigin;
        if (Math.Abs(distance)>3) _valueMoved=true;
        if (_valueMoved) { var slider=ParameterSlider(_valueDragging.Tag); slider.Value=Math.Clamp(Math.Round(_valueStart + distance * (ShiftHeld ? .2 : .8)), 0, slider.Maximum); }
        args.Handled=true;
    }
    private void OnValueReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_valueDragging is not TextBlock label) return;
        _valueDragging=null; label.ReleasePointerCaptures();
        if (!_valueMoved) _=OpenValueEditorAsync(label,++_valueClickVersion);
        args.Handled=true;
    }
    private async Task OpenValueEditorAsync(TextBlock label,long version)
    {
        await Task.Delay(500);
        if (version!=_valueClickVersion || !_active || IsLocked) return;
        var editor=ParameterEditor(label.Tag); editor.Text=ParameterSlider(label.Tag).Value.ToString("0"); label.Visibility=Visibility.Collapsed; editor.Visibility=Visibility.Visible; editor.Focus(FocusState.Programmatic); editor.SelectAll();
    }
    private void OnEditorKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (sender is not TextBox editor || args.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
        CloseEditor(editor,args.Key==VirtualKey.Enter); args.Handled=true;
    }
    private void OnEditorLostFocus(object sender, RoutedEventArgs args) { if (sender is TextBox editor) CloseEditor(editor,true); }
    private void CloseEditor(TextBox editor,bool commit)
    {
        if (_editorClosing || editor.Visibility!=Visibility.Visible) return; _editorClosing=true;
        var slider=ParameterSlider(editor.Tag);
        if (commit && !IsLocked && Stage4Interaction.TryValue(editor.Text,slider.Maximum,out double value)) slider.Value=value;
        editor.Visibility=Visibility.Collapsed; ParameterLabel(editor.Tag).Visibility=Visibility.Visible; _editorClosing=false;
    }
    private void OnVideoWheel(object sender, PointerRoutedEventArgs args)
    { StepVideo(Math.Sign(args.GetCurrentPoint(PositionSlider).Properties.MouseWheelDelta)*(ShiftHeld?10:1)); args.Handled=true; }
    private void UpdateModeBrushes(bool animate = true)
    {
        if (!IsLoaded) return;
        foreach (var button in new[] { ColorModeButton,LightModeButton,OriginalModeButton,RebuildModeButton })
        {
            bool selected = button.IsChecked == true, over = _hoveredModes.Contains(button);
            var accent = ((SolidColorBrush)StudioMotion.Brush(button, "StudioAccentBrush")).Color;
            var surface = ((SolidColorBrush)StudioMotion.Brush(button, "StudioSurfaceInsetBrush")).Color;
            var background = selected ? global::Windows.UI.Color.FromArgb(255,
                (byte)(accent.R * .14 + surface.R * .86), (byte)(accent.G * .14 + surface.G * .86), (byte)(accent.B * .14 + surface.B * .86)) : surface;
            var outline = selected ? global::Windows.UI.Color.FromArgb(153, accent.R, accent.G, accent.B)
                : ((SolidColorBrush)StudioMotion.Brush(button, over ? "StudioBorderStrongBrush" : "StudioBorderBrush")).Color;
            var foreground = ((SolidColorBrush)StudioMotion.Brush(button, selected || over ? "StudioTextPrimaryBrush" : "StudioTextSecondaryBrush")).Color;
            SolidColorBrush ChangeBrush(Brush previous, global::Windows.UI.Color target)
            {
                if (!animate || previous is not SolidColorBrush current) return new SolidColorBrush(target);
                var brush = new SolidColorBrush(current.Color);
                StudioMotion.ColorTo(brush, target, 200);
                return brush;
            }
            button.Background = ChangeBrush(button.Background, background);
            button.BorderBrush = ChangeBrush(button.BorderBrush, outline);
            button.Foreground = ChangeBrush(button.Foreground, foreground);
            button.FontWeight = selected ? Microsoft.UI.Text.FontWeights.Medium : Microsoft.UI.Text.FontWeights.Normal;
        }
    }
}
