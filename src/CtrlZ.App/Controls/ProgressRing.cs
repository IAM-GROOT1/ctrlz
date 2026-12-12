// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CtrlZ.App.Controls;

/// <summary>
/// A progress bar drawn as a circle, starting at the top. It is a <see cref="ProgressBar"/>, so
/// screen readers and <see cref="Motion"/> treat it like any other one.
/// </summary>
public sealed class ProgressRing : ProgressBar
{
    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness), typeof(double), typeof(ProgressRing),
        new FrameworkPropertyMetadata(14d, FrameworkPropertyMetadataOptions.AffectsRender));

    static ProgressRing()
    {
        ValueProperty.OverrideMetadata(typeof(ProgressRing),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    }

    public ProgressRing() => Template = null;

    public double Thickness
    {
        get => (double)GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var radius = (Math.Min(ActualWidth, ActualHeight) - Thickness) / 2;
        if (radius <= 0)
        {
            return;
        }

        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        drawing.DrawEllipse(null, new Pen(Background, Thickness), center, radius, radius);

        var share = Maximum > Minimum ? Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1) : 0;
        if (share <= 0)
        {
            return;
        }

        var pen = new Pen(Foreground, Thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (share >= 0.9999)
        {
            // An arc that ends where it starts draws nothing.
            drawing.DrawEllipse(null, pen, center, radius, radius);
            return;
        }

        var angle = share * 2 * Math.PI;
        var figure = new PathFigure { StartPoint = new Point(center.X, center.Y - radius) };
        figure.Segments.Add(new ArcSegment(
            new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle)),
            new Size(radius, radius), 0, share > 0.5, SweepDirection.Clockwise, isStroked: true));
        drawing.DrawGeometry(null, pen, new PathGeometry([figure]));
    }
}
