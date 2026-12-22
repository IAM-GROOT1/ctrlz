// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;

namespace CtrlZ.Core.Services;

/// <summary>Thin, testable wrapper around the winget executable.</summary>
public sealed class WingetCli
{
    private readonly ProcessRunner _runner;
    private readonly IAppLog _log;
    private string? _executable;
    private string? _version;
    private readonly SemaphoreSlim _discoveryLock = new(1, 1);

    public WingetCli(ProcessRunner runner, IAppLog log)
    {
        _runner = runner;
        _log = log;
    }

    public string Executable
    {
        get => _executable ?? "winget";
        internal init => _executable = value;
    }

    public string? Version => _version;

    /// <summary>
    /// True when an administrator turned winget off by policy. It then looks missing, but must not be
    /// replaced or worked around. Known after the first search for winget.
    /// </summary>
    public bool IsBlockedByPolicy =>
        _refusedByPolicy || IsTurnedOff("EnableAppInstaller") || IsTurnedOff("EnableWindowsPackageManagerCommandLineInterfaces");

    /// <summary>
    /// True when an administrator turned off winget or only its public app list. CTRL+Z then does not
    /// read that list itself either. Known at once, also where App Installer was removed.
    /// </summary>
    public bool IsCatalogBlockedByPolicy => IsBlockedByPolicy || IsTurnedOff("EnableDefaultSource");

    /// <summary>Reads one of App Installer's policies; tests replace it.</summary>
    internal Func<string, int?> ReadPolicy { get; init; } = name =>
    {
        try
        {
            return Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\AppInstaller", name, null) as int?;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    };

    private bool _refusedByPolicy;

    private bool IsTurnedOff(string policy) => ReadPolicy(policy) == 0;

    private const int BlockedByPolicy = unchecked((int)0x8A15003A);

    public void ResetDiscovery()
    {
        _refusedByPolicy = false;
        _executable = null;
        _version = null;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        return await EnsureDiscoveredAsync(cancellationToken).ConfigureAwait(false) != null;
    }

    public async Task<string?> EnsureDiscoveredAsync(CancellationToken cancellationToken = default)
    {
        // Under this policy winget still answers "--version" and refuses everything else.
        if (IsBlockedByPolicy)
        {
            return null;
        }

        if (_executable is not null)
        {
            return _executable;
        }

        await _discoveryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_executable is not null)
            {
                return _executable;
            }

            foreach (var candidate in CandidatePaths())
            {
                var result = await _runner.RunAsync(
                    candidate,
                    ["--version"],
                    new ProcessRunOptions { Timeout = TimeSpan.FromSeconds(20) },
                    cancellationToken).ConfigureAwait(false);

                if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.StandardOutput))
                {
                    _executable = candidate;
                    _version = result.StandardOutput.Trim().Split('\n')[0].Trim();
                    _log.Write(LogLevel.Info, $"winget {_version} found at {_executable}.");
                    return _executable;
                }

                if (result.ExitCode == BlockedByPolicy)
                {
                    _refusedByPolicy = true;
                    _log.Write(LogLevel.Warning, "winget is turned off by policy on this PC.");
                    return null;
                }
            }

            _refusedByPolicy = false;
            _log.Write(LogLevel.Warning, "winget was not found on PATH or in the WindowsApps alias folder.");
            return null;
        }
        finally
        {
            _discoveryLock.Release();
        }
    }

    public async Task<IReadOnlyList<WingetPackage>> ListInstalledAsync(CancellationToken cancellationToken = default)
    {
        if (await EnsureDiscoveredAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            return Array.Empty<WingetPackage>();
        }

        var result = await RunAsync(
            ["list", "--accept-source-agreements", "--disable-interactivity"],
            TimeSpan.FromMinutes(5),
            line => { },
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            _log.Write(LogLevel.Warning, $"winget list failed ({result.ExitCode}): {result.StandardError.Trim()}");
            return Array.Empty<WingetPackage>();
        }

        var packages = WingetTableParser.ParseList(result.CombinedOutput);
        _log.Write(LogLevel.Info, $"winget reported {packages.Count} installed packages.");
        return packages;
    }

    public async Task<IReadOnlyList<WingetPackage>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || await EnsureDiscoveredAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            return Array.Empty<WingetPackage>();
        }

        var result = await RunAsync(
            ["search", "--query", query, "--accept-source-agreements", "--disable-interactivity"],
            TimeSpan.FromMinutes(2),
            _ => { },
            cancellationToken).ConfigureAwait(false);

        return WingetTableParser.ParseSearch(result.CombinedOutput);
    }

    public Task<ProcessResult> RunAsync(
        IEnumerable<string> arguments,
        TimeSpan timeout,
        Action<ProcessLine>? onLine,
        CancellationToken cancellationToken = default)
    {
        return _runner.RunAsync(
            Executable,
            arguments,
            new ProcessRunOptions { Timeout = timeout, OnLine = onLine },
            cancellationToken);
    }

    /// <summary>Brings winget's copy of its public app list up to date, so the installs that follow do not have to.</summary>
    public Task<ProcessResult> RefreshCatalogAsync(CancellationToken cancellationToken = default)
    {
        _sourcesDidNotAnswer = false; // a new run asks again
        return RunAsync(["source", "update", "--name", "winget", "--disable-interactivity"], TimeSpan.FromSeconds(45), null, cancellationToken);
    }

    private bool? _onlyBuiltInSources;
    private volatile bool _sourcesDidNotAnswer;

    /// <summary>How long winget gets to list its sources. Replaceable for tests.</summary>
    internal TimeSpan SourcesTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// True when winget knows only Microsoft's own sources. A company can add its own and rank it first, and
    /// then winget has to choose the source itself. Asked until it answers; false when it does not. When it hangs,
    /// it is not asked again in this run: that would cost the whole wait for every app.
    /// </summary>
    public async Task<bool> HasOnlyBuiltInSourcesAsync(CancellationToken cancellationToken = default)
    {
        if (_onlyBuiltInSources is { } known)
        {
            return known;
        }

        if (_sourcesDidNotAnswer)
        {
            return false;
        }

        var result = await RunAsync(["source", "export", "--disable-interactivity"], SourcesTimeout, null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        _sourcesDidNotAnswer |= result.TimedOut;
        var only = result.ExitCode == 0 && AreBuiltInSources(result.StandardOutput);
        if (result.ExitCode == 0)
        {
            _onlyBuiltInSources = only;
        }

        _log.Write(LogLevel.Info, only ? "winget has only its built-in sources." : "winget has other sources, or did not list them; it chooses the source itself.");
        return only;
    }

    /// <summary>Reads <c>winget source export</c>: one JSON object per line.</summary>
    internal static bool AreBuiltInSources(string export)
    {
        var sawPublic = false;
        foreach (var line in export.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(line => line.StartsWith('{')))
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(line);
                var name = json.RootElement.GetProperty("Name").GetString();
                var host = Uri.TryCreate(json.RootElement.GetProperty("Arg").GetString(), UriKind.Absolute, out var uri) ? uri.Host : null;
                var isPublic = name == "winget" && host == "cdn.winget.microsoft.com";
                sawPublic |= isPublic;
                if (!isPublic && !(name == "msstore" && host == "storeedgefd.dsx.mp.microsoft.com") &&
                    !(name == "winget-font" && host == "cdn.winget.microsoft.com"))
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return false;
            }
        }

        return sawPublic;
    }

    public Task<ProcessResult> InstallAsync(
        string packageId,
        string? source,
        Action<ProcessLine>? onLine,
        CancellationToken cancellationToken = default,
        string? locale = null)
    {
        var args = new List<string>
        {
            "install",
            "--id", packageId,
            "--exact",
            "--silent",
            "--accept-package-agreements",
            "--accept-source-agreements",
            "--disable-interactivity"
        };
        if (!string.IsNullOrWhiteSpace(locale))
        {
            args.Add("--locale");
            args.Add(locale);
        }

        if (!string.IsNullOrWhiteSpace(source))
        {
            args.Add("--source");
            args.Add(source);
        }

        return RunAsync(args, TimeSpan.FromMinutes(45), onLine, cancellationToken);
    }

    /// <summary>Apps winget can update, from <c>winget upgrade</c>. Pinned ones are marked, not dropped.</summary>
    public async Task<IReadOnlyList<CtrlZ.Core.AppUpdates.AppUpdate>> ListUpgradesAsync(CancellationToken cancellationToken = default)
    {
        if (await EnsureDiscoveredAsync(cancellationToken).ConfigureAwait(false) is null)
        {
            return Array.Empty<CtrlZ.Core.AppUpdates.AppUpdate>();
        }

        var result = await RunAsync(
            ["upgrade", "--accept-source-agreements", "--disable-interactivity"],
            TimeSpan.FromMinutes(5),
            _ => { },
            cancellationToken).ConfigureAwait(false);

        var updates = CtrlZ.Core.AppUpdates.AppUpdateParser.Parse(result.CombinedOutput);
        _log.Write(LogLevel.Info, $"winget reported {updates.Count} available app updates.");
        return updates;
    }

    /// <summary>Updates one package by exact id, silently, accepting agreements like an install does.</summary>
    public Task<ProcessResult> UpgradeAsync(string packageId, Action<ProcessLine>? onLine, CancellationToken cancellationToken = default)
    {
        return RunAsync(
            ["upgrade", "--id", packageId, "--exact", "--silent", "--accept-package-agreements",
             "--accept-source-agreements", "--disable-interactivity"],
            TimeSpan.FromMinutes(45),
            onLine,
            cancellationToken);
    }

    public Task<ProcessResult> UpgradeAppInstallerAsync(Action<ProcessLine>? onLine, CancellationToken cancellationToken = default)
    {
        return RunAsync(
            ["upgrade", "--id", "Microsoft.AppInstaller", "--exact", "--silent", "--accept-package-agreements",
                "--accept-source-agreements", "--disable-interactivity"],
            TimeSpan.FromMinutes(15),
            onLine,
            cancellationToken);
    }

    private static IEnumerable<string> CandidatePaths()
    {
        yield return "winget";

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var alias = Path.Combine(local, "Microsoft", "WindowsApps", "winget.exe");
        if (File.Exists(alias))
        {
            yield return alias;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var packaged = Path.Combine(programFiles, "WindowsApps");
        if (Directory.Exists(packaged))
        {
            foreach (var file in Directory.EnumerateFiles(packaged, "winget.exe", SearchOption.AllDirectories).Take(3))
            {
                yield return file;
            }
        }
    }
}
