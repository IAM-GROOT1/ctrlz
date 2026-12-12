// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Localization;
using System.IO.Compression;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Install;

/// <summary>
/// Runs a downloaded or local installer. Silent switches are chosen per installer type
/// unless the profile explicitly supplies its own. ZIPs can be portable payloads or
/// installer bundles; the UI records which one the user chose.
/// </summary>
public sealed class FileInstallService
{
    private readonly AppPaths _paths;
    private readonly ProcessRunner _runner;
    private readonly IAppLog _log;
    private readonly CtrlZ.Core.AppUpdates.IShortcutWriter? _shortcuts;
    private readonly Func<bool> _shortcutsEnabled;
    private readonly IInstallerSignatureVerifier _signatures;

    /// <param name="shortcuts">Creates Start menu shortcuts for portable apps; null for none.</param>
    /// <param name="shortcutsEnabled">Read at install time, so the Settings toggle applies at once.</param>
    /// <param name="signatures">Authenticode check before an .exe or .msi runs; Windows' own by default.</param>
    public FileInstallService(
        AppPaths paths,
        ProcessRunner runner,
        IAppLog log,
        CtrlZ.Core.AppUpdates.IShortcutWriter? shortcuts = null,
        Func<bool>? shortcutsEnabled = null,
        IInstallerSignatureVerifier? signatures = null)
    {
        _paths = paths;
        _runner = runner;
        _log = log;
        _shortcuts = shortcuts;
        _shortcutsEnabled = shortcutsEnabled ?? (() => true);
        _signatures = signatures ?? AuthenticodeVerifier.Instance;
    }

    /// <summary>
    /// Checks the file's signature and writes the result to the install log. Returns a failure only
    /// when the signature is broken; unsigned and untrusted files continue.
    /// </summary>
    private InstallResult? RefuseBrokenSignature(AppEntry app, string path, InstallContext context)
    {
        SignatureCheck check;
        try
        {
            check = _signatures.Check(path);
        }
        catch (Exception ex)
        {
            _log.Write(LogLevel.Warning, "Signature check failed: " + LogPrivacy.Describe(ex));
            check = new SignatureCheck(SignatureStatus.NotChecked, null, 0);
        }

        context.Line(check.Describe());
        if (!check.BlocksInstall)
        {
            return null;
        }

        _log.Write(LogLevel.Warning, $"Refused {app.Name}: broken installer signature (0x{check.Code:X8}).");
        context.Report(app, InstallStatus.Failed, CoreText.Get("FileInstallService_InstallerSignatureIsBroken"));
        return InstallResult.Fail(check.Describe());
    }

    /// <summary>Adds a Start menu shortcut for a portable app when enabled; never fails the install.</summary>
    private void TryAddShortcut(AppEntry app, string? executable, InstallContext context)
    {
        if (_shortcuts is null || executable is null || !_shortcutsEnabled())
        {
            return;
        }

        if (_shortcuts.Create(app.Name, executable) is not null)
        {
            context.Line(CoreText.Format("FileInstallService_AddedToTheStartMenu", app.Name));
        }
    }

    public async Task<InstallResult> InstallAsync(
        AppEntry app,
        string localPath,
        GitHubAssetKind kind,
        InstallContext context,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(localPath))
        {
            return InstallResult.Fail(CoreText.Format("FileInstallService_TheDownloadedInstallerNoLonger", localPath));
        }

        var extension = Path.GetExtension(localPath).ToLowerInvariant();
        if (kind == GitHubAssetKind.PortableExecutable)
        {
            return CopyPortable(app, localPath, context);
        }

        if (kind == GitHubAssetKind.PortableArchive)
        {
            return extension == ".zip"
                ? ExtractPortable(app, localPath, context)
                : CopyPortable(app, localPath, context);
        }

        if (extension == ".zip")
        {
            return await ExtractAndRunInstallerAsync(app, localPath, context, cancellationToken).ConfigureAwait(false);
        }

        return await RunInstallerAsync(app, localPath, context, cancellationToken).ConfigureAwait(false);
    }

    public async Task<InstallResult> RunInstallerAsync(
        AppEntry app,
        string installerPath,
        InstallContext context,
        CancellationToken cancellationToken)
    {
        var type = SilentInstallerCatalog.Detect(installerPath);
        var extension = Path.GetExtension(installerPath).ToLowerInvariant();
        if (extension is ".msix" or ".appx" or ".msixbundle" or ".appxbundle")
        {
            return await InstallMsixAsync(app, installerPath, context, cancellationToken).ConfigureAwait(false);
        }

        if (extension is not (".exe" or ".msi"))
        {
            return InstallResult.NeedsAction(
                $"CTRL+Z cannot run {extension} files automatically. Use the installer .exe/.msi, or add the app as a portable archive.");
        }

        if (RefuseBrokenSignature(app, installerPath, context) is { } refused)
        {
            return refused;
        }

        var custom = app.SilentArgs?.Trim();
        var preset = SilentInstallerCatalog.GetPreset(type);
        var arguments = string.IsNullOrWhiteSpace(custom) ? preset.Arguments : custom;
        if (string.IsNullOrWhiteSpace(arguments))
        {
            arguments = "/S";
        }

        if (string.IsNullOrWhiteSpace(custom) && type == InstallerType.Unknown)
        {
            context.Line(CoreText.Get("FileInstallService_InstallerTypeWasNotRecognized"));
        }

        string fileName;
        string commandLine;
        if (extension == ".msi")
        {
            fileName = "msiexec.exe";
            commandLine = $"/i {Quote(installerPath)} {arguments}";
        }
        else
        {
            // Arguments only: the runner already puts the program first. Including the path here
            // handed every installer its own path as an extra first argument.
            fileName = installerPath;
            commandLine = arguments;
        }

        context.Line(CoreText.Format("FileInstallService_DetectedRunning", type.DisplayName(), SilentInstallerCatalog.BuildDisplayCommand(installerPath, arguments)));
        context.Report(app, InstallStatus.Installing, CoreText.Format("FileInstallService_InstallingSilentlyWith", type.DisplayName()));

        var result = await _runner.RunCommandLineAsync(
            fileName,
            commandLine,
            new ProcessRunOptions
            {
                Timeout = TimeSpan.FromMinutes(60),
                WorkingDirectory = Path.GetDirectoryName(installerPath),
                OnLine = line =>
                {
                    var text = line.Text.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        context.Line(text);
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);

        if (result.TimedOut)
        {
            context.Report(app, InstallStatus.Failed, CoreText.Get("FileInstallService_InstallerTimedOutReviewThe"));
            return InstallResult.Fail(
                CoreText.Get("FileInstallService_TheInstallerTimedOutIt"));
        }

        if (result.ExitCode == 0)
        {
            context.Report(app, InstallStatus.Success, CoreText.Get("FileInstallService_InstalledSilently"), 1);
            return InstallResult.Ok(CoreText.Get("FileInstallService_InstalledSilently"));
        }

        if (result.ExitCode is 3010 or 1641)
        {
            context.Report(app, InstallStatus.RebootRequired, CoreText.Get("FileInstallService_InstalledRestartRequired"), 1);
            return InstallResult.Reboot(CoreText.Get("FileInstallService_InstalledButWindowsNeedsA"));
        }

        if (result.ExitCode is 1602 or 1223)
        {
            return InstallResult.Fail(CoreText.Get("FileInstallService_TheInstallationWasCancelledOr"));
        }

        var lastLines = result.CombinedOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .TakeLast(3);
        var detail = string.Join(' ', lastLines);
        if (detail.Length > 400)
        {
            detail = detail[..400];
        }

        var error = CoreText.Format("FileInstallService_InstallerExitedWithCode", result.ExitCode) +
                    (string.IsNullOrWhiteSpace(detail) ? string.Empty : " " + detail);
        context.Report(app, InstallStatus.Failed, error);
        return InstallResult.Fail(error, result.ExitCode);
    }

    private async Task<InstallResult> InstallMsixAsync(
        AppEntry app,
        string path,
        InstallContext context,
        CancellationToken cancellationToken)
    {
        context.Line(CoreText.Get("FileInstallService_RegisteringMSIXPackage"));
        var script = $"Add-AppxPackage -Path '{path.Replace("'", "''")}' -ForceApplicationShutdown";
        var result = await _runner.RunAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
            new ProcessRunOptions
            {
                Timeout = TimeSpan.FromMinutes(15),
                OnLine = line => { if (!string.IsNullOrWhiteSpace(line.Text)) context.Line(line.Text.Trim()); }
            },
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode == 0)
        {
            context.Report(app, InstallStatus.Success, CoreText.Get("FileInstallService_MSIXPackageRegistered"), 1);
            return InstallResult.Ok(CoreText.Get("FileInstallService_MSIXPackageRegistered"));
        }

        var error = result.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim()
                    ?? CoreText.Get("FileInstallService_AddAppxPackageFailed");
        context.Report(app, InstallStatus.Failed, error);
        return InstallResult.Fail(error, result.ExitCode);
    }

    private InstallResult ExtractPortable(AppEntry app, string archivePath, InstallContext context)
    {
        var destination = Path.Combine(_paths.Apps, FileUtil.Slug(app.Name));
        try
        {
            Directory.CreateDirectory(destination);
            context.Line(CoreText.Format("FileInstallService_ExtractingPortableAppTo", destination));
            ZipFile.ExtractToDirectory(archivePath, destination, overwriteFiles: true);
            var executable = FindPortableExecutable(destination);
            var detail = executable is null ? CoreText.Format("FileInstallService_ExtractedTo", destination) : CoreText.Format("FileInstallService_ExtractedTo2", destination, Path.GetFileName(executable));
            TryAddShortcut(app, executable, context);
            context.Report(app, InstallStatus.Success, detail, 1);
            return InstallResult.Ok(detail);
        }
        catch (Exception ex)
        {
            _log.Write(LogLevel.Error, $"Could not extract portable app {app.Name}.", ex);
            context.Report(app, InstallStatus.Failed, CoreText.Get("FileInstallService_CouldNotExtractTheArchive"));
            return InstallResult.Fail(CoreText.Format("FileInstallService_CouldNotExtractThePortable", ex.Message));
        }
    }

    private InstallResult CopyPortable(AppEntry app, string filePath, InstallContext context)
    {
        if (Path.GetExtension(filePath).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            RefuseBrokenSignature(app, filePath, context) is { } refused)
        {
            return refused;
        }

        try
        {
            var destinationDirectory = Path.Combine(_paths.Apps, FileUtil.Slug(app.Name));
            Directory.CreateDirectory(destinationDirectory);
            var destination = Path.Combine(destinationDirectory, Path.GetFileName(filePath));
            File.Copy(filePath, destination, overwrite: true);
            context.Line(CoreText.Format("FileInstallService_CopiedPortableAppTo", destination));
            TryAddShortcut(app, destination, context);
            context.Report(app, InstallStatus.Success, CoreText.Format("FileInstallService_PortableAppCopiedTo", destination), 1);
            return InstallResult.Ok(CoreText.Format("FileInstallService_PortableAppCopiedTo", destination));
        }
        catch (Exception ex)
        {
            context.Report(app, InstallStatus.Failed, CoreText.Get("FileInstallService_CouldNotCopyThePortable"));
            return InstallResult.Fail(CoreText.Format("FileInstallService_CouldNotCopyThePortable2", ex.Message));
        }
    }

    private async Task<InstallResult> ExtractAndRunInstallerAsync(
        AppEntry app,
        string archivePath,
        InstallContext context,
        CancellationToken cancellationToken)
    {
        var staging = Path.Combine(_paths.Cache, "extracted", Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(staging);
            context.Line(CoreText.Get("FileInstallService_ExtractingInstallerArchive"));
            ZipFile.ExtractToDirectory(archivePath, staging, overwriteFiles: true);
            var installer = FindBundledInstaller(staging);
            if (installer is null)
            {
                // Just the program itself: running it as if it were an installer would open the app
                // and wait for it to be closed. Unpack it to a folder of its own instead.
                return FindPortableExecutable(staging) is null
                    ? InstallResult.NeedsAction(CoreText.Get("FileInstallService_ZipHasNoInstaller"))
                    : ExtractPortable(app, archivePath, context);
            }

            context.Line(CoreText.Format("FileInstallService_FoundBundledInstaller", Path.GetFileName(installer)));
            var result = await RunInstallerAsync(app, installer, context, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return InstallResult.Fail(CoreText.Format("FileInstallService_CouldNotUnpackTheInstaller", ex.Message));
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    /// <summary>
    /// Extracts a ZIP and runs the installer at <paramref name="relativePath"/> inside it (a winget
    /// manifest names it). The path must stay inside the extracted folder.
    /// </summary>
    public async Task<InstallResult> InstallFromArchiveAsync(
        AppEntry app,
        string archivePath,
        string relativePath,
        InstallContext context,
        CancellationToken cancellationToken)
    {
        var staging = Path.Combine(_paths.Cache, "extracted", Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(staging);
            context.Line(CoreText.Get("FileInstallService_ExtractingInstallerArchive"));
            ZipFile.ExtractToDirectory(archivePath, staging, overwriteFiles: true);
            var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            var installer = Path.GetFullPath(Path.Combine(staging, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!installer.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(installer))
            {
                return InstallResult.NeedsAction(CoreText.Get("FileInstallService_ZipHasNoInstaller"));
            }

            context.Line(CoreText.Format("FileInstallService_FoundBundledInstaller", Path.GetFileName(installer)));
            return await RunInstallerAsync(app, installer, context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return InstallResult.Fail(CoreText.Format("FileInstallService_CouldNotUnpackTheInstaller", ex.Message));
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    /// <summary>An MSI, or a program whose name or contents say it is an installer; null when there is none.</summary>
    internal static string? FindBundledInstaller(string directory)
    {
        var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToArray();
        return files
            .Where(path => path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
                           (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && IsInstaller(path)))
            .OrderByDescending(path =>
            {
                var name = Path.GetFileNameWithoutExtension(path);
                return name.Contains("setup", StringComparison.OrdinalIgnoreCase) ? 3
                    : name.Contains("install", StringComparison.OrdinalIgnoreCase) ? 2
                    : path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            })
            .ThenBy(path => path.Length)
            .FirstOrDefault();
    }

    private static bool IsInstaller(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return !name.Contains("unins", StringComparison.OrdinalIgnoreCase) &&
            (name.Contains("setup", StringComparison.OrdinalIgnoreCase) || name.Contains("install", StringComparison.OrdinalIgnoreCase) ||
             SilentInstallerCatalog.IsMarkedAsInstaller(path));
    }

    private static string? FindPortableExecutable(string directory)
    {
        return Directory.EnumerateFiles(directory, "*.exe", SearchOption.AllDirectories)
            .Where(path => !Path.GetFileName(path).Contains("unins", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path.Count(c => c == Path.DirectorySeparatorChar))
            .ThenBy(path => path.Length)
            .FirstOrDefault();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // The installer may still hold a file; staging is cleaned next time.
        }
    }

    private static string Quote(string value) => ElevationService.Quote(value);
}

public static class InstallerTypeNames
{
    public static string DisplayName(this InstallerType type) => type switch
    {
        InstallerType.InnoSetup => CoreText.Get("FileInstallService_InnoSetup"),
        InstallerType.Nsis => "NSIS",
        InstallerType.Msi => CoreText.Get("FileInstallService_WindowsInstaller"),
        InstallerType.InstallShield => "InstallShield",
        InstallerType.Squirrel => CoreText.Get("FileInstallService_Squirrel"),
        InstallerType.WixBurn => CoreText.Get("FileInstallService_WiXBurn"),
        InstallerType.Msix => "MSIX",
        InstallerType.PortableArchive => CoreText.Get("FileInstallService_PortableArchive"),
        InstallerType.PortableExecutable => CoreText.Get("FileInstallService_PortableExecutable"),
        _ => CoreText.Get("FileInstallService_UnknownInstaller")
    };
}
