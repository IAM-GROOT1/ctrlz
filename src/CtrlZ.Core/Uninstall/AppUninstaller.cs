// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;

namespace CtrlZ.Core.Uninstall;

public enum UninstallOutcome
{
    /// <summary>Windows no longer lists the app.</summary>
    Removed,

    /// <summary>Removed, and Windows wants a restart to clear the last files.</summary>
    RemovedNeedsRestart,

    /// <summary>The uninstaller ended and the app is still there: cancelled, failed, or handed over to another program.</summary>
    StillInstalled,

    /// <summary>The user said no to Windows' permission prompt.</summary>
    PermissionRefused,

    /// <summary>The user stopped waiting; the uninstaller itself was left alone.</summary>
    StoppedWaiting,
    Failed
}

public sealed record UninstallResult(UninstallOutcome Outcome, string? Detail = null)
{
    public bool IsRemoved => Outcome is UninstallOutcome.Removed or UninstallOutcome.RemovedNeedsRestart;
}

/// <summary>How an app can be removed, read fresh from Windows.</summary>
/// <param name="IsGone">Windows no longer lists the app, so there is nothing to remove.</param>
/// <param name="Command">The app's own uninstaller; null for a Store app or when it is missing.</param>
/// <param name="PackageFamily">Set for a Store app.</param>
/// <param name="QuietCommand">Removes the app without its own windows; null when that is not known for sure.</param>
public sealed record UninstallPlan(
    string Name, bool IsGone, UninstallCommand? Command, string? PackageFamily, string? RegistryKey, UninstallCommand? QuietCommand = null)
{
    public bool CanRun => !IsGone && (Command is not null || PackageFamily is not null);

    public bool CanRunQuietly => !IsGone && QuietCommand is not null;
}

/// <summary>
/// Removes an app with its own uninstaller, in its own window, or quietly when the user asks and the
/// app supports it. Nothing is deleted by CTRL+Z itself, and an app only counts as removed once
/// Windows stops listing it.
/// </summary>
public sealed class AppUninstaller
{
    /// <summary>The key of CTRL+Z's own setup: an app cannot remove itself while it runs.</summary>
    private const string OwnKey = "{0941C8F1-8BBA-4F3E-822A-7DDB6598644A}_is1";

    /// <summary>A "goodbye" page that stays open does not hold up a single uninstall for longer.</summary>
    private static readonly TimeSpan GoodbyePatience = TimeSpan.FromSeconds(8);

    /// <summary>With more apps to come, the window gets longer, so the next one rarely opens on top of it.</summary>
    private static readonly TimeSpan GoodbyePatienceInARow = TimeSpan.FromSeconds(30);

    private readonly IUninstallSystem _system;
    private readonly IAppLog _log;
    private readonly TimeSpan _poll;

    public AppUninstaller(IUninstallSystem system, IAppLog log, TimeSpan? poll = null)
    {
        _system = system;
        _log = log;
        _poll = poll ?? TimeSpan.FromMilliseconds(400);
    }

    /// <summary>True when the Scan page can offer to remove this app.</summary>
    public static bool IsOffered(ScannedApp app) =>
        !app.NoRemove && (IsDesktopKey(app.RegistryKey)
            ? !string.IsNullOrWhiteSpace(app.UninstallString) && !app.RegistryKey!.EndsWith(OwnKey, StringComparison.OrdinalIgnoreCase)
            : app.IsStoreApp && !string.IsNullOrWhiteSpace(app.RegistryKey));

    /// <summary>Desktop apps carry hive\view\path; Store apps carry their package family name.</summary>
    private static bool IsDesktopKey(string? key) => key?.Contains('\\') == true;

    /// <summary>Looks the app up again, because it may have changed or gone since the scan.</summary>
    public UninstallPlan Prepare(ScannedApp app)
    {
        if (!IsDesktopKey(app.RegistryKey))
        {
            return new UninstallPlan(app.Name, false, null, app.IsStoreApp ? app.RegistryKey : null, null);
        }

        var entry = _system.ReadEntry(app.RegistryKey!);
        if (entry is null)
        {
            return new UninstallPlan(app.Name, true, null, null, app.RegistryKey);
        }

        var command = UninstallCommand.Parse(entry.Command, entry.Is32Bit);
        return new UninstallPlan(
            app.Name, false, command, null, app.RegistryKey, UninstallCommand.Quiet(command, entry.QuietCommand, entry.Is32Bit, app.RegistryKey));
    }

    /// <summary>
    /// One app of several. It is looked up again, because an earlier uninstaller may have taken it
    /// along, and nothing that goes wrong with it stops the apps after it.
    /// </summary>
    /// <param name="quiet">Without the app's own windows, when it supports that.</param>
    public async Task<UninstallResult> RunNextAsync(ScannedApp app, CancellationToken stopWaiting = default, bool quiet = false)
    {
        UninstallPlan plan;
        try
        {
            plan = Prepare(app);
        }
        catch (Exception ex)
        {
            _log.Write(LogLevel.Warning, $"Uninstalling {app.Name} failed. " + LogPrivacy.Describe(ex));
            return new UninstallResult(UninstallOutcome.Failed, ex.Message);
        }

        if (plan.IsGone)
        {
            return new UninstallResult(UninstallOutcome.Removed);
        }

        return plan.CanRun
            ? await RunCoreAsync(plan, quiet, stopWaiting, GoodbyePatienceInARow).ConfigureAwait(false)
            : new UninstallResult(UninstallOutcome.Failed);
    }

    /// <param name="stopWaiting">Ends the waiting only. A half-finished uninstaller is never killed.</param>
    /// <param name="quiet">Without the app's own windows, when it supports that.</param>
    public Task<UninstallResult> RunAsync(UninstallPlan plan, CancellationToken stopWaiting = default, bool quiet = false) =>
        RunCoreAsync(plan, quiet, stopWaiting, GoodbyePatience);

    private async Task<UninstallResult> RunCoreAsync(UninstallPlan plan, bool quiet, CancellationToken stopWaiting, TimeSpan goodbye)
    {
        if (!plan.CanRun)
        {
            throw new InvalidOperationException("This plan has nothing to run.");
        }

        var command = quiet && plan.QuietCommand is { } quietCommand ? quietCommand : plan.Command;
        var kind = plan.PackageFamily is not null ? "Store app" : command!.IsWindowsInstaller ? "Windows Installer" : "own uninstaller";
        if (command != plan.Command)
        {
            kind += ", quietly";
        }

        _log.Write(LogLevel.Info, $"Uninstall started: {plan.Name} ({kind}).");
        UninstallResult result;
        try
        {
            result = plan.PackageFamily is not null
                ? await RemoveStoreAppAsync(plan.PackageFamily, stopWaiting).ConfigureAwait(false)
                : await RunUninstallerAsync(plan, command!, stopWaiting, goodbye, quietly: command != plan.Command).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = new UninstallResult(UninstallOutcome.StoppedWaiting);
        }
        catch (Exception ex)
        {
            _log.Write(LogLevel.Warning, $"Uninstalling {plan.Name} failed. " + LogPrivacy.Describe(ex));
            return new UninstallResult(UninstallOutcome.Failed, ex.Message);
        }

        _log.Write(LogLevel.Info, $"Uninstall ended: {plan.Name}, {result.Outcome}.");
        return result;
    }

    private async Task<UninstallResult> RemoveStoreAppAsync(string family, CancellationToken stopWaiting)
    {
        var (removed, error) = await _system.RemoveStoreAppAsync(family).WaitAsync(stopWaiting).ConfigureAwait(false);
        return removed ? new UninstallResult(UninstallOutcome.Removed) : new UninstallResult(UninstallOutcome.Failed, error);
    }

    private async Task<UninstallResult> RunUninstallerAsync(
        UninstallPlan plan, UninstallCommand command, CancellationToken stopWaiting, TimeSpan goodbye, bool quietly = false)
    {
        // A quiet uninstaller has no goodbye page: while it runs, it is still deleting, and its folder
        // must not be offered as left behind yet.
        var waitForTheEnd = command.IsWindowsInstaller || quietly;
        // Windows uses process numbers again. A program that was already running is never part of the
        // uninstaller, even when the number of what started it is now the uninstaller's.
        var before = _system.Processes().ToHashSet();
        using var process = _system.Start(command);
        if (process is null)
        {
            return new UninstallResult(UninstallOutcome.PermissionRefused);
        }

        // Many uninstallers copy themselves to the Temp folder, start the copy and end at once, so
        // everything they start is followed too.
        var family = new HashSet<int> { process.Id };
        var goneFor = 0;
        var endedFor = 0;

        // Windows Installer drops the entry before it is finished, and can still undo everything.
        // Other uninstallers may stay open on a "goodbye" page that nobody has to wait for.
        var patience = Steps(waitForTheEnd ? TimeSpan.FromMinutes(10) : goodbye);
        var grace = Steps(TimeSpan.FromSeconds(3));
        while (true)
        {
            try
            {
                await Task.Delay(_poll, stopWaiting).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (goneFor > 0 && !waitForTheEnd)
            {
                // Only its "goodbye" page was still open.
                return new UninstallResult(UninstallOutcome.Removed);
            }

            var running = IsRunning(family, before);
            var gone = _system.ReadEntry(plan.RegistryKey!) is null;
            goneFor = gone ? goneFor + 1 : 0;
            endedFor = running ? 0 : endedFor + 1;

            if (gone && (!running || goneFor >= patience))
            {
                return new UninstallResult(NeedsRestart(process.ExitCode) ? UninstallOutcome.RemovedNeedsRestart : UninstallOutcome.Removed);
            }

            if (endedFor >= grace)
            {
                return new UninstallResult(UninstallOutcome.StillInstalled);
            }
        }
    }

    private int Steps(TimeSpan time) => Math.Max(1, (int)(time / TimeSpan.FromMilliseconds(400)));

    /// <summary>Adds what the known processes have started, and says whether any of them still runs.</summary>
    private bool IsRunning(HashSet<int> family, HashSet<(int Id, int ParentId)> before)
    {
        var processes = _system.Processes().Where(process => !before.Contains(process)).ToList();
        bool added;
        do
        {
            added = false;
            foreach (var (id, parent) in processes)
            {
                added |= family.Contains(parent) && family.Add(id);
            }
        }
        while (added);
        return processes.Any(process => family.Contains(process.Id));
    }

    // 3010 and 1641: Windows Installer's "done, restart needed" and "done, restarting".
    private static bool NeedsRestart(int? exitCode) => exitCode is 3010 or 1641;
}
