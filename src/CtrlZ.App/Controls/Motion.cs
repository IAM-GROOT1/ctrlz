// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace CtrlZ.App.Controls;

/// <summary>
/// The app's small animations in one place. Styles only say what state something is in; this decides
/// how it gets there. With "Animation effects" off in Windows settings, everything changes at once.
/// </summary>
public static class Motion
{
    private const double PressedScale = 0.97;
    private const double EnterDistance = 8;

    private static readonly Duration Quick = TimeSpan.FromMilliseconds(120);
    private static readonly Duration Enter = TimeSpan.FromMilliseconds(190);
    private static readonly Duration Glide = TimeSpan.FromMilliseconds(250);
    private static readonly IEasingFunction Ease = CreateEase();

    /// <summary>Replaced by tests; otherwise the Windows setting.</summary>
    public static Func<bool> IsOn { get; set; } = () => SystemParameters.ClientAreaAnimation;

    // ---- Shown: a layer that fades in and out (hover, selected, check mark) ----

    public static readonly DependencyProperty ShownProperty = DependencyProperty.RegisterAttached(
        "Shown", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnShownChanged));

    public static bool GetShown(DependencyObject element) => (bool)element.GetValue(ShownProperty);
    public static void SetShown(DependencyObject element, bool value) => element.SetValue(ShownProperty, value);

    private static void OnShownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element)
        {
            // Nothing to watch before the element is on screen: it starts in its final state.
            Animate(element, UIElement.OpacityProperty, (bool)e.NewValue ? 1 : 0, Quick, element.IsLoaded);
        }
    }

    // ---- Pressed: a button gives a little under the mouse ----

    public static readonly DependencyProperty PressedProperty = DependencyProperty.RegisterAttached(
        "Pressed", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnPressedChanged));

    public static bool GetPressed(DependencyObject element) => (bool)element.GetValue(PressedProperty);
    public static void SetPressed(DependencyObject element, bool value) => element.SetValue(PressedProperty, value);

    private static void OnPressedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        var pressed = (bool)e.NewValue;
        if (element.RenderTransform is not ScaleTransform { IsFrozen: false } scale)
        {
            if (!pressed || !IsOn())
            {
                return;
            }

            scale = new ScaleTransform(1, 1);
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = scale;
        }

        // If animations are switched off half-way through, a button must still return to full size.
        var to = pressed && IsOn() ? PressedScale : 1;
        Animate(scale, ScaleTransform.ScaleXProperty, to, Quick, true);
        Animate(scale, ScaleTransform.ScaleYProperty, to, Quick, true);
    }

    // ---- HoverBrush: the colour a button style uses under the mouse ----

    public static readonly DependencyProperty HoverBrushProperty = DependencyProperty.RegisterAttached(
        "HoverBrush", typeof(Brush), typeof(Motion), new PropertyMetadata(null));

    public static Brush? GetHoverBrush(DependencyObject element) => (Brush?)element.GetValue(HoverBrushProperty);
    public static void SetHoverBrush(DependencyObject element, Brush? value) => element.SetValue(HoverBrushProperty, value);

    // ---- EnterOnLoad: a dialog's content slides in once ----

    public static readonly DependencyProperty EnterOnLoadProperty = DependencyProperty.RegisterAttached(
        "EnterOnLoad", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnEnterOnLoadChanged));

    public static bool GetEnterOnLoad(DependencyObject element) => (bool)element.GetValue(EnterOnLoadProperty);
    public static void SetEnterOnLoad(DependencyObject element, bool value) => element.SetValue(EnterOnLoadProperty, value);

    private static void OnEnterOnLoadChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element)
        {
            element.Loaded -= OnEnterLoaded;
            if ((bool)e.NewValue)
            {
                element.Loaded += OnEnterLoaded;
            }
        }
    }

    private static void OnEnterLoaded(object sender, RoutedEventArgs e) => PlayEnter((FrameworkElement)sender);

    // ---- FadeOnShow: a message or panel that appears fades in ----

    public static readonly DependencyProperty FadeOnShowProperty = DependencyProperty.RegisterAttached(
        "FadeOnShow", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnFadeOnShowChanged));

    public static bool GetFadeOnShow(DependencyObject element) => (bool)element.GetValue(FadeOnShowProperty);
    public static void SetFadeOnShow(DependencyObject element, bool value) => element.SetValue(FadeOnShowProperty, value);

    private static void OnFadeOnShowChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element)
        {
            element.IsVisibleChanged -= OnVisibleChanged;
            if ((bool)e.NewValue)
            {
                element.IsVisibleChanged += OnVisibleChanged;
            }
        }
    }

    private static void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            var element = (FrameworkElement)sender;
            Set(element, UIElement.OpacityProperty, IsOn() ? 0 : 1);
            Animate(element, UIElement.OpacityProperty, 1, Enter, true);
        }
    }

    // ---- Value: a progress bar that glides forward ----

    public static readonly DependencyProperty ValueProperty = DependencyProperty.RegisterAttached(
        "Value", typeof(double), typeof(Motion), new PropertyMetadata(0d, OnValueChanged));

    public static double GetValue(DependencyObject element) => (double)element.GetValue(ValueProperty);
    public static void SetValue(DependencyObject element, double value) => element.SetValue(ValueProperty, value);

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is RangeBase bar)
        {
            // Only forward: a bar that starts over jumps back instead of running in reverse.
            var value = (double)e.NewValue;
            Animate(bar, RangeBase.ValueProperty, value, Glide, bar.IsVisible && value > bar.Value);
        }
    }

    /// <summary>Fades and lifts a page or a dialog's content into place.</summary>
    public static void PlayEnter(FrameworkElement element)
    {
        if (!IsOn())
        {
            Set(element, UIElement.OpacityProperty, 1);
            if (element.RenderTransform is TranslateTransform { IsFrozen: false } still)
            {
                Set(still, TranslateTransform.YProperty, 0);
            }

            return;
        }

        if (element.RenderTransform is not TranslateTransform { IsFrozen: false } move)
        {
            move = new TranslateTransform();
            element.RenderTransform = move;
        }

        Set(element, UIElement.OpacityProperty, 0);
        Set(move, TranslateTransform.YProperty, EnterDistance);

        // Started after the new content is laid out. Building a page takes longer than a frame, and
        // an animation that is already running would be half over before anything is drawn.
        element.Dispatcher.BeginInvoke(() =>
        {
            Animate(element, UIElement.OpacityProperty, 1, Enter, true);
            Animate(move, TranslateTransform.YProperty, 0, Enter, true);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Moves from wherever the value is now, so a change of mind half-way never jumps. The final value
    /// is also the property's own value, so nothing depends on the animation finishing.
    /// </summary>
    private static void Animate(DependencyObject target, DependencyProperty property, double to, Duration duration, bool visible)
    {
        var from = (double)target.GetValue(property);
        Set(target, property, to);
        if (visible && from != to && IsOn())
        {
            ((IAnimatable)target).BeginAnimation(property,
                new DoubleAnimation(from, to, duration) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop });
        }
    }

    private static void Set(DependencyObject target, DependencyProperty property, double value)
    {
        ((IAnimatable)target).BeginAnimation(property, null);
        target.SetValue(property, value);
    }

    private static IEasingFunction CreateEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }
}
