// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Localization;
using System.Security.Cryptography.X509Certificates;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using CtrlZ.Core.WingetData;

namespace CtrlZ.Core.Safety;

/// <summary>
/// Performs every check an install would need, without installing anything.
/// <para>
/// winget ids are resolved through a search, GitHub assets through the release API, direct
/// URLs through a HEAD request and local files through an existence and signature check.
/// Without winget, ids are looked up in winget's public catalog, as the install does.
/// No installer is downloaded or run, and the profile is never modified.
/// The network calls are read-only lookups, so a dry run can be slower but can never install.
/// </para>
/// </summary>
public sealed class DryRunRunner
{
    private static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<string, CancellationToken, Task<IReadOnlyList<WingetPackage>>> _searchWinget;
    private readonly Func<string, CancellationToken, Task<GitHubRelease>> _latestRelease;
    private readonly Func<string, CancellationToken, Task<long?>> _head;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool?> _isSigned;
    private readonly Func<CancellationToken, Task<bool>>? _wingetAvailable;

    /// <summary>Says whether winget is missing only because an administrator turned it off.</summary>
    public Func<bool> WingetBlocked { get; init; } = () => false;

    /// <summary>Whether the install would run as administrator, which a few installers refuse.</summary>
    public bool AsAdministrator { get; init; } = Environment.IsPrivilegedProcess;
    private readonly Func<string, CancellationToken, Task<WingetManifest?>>? _findInCatalog;

    /// <param name="wingetAvailable">Says whether winget works on this PC; null assumes it does.</param>
    /// <param name="findInCatalog">Looks an id up in winget's public catalog, for PCs without winget.</param>
    public DryRunRunner(
        Func<string, CancellationToken, Task<IReadOnlyList<WingetPackage>>> searchWinget,
        Func<string, CancellationToken, Task<GitHubRelease>> latestRelease,
        Func<string, CancellationToken, Task<long?>> head,
        Func<string, bool>? fileExists = null,
        Func<string, bool?>? isSigned = null,
        Func<CancellationToken, Task<bool>>? wingetAvailable = null,
        Func<string, CancellationToken, Task<WingetManifest?>>? findInCatalog = null)
    {
        _searchWinget = searchWinget;
        _latestRelease = latestRelease;
        _head = head;
        _fileExists = fileExists ?? SafeFileExists;
        _isSigned = isSigned ?? ProbeSignature;
        _wingetAvailable = wingetAvailable;
        _findInCatalog = findInCatalog;
    }

    /// <summary>Reads a Scoop manifest; null leaves Scoop apps unchecked.</summary>
    public Func<Scoop.ScoopApp, CancellationToken, Task<Scoop.ScoopManifest>>? FindScoop { get; init; }

    /// <summary>Looks a package up in the Chocolatey repository; null leaves Chocolatey apps unchecked.</summary>
    public Func<string, CancellationToken, Task<Scoop.ChocolateyPackage?>>? FindChocolatey { get; init; }

    /// <summary>Whether Scoop and Chocolatey are installed; replaced in tests.</summary>
    public Func<bool> ScoopInstalled { get; init; } = () => Scoop.ScoopLocation.Command() is not null;

    public Func<bool> ChocolateyInstalled { get; init; } = () => Scoop.ChocolateySourceInstaller.Command() is not null;

    public async Task<DryRunReport> RunAsync(
        InstallPlan plan,
        IReadOnlyDictionary<string, AppEntry> appsById,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<DryRunItem>();
        var index = 0;

        foreach (var item in plan.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;
            progress?.Report(CoreText.Format("DryRunRunner_Checking", item.Name, index, plan.Count));

            appsById.TryGetValue(item.AppId, out var app);
            results.Add(await CheckAsync(item, app, cancellationToken).ConfigureAwait(false));
        }

        return new DryRunReport
        {
            ProfileName = plan.ProfileName,
            Items = results
        };
    }

    private async Task<DryRunItem> CheckAsync(InstallPlanItem item, AppEntry? app, CancellationToken cancellationToken)
    {
        if (app is null)
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("DryRunRunner_TheAppIsNoLonger"));
        }

        try
        {
            return app.Source switch
            {
                AppSource.Winget or AppSource.MicrosoftStore => await CheckWingetAsync(item, app, cancellationToken).ConfigureAwait(false),
                AppSource.GitHub => await CheckGitHubAsync(item, app, cancellationToken).ConfigureAwait(false),
                AppSource.DirectUrl => await CheckUrlAsync(item, app, cancellationToken).ConfigureAwait(false),
                AppSource.LocalFile => CheckLocalFile(item, app),
                AppSource.Scoop => await CheckScoopAsync(item, app, cancellationToken).ConfigureAwait(false),
                AppSource.Chocolatey => await CheckChocolateyAsync(item, app, cancellationToken).ConfigureAwait(false),
                _ => Result(item, PlanCheckStatus.Failed, CoreText.Get("DryRunRunner_UnsupportedSource"))
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("DryRunRunner_TheCheckFailed") + ex.Message);
        }
    }

    private async Task<DryRunItem> CheckWingetAsync(InstallPlanItem item, AppEntry app, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(app.PackageId))
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("DryRunRunner_NoWingetPackageIdIs"));
        }

        if (_wingetAvailable is not null && !await _wingetAvailable(cancellationToken).ConfigureAwait(false))
        {
            if (WingetBlocked())
            {
                return Result(item, PlanCheckStatus.Failed, CoreText.Get("Winget_BlockedByPolicy"));
            }

            // Store products are not in the public catalog: only winget can install them.
            return _findInCatalog is null || WingetSourceInstaller.IsStoreProduct(app)
                ? Result(item, PlanCheckStatus.Failed, CoreText.Get("WingetSourceInstaller_WingetIsNotAvailableInstall"))
                : await CheckCatalogAsync(item, app.PackageId, cancellationToken).ConfigureAwait(false);
        }

        var found = await _searchWinget(app.PackageId, cancellationToken).ConfigureAwait(false);
        var exact = found.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, app.PackageId, StringComparison.OrdinalIgnoreCase));

        if (exact is null)
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Format("DryRunRunner_WingetCannotFind", app.PackageId));
        }

        var version = string.IsNullOrWhiteSpace(exact.AvailableVersion)
            ? exact.Version
            : exact.AvailableVersion;

        var message = string.IsNullOrWhiteSpace(version)
            ? CoreText.Format("DryRunRunner_WingetResolves", exact.Id)
            : CoreText.Format("DryRunRunner_WingetResolvesVersion", exact.Id, version);

        return Result(item, PlanCheckStatus.Ready, message);
    }

    /// <summary>The same lookup the install does when winget is missing.</summary>
    private async Task<DryRunItem> CheckCatalogAsync(InstallPlanItem item, string packageId, CancellationToken cancellationToken)
    {
        var manifest = await _findInCatalog!(packageId, cancellationToken).ConfigureAwait(false);
        if (manifest is null)
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Format("WingetDirect_NotInCatalog", packageId));
        }

        return manifest.Choose(asAdministrator: AsAdministrator) is null
            ? Result(item, PlanCheckStatus.Failed, WingetDirectInstaller.WhyNone(manifest))
            : Result(item, PlanCheckStatus.Ready,
                CoreText.Format("DryRunRunner_CatalogResolvesVersion", manifest.PackageId, manifest.Version));
    }

    private async Task<DryRunItem> CheckGitHubAsync(InstallPlanItem item, AppEntry app, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(app.GitHubRepo))
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("DryRunRunner_NoGitHubRepositoryIsRecorded"));
        }

        var release = await _latestRelease(app.GitHubRepo, cancellationToken).ConfigureAwait(false);
        var asset = PickAsset(release, app);

        if (asset is null)
        {
            return Result(item, PlanCheckStatus.Failed,
                CoreText.Format("DryRunRunner_ReleaseHasNoAssetThat", release.TagName));
        }

        var size = asset.Size > 0 ? asset.Size : (long?)null;

        // A silent substitution is exactly what happens at install time, but the user should
        // know the recorded file is gone and something else will run instead.
        if (!string.IsNullOrWhiteSpace(app.GitHubAsset) &&
            !asset.Name.Equals(app.GitHubAsset, StringComparison.OrdinalIgnoreCase))
        {
            return Result(
                item,
                PlanCheckStatus.Warning,
                CoreText.Format("DryRunRunner_TheRecordedAssetIsNot", app.GitHubAsset, release.TagName) +
                CoreText.Format("DryRunRunner_TheInstallerWillFallBack", asset.Name),
                size);
        }

        return Result(item, PlanCheckStatus.Ready, CoreText.Format("DryRunRunner_ReleasePublishes", release.TagName, asset.Name), size);
    }

    private async Task<DryRunItem> CheckUrlAsync(InstallPlanItem item, AppEntry app, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(app.DownloadUrl))
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("DryRunRunner_NoDownloadURLIsRecorded"));
        }

        try
        {
            var bytes = await _head(app.DownloadUrl, cancellationToken).ConfigureAwait(false);
            var message = bytes is > 0
                ? CoreText.Format("DryRunRunner_TheLinkResponds", FileUtil.FormatBytes(bytes.Value))
                : CoreText.Get("DryRunRunner_TheLinkResponds2");

            return Result(item, PlanCheckStatus.Ready, message, bytes);
        }
        catch (DownloadException ex) when (ex.StatusCode == 405)
        {
            return Result(item, PlanCheckStatus.Warning,
                CoreText.Get("DryRunRunner_TheServerDoesNotSupport"));
        }
        catch (DownloadException ex)
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("DryRunRunner_TheLinkDidNotRespond") + ex.Message);
        }
    }

    private async Task<DryRunItem> CheckScoopAsync(InstallPlanItem item, AppEntry app, CancellationToken cancellationToken)
    {
        if (Scoop.ScoopApp.FromId(app.PackageId) is not { } scoopApp)
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("InstallPlanner_ScoopBadId"));
        }

        if (FindScoop is null)
        {
            return Result(item, PlanCheckStatus.Warning, CoreText.Get("DryRunRunner_UnsupportedSource"));
        }

        var manifest = await FindScoop(scoopApp, cancellationToken).ConfigureAwait(false);
        if (ScoopInstalled())
        {
            return Result(item, PlanCheckStatus.Ready, CoreText.Format("DryRunRunner_ScoopReady", manifest.Version));
        }

        return manifest.ChooseForDirectInstall() is not null
            ? Result(item, PlanCheckStatus.Ready, CoreText.Format("DryRunRunner_ScoopWithout", manifest.Version))
            : Result(item, PlanCheckStatus.Warning, CoreText.Format("DryRunRunner_ScoopNeeded", manifest.Version));
    }

    private async Task<DryRunItem> CheckChocolateyAsync(InstallPlanItem item, AppEntry app, CancellationToken cancellationToken)
    {
        if (!Scoop.ChocolateyFeed.IsId(app.PackageId))
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("InstallPlanner_ChocolateyBadId"));
        }

        if (FindChocolatey is null)
        {
            return Result(item, PlanCheckStatus.Warning, CoreText.Get("DryRunRunner_UnsupportedSource"));
        }

        if (await FindChocolatey(app.PackageId!, cancellationToken).ConfigureAwait(false) is not { } package)
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Format("DryRunRunner_ChocolateyMissing", app.PackageId!));
        }

        return ChocolateyInstalled()
            ? Result(item, PlanCheckStatus.Ready, CoreText.Format("DryRunRunner_ChocolateyReady", package.Version ?? "?"))
            : Result(item, PlanCheckStatus.Warning, CoreText.Format("DryRunRunner_ChocolateyNeeded", package.Version ?? "?"));
    }

    private DryRunItem CheckLocalFile(InstallPlanItem item, AppEntry app)
    {
        if (string.IsNullOrWhiteSpace(app.LocalPath))
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("DryRunRunner_NoLocalFileIsRecorded"));
        }

        if (!_fileExists(app.LocalPath))
        {
            return Result(item, PlanCheckStatus.Failed, CoreText.Get("DryRunRunner_TheInstallerFileIsNot"));
        }

        long? size = null;
        try
        {
            size = new FileInfo(app.LocalPath).Length;
        }
        catch
        {
            // Size is informational only.
        }

        return _isSigned(app.LocalPath) == false
            ? Result(item, PlanCheckStatus.Warning, CoreText.Get("DryRunRunner_TheInstallerIsPresentBut"), size)
            : Result(item, PlanCheckStatus.Ready, CoreText.Get("DryRunRunner_TheInstallerFileIsPresent"), size);
    }

    private static GitHubAsset? PickAsset(GitHubRelease release, AppEntry app)
    {
        if (!string.IsNullOrWhiteSpace(app.GitHubAsset))
        {
            var exact = release.Assets.FirstOrDefault(asset =>
                asset.Name.Equals(app.GitHubAsset, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        if (!string.IsNullOrWhiteSpace(app.GitHubAssetExtension))
        {
            var byExtension = release.Assets.FirstOrDefault(asset =>
                asset.Extension.Equals(app.GitHubAssetExtension, StringComparison.OrdinalIgnoreCase));
            if (byExtension is not null)
            {
                return byExtension;
            }
        }

        return release.Assets.FirstOrDefault();
    }

    private static DryRunItem Result(
        InstallPlanItem item,
        PlanCheckStatus status,
        string message,
        long? bytes = null) => new()
    {
        AppId = item.AppId,
        Name = item.Name,
        Source = item.Source,
        Status = status,
        Message = message,
        DownloadBytes = bytes
    };

    private static bool SafeFileExists(string path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static bool? ProbeSignature(string path)
    {
        try
        {
            // Obsolete since .NET 9 (SYSLIB0057) but still the only API that reads a file's
            // Authenticode signer; X509CertificateLoader cannot. Behaviour is unchanged.
#pragma warning disable SYSLIB0057
            using var certificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return certificate is not null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
        catch
        {
            return null;
        }
    }
}
