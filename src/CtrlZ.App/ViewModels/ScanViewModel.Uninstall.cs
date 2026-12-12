// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CtrlZ.App.Localization;
using CtrlZ.Core.Install;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Uninstall;

namespace CtrlZ.App.ViewModels;

/// <summary>Removing one app from the list, with the app's own uninstaller.</summary>
public sealed partial class ScanViewModel
{
    private CancellationTokenSource? _uninstallCts;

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
            ? Loc.Format("Scan_UninstallConfirm", item.Name) + "\n\n" + Loc.Format("Scan_UninstallStarts", $"{command.FileName} {command.Arguments}".Trim())
            : Loc.Format("Scan_UninstallConfirmStore", item.Name);
        if (!_dialogs.Confirm(Loc.Format("Scan_UninstallTitle", item.Name), message, Loc.Get("Scan_Uninstall"), danger: true))
        {
            return;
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
            : Loc.Format("Scan_UninstallWaiting", item.Name);

        var token = _uninstallCts.Token;
        var result = await Task.Run(() => _services.Uninstaller.RunAsync(plan, token));
        switch (result.Outcome)
        {
            case UninstallOutcome.Removed:
                Remove(item);
                UninstallText = Loc.Format("Scan_UninstallDone", item.Name);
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
