// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.App.ViewModels;
using Xunit;

namespace CtrlZ.App.Tests;

public class BulkUninstallTextTests
{
    [Fact]
    public void The_question_names_every_app_and_what_is_left_out()
    {
        var text = ScanViewModel.BulkQuestion(["7-Zip", "VLC"], ["Locked"], hasStoreApps: false);
        Assert.Contains("To be uninstalled:\n• 7-Zip\n• VLC", text);
        Assert.EndsWith("cannot uninstall them:\n• Locked", text);
        Assert.DoesNotContain("Store", text);
        Assert.DoesNotContain("Left out", ScanViewModel.BulkQuestion(["VLC"], [], hasStoreApps: true));
    }

    [Fact]
    public void The_result_says_what_is_gone_and_what_is_not()
    {
        Assert.Equal("Uninstalled: 3 of 3.", ScanViewModel.BulkResult(3, [], false, false));
        Assert.Equal("Uninstalled: 2 of 2. Restart Windows to finish.", ScanViewModel.BulkResult(2, [], true, false));
        Assert.StartsWith("Uninstalled: 1 of 2. You stopped the rest.", ScanViewModel.BulkResult(1, ["VLC"], false, true));
        Assert.Contains("Still installed: a, b, c, d, e, +2.", ScanViewModel.BulkResult(0, ["a", "b", "c", "d", "e", "f", "g"], false, false));
    }
}
