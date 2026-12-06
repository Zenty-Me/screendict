using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ScreenDict.UI.Popup
{
    /// <summary>
    /// Short, interruptible motion for the WPF content. Every entry point is a no-op
    /// when the user turned off client-area animations, except the spinner which is
    /// loading feedback.
    /// </summary>
    internal static class WpfMotion
    {
        private const double EnterMilliseconds = 150d;
        private const double TintMilliseconds = 150d;
        private const double ScrollMilliseconds = 150d;
        private const double SpinSeconds = 0.9d;
        private const double EnterOffsetPx = 4d;

        private static readonly CubicEase EaseOut = CreateEase();

        private static readonly DependencyProperty ScrollTargetProperty =
            DependencyProperty.RegisterAttached("ScrollTarget", typeof(double), typeof(WpfMotion),
                new FrameworkPropertyMetadata(double.NaN));

        // ScrollViewer.VerticalOffset is animation-prohibited, so the animated value lives here
        // and is pushed into the viewer on every tick.
        private static readonly DependencyProperty ScrollOffsetProperty =
            DependencyProperty.RegisterAttached("ScrollOffset", typeof(double), typeof(WpfMotion),
                new FrameworkPropertyMetadata(0d, OnScrollOffsetChanged));

        private static readonly DependencyProperty ScrollHookedProperty =
            DependencyProperty.RegisterAttached("ScrollHooked", typeof(bool), typeof(WpfMotion),
                new FrameworkPropertyMetadata(false));

        private static readonly DependencyProperty ScrollRetryProperty =
            DependencyProperty.RegisterAttached("ScrollRetry", typeof(bool), typeof(WpfMotion),
                new FrameworkPropertyMetadata(false));

        private static readonly DependencyProperty ScrollAnimatingProperty =
            DependencyProperty.RegisterAttached("ScrollAnimating", typeof(bool), typeof(WpfMotion),
                new FrameworkPropertyMetadata(false));

        // The clock driving ScrollOffsetProperty. Detaching it (cancel or a newer scroll) leaves
        // it running, so its Completed handler must know it no longer owns the offset.
        private static readonly DependencyProperty ScrollClockProperty =
            DependencyProperty.RegisterAttached("ScrollClock", typeof(AnimationClock), typeof(WpfMotion),
                new FrameworkPropertyMetadata(null));

        internal static bool AnimationsEnabled
        {
            get { return SystemParameters.ClientAreaAnimation; }
        }

        /// <summary>150ms fade plus a 4 physical pixel rise. Takes over RenderTransform.</summary>
        internal static void Enter(FrameworkElement visual)
        {
            if (visual == null) return;

            visual.Opacity = 1d;
            var translate = visual.RenderTransform as TranslateTransform;
            if (translate == null)
            {
                translate = new TranslateTransform();
                visual.RenderTransform = translate;
            }
            translate.Y = 0d;

            if (!AnimationsEnabled) return;

            double offset = OffsetDip(visual);
            var fade = new DoubleAnimation(0d, 1d, TimeSpan.FromMilliseconds(EnterMilliseconds));
            fade.EasingFunction = EaseOut;
            fade.FillBehavior = FillBehavior.Stop;
            visual.BeginAnimation(UIElement.OpacityProperty, fade);

            var slide = new DoubleAnimation(offset, 0d, TimeSpan.FromMilliseconds(EnterMilliseconds));
            slide.EasingFunction = EaseOut;
            slide.FillBehavior = FillBehavior.Stop;
            translate.BeginAnimation(TranslateTransform.YProperty, slide);
        }

        /// <summary>Crossfades a private brush to another tone; frozen brushes are ignored.</summary>
        internal static void Tint(SolidColorBrush brush, UiTone to)
        {
            if (brush == null || brush.IsFrozen) return;

            Color target = WpfTheme.WpfColor(to);
            Color from = brush.Color;
            brush.Color = target;
            if (!AnimationsEnabled || from == target) return;

            var tint = new ColorAnimation(from, target, TimeSpan.FromMilliseconds(TintMilliseconds));
            tint.EasingFunction = EaseOut;
            tint.FillBehavior = FillBehavior.Stop;
            brush.BeginAnimation(SolidColorBrush.ColorProperty, tint);
        }

        /// <summary>Continuous linear rotation while loading; stops the clock when done.</summary>
        internal static void SetSpinning(FrameworkElement visual, bool running)
        {
            if (visual == null) return;

            var rotate = visual.RenderTransform as RotateTransform;
            if (running)
            {
                if (rotate == null)
                {
                    rotate = new RotateTransform();
                    visual.RenderTransformOrigin = new Point(0.5d, 0.5d);
                    visual.RenderTransform = rotate;
                }
                if (!AnimationsEnabled || rotate.HasAnimatedProperties) return;

                var spin = new DoubleAnimation(0d, 360d, TimeSpan.FromSeconds(SpinSeconds));
                spin.RepeatBehavior = RepeatBehavior.Forever;
                rotate.BeginAnimation(RotateTransform.AngleProperty, spin);
                return;
            }

            if (rotate == null) return;
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rotate.Angle = 0d;
        }

        /// <summary>Eased vertical scroll; a new target replaces the running animation.</summary>
        internal static void ScrollTo(ScrollViewer viewer, double targetDip)
        {
            if (viewer == null || double.IsNaN(targetDip)) return;

            double target = targetDip;
            double max = viewer.ScrollableHeight;
            if (max < 0d) max = 0d;
            if (target < 0d) target = 0d;
            if (target > max) target = max;

            // Content was just rebuilt, so the viewer has no measured extent yet. Clamping to 0
            // here would silently swallow the scroll; retry once after the next layout pass.
            if (max <= 0d && targetDip > 0d && !(bool)viewer.GetValue(ScrollRetryProperty))
            {
                viewer.SetValue(ScrollRetryProperty, true);
                EventHandler retry = null;
                retry = delegate
                {
                    viewer.LayoutUpdated -= retry;
                    viewer.SetValue(ScrollRetryProperty, false);
                    ScrollTo(viewer, targetDip);
                };
                viewer.LayoutUpdated += retry;
                return;
            }

            if (!AnimationsEnabled)
            {
                StopScroll(viewer);
                viewer.ScrollToVerticalOffset(target);
                return;
            }

            HookScroll(viewer);
            viewer.SetValue(ScrollTargetProperty, target);

            var scroll = new DoubleAnimation(viewer.VerticalOffset, target, TimeSpan.FromMilliseconds(ScrollMilliseconds));
            scroll.EasingFunction = EaseOut;
            scroll.FillBehavior = FillBehavior.HoldEnd;

            AnimationClock clock = scroll.CreateClock();
            clock.Completed += delegate
            {
                // A cancel or a newer scroll already detached this clock; committing its stale
                // target here would jump the viewer away from where the user put it.
                if (!object.ReferenceEquals(viewer.GetValue(ScrollClockProperty), clock)) return;
                // Move the base value first so dropping the held animation changes nothing.
                viewer.SetValue(ScrollOffsetProperty, target);
                viewer.BeginAnimation(ScrollOffsetProperty, null);
                viewer.ScrollToVerticalOffset(target);
                viewer.SetValue(ScrollClockProperty, null);
                viewer.SetValue(ScrollAnimatingProperty, false);
            };
            viewer.ApplyAnimationClock(ScrollOffsetProperty, clock);
            viewer.SetValue(ScrollClockProperty, clock);
            viewer.SetValue(ScrollAnimatingProperty, true);
        }

        /// <summary>True while the eased scroll clock is driving the viewer.</summary>
        internal static bool IsScrollAnimating(ScrollViewer viewer)
        {
            return viewer != null && (bool)viewer.GetValue(ScrollAnimatingProperty);
        }

        /// <summary>
        /// Stops a running scroll where it currently is. The pending target is dropped rather
        /// than committed, so the user's own page or thumb move is not undone afterwards.
        /// </summary>
        internal static void CancelScroll(ScrollViewer viewer)
        {
            if (viewer == null || !(bool)viewer.GetValue(ScrollAnimatingProperty)) return;

            double current = viewer.VerticalOffset;
            viewer.SetValue(ScrollOffsetProperty, current);
            viewer.BeginAnimation(ScrollOffsetProperty, null);
            viewer.SetValue(ScrollTargetProperty, double.NaN);
            viewer.SetValue(ScrollClockProperty, null);
            viewer.SetValue(ScrollAnimatingProperty, false);
        }

        private static void OnScrollOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var viewer = d as ScrollViewer;
            if (viewer == null) return;
            double offset = (double)e.NewValue;
            if (double.IsNaN(offset)) return;
            viewer.ScrollToVerticalOffset(offset);
        }

        private static void StopScroll(ScrollViewer viewer)
        {
            double pending = (double)viewer.GetValue(ScrollTargetProperty);
            if (!double.IsNaN(pending))
            {
                viewer.SetValue(ScrollOffsetProperty, pending);
                viewer.ScrollToVerticalOffset(pending);
            }
            viewer.BeginAnimation(ScrollOffsetProperty, null);
            viewer.SetValue(ScrollClockProperty, null);
            viewer.SetValue(ScrollAnimatingProperty, false);
        }

        private static void HookScroll(ScrollViewer viewer)
        {
            if ((bool)viewer.GetValue(ScrollHookedProperty)) return;
            viewer.SetValue(ScrollHookedProperty, true);

            viewer.Unloaded += delegate
            {
                viewer.BeginAnimation(ScrollOffsetProperty, null);
                viewer.SetValue(ScrollClockProperty, null);
                viewer.SetValue(ScrollAnimatingProperty, false);
            };

            // A scrollbar press (track page or thumb drag) takes over from the wheel animation
            // right where it is; paging to the wheel's pending target would visibly jump.
            viewer.PreviewMouseLeftButtonDown += delegate
            {
                CancelScroll(viewer);
            };

            // User input wins: commit the pending target, then let the viewer scroll normally.
            viewer.PreviewMouseWheel += delegate
            {
                if (!viewer.HasAnimatedProperties) return;
                StopScroll(viewer);
            };
        }

        private static double OffsetDip(FrameworkElement visual)
        {
            try
            {
                DpiScale dpi = VisualTreeHelper.GetDpi(visual);
                if (dpi.DpiScaleY > 0.01d) return EnterOffsetPx / dpi.DpiScaleY;
            }
            catch (Exception)
            {
                // Disconnected visual: fall through to DIP-as-pixels.
            }
            return EnterOffsetPx;
        }

        private static CubicEase CreateEase()
        {
            var ease = new CubicEase();
            ease.EasingMode = EasingMode.EaseOut;
            ease.Freeze();
            return ease;
        }
    }
}