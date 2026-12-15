// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Services;
using Microsoft.Data.Sqlite;
using YamlDotNet.Serialization;

namespace CtrlZ.Core.WingetData;

/// <summary>Reads files from winget's public catalog over HTTPS (tests replace it).</summary>
public interface IWingetCatalogClient
{
    Task<byte[]> GetBytesAsync(string url, CancellationToken cancellationToken);
}

/// <summary>
/// Looks up a package in winget's public catalog without winget itself, so CTRL+Z can install an
/// app when winget is missing (Windows LTSC, a broken App Installer) or fails.
/// <para>
/// Every step is checked: the catalog file must carry a valid Microsoft signature; each package's
/// version list must match the SHA-256 recorded in that catalog; each manifest must match the
/// SHA-256 in the version list; and the manifest gives the installer's SHA-256, which the download
/// is checked against. Nothing unchecked is used.
/// </para>
/// </summary>
public sealed class WingetCatalog
{
    public const string BaseUrl = "https://cdn.winget.microsoft.com/cache/";

    /// <summary>How long one downloaded index is used before it is fetched again.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

    /// <summary>A catalog Microsoft built longer ago than this is refused (an old copy replayed).</summary>
    internal static readonly TimeSpan MaxCatalogAge = TimeSpan.FromDays(30);

    private readonly AppPaths _paths;
    private readonly IWingetCatalogClient _client;
    private readonly IInstallerSignatureVerifier _signatures;
    private readonly Func<string, bool> _microsoftChain;
    private readonly IAppLog _log;
    private readonly SemaphoreSlim _refresh = new(1, 1);

    // The index in use: checked by this process, and held open so nothing can swap it.
    private string? _indexFile;
    private FileStream? _indexHold;
    private DateTime _indexCheckedUtc;

    /// <param name="microsoftChain">Pins the signer's chain to Microsoft's root (tests replace it).</param>
    public WingetCatalog(
        AppPaths paths,
        IWingetCatalogClient client,
        IAppLog log,
        IInstallerSignatureVerifier? signatures = null,
        Func<string, bool>? microsoftChain = null)
    {
        _paths = paths;
        _client = client;
        _log = log;
        _signatures = signatures ?? AuthenticodeVerifier.Instance;
        _microsoftChain = microsoftChain ?? MicrosoftSignature.ChainsToMicrosoftRoot;
    }

    private string Folder => Path.Combine(_paths.Cache, "winget-catalog");

    /// <summary>The newest manifest for a winget id, or null when the catalog does not list it.</summary>
    /// <exception cref="WingetCatalogException">The catalog could not be read or failed a check.</exception>
    public async Task<WingetManifest?> FindAsync(string packageId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
        var entry = Lookup(packageId.Trim());
        if (entry is null)
        {
            return null;
        }

        var (id, latest, hash) = entry.Value;
        var versionsUrl = $"{BaseUrl}packages/{Uri.EscapeDataString(id)}/{hash[..8]}/versionData.mszyml";
        var versionData = await GetCheckedAsync(versionsUrl, hash, cancellationToken).ConfigureAwait(false);
        var (path, manifestHash) = PickVersion(Encoding.UTF8.GetString(MsZip.Decompress(versionData)), latest);
        if (path.Contains("..", StringComparison.Ordinal) || !path.StartsWith("manifests/", StringComparison.Ordinal))
        {
            throw new WingetCatalogException($"winget's version list for {id} points outside the catalog.");
        }

        var manifestBytes = await GetCheckedAsync(BaseUrl + path, manifestHash, cancellationToken).ConfigureAwait(false);
        try
        {
            return WingetManifest.Parse(Encoding.UTF8.GetString(MsZip.Decompress(manifestBytes)));
        }
        catch (FormatException ex)
        {
            throw new WingetCatalogException($"winget's manifest for {id} could not be read: {ex.Message}", ex);
        }
    }

    /// <summary>Picks the entry for <paramref name="latest"/> from a version list ("vD" items: v, rP, s256H).</summary>
    internal static (string Path, string Sha256) PickVersion(string yaml, string latest)
    {
        object? root;
        try
        {
            root = new DeserializerBuilder().Build().Deserialize<object>(yaml);
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new WingetCatalogException("winget's version list is not valid YAML.", ex);
        }

        var versions = (root is IDictionary<object, object> map ? Field(map, "vD") : null) as IList<object>;
        var entries = versions?.OfType<IDictionary<object, object>>()
            .Select(v => (Version: Field(v, "v") as string, Path: Field(v, "rP") as string, Sha: Field(v, "s256H") as string))
            .Where(v => v.Path is not null && v.Sha is not null)
            .ToList() ?? [];
        // Only the version the signed index calls latest; never guess another (it could be an old one).
        var chosen = entries.FirstOrDefault(v => string.Equals(v.Version, latest, StringComparison.OrdinalIgnoreCase));
        return chosen.Path is null
            ? throw new WingetCatalogException($"winget's version list does not list version {latest}.")
            : (chosen.Path, chosen.Sha!);
    }

    private static object? Field(IDictionary<object, object> map, string key) =>
        map.TryGetValue(key, out var value) ? value : null;

    private (string Id, string Latest, string Hash)? Lookup(string packageId)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _indexFile,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        try
        {
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id, latest_version, hash FROM packages WHERE id = $id COLLATE NOCASE LIMIT 1";
            command.Parameters.AddWithValue("$id", packageId);
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(2))
            {
                return null;
            }

            var hash = Convert.ToHexString((byte[])reader.GetValue(2)).ToLowerInvariant();
            return hash.Length == 64 ? (reader.GetString(0), reader.GetString(1), hash) : null;
        }
        catch (SqliteException ex)
        {
            _indexCheckedUtc = default; // fetch a new copy next time
            throw new WingetCatalogException("winget's catalog index could not be read: " + ex.Message, ex);
        }
    }

    private async Task EnsureIndexAsync(CancellationToken cancellationToken)
    {
        if (IsFresh())
        {
            return;
        }

        await _refresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsFresh())
            {
                return;
            }

            Directory.CreateDirectory(Folder);
            RemoveLeftovers();
            var bytes = await _client.GetBytesAsync(BaseUrl + "source2.msix", cancellationToken).ConfigureAwait(false);
            // Unique names, locked while checked and used: another account that can write to this
            // folder (portable mode) cannot swap a file between its check and its use.
            var name = Guid.NewGuid().ToString("n");
            var package = Path.Combine(Folder, name + ".msix");
            var index = Path.Combine(Folder, name + ".db");
            await File.WriteAllBytesAsync(package, bytes, cancellationToken).ConfigureAwait(false);
            // Reopened read-only and locked: from here nobody can change it. It must still be
            // exactly what was downloaded; the zip is then read from those same bytes.
            // (Not delete-on-close: Windows' signature check could not open it then.)
            try
            {
                using (var packageLock = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (!SHA256.HashData(packageLock).AsSpan().SequenceEqual(SHA256.HashData(bytes)))
                    {
                        throw new WingetCatalogException("winget's catalog file changed on disk before it was checked.");
                    }

                    var signature = _signatures.Check(package);
                    if (signature.Status != SignatureStatus.Valid || !_microsoftChain(package))
                    {
                        throw new WingetCatalogException($"winget's catalog file is not signed by Microsoft ({signature.Describe()}).");
                    }

                    using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
                    CheckBuildDate(archive);
                    var entry = archive.GetEntry("Public/index.db") ?? throw new WingetCatalogException("winget's catalog file has no index.");
                    // Not delete-on-close: SQLite could not open it then. Removed when replaced, or next time.
                    var hold = new FileStream(index, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
                    try
                    {
                        using (var source = entry.Open())
                        {
                            await source.CopyToAsync(hold, cancellationToken).ConfigureAwait(false);
                        }

                        await hold.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        hold.Dispose();
                        TryDelete(index);
                        throw;
                    }

                    var previous = _indexFile;
                    _indexHold?.Dispose();
                    _indexHold = hold;
                    _indexFile = index;
                    if (previous is not null)
                    {
                        TryDelete(previous);
                    }
                }
            }
            finally
            {
                TryDelete(package);
            }

            _indexCheckedUtc = DateTime.UtcNow;
            _log.Write(LogLevel.Info, "Downloaded and checked winget's public catalog index.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or DownloadException or UnauthorizedAccessException)
        {
            throw new WingetCatalogException("winget's public catalog could not be downloaded: " + ex.Message, ex);
        }
        finally
        {
            _refresh.Release();
        }
    }

    /// <summary>Index copies left by an earlier run (each run uses its own); ones in use stay.</summary>
    private void RemoveLeftovers()
    {
        foreach (var file in Directory.EnumerateFiles(Folder))
        {
            if (!string.Equals(file, _indexFile, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(file);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private bool IsFresh() => _indexFile is not null && DateTime.UtcNow - _indexCheckedUtc < MaxAge;

    /// <summary>
    /// The catalog package's version is its build time (2026.1211.2147.47 = 2026-12-11 21:47 UTC).
    /// A copy older than <see cref="MaxCatalogAge"/> is an old catalog replayed, so it is refused.
    /// </summary>
    private void CheckBuildDate(ZipArchive archive)
    {
        var manifest = archive.GetEntry("AppxManifest.xml");
        string? version = null;
        if (manifest is not null)
        {
            using var reader = new StreamReader(manifest.Open());
            var match = System.Text.RegularExpressions.Regex.Match(reader.ReadToEnd(), @"<Identity\b[^>]*\bVersion=""([0-9.]+)""");
            version = match.Success ? match.Groups[1].Value : null;
        }

        if (BuildDate(version) is not { } built)
        {
            _log.Write(LogLevel.Warning, $"winget's catalog version '{version}' has no readable build date; it is used without an age check.");
            return;
        }

        if (DateTime.UtcNow - built > MaxCatalogAge)
        {
            throw new WingetCatalogException($"winget's catalog file is from {built:yyyy-MM-dd}, too old to trust.");
        }
    }

    /// <summary>The build date in a catalog version such as 2026.1211.2147.47, or null.</summary>
    internal static DateTime? BuildDate(string? version)
    {
        var parts = version?.Split('.');
        if (parts is not { Length: >= 2 } ||
            !int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var year) ||
            !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var monthDay))
        {
            return null;
        }

        var month = monthDay / 100;
        var day = monthDay % 100;
        return year is >= 2020 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)
            ? new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc)
            : null;
    }

    private async Task<byte[]> GetCheckedAsync(string url, string expectedSha256, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = await _client.GetBytesAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or DownloadException or IOException)
        {
            throw new WingetCatalogException("A winget catalog file could not be downloaded: " + ex.Message, ex);
        }

        var actual = Convert.ToHexString(SHA256.HashData(bytes));
        if (!actual.Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new WingetCatalogException($"A winget catalog file failed its SHA-256 check ({url}).");
        }

        return bytes;
    }
}

public sealed class WingetCatalogException : Exception
{
    public WingetCatalogException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>Fetches catalog files with CTRL+Z's download service (proxy, retries, timeouts).</summary>
public sealed class DownloadServiceCatalogClient : IWingetCatalogClient
{
    private readonly DownloadService _downloads;

    public DownloadServiceCatalogClient(DownloadService downloads) => _downloads = downloads;

    public Task<byte[]> GetBytesAsync(string url, CancellationToken cancellationToken) =>
        _downloads.GetBytesAsync(url, TimeSpan.FromMinutes(2), cancellationToken);
}
