// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text.Json;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using CtrlZ.Core.Localization;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Scoop;

/// <summary>Where Scoop is installed for this user, if it is.</summary>
public static class ScoopLocation
{
    /// <summary>Scoop's own folder: %SCOOP%, or scoop in the user's folder.</summary>
    public static string Root =>
        Environment.GetEnvironmentVariable("SCOOP") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop");

    /// <summary>The scoop command, or null when Scoop is not installed.</summary>
    public static string? Command()
    {
        var shim = Path.Combine(Root, "shims", "scoop.cmd");
        return File.Exists(shim) ? shim : null;
    }

    public static bool HasBucket(string bucket) => Directory.Exists(Path.Combine(Root, "buckets", bucket));
}

/// <summary>
/// Installs an app from Scoop's public buckets. With Scoop installed, Scoop does it. Without
/// Scoop, CTRL+Z installs the app itself only when its manifest is one portable file with a
/// SHA-256 and no scripts; otherwise it asks for Scoop.
/// </summary>
public sealed class ScoopSourceInstaller : ISourceInstaller
{
    private readonly ScoopCatalog _catalog;
    private readonly DownloadService _downloads;
    private readonly FileInstallService _files;
    private readonly ProcessRunner _runner;
    private readonly IAppLog _log;
    private readonly Func<string?> _scoop;

    /// <param name="scoop">Finds the scoop command; replaced in tests.</param>
    public ScoopSourceInstaller(
        ScoopCatalog catalog, DownloadService downloads, FileInstallService files, ProcessRunner runner, IAppLog log, Func<string?>? scoop = null)
    {
        _catalog = catalog;
        _downloads = downloads;
        _files = files;
        _runner = runner;
        _log = log;
        _scoop = scoop ?? ScoopLocation.Command;
    }

    public bool CanHandle(AppSource source) => source == AppSource.Scoop;

    /// <summary>What Scoop is asked to install: the bucket's name when the bucket is there, else the manifest's address.</summary>
    public static string Target(ScoopApp app, Func<string, bool>? hasBucket = null) =>
        app.Bucket == "main" || (hasBucket ?? ScoopLocation.HasBucket)(app.Bucket) ? app.Id : ScoopCatalog.ManifestUrl(app);

    public async Task<InstallResult> InstallAsync(AppEntry app, InstallContext context, CancellationToken cancellationToken)
    {
        if (ScoopApp.FromId(app.PackageId) is not { } scoopApp)
        {
            return InstallResult.NeedsAction(CoreText.Format("Scoop_BadId", app.PackageId ?? string.Empty));
        }

        if (_scoop() is { } scoop)
        {
            return await InstallWithScoopAsync(app, scoopApp, scoop, context, cancellationToken).ConfigureAwait(false);
        }

        context.Report(app, InstallStatus.Preparing, CoreText.Get("Scoop_ReadingManifest"));
        ScoopManifest manifest;
        try
        {
            manifest = await _catalog.ManifestAsync(scoopApp, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DownloadException or FormatException or JsonException or HttpRequestException)
        {
            _log.Write(LogLevel.Warning, $"Scoop manifest for {scoopApp.Id} could not be read: {ex.Message}");
            return InstallResult.Fail(CoreText.Format("Scoop_ManifestFailed", scoopApp.Id, ex.Message));
        }

        if (manifest.ChooseForDirectInstall() is not { } download)
        {
            return InstallResult.NeedsAction(CoreText.Format("Scoop_NeedsScoop", app.Name));
        }

        context.Line(CoreText.Format("Scoop_InstallingWithoutScoop", scoopApp.Id, manifest.Version, download.Url));
        context.Report(app, InstallStatus.Downloading, CoreText.Get("Scoop_Downloading"));
        DownloadedFile file;
        try
        {
            file = await _downloads.DownloadAsync(download.Url, download.FileName, download.Sha256, null, cancellationToken).ConfigureAwait(false);
        }
        catch (DownloadHashMismatchException)
        {
            return InstallResult.Fail(CoreText.Format("Scoop_HashMismatch", scoopApp.Id));
        }
        catch (DownloadException ex)
        {
            return InstallResult.Fail(CoreText.Format("Scoop_DownloadFailed", ex.Message));
        }

        var kind = Path.GetExtension(file.Path).Equals(".zip", StringComparison.OrdinalIgnoreCase)
            ? GitHubAssetKind.PortableArchive
            : GitHubAssetKind.PortableExecutable;
        return await _files.InstallAsync(app, file.Path, kind, context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<InstallResult> InstallWithScoopAsync(
        AppEntry app, ScoopApp scoopApp, string scoop, InstallContext context, CancellationToken cancellationToken)
    {
        var target = Target(scoopApp);
        context.Line($"scoop install {target}");
        context.Report(app, InstallStatus.Installing, CoreText.Get("Scoop_Installing"));
        var result = await _runner.RunAsync(
            scoop,
            ["install", target],
            new ProcessRunOptions { Timeout = TimeSpan.FromMinutes(45), OnLine = line => context.Line(line.Text) },
            cancellationToken).ConfigureAwait(false);
        var output = result.CombinedOutput;
        if (result.ExitCode == 0 && !output.Contains("Couldn't find manifest", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("is already installed", StringComparison.OrdinalIgnoreCase))
        {
            context.Report(app, InstallStatus.Success, CoreText.Get("Scoop_Installed"), 1);
            return InstallResult.Ok(CoreText.Get("Scoop_Installed"));
        }

        return result.TimedOut
            ? InstallResult.Fail(CoreText.Get("Scoop_TimedOut"))
            : InstallResult.Fail(CoreText.Format("Scoop_Failed", LastLine(output)), result.ExitCode);
    }

    private static string LastLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;
}
