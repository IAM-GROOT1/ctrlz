// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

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
    public KeepFolderRow(string id, string label, string path)
    {
        Id = id;
        Label = label;
        Path = path;
        Exists = Directory.Exists(path);
        _isSelected = Exists;
    }

    public string Id { get; }
    public string Label { get; }
    public string Path { get; }
    public bool Exists { get; }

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
    private List<KeepFolderRow>? _keepFolders;

    public IReadOnlyList<KeepFolderRow> KeepFolders =>
        _keepFolders ??= BuildUserFolders(SafetyEnvironment.Detect())
            .Where(folder => folder.Id is not null && !folder.Id.StartsWith("Drive ", StringComparison.Ordinal))
            .Select(folder => new KeepFolderRow(folder.Id!, folder.Label, folder.Path))
            .Where(row => row.Exists)
            .ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanKeep))]
    private bool _isKeeping;

    [ObservableProperty]
    private string _keepStatus = Loc.Get("Readiness_KeepIntro");

    public bool CanKeep => !IsKeeping;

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
        switch (FolderCopier.ProblemWith(destination, folders, Environment.SystemDirectory))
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

        _keepCts?.Dispose();
        _keepCts = new CancellationTokenSource();
        var token = _keepCts.Token;
        IsKeeping = true;
        try
        {
            KeepStatus = Loc.Get("Readiness_KeepMeasuring");
            var needed = await Task.Run(() => folders.Sum(folder => FolderCopier.Measure(folder.Source, token)), token);
            var free = FreeSpace(destination);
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
            var progress = new Progress<FolderCopyProgress>(update =>
                KeepStatus = Loc.Format("Readiness_KeepCopying", update.Label, update.Files, FileUtil.FormatBytes(update.Bytes)));
            var report = await Task.Run(
                () => _copier.Copy(folders, destination, Environment.MachineName, progress, token), CancellationToken.None);

            if (!report.Cancelled)
            {
                var state = _stateStore.Load();
                foreach (var folder in report.Folders)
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
        var inCopy = FolderCopier.ReadCopy(copy);
        var targets = KeepFolders.ToDictionary(row => row.Id, row => row.Path, StringComparer.OrdinalIgnoreCase);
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

        _keepCts?.Dispose();
        _keepCts = new CancellationTokenSource();
        var token = _keepCts.Token;
        IsKeeping = true;
        try
        {
            var progress = new Progress<FolderCopyProgress>(update =>
                KeepStatus = Loc.Format("Readiness_KeepPuttingBack", update.Label, update.Files, FileUtil.FormatBytes(update.Bytes)));
            var report = await Task.Run(() => _copier.PutBack(copy, targets, progress, token), CancellationToken.None);
            _services.Log.Write(LogLevel.Info,
                $"Folder put-back {(report.Cancelled ? "cancelled" : "finished")}: {report.Folders.Count} folders, {report.Files} files, {report.Skipped} kept as they were.");
            KeepStatus = Describe(report, putBack: true);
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
