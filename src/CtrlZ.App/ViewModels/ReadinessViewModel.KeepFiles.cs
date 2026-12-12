// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CtrlZ.App.Localization;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Safety;
using Microsoft.Win32;

namespace CtrlZ.App.ViewModels;

/// <summary>One personal folder in "Keep your files", ticked to be copied.</summary>
public sealed partial class KeepFolderRow : ObservableObject
{
    public KeepFolderRow(string id, string label, string path, bool isSelected = true)
    {
        Id = id;
        Label = label;
        Path = path;
        _isSelected = isSelected;
    }

    public string Id { get; }
    public string Label { get; }
    public string Path { get; }

    [ObservableProperty]
    private bool _isSelected;

    public override string ToString() => Label;
}

/// <summary>
/// "Keep your files" on the Ready to wipe page: copies personal folders to another drive before
/// Windows is reinstalled, and puts them back afterwards. Nothing on this PC is changed or deleted
/// by a copy, and putting back never replaces a file that is already there.
/// </summary>
public sealed partial class ReadinessViewModel
{
    private readonly FolderCopier _copier = new();
    private CancellationTokenSource? _keepCts;

    /// <summary>The personal folders on this PC; filled by the check, which finds them in the background.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeepFolders))]
    private IReadOnlyList<KeepFolderRow> _keepFolders = [];

    public bool HasKeepFolders => KeepFolders.Count > 0;

    /// <summary>How far the copy is, 0 to 100.</summary>
    [ObservableProperty]
    private double _keepProgress;

    /// <summary>The line under the progress bar: percent, size so far and time left.</summary>
    [ObservableProperty]
    private string _keepDetail = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanKeep))]
    private bool _isKeeping;

    [ObservableProperty]
    private string _keepStatus = Loc.Get("Readiness_KeepIntro");

    public bool CanKeep => !IsKeeping && !IsScanning;

    /// <summary>Shows the folders a check found, keeping the user's ticks from the last time.</summary>
    private void ShowKeepFolders(IReadOnlyList<UserFolder> folders)
    {
        var unticked = KeepFolders.Where(row => !row.IsSelected).Select(row => row.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        KeepFolders = folders
            .Where(folder => folder is { Id: not null, Exists: true } && !folder.Id.StartsWith("Drive ", StringComparison.Ordinal))
            .Select(folder => new KeepFolderRow(folder.Id!, folder.Label, folder.Path, !unticked.Contains(folder.Id!)))
            .ToList();
    }

    /// <summary>
    /// Shows progress against <paramref name="total"/> bytes, with a guess of the time left once a
    /// few seconds have shown how fast the drive is.
    /// </summary>
    private IProgress<FolderCopyProgress> TrackCopy(Func<string, string> status, long total)
    {
        KeepProgress = 0;
        var clock = Stopwatch.StartNew();
        return new Progress<FolderCopyProgress>(update =>
        {
            if (!IsKeeping || total <= 0)
            {
                return;
            }

            // Files can grow or appear while the copy runs, so never past 100 %.
            var done = Math.Min(update.Bytes, total);
            KeepProgress = 100.0 * done / total;
            KeepStatus = status(update.Label);
            var detail = Loc.Format("Readiness_KeepDetail", (int)KeepProgress, FileUtil.FormatBytes(done), FileUtil.FormatBytes(total), update.Files);
            KeepDetail = TimeLeft(clock.Elapsed, done, total) is { } left ? detail + " · " + left : detail;
        });
    }

    /// <summary>"About 5 min left", or null while it is too early to tell.</summary>
    public static string? TimeLeft(TimeSpan elapsed, long done, long total)
    {
        if (elapsed < TimeSpan.FromSeconds(3) || done <= 0 || done >= total)
        {
            return null;
        }

        var minutes = elapsed.TotalMinutes * (total - done) / done;
        return minutes < 1 ? Loc.Get("Readiness_KeepUnderAMinute")
            : minutes < 90 ? Loc.Format("Readiness_KeepMinutesLeft", (int)Math.Ceiling(minutes))
            : Loc.Format("Readiness_KeepHoursLeft", Math.Round(minutes / 60, 1));
    }

    private void StartKeeping()
    {
        KeepProgress = 0;
        KeepDetail = string.Empty;
        IsKeeping = true;
        KeepStatus = Loc.Get("Readiness_KeepMeasuring");
    }

    [RelayCommand]
    private void CancelKeep() => _keepCts?.Cancel();

    [RelayCommand]
    private async Task CopyFoldersAsync()
    {
        var folders = KeepFolders.Where(row => row.IsSelected)
            .Select(row => new FolderToCopy(row.Id, row.Label, row.Path))
            .ToList();
        if (folders.Count == 0)
        {
            _dialogs.Info(Loc.Get("Readiness_KeepNothingTicked"));
            return;
        }

        var dialog = new OpenFolderDialog { Title = Loc.Get("Readiness_KeepPickDrive") };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var destination = dialog.FolderName;

        // A chosen network folder or sleeping disk can take seconds to answer.
        switch (await Task.Run(() => FolderCopier.ProblemWith(destination, folders, Environment.SystemDirectory)))
        {
            case "windows-drive":
                _dialogs.Error(Loc.Get("Readiness_KeepWindowsDrive"), Loc.Get("Readiness_KeepTitle"));
                return;
            case "inside-source":
                _dialogs.Error(Loc.Get("Readiness_KeepInsideFolder"), Loc.Get("Readiness_KeepTitle"));
                return;
            case "missing":
                return;
        }

        if (IsKeeping)
        {
            return;
        }

        _keepCts?.Dispose();
        _keepCts = new CancellationTokenSource();
        var token = _keepCts.Token;
        StartKeeping();
        try
        {
            var (needed, free) = await Task.Run(
                () => (folders.Sum(folder => FolderCopier.Measure(folder.Source, token)), FreeSpace(destination)), token);
            if (free is { } available && available < needed)
            {
                KeepStatus = Loc.Get("Readiness_KeepIntro");
                _dialogs.Error(
                    Loc.Format("Readiness_KeepNotEnoughSpace", FileUtil.FormatBytes(needed), FileUtil.FormatBytes(available)),
                    Loc.Get("Readiness_KeepTitle"));
                return;
            }

            if (!_dialogs.Confirm(
                    Loc.Get("Readiness_KeepTitle"),
                    Loc.Format("Readiness_KeepConfirm", string.Join(", ", folders.Select(folder => folder.Label)), FileUtil.FormatBytes(needed), destination),
                    Loc.Get("Readiness_KeepCopy"), Loc.Get("Readiness_Cancel")))
            {
                KeepStatus = Loc.Get("Readiness_KeepIntro");
                return;
            }

            var started = DateTimeOffset.UtcNow;
            var progress = TrackCopy(label => Loc.Format("Readiness_KeepCopying", label), needed);
            var report = await Task.Run(
                () => _copier.Copy(folders, destination, Environment.MachineName, progress, token), CancellationToken.None);

            if (!report.Cancelled)
            {
                var state = _stateStore.Load();

                // A folder with files that could not be copied must not count as safe to erase.
                foreach (var folder in report.Folders.Where(folder => folder.Skipped == 0))
                {
                    state.FolderCopies.RemoveAll(record => string.Equals(record.Id, folder.Id, StringComparison.OrdinalIgnoreCase));
                    state.FolderCopies.Add(new FolderCopyRecord(folder.Id, report.Destination, started));
                }

                _stateStore.Save(state);
            }

            _services.Log.Write(LogLevel.Info,
                $"Folder copy {(report.Cancelled ? "cancelled" : "finished")}: {report.Folders.Count} folders, {report.Files} files, {report.Skipped} skipped, {report.OnlineOnly} online-only.");
            KeepStatus = Describe(report, putBack: false);
            await ScanAsync();
        }
        catch (OperationCanceledException)
        {
            KeepStatus = Loc.Get("Readiness_KeepCancelled");
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Warning, "Folder copy failed. " + LogPrivacy.Describe(ex));
            KeepStatus = Loc.Get("Readiness_KeepIntro");
            _dialogs.Error(Loc.Get("Readiness_KeepFailed") + ex.Message, Loc.Get("Readiness_KeepTitle"));
        }
        finally
        {
            IsKeeping = false;
        }
    }

    [RelayCommand]
    private async Task PutBackAsync()
    {
        var dialog = new OpenFolderDialog { Title = Loc.Get("Readiness_KeepPickCopy") };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var copy = dialog.FolderName;
        var (inCopy, folders) = await Task.Run(() => (FolderCopier.ReadCopy(copy), BuildUserFolders(SafetyEnvironment.Detect())));
        var targets = folders.Where(folder => folder is { Id: not null, Exists: true })
            .ToDictionary(folder => folder.Id!, folder => folder.Path, StringComparer.OrdinalIgnoreCase);
        var matching = inCopy.Where(folder => targets.ContainsKey(folder.Id)).ToList();
        if (matching.Count == 0)
        {
            _dialogs.Error(Loc.Get("Readiness_KeepNotACopy"), Loc.Get("Readiness_KeepTitle"));
            return;
        }

        if (!_dialogs.Confirm(
                Loc.Get("Readiness_KeepPutBackTitle"),
                Loc.Format("Readiness_KeepPutBackConfirm", string.Join(", ", matching.Select(folder => folder.Label))),
                Loc.Get("Readiness_KeepPutBack"), Loc.Get("Readiness_Cancel")))
        {
            return;
        }

        if (IsKeeping)
        {
            return;
        }

        _keepCts?.Dispose();
        _keepCts = new CancellationTokenSource();
        var token = _keepCts.Token;
        StartKeeping();
        try
        {
            var total = await Task.Run(() => matching.Sum(folder => FolderCopier.Measure(folder.Source, token)), token);
            var progress = TrackCopy(label => Loc.Format("Readiness_KeepPuttingBack", label), total);
            var report = await Task.Run(() => _copier.PutBack(copy, targets, progress, token), CancellationToken.None);
            _services.Log.Write(LogLevel.Info,
                $"Folder put-back {(report.Cancelled ? "cancelled" : "finished")}: {report.Folders.Count} folders, {report.Files} files, {report.Skipped} kept as they were.");
            KeepStatus = Describe(report, putBack: true);
        }
        catch (OperationCanceledException)
        {
            KeepStatus = Loc.Get("Readiness_KeepCancelled");
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Warning, "Folder put-back failed. " + LogPrivacy.Describe(ex));
            KeepStatus = Loc.Get("Readiness_KeepIntro");
            _dialogs.Error(Loc.Get("Readiness_KeepFailed") + ex.Message, Loc.Get("Readiness_KeepPutBackTitle"));
        }
        finally
        {
            IsKeeping = false;
        }
    }

    private static string Describe(FolderCopyReport report, bool putBack)
    {
        var size = FileUtil.FormatBytes(report.Bytes);
        var text = report.Cancelled ? Loc.Get("Readiness_KeepStopped")
            : putBack ? Loc.Format("Readiness_KeepPutBackDone", report.Files, size, report.Destination)
            : Loc.Format("Readiness_KeepDone", report.Files, size, report.Destination);
        if (report.Skipped > 0)
        {
            text += " " + (putBack
                ? Loc.Format("Readiness_KeepAlreadyThere", report.Skipped)
                : Loc.Format("Readiness_KeepSkipped", report.Skipped));
        }

        if (report.OnlineOnly > 0)
        {
            text += " " + Loc.Format("Readiness_KeepOnlineOnly", report.OnlineOnly);
        }

        return text;
    }

    private static long? FreeSpace(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            return string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)
                ? null
                : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
