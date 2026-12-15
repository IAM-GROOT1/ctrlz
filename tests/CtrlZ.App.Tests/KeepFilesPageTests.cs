// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Globalization;
using System.IO;
using CtrlZ.App.Services;
using CtrlZ.App.ViewModels;
using CtrlZ.Core.Safety;
using Xunit;

namespace CtrlZ.App.Tests;

/// <summary>The three steps of the Ready to wipe page.</summary>
[Collection(nameof(DataFolderCollection))]
public class KeepFilesPageTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Theory]
    [InlineData(1, 10, 100, null)]
    [InlineData(10, 0, 100, null)]
    [InlineData(10, 100, 100, null)]
    [InlineData(10, 50, 100, "less than a minute left")]
    [InlineData(60, 10, 100, "about 9 min left")]
    [InlineData(600, 5, 100, "about 3.2 h left")]
    public void Time_left_waits_for_a_real_speed_and_uses_whole_steps(int seconds, long done, long total, string? expected) =>
        Assert.Equal(expected?.Replace(".", CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator),
            ReadinessViewModel.TimeLeft(TimeSpan.FromSeconds(seconds), done, total));

    [Fact]
    public void A_drive_that_is_plugged_in_appears_and_the_choice_stays()
    {
        WithPage(page =>
        {
            page.ShowDrives([]);
            Assert.True(page.HasNoTargets);

            var disk = new CopyDrive(@"D:\", "Data", 10 * Gb, 100 * Gb, Removable: false);
            page.ShowDrives([disk]);
            Assert.False(page.HasNoTargets);
            Assert.True(Assert.Single(page.Targets).IsChosen);

            page.ShowDrives([new CopyDrive(@"E:\", "", 5 * Gb, 64 * Gb, Removable: true), disk]);
            Assert.Equal(["USB drive (E:)", "Data (D:)"], page.Targets.Select(row => row.Title));
            Assert.Equal(@"D:\", page.Targets.Single(row => row.IsChosen).Path);

            // Nothing new: the rows stay the same objects, so the keyboard focus is not lost.
            var rows = page.Targets.ToList();
            page.ShowDrives([new CopyDrive(@"E:\", "", 5 * Gb, 64 * Gb, Removable: true), disk]);
            Assert.True(rows.SequenceEqual(page.Targets));

            // Pulled out again while chosen: no other one is chosen behind the user's back.
            page.ShowDrives([new CopyDrive(@"E:\", "", 5 * Gb, 64 * Gb, Removable: true)]);
            Assert.False(Assert.Single(page.Targets).IsChosen);
        });
    }

    [Fact]
    public void A_place_the_reinstall_could_erase_is_marked_and_never_chosen_for_the_user()
    {
        WithPage(page =>
        {
            var partition = new CopyDrive(@"D:\", "Data", 10 * Gb, 100 * Gb, Removable: false, CopyRisk.SameDisk);
            page.ShowDrives([partition, new CopyDrive(@"G:\", "Cloud", 10 * Gb, 100 * Gb, Removable: false, CopyRisk.Unknown)]);
            Assert.All(page.Targets, row => Assert.False(row.IsChosen));
            Assert.Contains("Same disk as Windows", page.Targets[0].Warning);
            Assert.Contains("Virtual or cloud", page.Targets[1].ToString());

            page.ShowDrives([new CopyDrive(@"E:\", "", 5 * Gb, 64 * Gb, Removable: true), partition]);
            Assert.Equal(@"E:\", page.Targets.Single(row => row.IsChosen).Path);
        });
    }

    [Fact]
    public void The_steps_along_the_top_follow_the_page()
    {
        WithPage(page =>
        {
            Assert.True(page.Steps[0].IsCurrent);
            page.Step = 2;
            Assert.True(page.Steps[0].IsDone);
            Assert.True(page.Steps[1].IsCurrent);
            page.Step = 3;
            Assert.True(page.Steps[2].IsCurrent);
            page.Outcome = KeepOutcome.Done;
            Assert.All(page.Steps, step => Assert.True(step.IsDone));
            page.Outcome = KeepOutcome.Attention;
            Assert.False(page.Steps[2].IsDone);
        });
    }

    [Fact]
    public void Back_works_while_the_drives_are_being_watched()
    {
        WithPage(page =>
        {
            page.KeepFolders = [new KeepFolderRow("Music", "Music", @"C:\Music", isSelected: true)];
            page.GoToStepCommand.Execute("2");
            Assert.Equal(2, page.Step);
            Assert.True(page.GoToStepCommand.CanExecute("1"));
            page.GoToStepCommand.Execute("1");
            Assert.Equal(1, page.Step);
        });
    }

    private static void WithPage(Action<ReadinessViewModel> check)
    {
        var folder = Directory.CreateTempSubdirectory("ctrlz-keep-files-").FullName;
        var previous = Environment.GetEnvironmentVariable("CTRLZ_DATA_DIR");
        try
        {
            File.WriteAllText(Path.Combine(folder, "settings.json"), """{"language":"en"}""");
            Environment.SetEnvironmentVariable("CTRLZ_DATA_DIR", folder);
            using var services = AppServices.Create();
            check(new ReadinessViewModel(services, new DialogService(), null!));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CTRLZ_DATA_DIR", previous);
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }
}
