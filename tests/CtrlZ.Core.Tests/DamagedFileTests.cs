// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Safety;
using CtrlZ.Core.Services;
using Xunit;

namespace CtrlZ.Core.Tests;

/// <summary>Saved files that were cut off or edited by hand must never break the page that reads them.</summary>
public class DamagedFileTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "ctrlz-damaged-" + Guid.NewGuid().ToString("n") + ".json");

    public void Dispose() => File.Delete(_file);

    private string Write(string text)
    {
        File.WriteAllText(_file, text);
        return _file;
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"items\":null,\"profileSnapshot\":null}")]
    [InlineData("{\"items\":[null],\"profileSnapshot\":{\"id\":null,\"name\":null,\"apps\":null}}")]
    [InlineData("{\"items\":[{\"appId\":\"a\",\"name\":\"A\"}],\"profileSnapshot\":{\"apps\":[null,{\"id\":\"a\",\"name\":\"A\"}]}}")]
    public void A_damaged_install_state_is_ignored_or_repaired(string json)
    {
        var state = new InstallStateStore(Write(json), NullAppLog.Instance).Load();

        if (state is not null)
        {
            Assert.DoesNotContain(null, state.Items);
            _ = state.HasUnfinishedWork;
            if (state.ProfileSnapshot is { } profile)
            {
                Assert.DoesNotContain(null, profile.Apps);
                Assert.False(string.IsNullOrWhiteSpace(profile.Id));
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"handledChecks\":null,\"ignoredChecks\":null,\"ignoredDriftKeys\":null,\"folderCopies\":null}")]
    public void A_damaged_safety_file_gives_usable_lists(string json)
    {
        var state = new SafetyStateStore(Write(json), NullAppLog.Instance).Load();

        Assert.NotNull(state.HandledChecks);
        Assert.NotNull(state.IgnoredChecks);
        Assert.NotNull(state.IgnoredDriftKeys);
        Assert.NotNull(state.FolderCopies);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"windowWidth\":\"wide\"}")]
    public void Damaged_settings_fall_back_to_the_defaults(string json)
    {
        Assert.Equal(new AppSettings().WindowWidth, new SettingsStore(Write(json), NullAppLog.Instance).Load().WindowWidth);
    }

    [Fact]
    public void A_profile_with_empty_entries_and_repeated_ids_still_works()
    {
        var profile = new AppProfile
        {
            Id = null!,
            Apps = [null!, new AppEntry { Id = "a", Name = "First" }, new AppEntry { Id = "a", Name = "Second" }]
        };

        profile.Normalize();

        Assert.False(string.IsNullOrWhiteSpace(profile.Id));
        Assert.Equal(2, profile.Apps.Count);
        Assert.Equal("First", profile.AppsById()["a"].Name);
    }
}
