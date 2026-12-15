// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CtrlZ.App.Localization;
using CtrlZ.App.Views;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Uninstall;

namespace CtrlZ.App.ViewModels;

/// <summary>Removing one app from the list, with the app's own uninstaller.</summary>
public sealed partial class ScanViewModel
{
    private CancellationTokenSource? _uninstallCts;
    private LeftoverFinder? _leftoverFinder;

    /// <summary>The last answer to "remove quietly", offered again while the app runs.</summary>
    private bool _quietChosen;

    private LeftoverFinder Leftovers => _leftoverFinder ??= LeftoverFinder.ForThisPc(_services.Paths.Root);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUninstall))]
    private bool _isUninstalling;

    /// <summary>What the uninstall is doing or how it ended; empty hides the bar.</summary>
    [ObservableProperty]
    private string _uninstallText = string.Empty;

    /// <summary>One at a time: most uninstallers refuse to run next to another one.</summary>
    public bool CanUninstall => !IsUninstalling;

    [RelayCommand]
    private void StopWaiting() => _uninstallCts?.Cancel();

    [RelayCommand]
    private void CloseUninstallText()
    {
        if (!IsUninstalling)
        {
            UninstallText = string.Empty;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task UninstallAsync(ScanItemViewModel? item)
    {
        if (item is null || IsUninstalling)
        {
            return;
        }

        IsUninstalling = true;
        UninstallText = string.Empty;
        try
        {
            await UninstallCoreAsync(item);
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Error, "The uninstall could not be started. " + LogPrivacy.Describe(ex));
            UninstallText = string.Empty;
            _dialogs.Error(Loc.Format("Scan_UninstallFailed", item.Name) + " " + ex.Message);
        }
        finally
        {
            item.IsUninstalling = false;
            IsUninstalling = false;
        }
    }

    private async Task UninstallCoreAsync(ScanItemViewModel item)
    {
        var plan = await Task.Run(() => _services.Uninstaller.Prepare(item.App));
        if (plan.IsGone)
        {
            Remove(item);
            UninstallText = Loc.Format("Scan_UninstallAlreadyGone", item.Name);
            return;
        }

        if (!plan.CanRun)
        {
            if (_dialogs.Confirm(
                    Loc.Format("Scan_UninstallTitle", item.Name), Loc.Get("Scan_UninstallNoProgram"), Loc.Get("Scan_UninstallOpenSettings")))
            {
                Process.Start(new ProcessStartInfo("ms-settings:appsfeatures") { UseShellExecute = true })?.Dispose();
            }

            return;
        }

        var message = plan.Command is { } command
            ? Loc.Format("Scan_UninstallConfirm", item.Name) + "\n\n" + Loc.Format("Scan_UninstallStarts", $"{command.FileName} {command.Arguments}".Trim()) +
              (plan.CanRunQuietly && plan.QuietCommand is { } quietCommand
                  ? "\n" + Loc.Format("Scan_UninstallStartsQuiet", $"{quietCommand.FileName} {quietCommand.Arguments}".Trim())
                  : string.Empty)
            : Loc.Format("Scan_UninstallConfirmStore", item.Name);
        var answer = _dialogs.Show(
            Loc.Format("Scan_UninstallTitle", item.Name),
            message,
            Loc.Get("Scan_Uninstall"),
            checkText: plan.CanRunQuietly ? Loc.Get("Scan_UninstallQuiet") : null,
            danger: true,
            isChecked: _quietChosen);
        if (answer.Outcome != DialogOutcome.Primary)
        {
            return;
        }

        var quiet = plan.CanRunQuietly && answer.IsChecked;
        if (plan.CanRunQuietly)
        {
            _quietChosen = answer.IsChecked;
        }

        // The same lock an install run holds, so the two never get in each other's way.
        using var installLock = InstallLock.TryAcquire();
        if (installLock is null)
        {
            _dialogs.Info(Loc.Get("Scan_UninstallBusy"));
            return;
        }

        using var activity = _services.Activity.Begin(Loc.Format("Scan_UninstallActivity", item.Name));
        _uninstallCts?.Dispose();
        _uninstallCts = new CancellationTokenSource();
        item.IsUninstalling = true;
        UninstallText = plan.Command is null
            ? Loc.Format("Scan_UninstallActivity", item.Name)
            : quiet ? Loc.Format("Scan_UninstallQuietWaiting", item.Name) : Loc.Format("Scan_UninstallWaiting", item.Name);

        var token = _uninstallCts.Token;
        var places = plan.Command is null ? null : await Task.Run(() => Leftovers.Places(item.App, plan.Command));
        var result = await Task.Run(() => _services.Uninstaller.RunAsync(plan, token, quiet));
        switch (result.Outcome)
        {
            case UninstallOutcome.Removed:
                Remove(item);
                UninstallText = Loc.Format("Scan_UninstallDone", item.Name);
                activity.Dispose();
                AddToUninstallText(await OfferLeftoversAsync(places is null ? [] : [places]));
                break;
            case UninstallOutcome.RemovedNeedsRestart:
                Remove(item);
                UninstallText = Loc.Format("Scan_UninstallRestart", item.Name);
                break;
            case UninstallOutcome.PermissionRefused:
                UninstallText = Loc.Format("Scan_UninstallRefused", item.Name);
                break;
            case UninstallOutcome.StoppedWaiting:
                UninstallText = Loc.Format("Scan_UninstallStopped", item.Name);
                break;
            case UninstallOutcome.StillInstalled:
                UninstallText = Loc.Format("Scan_UninstallStillThere", item.Name);
                break;
            default:
                UninstallText = string.Empty;
                _dialogs.Error(Loc.Format("Scan_UninstallFailed", item.Name) + " " + result.Detail);
                break;
        }
    }

    /// <summary>
    /// Offers the folders the removed apps left behind, and moves the ticked ones to the Recycle Bin.
    /// Returns what happened, or nothing when there was nothing to offer or the user kept them.
    /// </summary>
    private async Task<string> OfferLeftoversAsync(IReadOnlyList<LeftoverPlaces> removed)
    {
        if (removed.Count == 0)
        {
            return string.Empty;
        }

        // Every program Windows still lists, hidden parts included, and not only the rows of the last scan.
        var staying = Items.Select(row => row.App).ToList();
        IReadOnlyList<Leftover> found;
        try
        {
            found = await Task.Run(() =>
            {
                var everything = staying.Concat(new CtrlZ.Core.Services.RegistryAppScanner(_services.Log).Scan(includeHidden: true));
                var others = everything.Select(app => (app.Name, Leftovers.FoldersOf(app))).ToList();
                return removed.SelectMany(places => Leftovers.Find(places, others)).ToList();
            });
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Warning, "Looking for leftover folders failed. " + LogPrivacy.Describe(ex));
            return string.Empty;
        }

        if (found.Count == 0)
        {
            return string.Empty;
        }

        _services.Log.Write(LogLevel.Info, $"Leftover folders found: {found.Count}.");
        var severalApps = found.Select(leftover => leftover.AppName).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        var choices = found.Select(leftover => (LeftoverText(leftover, severalApps), leftover.TickedByDefault)).ToList();
        var answer = _dialogs.Show(
            Loc.Get("Scan_LeftoversTitle"), Loc.Get("Scan_LeftoversMessage"), Loc.Get("Scan_LeftoversRecycle"), Loc.Get("Scan_LeftoversKeep"), choices: choices);
        var chosen = answer.Outcome == DialogOutcome.Primary
            ? found.Where((_, index) => index < answer.Choices.Count && answer.Choices[index]).Select(leftover => leftover.Path).ToList()
            : [];
        if (chosen.Count == 0)
        {
            return string.Empty;
        }

        IReadOnlyList<string> stillThere;
        using (_services.Activity.Begin(Loc.Get("Scan_LeftoversRecycle")))
        {
            stillThere = RecycleBin.Move(chosen, _dialogs.OwnerHandle);
        }

        _services.Log.Write(LogLevel.Info, $"Leftover folders moved to the Recycle Bin: {chosen.Count - stillThere.Count} of {chosen.Count}.");
        return Loc.Format("Scan_LeftoversMoved", chosen.Count - stillThere.Count, chosen.Count);
    }

    public static string LeftoverText(Leftover leftover, bool withAppName)
    {
        var size = FileUtil.FormatBytes(leftover.Bytes);
        var text = leftover.IsSettings ? Loc.Format("Scan_LeftoverSettings", leftover.Path, size) : Loc.Format("Scan_LeftoverFolder", leftover.Path, size);
        return withAppName ? Loc.Format("Scan_LeftoverOf", leftover.AppName, text) : text;
    }

    private void AddToUninstallText(string more)
    {
        if (more.Length > 0)
        {
            UninstallText = UninstallText.Length == 0 ? more : UninstallText + " " + more;
        }
    }

    /// <summary>Takes the app off the list. A new scan may have replaced the row in the meantime.</summary>
    private void Remove(ScanItemViewModel item)
    {
        foreach (var row in Items.Where(row => row == item || row.App.RegistryKey == item.App.RegistryKey).ToList())
        {
            row.SelectionChanged -= OnItemSelectionChanged;
            Items.Remove(row);
        }

        UpdateCounts();
        ScanStatus = Loc.Format("Scan_FoundProgramsMatchedUnmatched", TotalCount, MatchedCount, UnmatchedCount);
    }
}
