// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using CtrlZ.Core.Localization;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Scoop;

/// <summary>A package in the Chocolatey community repository.</summary>
public sealed record ChocolateyPackage(string Id, string Title, string? Version, string? Summary);

/// <summary>Searches the Chocolatey community repository. Chocolatey itself is not needed for that.</summary>
public sealed partial class ChocolateyFeed
{
    private const string Feed = "https://community.chocolatey.org/api/v2/";
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Data = "http://schemas.microsoft.com/ado/2007/08/dataservices";
    private static readonly XNamespace Meta = "http://schemas.microsoft.com/ado/2007/08/dataservices/metadata";
    private readonly DownloadService _downloads;
    private readonly IAppLog _log;

    public ChocolateyFeed(DownloadService downloads, IAppLog log)
    {
        _downloads = downloads;
        _log = log;
    }

    /// <summary>A package id as Chocolatey writes them; nothing else is ever passed to choco.</summary>
    public static bool IsId(string? id) => id is not null && IdPattern().IsMatch(id);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z")]
    private static partial Regex IdPattern();

    public async Task<IReadOnlyList<ChocolateyPackage>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var text = query.Trim().Replace("'", "''", StringComparison.Ordinal);
        if (text.Length < 2)
        {
            return [];
        }

        var url = Feed + "Search()?$filter=IsLatestVersion&searchTerm=" + Uri.EscapeDataString($"'{text}'") +
                  "&targetFramework=''&includePrerelease=false&$top=10";
        var packages = Parse(await _downloads.GetStringAsync(url, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false));
        _log.Write(LogLevel.Info, $"Chocolatey search: {packages.Count} packages.");
        return packages;
    }

    /// <summary>The latest version of one package, or null when the repository does not have it.</summary>
    public async Task<ChocolateyPackage?> FindAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!IsId(id))
        {
            return null;
        }

        // FindPackagesById ignores IsLatestVersion, so the package list is filtered instead.
        var url = Feed + "Packages()?$filter=" + Uri.EscapeDataString($"Id eq '{id}' and IsLatestVersion");
        var packages = Parse(await _downloads.GetStringAsync(url, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false));
        return packages.FirstOrDefault(package => package.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    internal static List<ChocolateyPackage> Parse(string xml)
    {
        var document = XDocument.Parse(xml);
        var packages = new List<ChocolateyPackage>();
        foreach (var entry in document.Descendants(Atom + "entry"))
        {
            var properties = entry.Element(Meta + "properties");
            var id = entry.Element(Atom + "title")?.Value.Trim() ?? properties?.Element(Data + "Id")?.Value;
            if (!IsId(id))
            {
                continue;
            }

            var title = properties?.Element(Data + "Title")?.Value;
            var summary = properties?.Element(Data + "Summary")?.Value is { Length: > 0 } text ? text : entry.Element(Atom + "summary")?.Value;
            packages.Add(new ChocolateyPackage(
                id!, string.IsNullOrWhiteSpace(title) ? id! : title.Trim(), properties?.Element(Data + "Version")?.Value, summary?.Trim()));
        }

        return packages;
    }
}

/// <summary>
/// Installs a Chocolatey package with Chocolatey. CTRL+Z never installs Chocolatey itself and never
/// runs a package's scripts without it. Chocolatey needs administrator rights, so Windows asks.
/// </summary>
public sealed class ChocolateySourceInstaller : ISourceInstaller
{
    private const int PermissionRefused = 1223;
    private readonly ProcessRunner _runner;
    private readonly IAppLog _log;
    private readonly Func<string?> _choco;

    public ChocolateySourceInstaller(ProcessRunner runner, IAppLog log, Func<string?>? choco = null)
    {
        _runner = runner;
        _log = log;
        _choco = choco ?? Command;
    }

    /// <summary>choco.exe, or null when Chocolatey is not installed.</summary>
    public static string? Command()
    {
        var root = Environment.GetEnvironmentVariable("ChocolateyInstall") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey");
        var choco = Path.Combine(root, "bin", "choco.exe");
        return File.Exists(choco) ? choco : null;
    }

    public bool CanHandle(AppSource source) => source == AppSource.Chocolatey;

    public static string[] Arguments(string id) => ["install", id, "--yes", "--no-progress", "--limit-output"];

    public async Task<InstallResult> InstallAsync(AppEntry app, InstallContext context, CancellationToken cancellationToken)
    {
        if (!ChocolateyFeed.IsId(app.PackageId))
        {
            return InstallResult.NeedsAction(CoreText.Format("Chocolatey_BadId", app.PackageId ?? string.Empty));
        }

        if (_choco() is not { } choco)
        {
            return InstallResult.NeedsAction(CoreText.Format("Chocolatey_NotInstalled", app.Name));
        }

        var arguments = Arguments(app.PackageId!);
        context.Line("choco " + string.Join(' ', arguments));
        context.Report(app, InstallStatus.Installing, CoreText.Get("Chocolatey_Installing"));
        int exitCode;
        if (context.IsElevated)
        {
            var result = await _runner.RunAsync(
                choco, arguments, new ProcessRunOptions { Timeout = TimeSpan.FromMinutes(45), OnLine = line => context.Line(line.Text) },
                cancellationToken).ConfigureAwait(false);
            if (result.TimedOut)
            {
                return InstallResult.Fail(CoreText.Get("Chocolatey_TimedOut"));
            }

            exitCode = result.ExitCode;
        }
        else
        {
            // Through Windows' permission prompt; its output stays in Chocolatey's own log.
            context.Line(CoreText.Get("Chocolatey_AsksPermission"));
            try
            {
                using var process = Process.Start(new ProcessStartInfo(choco, string.Join(' ', arguments))
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Environment.SystemDirectory
                }) ?? throw new InvalidOperationException("Windows did not start Chocolatey.");
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == PermissionRefused)
            {
                return InstallResult.NeedsAction(CoreText.Get("Chocolatey_PermissionRefused"));
            }
        }

        _log.Write(LogLevel.Info, $"Chocolatey install of {app.PackageId} ended with {exitCode}.");
        switch (exitCode)
        {
            case 0:
                context.Report(app, InstallStatus.Success, CoreText.Get("Chocolatey_Installed"), 1);
                return InstallResult.Ok(CoreText.Get("Chocolatey_Installed"));
            case 3010 or 1641 or 350:
                return InstallResult.Reboot(CoreText.Get("Chocolatey_Restart"));
            default:
                return InstallResult.Fail(CoreText.Format("Chocolatey_Failed", exitCode), exitCode);
        }
    }
}
