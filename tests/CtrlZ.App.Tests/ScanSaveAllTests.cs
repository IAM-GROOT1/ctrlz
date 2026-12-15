// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.App.ViewModels;
using Xunit;

namespace CtrlZ.App.Tests;

public class ScanSaveAllTests
{
    [Theory]
    [InlineData(5, 0, "Saves all 5 apps that have an install source.")]
    [InlineData(5, 2, "Saves all 5 apps that have an install source. 2 apps without a source are left out.")]
    [InlineData(1, 1, "Saves the 1 app that has an install source. 1 app without a source is left out.")]
    public void Save_all_says_what_is_kept_and_what_is_left_out(int with, int without, string expected) =>
        Assert.Equal(expected, ScanViewModel.SaveAllText(with, without));
}
