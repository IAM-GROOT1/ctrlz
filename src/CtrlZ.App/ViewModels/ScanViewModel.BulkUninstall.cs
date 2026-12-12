// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CommunityToolkit.Mvvm.Input;
using CtrlZ.App.Localization;
using CtrlZ.Core.Install;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Uninstall;

namespace CtrlZ.App.ViewModels;

/// <summary>Removing the ticked apps one after another, each with its own uninstaller.</summary>
public sealed partial class ScanViewModel
{
    private const int MaxNamesInBar = 5;

    private bool _isBulk;

    /// <summary>One app: stop waiting for it. Several: also leave the rest alone.</summary>
    public string StopText => _isBulk ? Loc.Get("Scan_BulkStop") : Loc.Get("Scan_UninstallStopWaiting");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task UninstallSelectedAsync()
    {
        var selected = Items.Where(item => item.IsSelected).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (selected.Count == 0 || IsUninstalling)
        {
            return;
        }

        if (selected.Count == 1 && selected[0].ShowUninstall)
        {
            await UninstallAsync(selected[0]);
            return;
        }

        SetBulk(true);
        IsUninstalling = true;
        UninstallText = string.Empty;
        try
        {
            await UninstallSeveralAsync(selected);
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Error, "Uninstalling the selected apps failed. " + LogPrivacy.Describe(ex));
            UninstallText = string.Empty;
            _dialogs.Error(ex.Message);
        }
        finally
        {
            foreach (var item in selected)
            {
                item.IsUninstalling = false;
            }

            IsUninstalling = false;
            SetBulk(false);
        }
    }

    private async Task UninstallSeveralAsync(List<ScanItemViewModel> selected)
    {
        // Looked up before asking, so the question only promises what can be done.
        var removable = await Task.Run(() => selected.Where(CanRemove).ToList());
        if (removable.Count == 0)
        {
            _dialogs.Info(Loc.Get("Scan_BulkNothing"));
            return;
        }

        var message = BulkQuestion(
            removable.Select(item => item.Name), selected.Except(removable).Select(item => item.Name), removable.Any(item => item.IsStore));
        if (!_dialogs.Confirm(Loc.Plural("Scan_BulkTitle", removable.Count), message, Loc.Get("Scan_Uninstall"), danger: true))
        {
            return;
        }

        using var installLock = InstallLock.TryAcquire();
        if (installLock is null)
        {
            _dialogs.Info(Loc.Get("Scan_UninstallBusy"));
            return;
        }

        using var activity = _services.Activity.Begin(Loc.Get("Scan_BulkActivity"));
        _uninstallCts?.Dispose();
        _uninstallCts = new CancellationTokenSource();
        var token = _uninstallCts.Token;
        var removed = 0;
        var needsRestart = false;
        var left = new List<string>();
        for (var index = 0; index < removable.Count; index++)
        {
            var item = removable[index];
            if (token.IsCancellationRequested)
            {
                left.Add(item.Name);
                continue;
            }

            item.IsUninstalling = true;
            UninstallText = Loc.Format("Scan_BulkStep", index + 1, removable.Count, item.IsStore
                ? Loc.Format("Scan_UninstallActivity", item.Name)
                : Loc.Format("Scan_UninstallWaiting", item.Name));
            var result = await Task.Run(() => _services.Uninstaller.RunNextAsync(item.App, token));
            item.IsUninstalling = false;
            if (result.IsRemoved)
            {
                removed++;
                needsRestart |= result.Outcome == UninstallOutcome.RemovedNeedsRestart;
                Remove(item);
            }
            else
            {
                // Stays ticked, so trying again is one click.
                left.Add(item.Name);
            }
        }

        UninstallText = BulkResult(removed, left, needsRestart, token.IsCancellationRequested);
    }

    private bool CanRemove(ScanItemViewModel item)
    {
        if (!AppUninstaller.IsOffered(item.App))
        {
            return false;
        }

        var plan = _services.Uninstaller.Prepare(item.App);
        return plan.IsGone || plan.CanRun;
    }

    private void SetBulk(bool value)
    {
        _isBulk = value;
        OnPropertyChanged(nameof(StopText));
    }

    /// <summary>Names every app, also the ones a search or filter hides right now.</summary>
    public static string BulkQuestion(IEnumerable<string> removable, IEnumerable<string> leftOut, bool hasStoreApps)
    {
        var text = Loc.Get("Scan_BulkConfirm") + (hasStoreApps ? " " + Loc.Get("Scan_BulkStore") : string.Empty) +
                   "\n\n" + Loc.Get("Scan_BulkWillGo") + List(removable);
        var skipped = List(leftOut);
        return skipped.Length == 0 ? text : text + "\n\n" + Loc.Get("Scan_BulkLeftOut") + skipped;

        static string List(IEnumerable<string> names) => string.Concat(names.Select(name => "\n• " + name));
    }

    public static string BulkResult(int removed, IReadOnlyList<string> left, bool needsRestart, bool stopped)
    {
        var parts = new List<string> { Loc.Format("Scan_BulkDone", removed, removed + left.Count) };
        if (stopped)
        {
            parts.Add(Loc.Get("Scan_BulkStopped"));
        }

        if (left.Count > 0)
        {
            var names = string.Join(", ", left.Take(MaxNamesInBar));
            parts.Add(Loc.Format("Scan_BulkLeft", left.Count > MaxNamesInBar ? $"{names}, +{left.Count - MaxNamesInBar}" : names));
        }

        if (needsRestart)
        {
            parts.Add(Loc.Get("Scan_BulkRestart"));
        }

        return string.Join(" ", parts);
    }
}
