// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Services;

namespace CtrlZ.Core.Tests;

public class BrowserRegistryLookupTests
{
    [Theory]
    [InlineData("Mozilla Firefox (AArch64 en-US)", "Firefox")]
    [InlineData("Mozilla Firefox (x64 en-US)", "Firefox")]
    [InlineData("Intel Arc Control", "")]
    [InlineData("Everything Search", "")]
    [InlineData("AMD Ryzen Master", "")]
    [InlineData("Operations Manager", "")]
    [InlineData("Arc", "Arc")]
    [InlineData("Zen Browser (x64 en-US)", "Zen")]
    [InlineData("Naver Whale", "Naver Whale")]
    [InlineData("Google Chrome", "Google Chrome")]
    public void A_program_is_only_a_browser_when_its_name_says_so(string installed, string expected)
    {
        RegistryBrowserInfo[] entries = [new(installed, "1.0", null)];
        var found = BrowserCatalog.Definitions.Where(browser => BrowserRegistryLookup.Match(entries, browser) is not null)
            .Select(browser => browser.DisplayName).ToList();

        Assert.Equal(expected.Length > 0, found.Count > 0);
        Assert.All(found, name => Assert.Contains(expected, name));
        Assert.True(found.Count < 2, string.Join(", ", found));
    }
}
