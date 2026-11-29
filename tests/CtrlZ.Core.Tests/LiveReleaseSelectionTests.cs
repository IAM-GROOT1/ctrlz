// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Updates;

namespace CtrlZ.Core.Tests;

/// <summary>
/// Runs only in the end-to-end workflow, which sets CTRLZ_E2E_RELEASES_JSON to a GitHub releases
/// payload (the live API, or one built from the release files). On the machine it runs on, the
/// updater must pick this machine's own build for every kind of copy, and never the other one.
/// Elsewhere it does nothing.
/// </summary>
public class LiveReleaseSelectionTests
{
    [Fact]
    public void A_real_release_offers_this_machine_its_own_build_only()
    {
        var path = Environment.GetEnvironmentVariable("CTRLZ_E2E_RELEASES_JSON");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var expectedVersion = Environment.GetEnvironmentVariable("CTRLZ_E2E_VERSION");
        var release = UpdateService.ParseReleases(File.ReadAllText(path))
            .Single(candidate => candidate.Version.ToString() == expectedVersion);
        var architecture = UpdateAssetSelector.Current;
        var suffix = architecture == UpdateArchitecture.Arm64 ? "-arm64" : string.Empty;
        var other = architecture == UpdateArchitecture.Arm64 ? UpdateArchitecture.X64 : UpdateArchitecture.Arm64;

        Assert.True(UpdateAssetSelector.TrySelect(release, UpdateInstallKind.Portable, architecture, out var portable, out var error), error);
        Assert.True(UpdateAssetSelector.TrySelect(release, UpdateInstallKind.Installed, architecture, out var setup, out error), error);
        Assert.True(UpdateAssetSelector.TrySelectCli(release, architecture, out var cli, out error), error);
        Assert.Equal($"CTRL+Z-Portable-{expectedVersion}{suffix}.exe", portable!.Asset.Name);
        Assert.Equal($"CTRL+Z-Setup-{expectedVersion}{suffix}.exe", setup!.Asset.Name);
        Assert.Equal($"ctrlz-{expectedVersion}{suffix}.exe", cli!.Asset.Name);

        // The other kind is there too, and is only ever picked by a copy of that kind.
        Assert.True(UpdateAssetSelector.TrySelect(release, UpdateInstallKind.Portable, other, out var otherPortable, out error), error);
        Assert.NotEqual(portable.Asset.Name, otherPortable!.Asset.Name);
        Assert.NotNull(UpdateAssetSelector.FindChecksumsAsset(release));

        File.WriteAllText(path + ".selected.txt", string.Join("\n", portable.Asset.Name, setup.Asset.Name, cli.Asset.Name));
    }
}
