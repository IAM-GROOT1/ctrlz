// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.IO;
using CtrlZ.App.Services;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using Xunit;

namespace CtrlZ.App.Tests;

/// <summary>Errors that once ended the app, or could, and what must happen instead.</summary>
public class CrashResistanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static Exception Thrown(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new InvalidOperationException("Nothing was thrown.");
    }

    private static Exception OneError() => Thrown(() => throw new ArgumentException("row"));

    private static Exception OtherError() => Thrown(() => throw new IOException("disk"));

    [Fact]
    public void The_first_error_is_shown()
    {
        Assert.Equal(UiErrorAction.Show, new UiErrorGate().Next(OneError(), Now));
    }

    [Fact]
    public void An_error_while_a_message_is_open_never_opens_a_second_one()
    {
        var gate = new UiErrorGate();
        gate.Next(OneError(), Now);

        Assert.Equal(UiErrorAction.LogOnly, gate.Next(OtherError(), Now));
    }

    [Fact]
    public void An_error_on_every_redraw_is_shown_once_and_does_not_fill_the_log()
    {
        var gate = new UiErrorGate();
        Assert.Equal(UiErrorAction.Show, gate.Next(OneError(), Now));
        gate.Closed();

        var rest = Enumerable.Range(0, 1000).Select(_ => gate.Next(OneError(), Now.AddSeconds(1))).ToList();

        Assert.DoesNotContain(UiErrorAction.Show, rest);
        Assert.Equal(5, rest.Count(action => action == UiErrorAction.LogOnly));
    }

    [Fact]
    public void The_same_error_is_shown_again_later_and_a_different_one_right_away()
    {
        var gate = new UiErrorGate();
        gate.Next(OneError(), Now);
        gate.Closed();

        Assert.Equal(UiErrorAction.Show, gate.Next(OtherError(), Now));
        gate.Closed();
        Assert.Equal(UiErrorAction.Show, gate.Next(OneError(), Now.AddMinutes(1)));
    }

    [Theory]
    [InlineData("dzgs}pu")] // hashes to int.MinValue, where Math.Abs throws
    [InlineData("\ud83d")]
    [InlineData("")]
    [InlineData(null)]
    public void Every_name_gets_a_colour_for_its_initials(string? name)
    {
        Assert.NotNull(IconLoader.FallbackBrush(name));
    }

    [Fact]
    public void A_profile_that_cannot_be_saved_is_reported_and_the_list_is_kept()
    {
        var root = Path.Combine(Path.GetTempPath(), "ctrlz-save-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var paths = new AppPaths(root);
            var settings = new SettingsStore(Path.Combine(root, "settings.json"), NullAppLog.Instance);
            var state = new AppState(new ProfileStore(paths, NullAppLog.Instance), settings, settings.Load(), NullAppLog.Instance);
            state.Initialize();
            var failures = new List<Exception>();
            state.SaveFailed += (_, error) => failures.Add(error);
            var file = Directory.GetFiles(paths.Profiles, "*.json").Single();

            File.SetAttributes(file, FileAttributes.ReadOnly);
            var (added, _) = state.AddApps([new AppEntry { Name = "Tool", PackageId = "Some.Tool" }]);
            File.SetAttributes(file, FileAttributes.Normal);

            Assert.Equal(1, added);
            Assert.Single(failures);
            Assert.Equal("Tool", Assert.Single(state.ActiveProfile.Apps).Name);

            // The next change saves both.
            state.AddApps([new AppEntry { Name = "Other", PackageId = "Some.Other" }]);
            Assert.Single(failures);
            Assert.Equal(2, new ProfileStore(paths, NullAppLog.Instance).Load(file).Apps.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
