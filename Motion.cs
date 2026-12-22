using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Islet;

/// Short movements that run once and stop, so a still island costs nothing. All of them end exactly where the layout put things.
public static class Motion
{
    /// Follows Windows' animation setting until the user picks for themselves.
    public static bool On => Store.Data.Settings.Motion ?? SystemParameters.ClientAreaAnimation;

    static DoubleAnimation Move(double from, double to, int ms, IEasingFunction? ease = null) =>
        new(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease ?? new QuinticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop };

    static T Own<T>(FrameworkElement e) where T : Transform, new()
    {
        if (e.RenderTransform is T { IsFrozen: false } t) return t;
        e.RenderTransformOrigin = new(0.5, 0.5);
        e.RenderTransform = t = new T();
        return t;
    }

    /// Glides into place from an offset.
    public static void Slide(FrameworkElement e, double x, double y, int ms = 240, bool fade = true)
    {
        if (!On || !e.IsVisible) return;
        var t = Own<TranslateTransform>(e);
        t.BeginAnimation(TranslateTransform.XProperty, x == 0 ? null : Move(x, 0, ms));
        t.BeginAnimation(TranslateTransform.YProperty, y == 0 ? null : Move(y, 0, ms));
        if (fade) e.BeginAnimation(UIElement.OpacityProperty, Move(0, 1, ms * 3 / 4, new SineEase()));
    }

    /// Grows into place with a small bounce.
    public static void Pop(FrameworkElement e, double from = 0.86, int ms = 320)
    {
        if (!On || !e.IsVisible) return;
        var t = Own<ScaleTransform>(e);
        var ease = new BackEase { Amplitude = 0.5, EasingMode = EasingMode.EaseOut };
        t.BeginAnimation(ScaleTransform.ScaleXProperty, Move(from, 1, ms, ease));
        t.BeginAnimation(ScaleTransform.ScaleYProperty, Move(from, 1, ms, ease));
        e.BeginAnimation(UIElement.OpacityProperty, Move(0, 1, ms / 2, new SineEase()));
    }

    /// Rings like a bell, for alerts.
    public static void Ring(FrameworkElement e)
    {
        if (!On || !e.IsVisible) return;
        var t = Own<RotateTransform>(e);
        e.RenderTransformOrigin = new(0.5, 0.1);
        var a = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop, BeginTime = TimeSpan.FromMilliseconds(250) };
        var (at, side) = (0, 1);
        foreach (var angle in new[] { 0, 18, 15, 11, 7, 3, 0 })
        {
            a.KeyFrames.Add(new EasingDoubleKeyFrame(angle * side, TimeSpan.FromMilliseconds(at), new SineEase { EasingMode = EasingMode.EaseInOut }));
            (at, side) = (at + 95, -side);
        }
        t.BeginAnimation(RotateTransform.AngleProperty, a);
    }

    static void Press(FrameworkElement e, bool down)
    {
        if (down ? !On : e.RenderTransform is not ScaleTransform { IsFrozen: false, ScaleX: < 1 }) return;
        var t = Own<ScaleTransform>(e);
        var a = Move(t.ScaleX, down ? 0.94 : 1, down ? 80 : 180);
        if (down) a.FillBehavior = FillBehavior.HoldEnd; // stays pressed until the button is let go
        t.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        t.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    /// Buttons give a little when pressed and switches slide, in every Islet window.
    public static void Attach()
    {
        foreach (var type in new[] { typeof(Button), typeof(RadioButton) })
        {
            EventManager.RegisterClassHandler(type, UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((s, _) => Press((FrameworkElement)s, true)));
            EventManager.RegisterClassHandler(type, UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((s, _) => Press((FrameworkElement)s, false)));
            EventManager.RegisterClassHandler(type, UIElement.LostMouseCaptureEvent, new MouseEventHandler((s, _) => Press((FrameworkElement)s, false)));
            EventManager.RegisterClassHandler(type, UIElement.MouseLeaveEvent, new MouseEventHandler((s, _) => Press((FrameworkElement)s, false)));
        }
        var flip = new RoutedEventHandler((s, _) =>
        {
            var c = (CheckBox)s;
            if (c.Template?.FindName("K", c) is FrameworkElement knob) Slide(knob, c.IsChecked == true ? -16 : 16, 0, 200, false);
        });
        EventManager.RegisterClassHandler(typeof(CheckBox), ToggleButton.CheckedEvent, flip);
        EventManager.RegisterClassHandler(typeof(CheckBox), ToggleButton.UncheckedEvent, flip);
    }
}
