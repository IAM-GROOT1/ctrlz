// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.IO;
using CtrlZ.App.Services;
using CtrlZ.App.ViewModels;
using Xunit;

namespace CtrlZ.App.Tests;

/// <summary>
/// The Profile box in My Apps must name the profile whose apps are listed. It once kept the
/// previous one after a new profile was made, so Delete would have removed the wrong profile.
/// </summary>
[Collection(nameof(DataFolderCollection))]
public class OpenProfileSelectionTests
{
    [Fact]
    public void A_new_profile_is_the_selected_one()
    {
        var folder = Directory.CreateTempSubdirectory("ctrlz-open-profile-").FullName;
        var previous = Environment.GetEnvironmentVariable("CTRLZ_DATA_DIR");
        try
        {
            File.WriteAllText(Path.Combine(folder, "settings.json"), """{"language":"en"}""");
            Environment.SetEnvironmentVariable("CTRLZ_DATA_DIR", folder);
            using var services = AppServices.Create();
            var page = new MyAppsViewModel(services, new DialogService(), null!);
            var first = page.SelectedProfile!.Id;

            var created = services.State.CreateProfile("From a scan");
            page.ReloadIfActive();

            Assert.NotEqual(first, created.Id);
            Assert.Equal(created.Id, page.SelectedProfile?.Id);

            // Picking a profile in the box still opens it.
            page.SelectedProfile = page.Profiles.Single(profile => profile.Id == first);
            Assert.Equal(first, services.State.ActiveProfile.Id);
            page.ReloadIfActive();
            Assert.Equal(first, page.SelectedProfile?.Id);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CTRLZ_DATA_DIR", previous);
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }
}
