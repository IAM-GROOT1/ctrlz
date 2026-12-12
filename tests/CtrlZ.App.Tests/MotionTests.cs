// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CtrlZ.App.Controls;
using Xunit;

namespace CtrlZ.App.Tests;

/// <summary>Animations are decoration: whatever happens to them, the final state must be right.</summary>
[Collection(MotionCollection.Name)]
public sealed class MotionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Everything_ends_in_its_final_state(bool animationsOn) => Run(animationsOn, () =>
    {
        var layer = new Border { Opacity = 0 };
        var page = new Border();
        var button = new Border();
        var bar = new ProgressBar { Maximum = 100 };

        Motion.SetShown(layer, true);
        Motion.PlayEnter(page);
        Motion.SetPressed(button, true);
        Motion.SetPressed(button, false);
        Motion.SetValue(bar, 60);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

        Assert.Equal(1, Final(layer, UIElement.OpacityProperty));
        Assert.Equal(1, Final(page, UIElement.OpacityProperty));
        Assert.Equal(0, page.RenderTransform is TranslateTransform move ? Final(move, TranslateTransform.YProperty) : 0);
        Assert.Equal(1, button.RenderTransform is ScaleTransform scale ? Final(scale, ScaleTransform.ScaleXProperty) : 1);
        Assert.Equal(60, Final(bar, ProgressBar.ValueProperty));

        Motion.SetShown(layer, false);
        Motion.SetValue(bar, 0);
        Assert.Equal(0, Final(layer, UIElement.OpacityProperty));
        Assert.Equal(0, bar.Value);
    });

    [Fact]
    public void With_animations_off_a_page_shows_at_once_and_a_button_keeps_its_size() => Run(false, () =>
    {
        var page = new Border();
        Motion.PlayEnter(page);
        Assert.Equal(1, page.Opacity);

        var button = new Border();
        Motion.SetPressed(button, true);
        Assert.False(button.RenderTransform is ScaleTransform);
    });

    private static double Final(DependencyObject target, DependencyProperty property) =>
        (double)((IAnimatable)target).GetAnimationBaseValue(property);

    private static void Run(bool animationsOn, Action test)
    {
        Exception? failure = null;
        var before = Motion.IsOn;
        Motion.IsOn = () => animationsOn;
        try
        {
            var thread = new Thread(() =>
            {
                try
                {
                    test();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
        }
        finally
        {
            Motion.IsOn = before;
        }

        Assert.True(failure is null, failure?.ToString());
    }
}

/// <summary>The animation switch is shared, so nothing else runs while a test replaces it.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MotionCollection
{
    public const string Name = "Motion";
}
