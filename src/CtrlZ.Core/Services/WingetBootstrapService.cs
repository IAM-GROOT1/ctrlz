// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Localization;
using System.Text.RegularExpressions;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;

namespace CtrlZ.Core.Services;

public sealed class WingetBootstrapException : Exception
{
    public WingetBootstrapException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Makes winget usable on a clean Windows install. Normally winget is already present on
/// Windows 11; the fallback downloads App Installer and registers the MSIX bundle.
/// </summary>
public sealed partial class WingetBootstrapService
{
    private static readonly Version MinimumRecommendedVersion = new(1, 6);

    /// <summary>
    /// Microsoft's short link first, then the same bundle from Microsoft's own winget-cli releases
    /// on GitHub if the short link fails. Both are Microsoft-published; Windows checks the bundle's
    /// signature when it is registered.
    /// </summary>
    public static readonly IReadOnlyList<string> AppInstallerUrls =
    [
        "https://aka.ms/getwinget",
        "https://github.com/microsoft/winget-cli/releases/latest/download/Microsoft.DesktopAppInstaller_8wekyb3d8bbwe.msixbundle"
    ];
    private readonly WingetCli _winget;
    private readonly DownloadService _downloads;
    private readonly ProcessRunner _runner;
    private readonly AppPaths _paths;
    private readonly IAppLog _log;
    private readonly AppInstallerAttempts _attempts;

    public WingetBootstrapService(WingetCli winget, DownloadService downloads, ProcessRunner runner, AppPaths paths, IAppLog log)
    {
        _winget = winget;
        _downloads = downloads;
        _runner = runner;
        _paths = paths;
        _log = log;
        _attempts = new AppInstallerAttempts(paths.State);
    }

    /// <summary>How long an install waits for the App Installer download before it goes on without winget.</summary>
    internal TimeSpan DownloadLimit { get; init; } = TimeSpan.FromMinutes(2);

    [GeneratedRegex(@"(\d+)\.(\d+)(?:\.(\d+))?")]
    private static partial Regex VersionRegex();

    /// <param name="giveUpSoon">
    /// For installs that also work without winget: limits the download time and does not repeat a
    /// recent failure. Leave it off when the user asked for winget, or when only winget will do.
    /// </param>
    public async Task<bool> EnsureReadyAsync(
        Action<string> log, CancellationToken cancellationToken = default, bool giveUpSoon = false)
    {
        if (await _winget.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            log(CoreText.Format("WingetBootstrapService_WingetIsAvailable", _winget.Version));
            if (TryParseVersion(_winget.Version, out var version) && version < MinimumRecommendedVersion)
            {
                log(CoreText.Format("WingetBootstrapService_WingetIsOlderThanThe", _winget.Version, MinimumRecommendedVersion));
                var update = await _winget.UpgradeAppInstallerAsync(
                    line => { if (!string.IsNullOrWhiteSpace(line.Text)) log(line.Text.Trim()); },
                    cancellationToken).ConfigureAwait(false);
                if (update.ExitCode == 0)
                {
                    _winget.ResetDiscovery();
                    await _winget.EnsureDiscoveredAsync(cancellationToken).ConfigureAwait(false);
                    log(CoreText.Get("WingetBootstrapService_WingetUpdateCompleted"));
                }
                else
                {
                    log(CoreText.Get("WingetBootstrapService_WingetCouldNotUpdateItself"));
                }
            }

            return true;
        }

        if (_winget.IsBlockedByPolicy)
        {
            throw new WingetBootstrapException(CoreText.Get("Winget_BlockedByPolicy"));
        }

        return await SetUpAsync(log, giveUpSoon, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshes winget's app list once before a run. A failure only means winget does it itself later.
    /// </summary>
    public async Task RefreshCatalogAsync(Action<string> log, CancellationToken cancellationToken = default)
    {
        if (!await _winget.IsAvailableAsync(cancellationToken).ConfigureAwait(false) || _winget.IsCatalogBlockedByPolicy)
        {
            return;
        }

        log(CoreText.Get("WingetBootstrapService_RefreshingCatalog"));
        var result = await _winget.RefreshCatalogAsync(cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            _log.Write(LogLevel.Warning, $"winget source update ended with {result.ExitCode}.");
        }
    }

    /// <summary>Downloads and registers App Installer.</summary>
    internal async Task<bool> SetUpAsync(Action<string> log, bool giveUpSoon, CancellationToken cancellationToken)
    {
        if (giveUpSoon && _attempts.NextAttempt(DateTimeOffset.UtcNow) is { } next)
        {
            throw new WingetBootstrapException(
                CoreText.Format("WingetBootstrapService_NotTriedAgain", next.ToLocalTime()));
        }

        log(CoreText.Get("WingetBootstrapService_WingetIsMissingDownloadingMicrosoft"));
        Directory.CreateDirectory(_paths.Downloads);
        try
        {
            var download = await DownloadAsync(giveUpSoon, cancellationToken).ConfigureAwait(false);

            if (download.Size < 512 * 1024)
            {
                throw new WingetBootstrapException(
                    "The App Installer download was unexpectedly small. Download it manually from https://aka.ms/getwinget.");
            }

            log(CoreText.Format("WingetBootstrapService_DownloadedAppInstallerRegisteringIt", FileUtil.FormatBytes(download.Size)));
            var script = $"Add-AppxPackage -Path '{download.Path.Replace("'", "''")}' -ForceApplicationShutdown";
            var result = await _runner.RunAsync(
                "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
                new ProcessRunOptions
                {
                    Timeout = TimeSpan.FromMinutes(10),
                    // PowerShell's full error goes to the app log; the user gets one short reason.
                    OnLine = line => { if (!string.IsNullOrWhiteSpace(line.Text)) _log.Write(LogLevel.Info, "App Installer setup: " + line.Text.Trim()); }
                },
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (result.ExitCode != 0)
            {
                _attempts.RecordFailure(DateTimeOffset.UtcNow);
                throw new WingetBootstrapException(
                    $"App Installer could not be set up ({ShortReason(ErrorText(result))}). Install it from https://aka.ms/getwinget, then retry.");
            }

            _attempts.Clear();
            _winget.ResetDiscovery();
            if (await _winget.IsAvailableAsync(cancellationToken).ConfigureAwait(false))
            {
                log(CoreText.Format("WingetBootstrapService_WingetIsReady", _winget.Version));
                return true;
            }

            throw new WingetBootstrapException(
                "App Installer was installed, but winget is not visible yet. Sign out and back in, or install it from https://aka.ms/getwinget.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WingetBootstrapException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Write(LogLevel.Error, "winget bootstrap failed.", ex);
            throw new WingetBootstrapException(
                "winget could not be installed automatically. Install App Installer from https://aka.ms/getwinget, then retry. " +
                ex.Message, ex);
        }
    }

    private async Task<DownloadedFile> DownloadAsync(bool giveUpSoon, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (giveUpSoon)
        {
            limit.CancelAfter(DownloadLimit);
        }

        try
        {
            return await _downloads.DownloadAsync(
                AppInstallerUrls,
                "Microsoft.DesktopAppInstaller.msixbundle",
                expectedSha256: null,
                progress: null,
                limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && limit.IsCancellationRequested)
        {
            _attempts.RecordFailure(DateTimeOffset.UtcNow);
            throw new WingetBootstrapException(CoreText.Get("WingetBootstrapService_TookTooLong"));
        }
    }

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = VersionRegex().Match(text);
        if (!match.Success)
        {
            return false;
        }

        var major = int.Parse(match.Groups[1].Value);
        var minor = int.Parse(match.Groups[2].Value);
        var build = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
        version = new Version(major, minor, build);
        return true;
    }

    private static string ErrorText(ProcessResult result) =>
        string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;

    /// <summary>
    /// Turns PowerShell's multi-line Add-AppxPackage error into one short reason for the live log,
    /// e.g. "error 0x80073CF3: it needs Microsoft.WindowsAppRuntime.1.8, which is missing".
    /// </summary>
    internal static string ShortReason(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "no details";
        }

        // PowerShell wraps long lines at the console width; join them before searching.
        var joined = string.Join(' ', text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var hresult = HResultRegex().Match(joined);
        var framework = FrameworkRegex().Match(joined);
        if (hresult.Success)
        {
            var code = "error " + hresult.Groups[1].Value.ToUpperInvariant().Replace("0X", "0x");
            return framework.Success
                ? $"{code}: it needs {framework.Groups[1].Value}, which is missing"
                : code;
        }

        var first = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => !line.StartsWith('+') && !line.StartsWith("At line", StringComparison.OrdinalIgnoreCase))
            ?? "no details";
        var colon = first.IndexOf(" : ", StringComparison.Ordinal);
        if (colon > 0 && colon < 40)
        {
            first = first[(colon + 3)..];
        }

        return first.Length <= 160 ? first.TrimEnd('.') : first[..157] + "...";
    }

    [GeneratedRegex(@"HRESULT:?\s*(0x[0-9A-Fa-f]{8})")]
    private static partial Regex HResultRegex();

    [GeneratedRegex(@"framework\s+""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex FrameworkRegex();
}
