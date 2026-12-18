// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Localization;
using System.Text.RegularExpressions;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Install;

public sealed partial class WingetSourceInstaller : ISourceInstaller
{
    private readonly WingetCli _winget;
    private readonly WingetDirectInstaller? _direct;
    private readonly Func<string?> _language;

    // winget's "no installer fits" and "no package found".
    private const int NoApplicableInstaller = unchecked((int)0x8A150010);
    private const int NoPackageFound = unchecked((int)0x8A150014);
    private const int NoSuchSource = unchecked((int)0x8A150012);
    private const string PublicSource = "winget";

    /// <param name="direct">
    /// Installs from winget's public catalog without winget when winget is missing or fails;
    /// null keeps winget as the only way.
    /// </param>
    /// <param name="language">The Settings choice of install language; null or empty follows Windows.</param>
    public WingetSourceInstaller(WingetCli winget, WingetDirectInstaller? direct = null, Func<string?>? language = null)
    {
        _winget = winget;
        _direct = direct;
        _language = language ?? (() => null);
    }

    public bool CanHandle(AppSource source) => source is AppSource.Winget or AppSource.MicrosoftStore;

    /// <summary>
    /// Product ids from the Microsoft Store source are 12-character alphanumeric ids.
    /// A winget id such as Microsoft.PowerToys must not be forced to msstore.
    /// </summary>
    internal static bool IsStoreProduct(AppEntry app) =>
        app.Source == AppSource.MicrosoftStore &&
        Regex.IsMatch(app.PackageId ?? string.Empty, "^9[A-Za-z0-9]{11}$");

    [GeneratedRegex(@"(\d{1,3})\s*%")]
    private static partial Regex PercentRegex();

    public async Task<InstallResult> InstallAsync(AppEntry app, InstallContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(app.PackageId))
        {
            return InstallResult.NeedsAction(
                CoreText.Get("WingetSourceInstaller_NoWingetPackageIdIs"));
        }

        var isStore = IsStoreProduct(app);
        // Store products are not in winget's public catalog, so only winget can install them.
        var direct = isStore ? null : _direct;

        if (!await _winget.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_winget.IsCatalogBlockedByPolicy)
            {
                return InstallResult.NeedsAction(CoreText.Get("Winget_BlockedByPolicy"));
            }

            if (direct is not null)
            {
                context.Line(CoreText.Get("WingetDirect_WingetMissing"));
                return await direct.InstallAsync(app, context, cancellationToken).ConfigureAwait(false);
            }

            return InstallResult.NeedsAction(
                CoreText.Get("WingetSourceInstaller_WingetIsNotAvailableInstall"));
        }

        // Naming the source saves winget from asking the Microsoft Store about every app. Where the PC has
        // sources of its own, or an administrator turned the public list off, winget decides as before.
        var source = isStore ? "msstore"
            : !_winget.IsCatalogBlockedByPolicy && await _winget.HasOnlyBuiltInSourcesAsync(cancellationToken).ConfigureAwait(false) ? PublicSource
            : null;

        // The Store picks its own language; winget's catalog has installers per language.
        var culture = InstallLanguage.For(app.InstallLanguage, _language());
        // English (US) is what nearly every installer is in, and many declare no language at all, so
        // asking for it would only make winget look twice.
        var locale = !isStore && !InstallLanguage.IsEnglishUs(culture) ? culture.Name : null;
        var localized = !isStore ? InstallLanguage.LanguagePackage(app.PackageId, culture) : null;
        var packageId = localized ?? app.PackageId;
        var lastPercent = -1;
        var handedOver = false;
        if (context.Prepared is { } prepared)
        {
            try
            {
                handedOver = await prepared.GiveToWingetAsync().ConfigureAwait(false);
                if (handedOver)
                {
                    // winget shows a percentage only for its own download, and there is none now.
                    context.Report(app, InstallStatus.Installing, CoreText.Get("WingetSourceInstaller_Installing"));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                context.Warn($"The file downloaded ahead for {app.PackageId} could not be given to winget: {ex.Message}");
            }
        }

        var result = await RunWingetAsync(packageId, locale).ConfigureAwait(false);
        if (localized is not null && IsNotFound(result))
        {
            context.Line(CoreText.Format("InstallLanguage_NoLanguagePackage", localized, app.PackageId));
            packageId = app.PackageId;
            result = await RunWingetAsync(packageId, locale).ConfigureAwait(false);
        }

        if (source == PublicSource && IsNotInSource(result))
        {
            // Only another source this PC has (a company's, or the Store) can know it.
            source = null;
            result = await RunWingetAsync(packageId, locale).ConfigureAwait(false);
        }

        if (locale is not null && IsNoInstallerForLanguage(result))
        {
            context.Line(CoreText.Format("InstallLanguage_NoInstallerInLanguage", culture.NativeName));
            result = await RunWingetAsync(packageId, null).ConfigureAwait(false);
        }

        Task<ProcessResult> RunWingetAsync(string id, string? withLocale)
        {
            context.Line($"winget install --id {id} --exact --silent" + (source is null ? string.Empty : $" --source {source}") +
                         (withLocale is null ? string.Empty : $" --locale {withLocale}"));
            return _winget.InstallAsync(
            id,
            source,
            line =>
            {
                var text = CleanLine(line.Text);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }

                context.Line(text);
                var match = PercentRegex().Match(text);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var percent) &&
                    percent is >= 0 and <= 100 && percent > lastPercent)
                {
                    lastPercent = percent;
                    context.Report(app, InstallStatus.Installing, CoreText.Format("WingetSourceInstaller_DownloadingOrInstalling", percent), percent / 100d);
                }
            },
            cancellationToken,
            withLocale);
        }

        if (handedOver && context.Prepared is { } given && result.CombinedOutput.Contains(given.Url, StringComparison.OrdinalIgnoreCase))
        {
            // winget prints the link of a file only when it downloads it itself.
            given.Ignored();
        }

        var combined = result.CombinedOutput;
        if (result.ExitCode == 0 ||
            combined.Contains("already installed", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("No available upgrade", StringComparison.OrdinalIgnoreCase))
        {
            context.Report(app, InstallStatus.Success, CoreText.Get("WingetSourceInstaller_InstalledWithWinget"), 1);
            return InstallResult.Ok(CoreText.Get("WingetSourceInstaller_InstalledWithWinget"));
        }

        if (result.ExitCode is 3010 or 1641 || IsRebootNeeded(result.ExitCode) ||
            combined.Contains("reboot", StringComparison.OrdinalIgnoreCase) && result.ExitCode == 0)
        {
            context.Report(app, InstallStatus.RebootRequired, CoreText.Get("WingetSourceInstaller_ARestartIsNeededTo"), 1);
            return InstallResult.Reboot(CoreText.Get("WingetSourceInstaller_InstalledButWindowsNeedsA"));
        }

        if (result.ExitCode == -1978335189 || result.ExitCode == unchecked((int)0x8A15002B) ||
            result.ExitCode == unchecked((int)0x8A15010D) || result.ExitCode == unchecked((int)0x8A150061))
        {
            context.Report(app, InstallStatus.Success, CoreText.Get("WingetSourceInstaller_AlreadyInstalled"), 1);
            return InstallResult.Ok(CoreText.Get("WingetSourceInstaller_AlreadyInstalled"));
        }

        if (result.ExitCode == 1618 || result.ExitCode == unchecked((int)0x8A150102) || combined.Contains("another installation is in progress", StringComparison.OrdinalIgnoreCase))
        {
            return InstallResult.NeedsAction(CoreText.Get("WingetSourceInstaller_AnotherInstallerIsAlreadyRunning"));
        }

        if (result.TimedOut)
        {
            return InstallResult.Fail(CoreText.Get("WingetSourceInstaller_WingetTimedOutAfter45"));
        }

        var error = ExtractError(combined, result.ExitCode);
        if (direct is not null && ShouldInstallDirectly(result.ExitCode) && !_winget.IsCatalogBlockedByPolicy)
        {
            context.Line(CoreText.Format("WingetDirect_WingetFailedTrying", error));
            var fallback = await direct.InstallAsync(app, context, cancellationToken).ConfigureAwait(false);
            if (fallback.Success)
            {
                return fallback;
            }

            error = CoreText.Format("WingetDirect_BothFailed", error, fallback.Error ?? fallback.Detail ?? string.Empty);
        }

        context.Report(app, InstallStatus.Failed, error);
        return InstallResult.Fail(error, result.ExitCode);
    }

    /// <summary>winget's "restart needed to finish" and "restart started" (0x8A150109, 0x8A15010B).</summary>
    internal static bool IsRebootNeeded(int exitCode) =>
        exitCode == unchecked((int)0x8A150109) || exitCode == unchecked((int)0x8A15010B);

    /// <summary>
    /// Whether a failed winget run may be followed by CTRL+Z's own download from winget's catalog.
    /// Only when winget failed before an installer ran (it could not read its source, find the
    /// package or download the file) or winget itself crashed. Never after the person cancelled,
    /// after a policy block, or once an installer has run (0x8A1501xx and plain exit codes), so an
    /// installer is never started twice and an administrator's winget policy is never bypassed.
    /// See winget's returnCodes.md.
    /// </summary>
    /// <summary>winget found the package, but no installer in the language asked for.</summary>
    internal static bool IsNoInstallerForLanguage(ProcessResult result) =>
        result.ExitCode == NoApplicableInstaller ||
        result.ExitCode != 0 && result.CombinedOutput.Contains("No applicable installer", StringComparison.OrdinalIgnoreCase);

    /// <summary>The package is not in winget's public source, or this PC has no source of that name.</summary>
    internal static bool IsNotInSource(ProcessResult result) => IsNotFound(result) || result.ExitCode == NoSuchSource;

    internal static bool IsNotFound(ProcessResult result) =>
        result.ExitCode == NoPackageFound ||
        result.ExitCode != 0 && result.CombinedOutput.Contains("No package found", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldInstallDirectly(int exitCode)
    {
        var code = unchecked((uint)exitCode);
        if ((code & 0xFFFF0000) == 0x8A150000)
        {
            return (code & 0xFFFF) < 0x100 && code is not (
                0x8A150005 or // Ctrl+C
                0x8A15006A or // shutdown signal
                0x8A150006 or // the installer ran and failed
                0x8A150049 or // the MSI ran and failed
                0x8A150052 or // the portable install ran and failed
                0x8A15001B or 0x8A15001C or 0x8A15003A or // blocked by policy
                0x8A15002D or 0x8A150060 or // refused by a security check or a malware scan
                0x8A15004F or 0x8A150054 or // this or a newer version is already there
                0x8A150041 or 0x8A150046 or // agreements not accepted
                0x8A150056 or 0x8A15007D or // must not run as administrator
                0x8A150077); // sign-in cancelled
        }

        // Windows tried to install the package and refused, for example because the app is open.
        if (code is >= 0x80073CF0 and <= 0x80073DFF)
        {
            return false;
        }

        // Other HRESULTs mean winget itself broke (a missing DLL, a crash), except "cancelled".
        return exitCode < 0 && code != 0x800704C7;
    }

    private static string CleanLine(string text)
    {
        var cleaned = new string(text.Where(c => c is not ('\r' or '\b' or '\0')).ToArray()).Trim();
        return cleaned;
    }

    private static string ExtractError(string output, int exitCode)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.Contains('%') && !line.StartsWith("â", StringComparison.Ordinal))
            .TakeLast(4)
            .ToArray();
        var text = string.Join(' ', lines);
        if (text.Length > 500)
        {
            text = text[..500];
        }

        return string.IsNullOrWhiteSpace(text)
            ? CoreText.Format("WingetSourceInstaller_WingetFailedWithExitCode", exitCode)
            : CoreText.Format("WingetSourceInstaller_WingetFailed", exitCode, text);
    }
}
