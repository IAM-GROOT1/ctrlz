// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Collections.ObjectModel;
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

/// <summary>How a copy or put-back stands.</summary>
public enum KeepOutcome
{
    Running,
    Done,

    /// <summary>Finished or broken off, and something needs the user's eyes before Windows is erased.</summary>
    Attention,
    Stopped
}

/// <summary>
/// The three steps of the Ready to wipe page: choose the folders, choose where they go, copy. The
/// same last step puts a copy back after Windows was reinstalled. Nothing on this PC is changed or
/// deleted by a copy, and putting back never replaces a file that is already there.
/// </summary>
public sealed partial class ReadinessViewModel
{
    private const int MostFilesNamed = 5;

    private readonly FolderCopier _copier = new();
    private CancellationTokenSource? _keepCts;
    private CancellationTokenSource? _measureCts;
    private string? _copyFolder;

    // ---- The steps ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChoosing), nameof(IsPickingPlace), nameof(IsCopyStep), nameof(ShowSteps), nameof(ShowNotChecked))]
    private int _step = 1;

    public bool IsChoosing => Step == 1;
    public bool IsPickingPlace => Step == 2;
    public bool IsCopyStep => Step == 3;

    /// <summary>The numbered steps along the top.</summary>
    public IReadOnlyList<KeepStepRow> Steps { get; } =
    [
        new(1, Loc.Get("Readiness_StepChoose")) { IsCurrent = true },
        new(2, Loc.Get("Readiness_StepWhere")),
        new(3, Loc.Get("Readiness_StepCopy"))
    ];

    partial void OnStepChanged(int value) => MarkSteps();

    partial void OnOutcomeChanged(KeepOutcome value) => MarkSteps();

    private void MarkSteps()
    {
        foreach (var row in Steps)
        {
            row.IsDone = row.Number < Step || (IsCopyStep && Outcome == KeepOutcome.Done);
            row.IsCurrent = row.Number == Step && !row.IsDone;
        }
    }

    public bool ShowSteps => !IsScanning && (HasKeepFolders || IsCopyStep);
    public bool ShowNotChecked => !IsScanning && !ShowSteps;

    /// <summary>Goes to step 1 or 2; the third is only reached by copying or putting back.</summary>
    [RelayCommand]
    private void GoToStep(string? step)
    {
        if (IsKeeping)
        {
            return;
        }

        if (step == "2")
        {
            if (!KeepFolders.Any(row => row.IsSelected))
            {
                _dialogs.Info(Loc.Get("Readiness_KeepNothingTicked"));
                return;
            }

            Step = 2;

            // Not waited for: it runs as long as step 2 is open, and the buttons must stay usable.
            _ = WatchDrivesAsync();
            return;
        }

        Step = 1;
    }

    // ---- Step 1: the folders ----

    /// <summary>The personal folders on this PC; filled by the check, which finds them in the background.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeepFolders), nameof(ShowSteps), nameof(ShowNotChecked))]
    private IReadOnlyList<KeepFolderRow> _keepFolders = [];

    public bool HasKeepFolders => KeepFolders.Count > 0;

    /// <summary>"6 folders, 215 GB", or only the number while sizes are still being added up.</summary>
    [ObservableProperty]
    private string _selectionText = string.Empty;

    [ObservableProperty]
    private string _copyButtonText = Loc.Get("Readiness_KeepCopy");

    /// <summary>Names the folders that could not be found, for example on a drive that is not plugged in.</summary>
    [ObservableProperty]
    private string _missingFoldersText = string.Empty;

    /// <summary>Shows the folders a check found, keeping the user's ticks from the last time.</summary>
    private void ShowKeepFolders(IReadOnlyList<UserFolder> folders)
    {
        var before = KeepFolders.ToDictionary(row => row.Id, StringComparer.OrdinalIgnoreCase);
        var rows = new List<KeepFolderRow>();
        foreach (var folder in folders.Where(folder => folder is { Id: not null, Exists: true }))
        {
            // A folder that was moved to another disk is not erased with Windows, so it starts unticked.
            var safe = !folder.OnWindowsDrive && folder.Risk == CopyRisk.None;
            var drive = Path.GetPathRoot(folder.Path)?.TrimEnd('\\');
            var row = new KeepFolderRow(folder.Id!, folder.Label, folder.Path,
                before.TryGetValue(folder.Id!, out var old) ? old.IsSelected : !safe)
            {
                Note = folder.OnWindowsDrive ? string.Empty
                    : safe ? Loc.Format("Readiness_KeepNotErased", drive)
                    : folder.Risk == CopyRisk.SameDisk ? Loc.Format("Readiness_KeepOnSameDisk", drive)
                    : Loc.Format("Readiness_KeepMayBeErased", drive)
            };
            row.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(KeepFolderRow.IsSelected))
                {
                    DescribeSelection();
                }
            };
            rows.Add(row);
        }

        KeepFolders = rows;
        var missing = folders.Where(folder => !folder.Exists).Select(folder => folder.Label).ToList();
        MissingFoldersText = missing.Count == 0 ? string.Empty : Loc.Format("Readiness_KeepMissingFolders", string.Join(", ", missing));
        DescribeSelection();
    }

    /// <summary>Marks the folders that were copied earlier and have not changed since.</summary>
    private void ShowCopiesMade(ReadinessRequest request, ReadinessReport report)
    {
        foreach (var row in KeepFolders)
        {
            if (!request.FolderCopies.Any(copy => string.Equals(copy.Id, row.Id, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var check = report.Checks.FirstOrDefault(found => found.Id.Equals("folder." + row.Id, StringComparison.OrdinalIgnoreCase));
            row.IsKept = check?.CopyState == FolderCopyState.Kept;
            row.Note = check?.CopyState switch
            {
                FolderCopyState.Kept => Loc.Get("Readiness_KeepCopied"),
                FolderCopyState.Changed => Loc.Get("Readiness_KeepChanged"),
                FolderCopyState.DriveAway => Loc.Get("Readiness_KeepDriveAway"),
                FolderCopyState.CopyGone => Loc.Get("Readiness_KeepCopyGone"),
                FolderCopyState.NotSure => Loc.Get("Readiness_KeepNotSure"),
                _ => row.Note
            };
        }
    }

    /// <summary>Adds up the folders one by one; the page is usable meanwhile.</summary>
    private async Task MeasureFoldersAsync()
    {
        _measureCts?.Cancel();
        _measureCts = new CancellationTokenSource();
        var token = _measureCts.Token;
        try
        {
            foreach (var row in KeepFolders)
            {
                row.Bytes = await Task.Run(() => FolderCopier.Measure(row.Path, token), token);
                var largest = KeepFolders.Max(folder => folder.Bytes ?? 0);
                foreach (var folder in KeepFolders)
                {
                    folder.Share = largest == 0 ? 0 : 100.0 * (folder.Bytes ?? 0) / largest;
                }

                DescribeSelection();
            }
        }
        catch (OperationCanceledException)
        {
            // A copy or a new check started; both measure for themselves.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _services.Log.Write(LogLevel.Warning, "Measuring the folders stopped. " + LogPrivacy.Describe(ex));
        }
    }

    private void DescribeSelection()
    {
        var chosen = KeepFolders.Where(row => row.IsSelected).ToList();
        var known = chosen.All(row => row.Bytes is not null);
        var size = FileUtil.FormatBytes(chosen.Sum(row => row.Bytes ?? 0));
        var count = Loc.Plural("Readiness_KeepFolders", chosen.Count);
        SelectionText = known && chosen.Count > 0 ? count + " · " + size : count;
        CopyButtonText = known ? Loc.Format("Readiness_KeepCopySize", size) : Loc.Get("Readiness_KeepCopy");
    }

    // ---- Step 2: the place ----

    public ObservableCollection<KeepTargetRow> Targets { get; } = new();

    [ObservableProperty]
    private bool _hasNoTargets;

    private KeepTargetRow? ChosenTarget => Targets.FirstOrDefault(row => row.IsChosen);

    private void ChooseTarget(KeepTargetRow? target)
    {
        foreach (var row in Targets)
        {
            row.IsChosen = row == target;
        }
    }

    /// <summary>
    /// Keeps the list of drives current while step 2 is open, so a USB drive shows up when it is
    /// plugged in.
    /// </summary>
    private async Task WatchDrivesAsync()
    {
        if (_isWatchingDrives)
        {
            return;
        }

        _isWatchingDrives = true;
        try
        {
            while (IsPickingPlace)
            {
                if (_main is null || _main.CurrentPage == this)
                {
                    ShowDrives(await Task.Run(() => CopyDrives.Find(Environment.SystemDirectory)));
                }

                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Warning, "Could not list the drives. " + LogPrivacy.Describe(ex));
        }
        finally
        {
            _isWatchingDrives = false;
        }
    }

    private bool _isWatchingDrives;

    /// <summary>The last place that was chosen, so it is chosen again when its drive comes back.</summary>
    private string? _chosenBefore;

    public void ShowDrives(IReadOnlyList<CopyDrive> drives)
    {
        var rows = drives.Select(ToTarget).Concat(Targets.Where(row => row.IsPicked)).ToList();

        // Only when something changed: rebuilding the list would take the keyboard focus away.
        if (!rows.Select(row => row.ToString()).SequenceEqual(Targets.Select(row => row.ToString())))
        {
            _chosenBefore = ChosenTarget?.Path ?? _chosenBefore;
            var chosen = _chosenBefore;
            Targets.Clear();
            foreach (var row in rows)
            {
                Targets.Add(row);
            }

            // Never quietly swaps a drive that was pulled out for another one, and a place the
            // reinstall could erase is only ever the user's own choice.
            ChooseTarget(chosen is null
                ? Targets.FirstOrDefault(row => row.Warning.Length == 0)
                : Targets.FirstOrDefault(row => row.Path == chosen));
        }

        HasNoTargets = Targets.Count == 0;
    }

    private static KeepTargetRow ToTarget(CopyDrive drive)
    {
        var letter = drive.Root.TrimEnd('\\');
        var name = !string.IsNullOrWhiteSpace(drive.Name) ? drive.Name
            : (drive.Removable ? Loc.Get("Readiness_KeepUsbDrive") : Loc.Get("Readiness_KeepOtherDrive"));
        return new KeepTargetRow(drive.Root, $"{name} ({letter})",
            Loc.Format("Readiness_KeepFree", FileUtil.FormatBytes(drive.FreeBytes), FileUtil.FormatBytes(drive.TotalBytes)), drive.Removable,
            warning: WarningFor(drive.Risk));
    }

    private static string WarningFor(CopyRisk risk) => risk switch
    {
        CopyRisk.SameDisk => Loc.Get("Readiness_KeepSameDisk"),
        CopyRisk.Unknown => Loc.Get("Readiness_KeepUnknownDisk"),
        _ => string.Empty
    };

    [RelayCommand]
    private void PickOtherPlace()
    {
        var dialog = new OpenFolderDialog { Title = Loc.Get("Readiness_KeepPickDrive") };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        foreach (var old in Targets.Where(row => row.IsPicked || row.Path == dialog.FolderName).ToList())
        {
            Targets.Remove(old);
        }

        var picked = new KeepTargetRow(dialog.FolderName, dialog.SafeFolderName, dialog.FolderName, removable: false, isPicked: true);
        Targets.Add(picked);
        ChooseTarget(picked);
        HasNoTargets = false;
    }

    // ---- Step 3: the copy ----

    /// <summary>The folders of the copy or put-back on screen.</summary>
    [ObservableProperty]
    private IReadOnlyList<KeepFolderRow> _activeFolders = [];

    /// <summary>How far the copy is, 0 to 100.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeepPercent))]
    private double _keepProgress;

    public string KeepPercent => Loc.Format("Readiness_KeepPercent", (int)KeepProgress);

    /// <summary>"155 GB of 215 GB", inside the ring.</summary>
    [ObservableProperty]
    private string _keepAmount = string.Empty;

    [ObservableProperty]
    private string _keepStatus = string.Empty;

    [ObservableProperty]
    private string _keepDetail = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<string> _notCopied = [];

    [ObservableProperty]
    private KeepOutcome _outcome;

    [ObservableProperty]
    private bool _canOpenCopy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanKeep))]
    private bool _isKeeping;

    public bool CanKeep => !IsKeeping && !IsScanning;

    [RelayCommand]
    private void CancelKeep() => _keepCts?.Cancel();

    [RelayCommand]
    private void OpenCopy()
    {
        try
        {
            if (Directory.Exists(_copyFolder))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_copyFolder}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _services.Log.Write(LogLevel.Warning, "Could not open the copy. " + LogPrivacy.Describe(ex));
        }
    }

    [RelayCommand]
    private async Task CopyFoldersAsync()
    {
        var rows = KeepFolders.Where(row => row.IsSelected).ToList();
        if (rows.Count == 0)
        {
            _dialogs.Info(Loc.Get("Readiness_KeepNothingTicked"));
            return;
        }

        if (ChosenTarget is not { } target)
        {
            _dialogs.Info(Loc.Get("Readiness_KeepNoPlace"));
            return;
        }

        var folders = rows.Select(row => new FolderToCopy(row.Id, row.Label, row.Path)).ToList();
        var copied = false;
        await RunAsync(rows, Loc.Get("Readiness_KeepCopyingActivity"), async token =>
        {
            var problem = await Task.Run(() => FolderCopier.ProblemWith(target.Path, folders, Environment.SystemDirectory), token);
            if (problem is not null)
            {
                _dialogs.Error(
                    problem switch
                    {
                        "windows-drive" => Loc.Get("Readiness_KeepWindowsDrive"),
                        "inside-source" => Loc.Get("Readiness_KeepInsideFolder"),
                        _ => Loc.Get("Readiness_KeepPlaceGone")
                    },
                    Loc.Get("Readiness_KeepTitle"));
                return false;
            }

            var risk = await Task.Run(() => CopyDrives.RiskOf(target.Path, Environment.SystemDirectory), token);
            if (risk != CopyRisk.None && !_dialogs.Confirm(
                    Loc.Get("Readiness_KeepTitle"),
                    WarningFor(risk) + "\n\n" + Loc.Get("Readiness_KeepRiskAdvice"),
                    Loc.Get("Readiness_KeepCopyAnyway"), Loc.Get("Readiness_Cancel")))
            {
                return false;
            }

            if (!await AcceptFilesTooLargeAsync(target.Path, folders, token))
            {
                return false;
            }

            var total = await MeasureAsync(rows, folders, token);
            var free = await Task.Run(() => FreeSpace(target.Path), token);
            if (free is { } available && available < total)
            {
                _dialogs.Error(
                    Loc.Format("Readiness_KeepNotEnoughSpace", FileUtil.FormatBytes(total), FileUtil.FormatBytes(available)),
                    Loc.Get("Readiness_KeepTitle"));
                return false;
            }

            var started = DateTimeOffset.UtcNow;
            var progress = TrackCopy(label => Loc.Format("Readiness_KeepCopying", label), total);
            var report = await Task.Run(
                () => _copier.Copy(folders, target.Path, Environment.MachineName, progress, token), CancellationToken.None);
            _services.Log.Write(LogLevel.Info,
                $"Folder copy {(report.Cancelled ? "cancelled" : "finished")}: {report.Folders.Count} folders, {report.Files} files, {report.Skipped} skipped, {report.OnlineOnly} online-only.");

            _copyFolder = report.Destination;
            CanOpenCopy = true;
            if (!report.Cancelled)
            {
                Remember(report, started);
            }

            ShowReport(report, putBack: false);
            copied = true;
            return true;
        });

        // Only now, so the page does not still say "copying" while the list below is checked again.
        if (copied)
        {
            await CheckAsync(showLoading: false);
        }
    }

    private void Remember(FolderCopyReport report, DateTimeOffset started)
    {
        var state = _stateStore.Load();

        // A folder with anything the copy does not fully hold must not count as safe to erase.
        foreach (var folder in report.Folders.Where(folder => folder.IsClean))
        {
            state.FolderCopies.RemoveAll(record => string.Equals(record.Id, folder.Id, StringComparison.OrdinalIgnoreCase));
            state.FolderCopies.Add(new FolderCopyRecord(folder.Id, report.Destination, started, folder.Source));
        }

        _stateStore.Save(state);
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

        var rows = matching.Select(folder => new KeepFolderRow(folder.Id, folder.Label, folder.Source)).ToList();
        await RunAsync(rows, Loc.Get("Readiness_KeepPuttingBackActivity"), async token =>
        {
            var total = await MeasureAsync(rows, matching, token);
            if (await Task.Run(() => ShortOfSpace(matching, targets, token), token) is { } shortOf)
            {
                _dialogs.Error(
                    Loc.Format("Readiness_KeepNoRoomToPutBack", FileUtil.FormatBytes(shortOf.Needed), shortOf.Drive, FileUtil.FormatBytes(shortOf.Free)),
                    Loc.Get("Readiness_KeepPutBackTitle"));
                return false;
            }

            var progress = TrackCopy(label => Loc.Format("Readiness_KeepPuttingBack", label), total);
            var report = await Task.Run(() => _copier.PutBack(copy, targets, progress, token), CancellationToken.None);
            _services.Log.Write(LogLevel.Info,
                $"Folder put-back {(report.Cancelled ? "cancelled" : "finished")}: {report.Folders.Count} folders, {report.Files} files, {report.Skipped} kept as they were.");
            ShowReport(report, putBack: true);
            return true;
        });
    }

    /// <summary>
    /// Shows step 3 and runs <paramref name="work"/> in it. The work returns false when it could not
    /// begin, and the page goes back to where it was.
    /// </summary>
    private async Task RunAsync(IReadOnlyList<KeepFolderRow> rows, string activityName, Func<CancellationToken, Task<bool>> work)
    {
        if (IsKeeping)
        {
            return;
        }

        var previousStep = Step;
        _measureCts?.Cancel();
        _keepCts?.Dispose();
        _keepCts = new CancellationTokenSource();

        // Closing the app asks first, and an update waits, while this runs.
        using var activity = _services.Activity.Begin(activityName);
        foreach (var row in rows)
        {
            row.Progress = 0;
        }

        ActiveFolders = rows;
        KeepProgress = 0;
        KeepAmount = string.Empty;
        KeepDetail = string.Empty;
        NotCopied = [];
        CanOpenCopy = false;
        Outcome = KeepOutcome.Running;
        KeepStatus = Loc.Get("Readiness_KeepMeasuring");
        IsKeeping = true;
        Step = 3;
        try
        {
            if (!await work(_keepCts.Token))
            {
                LeaveCopyStep(previousStep);
            }
        }
        catch (OperationCanceledException)
        {
            LeaveCopyStep(previousStep);
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Warning, "Copying folders failed. " + LogPrivacy.Describe(ex));
            Outcome = KeepOutcome.Attention;
            KeepStatus = Loc.Get("Readiness_KeepFailed");
            KeepDetail = ex.Message;
        }
        finally
        {
            IsKeeping = false;
        }
    }

    private void LeaveCopyStep(int step)
    {
        IsKeeping = false;
        Step = step == 3 ? 1 : step;
        if (Step == 2)
        {
            // Not waited for: it runs as long as step 2 is open.
            _ = WatchDrivesAsync();
        }
    }

    /// <summary>
    /// A FAT32 drive cannot hold a file over 4 GB (issue #94). Says so before the copy starts, names the
    /// biggest such files, and lets the user copy the rest or cancel and pick an exFAT or NTFS drive.
    /// </summary>
    private async Task<bool> AcceptFilesTooLargeAsync(
        string target, IReadOnlyList<FolderToCopy> folders, CancellationToken cancellationToken)
    {
        if (await Task.Run(() => CopyDrives.LargestFile(target), cancellationToken) is not { } limit)
        {
            return true;
        }

        var tooLarge = await Task.Run(
            () => folders.SelectMany(folder => FolderCopier.FilesLargerThan(folder.Source, limit, cancellationToken))
                .OrderByDescending(file => file.Bytes)
                .ToList(),
            cancellationToken);
        if (tooLarge.Count == 0)
        {
            return true;
        }

        var names = string.Join("\n", tooLarge.Take(5).Select(file =>
            "• " + Path.GetFileName(file.Path) + " (" + FileUtil.FormatBytes(file.Bytes) + ")"));
        if (tooLarge.Count > 5)
        {
            names += "\n" + Loc.Format("Readiness_KeepTooLargeMore", tooLarge.Count - 5);
        }

        _services.Log.Write(LogLevel.Info, $"FAT32 target: {tooLarge.Count} files are over 4 GB and cannot be copied.");
        return _dialogs.Confirm(
            Loc.Get("Readiness_KeepTitle"),
            Loc.Format("Readiness_KeepTooLargeBefore", tooLarge.Count) + "\n\n" + names + "\n\n" +
            Loc.Get("Readiness_KeepTooLargeAdvice"),
            Loc.Get("Readiness_KeepCopyTheRest"), Loc.Get("Readiness_Cancel"));
    }

    private static async Task<long> MeasureAsync(
        IReadOnlyList<KeepFolderRow> rows, IReadOnlyList<FolderToCopy> folders, CancellationToken cancellationToken)
    {
        long total = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var source = folders[i].Source;
            var bytes = await Task.Run(() => FolderCopier.Measure(source, cancellationToken), cancellationToken);
            rows[i].Bytes = bytes;
            total += bytes;
        }

        return total;
    }

    /// <summary>
    /// Shows progress against <paramref name="total"/> bytes, with a guess of the time left once a
    /// few seconds have shown how fast the drive is.
    /// </summary>
    private IProgress<FolderCopyProgress> TrackCopy(Func<string, string> status, long total)
    {
        var clock = Stopwatch.StartNew();
        return new Progress<FolderCopyProgress>(update =>
        {
            if (Outcome != KeepOutcome.Running)
            {
                return;
            }

            // Files can grow or appear while the copy runs, so never past 100 %.
            var done = Math.Min(update.Bytes, total);
            KeepProgress = Percent(done, total);
            KeepStatus = status(update.Label);
            KeepAmount = Loc.Format("Readiness_KeepAmount", FileUtil.FormatBytes(done), FileUtil.FormatBytes(total));
            var files = Loc.Format("Readiness_KeepFilesDone", update.Files);
            KeepDetail = TimeLeft(clock.Elapsed, done, total) is { } left ? files + " · " + left : files;

            foreach (var row in ActiveFolders)
            {
                if (row.Id == update.Id)
                {
                    row.Progress = Percent(update.FolderBytes, row.Bytes ?? 0);
                    break;
                }

                // Folders are copied in this order, so the ones before are finished.
                row.Progress = 100;
            }
        });
    }

    private static double Percent(long done, long total) => total <= 0 ? 0 : Math.Min(100.0, 100.0 * done / total);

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

    private void ShowReport(FolderCopyReport report, bool putBack)
    {
        var size = FileUtil.FormatBytes(report.Bytes);
        var lines = new List<string>
        {
            putBack
                ? Loc.Format("Readiness_KeepPutBackDone", report.Files, size)
                : Loc.Format("Readiness_KeepDone", report.Files, size, report.Destination)
        };

        // Putting back skips files that are already there on purpose; only real failures are named.
        var alreadyThere = report.Skipped - report.Failed;
        var inUse = report.Failed - report.TooLarge;
        if (alreadyThere > 0)
        {
            lines.Add(Loc.Format("Readiness_KeepAlreadyThere", alreadyThere));
        }

        if (report.Different > 0)
        {
            lines.Add(Loc.Format("Readiness_KeepDifferent", report.Different));
        }

        if (inUse > 0)
        {
            lines.Add(Loc.Format("Readiness_KeepSkipped", inUse));
        }

        if (report.TooLarge > 0)
        {
            lines.Add(Loc.Format("Readiness_KeepTooLarge", report.TooLarge));
        }

        if (report.Links > 0)
        {
            lines.Add(Loc.Format("Readiness_KeepLinks", report.Links));
        }

        if (report.Encrypted > 0)
        {
            lines.Add(Loc.Format("Readiness_KeepEncrypted", report.Encrypted));
        }

        if (report.Readable > 0)
        {
            lines.Add(Loc.Format("Readiness_KeepReadable", report.Readable));
        }

        if (report.NoPlace.Count > 0)
        {
            lines.Add(Loc.Format("Readiness_KeepNoPlaceHere", string.Join(", ", report.NoPlace)));
        }

        if (report.CopyWasIncomplete)
        {
            lines.Add(Loc.Get("Readiness_KeepCopyWasIncomplete"));
        }

        if (report.OnlineOnly > 0)
        {
            lines.Add(Loc.Format("Readiness_KeepOnlineOnly", report.OnlineOnly));
        }

        var names = report.Folders.SelectMany(folder => folder.NotCopied).Take(MostFilesNamed).ToList();
        NotCopied = report.Failed + report.Links + report.Encrypted + report.Different > names.Count ? [.. names, "…"] : names;
        KeepDetail = string.Join(" ", lines);
        if (report.Cancelled)
        {
            Outcome = KeepOutcome.Stopped;
            KeepStatus = Loc.Get("Readiness_KeepStopped");
            return;
        }

        KeepProgress = 100;
        foreach (var row in ActiveFolders)
        {
            row.Progress = 100;
        }

        Outcome = report.IsClean ? KeepOutcome.Done : KeepOutcome.Attention;
        KeepStatus = report.Failed > 0 ? Loc.Get("Readiness_KeepSomeLeft")
            : !report.IsClean ? Loc.Get("Readiness_KeepLook")
            : putBack ? Loc.Get("Readiness_KeepBackTitle")
            : Loc.Get("Readiness_KeepSafeTitle");
    }

    /// <summary>The first drive that has too little room for what is missing on it, or null.</summary>
    private static (long Needed, string Drive, long Free)? ShortOfSpace(
        IReadOnlyList<FolderToCopy> folders, IReadOnlyDictionary<string, string> targets, CancellationToken cancellationToken)
    {
        foreach (var drive in folders.GroupBy(folder => Path.GetPathRoot(targets[folder.Id]) ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            var needed = drive.Sum(folder => FolderCopier.Measure(folder.Source, cancellationToken, notIn: targets[folder.Id]));
            if (FreeSpace(drive.Key) is { } free && free < needed)
            {
                return (needed, drive.Key.TrimEnd('\\'), free);
            }
        }

        return null;
    }

    private static long? FreeSpace(string folder)
    {
        try
        {
            var root = string.IsNullOrEmpty(folder) ? null : Path.GetPathRoot(Path.GetFullPath(folder));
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
