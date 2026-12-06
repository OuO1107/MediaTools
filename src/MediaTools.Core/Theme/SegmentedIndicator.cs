using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MediaTools.Core.Theme
{
    /// <summary>为现有 ListBox 模板提供跨项共享的选中块，不改变原生选择与键盘行为。</summary>
    public static class SegmentedIndicator
    {
        public static readonly DependencyProperty EnableProperty = DependencyProperty.RegisterAttached(
            "Enable", typeof(bool), typeof(SegmentedIndicator), new PropertyMetadata(false, OnEnableChanged));
        public static readonly DependencyProperty MotionEnabledProperty = DependencyProperty.RegisterAttached(
            "MotionEnabled", typeof(bool), typeof(SegmentedIndicator), new PropertyMetadata(true, OnMotionChanged));
        private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
            "State", typeof(IndicatorState), typeof(SegmentedIndicator));

        public static bool GetEnable(DependencyObject obj) { return (bool)obj.GetValue(EnableProperty); }
        public static void SetEnable(DependencyObject obj, bool value) { obj.SetValue(EnableProperty, value); }
        public static bool GetMotionEnabled(DependencyObject obj) { return (bool)obj.GetValue(MotionEnabledProperty); }
        public static void SetMotionEnabled(DependencyObject obj, bool value) { obj.SetValue(MotionEnabledProperty, value); }

        private static void OnEnableChanged(DependencyObject obj, DependencyPropertyChangedEventArgs e)
        {
            if (obj is not ListBox box) return;
            if (box.GetValue(StateProperty) is IndicatorState previous) previous.Detach();
            box.ClearValue(StateProperty);
            if (!(bool)e.NewValue) return;
            box.SetResourceReference(MotionEnabledProperty, "Motion.Enabled");
            IndicatorState state = new IndicatorState(box);
            box.SetValue(StateProperty, state);
            state.Attach();
        }

        private static void OnMotionChanged(DependencyObject obj, DependencyPropertyChangedEventArgs e)
        {
            if (obj.GetValue(StateProperty) is IndicatorState state && !(bool)e.NewValue) state.Queue(false);
        }

        private sealed class IndicatorState
        {
            private readonly ListBox _box;
            private FrameworkElement _host;
            private Border _indicator;
            private TranslateTransform _translate;
            private Rect _target = Rect.Empty;
            private DpiScale _dpi;
            private int _revision;
            private bool _listening;

            public IndicatorState(ListBox box) { _box = box; }

            public void Attach()
            {
                _box.Loaded += OnLoaded;
                _box.Unloaded += OnUnloaded;
                if (_box.IsLoaded) Start();
            }

            public void Detach()
            {
                Stop();
                _box.Loaded -= OnLoaded;
                _box.Unloaded -= OnUnloaded;
            }

            private void OnLoaded(object sender, RoutedEventArgs e) { Start(); }
            private void OnUnloaded(object sender, RoutedEventArgs e) { Stop(); }

            private void Start()
            {
                if (_listening) return;
                _listening = true;
                _box.SelectionChanged += OnSelectionChanged;
                _box.SizeChanged += OnSizeChanged;
                _box.LayoutUpdated += OnLayoutUpdated;
                ThemeManager.ThemeChanged += OnThemeChanged;
                Queue(false);
            }

            private void Stop()
            {
                ++_revision;
                if (!_listening) return;
                _listening = false;
                _box.SelectionChanged -= OnSelectionChanged;
                _box.SizeChanged -= OnSizeChanged;
                _box.LayoutUpdated -= OnLayoutUpdated;
                ThemeManager.ThemeChanged -= OnThemeChanged;
                _target = Rect.Empty;
            }

            private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
            {
                if (ReferenceEquals(e.OriginalSource, _box)) Queue(true);
            }
            private void OnSizeChanged(object sender, SizeChangedEventArgs e) { Queue(false); }
            private void OnThemeChanged(object sender, EventArgs e) { Queue(false); }
            private void OnLayoutUpdated(object sender, EventArgs e) { Position(false, false); }

            public void Queue(bool animate)
            {
                int revision = ++_revision;
                _box.Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(delegate
                {
                    if (_listening && revision == _revision) Position(animate, true);
                }));
            }

            private void Position(bool animate, bool force)
            {
                if (_box.Template == null) return;
                FrameworkElement host = _box.Template.FindName("PART_IndicatorHost", _box) as FrameworkElement;
                Border indicator = _box.Template.FindName("PART_SelectionIndicator", _box) as Border;
                if (host == null || indicator == null) return;
                if (!ReferenceEquals(indicator, _indicator))
                {
                    _host = host;
                    _indicator = indicator;
                    // 模板内的 Freezable 可能共享并冻结；每个选中块持有自己的可写副本。
                    _translate = (indicator.RenderTransform as TranslateTransform)?.CloneCurrentValue();
                    if (_translate != null) indicator.RenderTransform = _translate;
                    _target = Rect.Empty;
                }
                if (_translate == null) return;
                if (_box.ItemContainerGenerator.ContainerFromIndex(_box.SelectedIndex) is not ListBoxItem item)
                {
                    _indicator.Opacity = 0;
                    _target = Rect.Empty;
                    return;
                }
                if (item.ActualWidth <= 0 || item.ActualHeight <= 0) return;
                Rect target = new Rect(item.TranslatePoint(new Point(), _host), item.RenderSize);
                DpiScale dpi = VisualTreeHelper.GetDpi(_box);
                bool dpiChanged = dpi.DpiScaleX != _dpi.DpiScaleX || dpi.DpiScaleY != _dpi.DpiScaleY;
                if (!force && target == _target && !dpiChanged) return;
                // SelectionChanged 的 Render 请求尚未落地时，不让同帧 LayoutUpdated 抢先跳到终点。
                if (!force && !_target.IsEmpty && !dpiChanged &&
                    target.Size == _target.Size && target.Top == _target.Top && target.Left != _target.Left) return;
                double from = _translate.X;
                bool play = animate && !_target.IsEmpty && !dpiChanged && GetMotionEnabled(_box);
                _dpi = dpi;
                _target = target;
                _translate.BeginAnimation(TranslateTransform.XProperty, null);
                _translate.X = target.X;
                _translate.Y = target.Y;
                _indicator.Width = target.Width;
                _indicator.Height = target.Height;
                _indicator.Opacity = 1;
                if (!play || Math.Abs(from - target.X) < 0.1) return;

                // 总长 200ms：CubicEase 主行程，最后 70ms 以 BackEase(0.15) 小幅收尾。
                // 只动画 RenderTransform，宽高直接赋值，符合 A8。
                DoubleAnimationUsingKeyFrames motion = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromMilliseconds(200),
                    FillBehavior = FillBehavior.Stop
                };
                motion.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                motion.KeyFrames.Add(new EasingDoubleKeyFrame(from + (target.X - from) * 0.88,
                    KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130)), new CubicEase { EasingMode = EasingMode.EaseOut }));
                motion.KeyFrames.Add(new EasingDoubleKeyFrame(target.X,
                    KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)), new BackEase { Amplitude = 0.15, EasingMode = EasingMode.EaseOut }));
                _translate.BeginAnimation(TranslateTransform.XProperty, motion);
            }
        }
    }
}
