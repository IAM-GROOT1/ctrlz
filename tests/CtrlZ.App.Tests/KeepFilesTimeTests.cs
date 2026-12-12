// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.App.ViewModels;
using Xunit;

namespace CtrlZ.App.Tests;

public class KeepFilesTimeTests
{
    [Theory]
    [InlineData(1, 10, 100, null)]
    [InlineData(10, 0, 100, null)]
    [InlineData(10, 100, 100, null)]
    [InlineData(10, 50, 100, "less than a minute left")]
    [InlineData(60, 10, 100, "about 9 min left")]
    [InlineData(600, 5, 100, "about 3.2 h left")]
    public void Time_left_waits_for_a_real_speed_and_uses_whole_steps(int seconds, long done, long total, string? expected) =>
        Assert.Equal(expected?.Replace(".", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator),
            ReadinessViewModel.TimeLeft(TimeSpan.FromSeconds(seconds), done, total));
}
