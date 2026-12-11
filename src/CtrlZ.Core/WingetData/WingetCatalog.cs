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
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

    private readonly AppPaths _paths;
    private readonly IWingetCatalogClient _client;
    private readonly IInstallerSignatureVerifier _signatures;
    private readonly IAppLog _log;
    private readonly SemaphoreSlim _refresh = new(1, 1);

    public WingetCatalog(AppPaths paths, IWingetCatalogClient client, IAppLog log, IInstallerSignatureVerifier? signatures = null)
    {
        _paths = paths;
        _client = client;
        _log = log;
        _signatures = signatures ?? AuthenticodeVerifier.Instance;
    }

    private string Folder => Path.Combine(_paths.Cache, "winget-catalog");
    private string IndexFile => Path.Combine(Folder, "index.db");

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
        var chosen = entries.FirstOrDefault(v => string.Equals(v.Version, latest, StringComparison.OrdinalIgnoreCase));
        if (chosen.Path is null)
        {
            chosen = entries.FirstOrDefault();
        }

        return chosen.Path is null
            ? throw new WingetCatalogException("winget's version list has no versions.")
            : (chosen.Path, chosen.Sha!);
    }

    private static object? Field(IDictionary<object, object> map, string key) =>
        map.TryGetValue(key, out var value) ? value : null;

    private (string Id, string Latest, string Hash)? Lookup(string packageId)
    {
        using var connection = new SqliteConnection($"Data Source={IndexFile};Mode=ReadOnly;Pooling=False");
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
            var package = Path.Combine(Folder, "source2.msix");
            var bytes = await _client.GetBytesAsync(BaseUrl + "source2.msix", cancellationToken).ConfigureAwait(false);
            await File.WriteAllBytesAsync(package, bytes, cancellationToken).ConfigureAwait(false);

            var signature = _signatures.Check(package);
            if (signature.Status != SignatureStatus.Valid ||
                signature.Publisher?.Contains("Microsoft Corporation", StringComparison.OrdinalIgnoreCase) != true)
            {
                TryDelete(package);
                throw new WingetCatalogException($"winget's catalog file is not signed by Microsoft ({signature.Describe()}).");
            }

            var temp = IndexFile + ".new";
            using (var archive = ZipFile.OpenRead(package))
            {
                var entry = archive.GetEntry("Public/index.db") ?? throw new WingetCatalogException("winget's catalog file has no index.");
                entry.ExtractToFile(temp, overwrite: true);
            }

            File.Move(temp, IndexFile, overwrite: true);
            TryDelete(package);
            _log.Write(LogLevel.Info, "Downloaded winget's public catalog index.");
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

    private bool IsFresh()
    {
        var file = new FileInfo(IndexFile);
        return file.Exists && DateTime.UtcNow - file.LastWriteTimeUtc < MaxAge;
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
