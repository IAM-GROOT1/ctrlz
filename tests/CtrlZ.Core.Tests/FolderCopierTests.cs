// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Safety;

namespace CtrlZ.Core.Tests;

public class FolderCopierTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 15, 30, 0, TimeSpan.Zero);

    private static FolderCopier Copier() => new(() => Now);

    [Fact]
    public void A_copy_goes_into_a_new_folder_and_leaves_the_originals_alone()
    {
        using var temp = new TestDirectory();
        temp.Write("pc/Desktop/a.txt", "a");
        temp.Write("pc/Desktop/sub/b.txt", "bb");
        temp.Write("pc/Documents/c.txt", "ccc");
        Directory.CreateDirectory(temp.PathOf("usb"));
        var before = Directory.GetFiles(temp.PathOf("pc"), "*", SearchOption.AllDirectories).Length;

        var report = Copier().Copy(
            [new FolderToCopy("Desktop", "Desktop", temp.PathOf("pc", "Desktop")), new FolderToCopy("Documents", "Documents", temp.PathOf("pc", "Documents"))],
            temp.PathOf("usb"), "HOME-PC");

        Assert.False(report.Cancelled);
        Assert.Equal(temp.PathOf("usb", "CTRL+Z folders HOME-PC 2026-11-29 1530"), report.Destination);
        Assert.Equal(3, report.Files);
        Assert.Equal(6, report.Bytes);
        Assert.Equal("bb", File.ReadAllText(Path.Combine(report.Destination, "Desktop", "sub", "b.txt")));
        Assert.Equal("ccc", File.ReadAllText(Path.Combine(report.Destination, "Documents", "c.txt")));
        Assert.True(File.Exists(Path.Combine(report.Destination, FolderCopier.ManifestName)));
        Assert.Equal(before, Directory.GetFiles(temp.PathOf("pc"), "*", SearchOption.AllDirectories).Length);
        Assert.Equal(6, FolderCopier.Measure(temp.PathOf("pc")));
    }

    [Fact]
    public void A_second_copy_never_writes_into_the_first()
    {
        using var temp = new TestDirectory();
        temp.Write("pc/Desktop/a.txt", "a");
        Directory.CreateDirectory(temp.PathOf("usb"));
        var folders = new[] { new FolderToCopy("Desktop", "Desktop", temp.PathOf("pc", "Desktop")) };

        var first = Copier().Copy(folders, temp.PathOf("usb"), "PC");
        var second = Copier().Copy(folders, temp.PathOf("usb"), "PC");

        Assert.NotEqual(first.Destination, second.Destination);
        Assert.EndsWith("(2)", second.Destination);
    }

    [Fact]
    public void Putting_back_adds_missing_files_and_never_replaces_one()
    {
        using var temp = new TestDirectory();
        temp.Write("pc/Desktop/a.txt", "old a");
        temp.Write("pc/Desktop/sub/b.txt", "b");
        Directory.CreateDirectory(temp.PathOf("usb"));
        var copy = Copier().Copy([new FolderToCopy("Desktop", "Desktop", temp.PathOf("pc", "Desktop"))], temp.PathOf("usb"), "PC");

        // After the reinstall: a new Desktop with its own a.txt.
        Directory.Delete(temp.PathOf("pc"), recursive: true);
        temp.Write("new/Desktop/a.txt", "new a");

        var report = Copier().PutBack(copy.Destination, new Dictionary<string, string> { ["Desktop"] = temp.PathOf("new", "Desktop") });

        Assert.Equal("new a", File.ReadAllText(temp.PathOf("new", "Desktop", "a.txt")));
        Assert.Equal("b", File.ReadAllText(temp.PathOf("new", "Desktop", "sub", "b.txt")));
        Assert.Equal(1, report.Files);
        Assert.Equal(1, report.Skipped);
        Assert.Equal(0, report.Failed);
    }

    [Fact]
    public void Only_a_CTRLZ_copy_can_be_put_back()
    {
        using var temp = new TestDirectory();
        temp.Write("random/Desktop/a.txt", "a");

        Assert.Empty(FolderCopier.ReadCopy(temp.PathOf("random")));
        Assert.Empty(FolderCopier.ReadCopy(temp.PathOf("nothing-here")));
    }

    [Fact]
    public void A_copy_cannot_go_onto_the_Windows_drive_or_inside_a_copied_folder()
    {
        using var temp = new TestDirectory();
        Directory.CreateDirectory(temp.PathOf("pc", "Documents", "backup"));
        Directory.CreateDirectory(temp.PathOf("usb"));
        var folders = new[] { new FolderToCopy("Documents", "Documents", temp.PathOf("pc", "Documents")) };
        var root = Path.GetPathRoot(temp.Root)!;
        var otherDrive = root.StartsWith("Z", StringComparison.OrdinalIgnoreCase) ? @"Y:\" : @"Z:\";

        Assert.Equal("windows-drive", FolderCopier.ProblemWith(temp.PathOf("usb"), folders, root));
        Assert.Equal("inside-source", FolderCopier.ProblemWith(temp.PathOf("pc", "Documents", "backup"), folders, otherDrive));
        Assert.Equal("missing", FolderCopier.ProblemWith(temp.PathOf("gone"), folders, otherDrive));
        Assert.Null(FolderCopier.ProblemWith(temp.PathOf("usb"), folders, otherDrive));
    }

    [Fact]
    public void Links_are_not_followed()
    {
        using var temp = new TestDirectory();
        temp.Write("pc/Desktop/a.txt", "a");
        temp.Write("elsewhere/big.txt", "not mine");
        Directory.CreateDirectory(temp.PathOf("usb"));
        try
        {
            Directory.CreateSymbolicLink(temp.PathOf("pc", "Desktop", "link"), temp.PathOf("elsewhere"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // Creating links needs Developer Mode or admin rights; nothing to check here.
        }

        var report = Copier().Copy([new FolderToCopy("Desktop", "Desktop", temp.PathOf("pc", "Desktop"))], temp.PathOf("usb"), "PC");

        Assert.Equal(1, report.Files);
        Assert.Equal(0, report.Skipped);
        Assert.False(Directory.Exists(Path.Combine(report.Destination, "Desktop", "link")));
    }

    [Fact]
    public void A_cancelled_copy_says_so_and_keeps_what_was_copied()
    {
        using var temp = new TestDirectory();
        temp.Write("pc/Desktop/a.txt", "a");
        Directory.CreateDirectory(temp.PathOf("usb"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var report = Copier().Copy([new FolderToCopy("Desktop", "Desktop", temp.PathOf("pc", "Desktop"))], temp.PathOf("usb"), "PC", null, cts.Token);

        Assert.True(report.Cancelled);
        Assert.True(Directory.Exists(report.Destination));
        Assert.True(File.Exists(Path.Combine(report.Destination, FolderCopier.ManifestName)));
    }

    private sealed class Seen : IProgress<FolderCopyProgress>
    {
        public List<FolderCopyProgress> Updates { get; } = [];

        public void Report(FolderCopyProgress value) => Updates.Add(value);
    }

    [Fact]
    public void Progress_adds_up_over_the_folders_and_ends_at_the_measured_size()
    {
        using var temp = new TestDirectory();
        temp.Write("pc/Desktop/a.txt", "aaa");
        temp.Write("pc/Documents/b.txt", "bbbbb");
        Directory.CreateDirectory(temp.PathOf("usb"));
        FolderToCopy[] folders = [new("Desktop", "Desktop", temp.PathOf("pc", "Desktop")), new("Documents", "Documents", temp.PathOf("pc", "Documents"))];
        var seen = new Seen();

        Copier().Copy(folders, temp.PathOf("usb"), "PC", seen);

        var last = seen.Updates[^1];
        Assert.Equal(folders.Sum(folder => FolderCopier.Measure(folder.Source)), last.Bytes);
        Assert.Equal(2, last.Files);
        Assert.Equal("Documents", last.Id);
        Assert.Equal(5, last.FolderBytes);
        Assert.Equal(seen.Updates.Select(update => update.Bytes).Order(), seen.Updates.Select(update => update.Bytes));
    }

    [Fact]
    public void Putting_back_reaches_the_full_size_even_when_every_file_is_already_there()
    {
        using var temp = new TestDirectory();
        temp.Write("pc/Desktop/a.txt", "aaa");
        Directory.CreateDirectory(temp.PathOf("usb"));
        var copy = Copier().Copy([new FolderToCopy("Desktop", "Desktop", temp.PathOf("pc", "Desktop"))], temp.PathOf("usb"), "PC");
        var seen = new Seen();

        var report = Copier().PutBack(copy.Destination, new Dictionary<string, string> { ["Desktop"] = temp.PathOf("pc", "Desktop") }, seen);

        Assert.Equal(0, report.Files);
        Assert.Equal(3, seen.Updates[^1].Bytes);
        Assert.Equal(0, seen.Updates[^1].Files);
    }

    [Fact]
    public void A_large_file_reports_on_the_way_and_stopping_leaves_no_half_file()
    {
        using var temp = new TestDirectory();
        const long size = 64L * 1024 * 1024;
        var source = temp.Write("pc/Videos/film.bin", "");
        using (var stream = File.OpenWrite(source))
        {
            stream.SetLength(size);
        }

        var target = temp.PathOf("film-copy.bin");
        var steps = new List<long>();
        FileCopyWithProgress.Copy(source, target, steps.Add, CancellationToken.None);
        Assert.Contains(steps, step => step > 0 && step < size);
        Assert.Equal(size, new FileInfo(target).Length);

        using var stop = new CancellationTokenSource();
        var half = temp.PathOf("half.bin");
        Assert.Throws<OperationCanceledException>(() =>
            FileCopyWithProgress.Copy(source, half, done => { if (done > 0) { stop.Cancel(); } }, stop.Token));
        Assert.False(File.Exists(half));
    }

    [Fact]
    public void A_file_copy_keeps_the_date_never_replaces_and_takes_long_paths()
    {
        using var temp = new TestDirectory();
        var source = temp.Write("a.txt", "new");
        var date = new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, date);
        var existing = temp.Write("b.txt", "old");
        Assert.Throws<IOException>(() => FileCopyWithProgress.Copy(source, existing, null, CancellationToken.None));
        Assert.Equal("old", File.ReadAllText(existing));

        var deep = temp.Root;
        while (deep.Length < 300)
        {
            deep = Path.Combine(deep, new string('d', 40));
        }

        Directory.CreateDirectory(deep);
        var target = Path.Combine(deep, "a.txt");
        FileCopyWithProgress.Copy(source, target, null, CancellationToken.None);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal(date, File.GetLastWriteTimeUtc(target));
    }

    [Fact]
    public void One_locked_file_is_skipped_and_counted()
    {
        using var temp = new TestDirectory();
        temp.Write("pc/Desktop/a.txt", "a");
        var locked = temp.Write("pc/Desktop/locked.txt", "b");
        Directory.CreateDirectory(temp.PathOf("usb"));
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);

        var report = Copier().Copy([new FolderToCopy("Desktop", "Desktop", temp.PathOf("pc", "Desktop"))], temp.PathOf("usb"), "PC");

        Assert.Equal(1, report.Files);
        Assert.Equal(1, report.Failed);
        Assert.Equal(locked, Assert.Single(Assert.Single(report.Folders).NotCopied));
    }

    [Fact]
    public void The_Windows_drive_is_never_offered_for_a_copy()
    {
        var windows = Environment.SystemDirectory;
        Assert.DoesNotContain(CopyDrives.Find(windows), drive => CopyDrives.IsOnWindowsDrive(drive.Root, windows));
        Assert.True(CopyDrives.IsOnWindowsDrive(windows, windows));
        Assert.False(CopyDrives.IsOnWindowsDrive(@"Q:\Photos", windows));
    }

    [Fact]
    public void The_checklist_counts_a_folder_as_kept_until_it_changes()
    {
        using var home = new TestDirectory();
        var file = home.Write("Desktop/big.bin", new string('x', 40));
        File.SetLastWriteTimeUtc(file, Now.UtcDateTime.AddDays(-2));
        var request = new ReadinessRequest
        {
            Environment = new SafetyEnvironment
            {
                HomeDirectory = home.PathOf("home"), AppData = home.PathOf("home"), LocalAppData = home.PathOf("home"),
                ProgramData = home.PathOf("home"), ProgramFiles = home.PathOf("home"), ProgramFilesX86 = home.PathOf("home"),
                Documents = home.PathOf("Documents"), SavedGames = home.PathOf("SavedGames"), FixedDrives = []
            },
            UserFolders = [new UserFolder("Desktop", home.PathOf("Desktop"), Id: "Desktop")],
            FolderCopies = [new FolderCopyRecord("Desktop", @"E:\CTRL+Z folders PC", Now.AddDays(-1))],
            Now = Now,
            LargeFolderBytes = 10,
            FolderOptions = new FolderUsageOptions { MaxDepth = 8, MaxFiles = 10_000, MaxDuration = TimeSpan.Zero }
        };

        var kept = new ReadinessScanner().Scan(request).Checks.Single(c => c.Id == "folder.desktop");
        File.SetLastWriteTimeUtc(file, Now.UtcDateTime.AddHours(-1));
        var changed = new ReadinessScanner().Scan(request).Checks.Single(c => c.Id == "folder.desktop");

        Assert.Equal(ReadinessStatus.Pass, kept.Status);
        Assert.Contains("Copied with CTRL+Z", kept.Summary);
        Assert.Contains(kept.Details, line => line.Contains(@"E:\CTRL+Z folders PC", StringComparison.Ordinal));
        Assert.Equal(ReadinessStatus.Warning, changed.Status);
        Assert.Contains("Changed since your copy", changed.Summary);
    }
}
