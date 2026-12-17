// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using Xunit;

namespace CtrlZ.Core.Tests;

/// <summary>Issue #95: an app installed both normally and from the Store gets a row for each copy.</summary>
public class StoreAndDesktopRowsTests
{
    private static ScannedApp Desktop(string location) => new()
    {
        Name = "Spotify", Version = "1.2.3", Source = AppSource.Winget,
        InstallLocation = location, RegistryKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Spotify",
    };

    private static ScannedApp Store() => new()
    {
        Name = "Spotify", Version = "1.2.3", Source = AppSource.MicrosoftStore, IsStoreApp = true,
        InstallLocation = @"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic_1.2.3.0_x64__zpdnekdrzrea0",
        RegistryKey = "SpotifyAB.SpotifyMusic_zpdnekdrzrea0",
    };

    [Fact]
    public void A_normal_copy_and_a_Store_copy_are_two_rows_each_with_its_own_uninstall()
    {
        var merged = AppScanner.MergeStoreApps([Desktop(@"C:\Users\me\AppData\Roaming\Spotify")], [Store()], [], out var storeRows);

        Assert.Equal(1, storeRows);
        Assert.Equal(2, merged.Count);
        var desktop = Assert.Single(merged, app => !app.IsStoreApp);
        var store = Assert.Single(merged, app => app.IsStoreApp);
        Assert.StartsWith(@"HKCU\", desktop.RegistryKey);
        Assert.Equal("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", store.RegistryKey);
    }

    [Fact]
    public void A_registry_entry_inside_the_Store_package_is_the_same_app()
    {
        var merged = AppScanner.MergeStoreApps(
            [Desktop(@"C:\Program Files\WindowsApps\SpotifyAB.SpotifyMusic_1.2.3.0_x64__zpdnekdrzrea0\")], [Store()], [], out var storeRows);

        var only = Assert.Single(merged);
        Assert.Equal(0, storeRows);
        Assert.True(only.IsStoreApp);
        Assert.Equal("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", only.RegistryKey);
    }

    [Fact]
    public void A_registry_entry_without_a_folder_is_not_taken_for_the_Store_copy()
    {
        var merged = AppScanner.MergeStoreApps([Desktop("")], [Store()], [], out _);
        Assert.Equal(2, merged.Count);
    }
}
