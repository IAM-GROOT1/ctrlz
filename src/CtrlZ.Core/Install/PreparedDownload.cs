// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Install;

/// <summary>
/// An installer that was downloaded, and matched its SHA-256, before its app's turn came. Whoever uses it
/// checks the SHA-256 again at that moment, because the file may have waited on disk for a long time.
/// </summary>
public sealed class PreparedDownload
{
    private readonly Action? _ignored;
    private bool _taken;

    /// <param name="packageId">The winget package it belongs to; null for a file with its own link.</param>
    /// <param name="ignored">Called when winget downloaded the same file again instead of using this one.</param>
    public PreparedDownload(string path, string url, string sha256, string? packageId, string? version, Action? ignored = null)
    {
        Path = path;
        Url = url;
        Sha256 = DownloadService.NormalizeHash(sha256);
        PackageId = packageId;
        Version = version;
        _ignored = ignored;
    }

    public string Path { get; private set; }
    public string Url { get; }
    public string Sha256 { get; }
    public string? PackageId { get; }
    public string? Version { get; }

    /// <summary>
    /// Puts the file where winget keeps its own unfinished downloads: %TEMP%\WinGet\{id}.{version}\{sha256}.
    /// Before downloading, winget looks there, checks the SHA-256 against its manifest and uses the file only
    /// when it matches, so winget still decides what it installs and how.
    /// </summary>
    /// <returns>False when there was nothing to hand over.</returns>
    public async Task<bool> GiveToWingetAsync(string? tempFolder = null)
    {
        if (PackageId is null || Version is null || !File.Exists(Path))
        {
            return false;
        }

        var folder = System.IO.Path.Combine(tempFolder ?? System.IO.Path.GetTempPath(), "WinGet", FolderName(PackageId, Version));
        var target = System.IO.Path.Combine(folder, Sha256);
        await Task.Run(() =>
        {
            Directory.CreateDirectory(folder);
            File.Move(Path, target, overwrite: true);
        }).ConfigureAwait(false);
        Path = target;
        return true;
    }

    /// <summary>Tells the run that winget did not use the file, so no more are downloaded for nothing.</summary>
    public void Ignored() => _ignored?.Invoke();

    /// <summary>
    /// The file under its real name in <paramref name="folder"/>, or null when it is not the one asked for
    /// or no longer matches its SHA-256.
    /// </summary>
    public async Task<DownloadedFile?> TakeAsync(string? sha256, string folder, string fileName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sha256) || DownloadService.NormalizeHash(sha256) != Sha256 || !File.Exists(Path))
        {
            return null;
        }

        try
        {
            var name = FileUtil.SafeFileName(fileName, fallback: "download.bin");
            var target = System.IO.Path.Combine(folder, name);
            Directory.CreateDirectory(folder);
            File.Move(Path, target, overwrite: true);
            Path = target;
            var actual = await FileUtil.Sha256Async(target, cancellationToken).ConfigureAwait(false);
            if (!actual.Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(target);
                return null;
            }

            _taken = true;
            return new DownloadedFile(target, name, new FileInfo(target).Length, actual, HashVerified: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // downloaded again, as if it had never been here
        }
    }

    /// <summary>Removes the file when nobody used it.</summary>
    public void Discard()
    {
        if (_taken)
        {
            return;
        }

        try
        {
            File.Delete(Path);
            if (System.IO.Path.GetDirectoryName(Path) is { } folder && PackageId is not null && Version is not null &&
                System.IO.Path.GetFileName(folder) == FolderName(PackageId, Version) &&
                !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a leftover in the temp folder.
        }
    }

    /// <summary>The folder name winget uses, with the characters it replaces replaced.</summary>
    internal static string FolderName(string packageId, string version)
    {
        var name = new string($"{packageId}.{version}".Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).TrimEnd(' ');
        return name.EndsWith('.') ? name[..^1] + "_" : name;
    }
}
