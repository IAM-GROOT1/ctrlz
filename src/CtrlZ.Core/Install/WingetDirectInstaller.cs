// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text.RegularExpressions;
using CtrlZ.Core.Localization;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using CtrlZ.Core.WingetData;

namespace CtrlZ.Core.Install;

/// <summary>
/// Installs a winget package without winget: the installer named in winget's own (checked)
/// manifest is downloaded, its SHA-256 is verified, and it is run with the manifest's silent
/// switches. When that download link is gone and the app is published on GitHub, the newest
/// GitHub release is tried instead. As a last resort the app's homepage is named.
/// </summary>
public sealed partial class WingetDirectInstaller
{
    private readonly WingetCatalog _catalog;
    private readonly DownloadService _downloads;
    private readonly FileInstallService _files;
    private readonly GitHubSourceInstaller? _github;
    private readonly IAppLog _log;
    private readonly Func<string, string?> _websiteFor;
    private readonly Func<string?> _language;

    /// <param name="websiteFor">The app's website by winget id (from CTRL+Z's app list), named when nothing else works.</param>
    public WingetDirectInstaller(
        WingetCatalog catalog,
        DownloadService downloads,
        FileInstallService files,
        IAppLog log,
        GitHubSourceInstaller? github = null,
        Func<string, string?>? websiteFor = null,
        Func<string?>? language = null)
    {
        _language = language ?? (() => null);
        _catalog = catalog;
        _downloads = downloads;
        _files = files;
        _log = log;
        _github = github;
        _websiteFor = websiteFor ?? (_ => null);
    }

    public Task<InstallResult> InstallAsync(AppEntry app, InstallContext context, CancellationToken cancellationToken) =>
        InstallAsync(app, context, cancellationToken, new HashSet<string>(StringComparer.OrdinalIgnoreCase), level: 0);

    // winget's own limit on how deep dependencies go is small too; real manifests rarely go past one.
    private const int MostDependencyLevels = 2;

    private async Task<InstallResult> InstallAsync(
        AppEntry app, InstallContext context, CancellationToken cancellationToken, HashSet<string> started, int level)
    {
        if (string.IsNullOrWhiteSpace(app.PackageId))
        {
            return InstallResult.NeedsAction(CoreText.Get("WingetSourceInstaller_NoWingetPackageIdIs"));
        }

        context.Report(app, InstallStatus.Preparing, CoreText.Get("WingetDirect_ReadingCatalog"));
        WingetManifest? manifest;
        try
        {
            // The app's package in the install language first, such as Mozilla.Firefox.de.
            var culture = InstallLanguage.For(app.InstallLanguage, _language());
            manifest = InstallLanguage.LanguagePackage(app.PackageId, culture) is { } localized
                ? await _catalog.FindAsync(localized, cancellationToken).ConfigureAwait(false)
                : null;
            manifest ??= await _catalog.FindAsync(app.PackageId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Write(LogLevel.Warning, $"winget catalog lookup failed for {app.PackageId}: {ex.Message}");
            return InstallResult.Fail(WebsiteHint(app, null, CoreText.Format("WingetDirect_CatalogFailed", ex.Message)));
        }

        if (manifest is null)
        {
            return InstallResult.NeedsAction(WebsiteHint(app, null, CoreText.Format("WingetDirect_NotInCatalog", app.PackageId)));
        }

        var installer = manifest.Choose(culture: InstallLanguage.For(app.InstallLanguage, _language()), asAdministrator: context.IsElevated);
        if (installer is null)
        {
            return InstallResult.NeedsAction(WebsiteHint(app, manifest, WhyNone(manifest)));
        }

        started.Add(app.PackageId);
        var missing = new List<string>();
        var restartFromDependency = false;
        if (level < MostDependencyLevels)
        {
            foreach (var dependency in installer.PackageDependencies.Where(id => !started.Contains(id)))
            {
                // Reported on the app's own row: the dependency has none.
                context.Line(CoreText.Format("WingetDirect_InstallingDependency", dependency, app.Name));
                var needed = Copy(app);
                needed.Name = dependency;
                needed.PackageId = dependency;
                needed.InstallLanguage = null;
                var result = await InstallAsync(needed, context, cancellationToken, started, level + 1).ConfigureAwait(false);
                restartFromDependency |= result.Status == InstallStatus.RebootRequired;
                if (!result.Success)
                {
                    missing.Add(dependency);
                    context.Line(CoreText.Format("WingetDirect_DependencyFailed", dependency, result.Error ?? result.Detail ?? string.Empty, app.Name));
                }
            }
        }

        context.Line(CoreText.Format("WingetDirect_Using", manifest.PackageId, manifest.Version, installer.Type, installer.Architecture ?? "neutral", installer.Url));
        DownloadedFile download;
        try
        {
            context.Report(app, InstallStatus.Downloading, CoreText.Get("DirectUrlSourceInstaller_DownloadingInstaller"), 0);
            var ready = context.Prepared is { } prepared
                ? await prepared.TakeAsync(installer.Sha256, context.Paths.Downloads, FileName(manifest, installer), cancellationToken).ConfigureAwait(false)
                : null;
            download = ready ?? await _downloads.DownloadAsync(
                installer.Url,
                FileName(manifest, installer),
                installer.Sha256,
                new Progress<DownloadProgress>(p =>
                    context.Report(app, InstallStatus.Downloading, CoreText.Get("DirectUrlSourceInstaller_DownloadingInstaller"), p.Fraction)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DownloadHashMismatchException ex)
        {
            // Never fall back to another copy of a file that failed its check.
            // (Publishers that reuse one link for every version, like Sysinternals, cause this too.)
            context.Report(app, InstallStatus.Failed, CoreText.Get("DirectUrlSourceInstaller_SHA256VerificationFailed"));
            return InstallResult.Fail(WebsiteHint(app, manifest, ex.Message));
        }
        catch (Exception ex)
        {
            _log.Write(LogLevel.Warning, $"Direct download for {app.PackageId} failed: {ex.Message}");
            if (_github is not null && !NamesAVersion(app.PackageId) && GitHubRepo(installer.Url) is { } repo)
            {
                context.Line(CoreText.Format("WingetDirect_TryingGitHub", repo));
                // A newer release than the manifest's: only with a SHA-256 GitHub or the release publishes.
                var viaGitHub = await _github.InstallAsync(GitHubCopy(app, repo, installer), context, cancellationToken, requireHash: true, sameAs: installer.Url).ConfigureAwait(false);
                if (viaGitHub.Success || viaGitHub.Status == InstallStatus.RebootRequired)
                {
                    return viaGitHub;
                }
            }

            return InstallResult.Fail(WebsiteHint(app, manifest, CoreText.Format("DirectUrlSourceInstaller_DownloadFailed", ex.Message)));
        }

        var plan = Plan(app, installer);
        if (installer.SilentSwitch is null && installer.Type == "exe")
        {
            context.Line(CoreText.Get("WingetDirect_NotSilent"));
        }

        var installed = installer.Type == "zip" && installer.NestedType != "portable" && installer.NestedFile is not null
            ? await _files.InstallFromArchiveAsync(plan.App, download.Path, installer.NestedFile, context, cancellationToken).ConfigureAwait(false)
            : await _files.InstallAsync(plan.App, download.Path, plan.Kind, context, cancellationToken).ConfigureAwait(false);
        var outcome = WithManifestCodes(installed, installer, isDependency: level > 0);
        if (outcome.Status == InstallStatus.Success && restartFromDependency)
        {
            outcome = InstallResult.Reboot(CoreText.Get("FileInstallService_InstalledButWindowsNeedsA"));
        }

        if (outcome.Success && missing.Count > 0)
        {
            // Installed, but something it needs is not: say so on the row instead of a plain success.
            outcome = outcome with { Detail = $"{outcome.Detail} {CoreText.Format("WingetDirect_DependencyMissing", string.Join(", ", missing))}".Trim() };
        }

        if (outcome != installed)
        {
            context.Report(plan.App, outcome.Status, outcome.Detail, 1);
        }

        return outcome;
    }

    /// <summary>
    /// Exit codes the manifest says are not failures: its own success codes, "already installed" and
    /// "restart needed". For a dependency, 1638 (a newer version is already installed) is fine as well.
    /// </summary>
    internal static InstallResult WithManifestCodes(InstallResult result, WingetInstaller installer, bool isDependency)
    {
        // For MSIX the exit code is PowerShell's, not the installer's.
        if (result.Success || result.ExitCode is not { } code || installer.Type is "msix" or "appx")
        {
            return result;
        }

        if (installer.RestartFirstCodes.Contains(code))
        {
            return InstallResult.Fail(CoreText.Get("WingetDirect_RestartFirst"), code);
        }

        if (installer.RestartCodes.Contains(code))
        {
            return InstallResult.Reboot(CoreText.Get("FileInstallService_InstalledButWindowsNeedsA"));
        }

        if (installer.SuccessCodes.Contains(code))
        {
            return InstallResult.Ok(CoreText.Get("FileInstallService_InstalledSilently"));
        }

        return installer.AlreadyInstalledCodes.Contains(code) || (isDependency && code == 1638)
            ? InstallResult.Ok(CoreText.Get("WingetDirect_AlreadyInstalled"))
            : result;
    }

    /// <summary>
    /// True for an id such as Python.Python.3.12 or EclipseAdoptium.Temurin.17.JDK. The person chose
    /// that version, so the newest release on GitHub is not a replacement for it.
    /// </summary>
    internal static bool NamesAVersion(string packageId) =>
        packageId.Split('.').Any(part => part.Length > 0 && part.All(char.IsAsciiDigit));

    /// <summary>The message for a manifest without an installer to use: "not as administrator", or none at all.</summary>
    internal static string WhyNone(WingetManifest manifest, Version? windows = null)
    {
        if (manifest.Choose(windows: windows) is not null)
        {
            return CoreText.Get("WingetDirect_NotAsAdministrator");
        }

        // Only a newer Windows is missing: say which.
        var needed = manifest.Installers.Where(i => i.MinimumWindows is not null).Select(i => i.MinimumWindows!).OrderBy(v => v).FirstOrDefault();
        return needed is not null && manifest.Choose(windows: needed) is not null
            ? CoreText.Format("WingetDirect_NeedsNewerWindows", needed.ToString())
            : CoreText.Get("WingetDirect_NoUsableInstaller");
    }

    /// <summary>The app as FileInstallService should run it: the manifest's switches, or the usual ones for its type.</summary>
    internal static (AppEntry App, GitHubAssetKind Kind) Plan(AppEntry app, WingetInstaller installer)
    {
        var type = installer.Type == "zip" ? installer.NestedType ?? "zip" : installer.Type;
        var kind = type switch
        {
            "portable" when installer.Type == "zip" => GitHubAssetKind.PortableArchive,
            "portable" => GitHubAssetKind.PortableExecutable,
            _ => GitHubAssetKind.Installer
        };

        var silent = installer.SilentSwitch ?? DefaultSwitches(type);
        var arguments = string.Join(' ', new[] { silent, installer.CustomSwitch }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var copy = Copy(app);
        // The manifest's switches only. A switch saved on a winget app was written for winget
        // (it was never passed to an installer before), so it is not used here. With none,
        // CTRL+Z's own installer detection chooses, as for any other downloaded installer.
        copy.SilentArgs = arguments.Length > 0 ? arguments : null;
        return (copy, kind);
    }

    /// <summary>What winget itself passes when a manifest names no silent switch.</summary>
    internal static string? DefaultSwitches(string type) => type switch
    {
        "inno" => "/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
        "nullsoft" => "/S",
        "msi" or "wix" => "/quiet /norestart",
        "burn" => "/quiet /norestart",
        _ => null
    };

    /// <summary>owner/repo when the installer is a GitHub release download.</summary>
    internal static string? GitHubRepo(string url)
    {
        var match = GitHubReleaseUrl().Match(url);
        return match.Success ? $"{match.Groups[1].Value}/{match.Groups[2].Value}" : null;
    }

    /// <summary>
    /// The download's file name. FileInstallService picks the install method by extension, so it
    /// must match the installer type: the link's own name when it does, otherwise id-version.ext.
    /// </summary>
    internal static string FileName(WingetManifest manifest, WingetInstaller installer)
    {
        var fromUrl = Uri.UnescapeDataString(Path.GetFileName(new Uri(installer.Url).AbsolutePath));
        var urlExtension = Path.GetExtension(fromUrl).ToLowerInvariant();
        var extension = installer.Type switch
        {
            "msi" or "wix" => ".msi",
            "msix" or "appx" => urlExtension is ".msix" or ".msixbundle" or ".appx" or ".appxbundle" ? urlExtension : ".msixbundle",
            "zip" => ".zip",
            _ => ".exe"
        };

        var name = urlExtension == extension && fromUrl.Length > extension.Length
            ? fromUrl
            : $"{manifest.PackageId}-{manifest.Version}{extension}";
        return FileUtilName(name);
    }

    private static string FileUtilName(string name) =>
        string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));

    private string WebsiteHint(AppEntry app, WingetManifest? manifest, string message)
    {
        var page = SafeWebsite(_websiteFor(app.PackageId!)) ?? manifest?.Homepage;
        return page is null ? message : message + " " + CoreText.Format("WingetDirect_GetItFrom", page);
    }

    private static string? SafeWebsite(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;

    private static AppEntry GitHubCopy(AppEntry app, string repo, WingetInstaller installer)
    {
        var copy = Copy(app);
        copy.Source = AppSource.GitHub;
        copy.GitHubRepo = repo;
        copy.GitHubAssetExtension = Path.GetExtension(new Uri(installer.Url).AbsolutePath).ToLowerInvariant();
        copy.GitHubAssetKind = installer.Type == "portable" ? GitHubAssetKind.PortableExecutable
            : installer.Type == "zip" && installer.NestedType == "portable" ? GitHubAssetKind.PortableArchive
            : GitHubAssetKind.Installer;
        copy.ExpectedSha256 = null; // a newer release has a different file; GitHub's own digest is used.
        return copy;
    }

    private static AppEntry Copy(AppEntry app) => new()
    {
        Id = app.Id,
        Name = app.Name,
        Source = app.Source,
        Category = app.Category,
        Publisher = app.Publisher,
        Version = app.Version,
        PackageId = app.PackageId,
        SilentArgs = app.SilentArgs,
        InstallLocation = app.InstallLocation,
        IconPath = app.IconPath
    };

    [GeneratedRegex(@"^https://github\.com/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)/releases/download/", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubReleaseUrl();
}
