// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text.Json;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Scoop;

/// <summary>An app in one of Scoop's public buckets, such as "extras/obs-studio".</summary>
public sealed record ScoopApp(string Bucket, string Name, string? Version = null, string? Description = null)
{
    public string Id => $"{Bucket}/{Name}";

    /// <summary>"main/7zip" or "extras/obs-studio"; null for anything else.</summary>
    public static ScoopApp? FromId(string? id)
    {
        var parts = (id ?? string.Empty).Trim().Split('/');
        return parts.Length == 2 && ScoopCatalog.Buckets.ContainsKey(parts[0]) && IsName(parts[1])
            ? new ScoopApp(parts[0].ToLowerInvariant(), parts[1])
            : null;
    }

    internal static bool IsName(string name) =>
        name.Length is > 0 and <= 100 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !name.StartsWith('.');
}

/// <summary>
/// Reads Scoop's two public buckets, main and extras, straight from GitHub. Scoop itself is not
/// needed for searching: the list of app names is cached for a day, and a manifest is read when
/// it is needed.
/// </summary>
public sealed class ScoopCatalog
{
    /// <summary>The buckets CTRL+Z reads, with their GitHub repositories.</summary>
    public static readonly IReadOnlyDictionary<string, string> Buckets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["main"] = "ScoopInstaller/Main",
        ["extras"] = "ScoopInstaller/Extras"
    };

    private static readonly TimeSpan IndexAge = TimeSpan.FromDays(1);
    private readonly DownloadService _downloads;
    private readonly IAppLog _log;
    private readonly string _cacheFolder;

    public ScoopCatalog(AppPaths paths, DownloadService downloads, IAppLog log)
    {
        _downloads = downloads;
        _log = log;
        _cacheFolder = Path.Combine(paths.Cache, "scoop");
    }

    /// <summary>Apps whose name fits the search, best first, with their versions and descriptions.</summary>
    public async Task<IReadOnlyList<ScoopApp>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var words = Words(query);
        if (words.Count == 0)
        {
            return [];
        }

        var found = new List<(ScoopApp App, int Rank)>();
        foreach (var bucket in Buckets.Keys)
        {
            foreach (var name in await NamesAsync(bucket, cancellationToken).ConfigureAwait(false))
            {
                if (Rank(name, words) is { } rank)
                {
                    found.Add((new ScoopApp(bucket, name), rank));
                }
            }
        }

        var best = found.OrderBy(item => item.Rank).ThenBy(item => item.App.Name.Length).ThenBy(item => item.App.Bucket == "main" ? 0 : 1)
            .Take(10).Select(item => item.App).ToList();
        var detailed = await Task.WhenAll(best.Select(async app =>
        {
            try
            {
                var manifest = await ManifestAsync(app, cancellationToken).ConfigureAwait(false);
                return app with { Version = manifest.Version, Description = manifest.Description };
            }
            catch (Exception ex) when (ex is DownloadException or FormatException or JsonException or HttpRequestException)
            {
                return app;
            }
        })).ConfigureAwait(false);
        _log.Write(LogLevel.Info, $"Scoop search: {found.Count} apps.");
        return detailed;
    }

    public async Task<ScoopManifest> ManifestAsync(ScoopApp app, CancellationToken cancellationToken = default)
    {
        var url = $"https://raw.githubusercontent.com/{Buckets[app.Bucket]}/master/bucket/{Uri.EscapeDataString(app.Name)}.json";
        var json = await _downloads.GetStringAsync(url, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return ScoopManifest.Parse(app.Name, json);
    }

    /// <summary>The manifest's address, which Scoop can install from without the bucket being added.</summary>
    public static string ManifestUrl(ScoopApp app) =>
        $"https://raw.githubusercontent.com/{Buckets[app.Bucket]}/master/bucket/{app.Name}.json";

    private async Task<IReadOnlyList<string>> NamesAsync(string bucket, CancellationToken cancellationToken)
    {
        var file = Path.Combine(_cacheFolder, bucket + ".txt");
        if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < IndexAge)
        {
            return await File.ReadAllLinesAsync(file, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var url = $"https://api.github.com/repos/{Buckets[bucket]}/git/trees/master?recursive=1";
            var json = await _downloads.GetStringAsync(url, TimeSpan.FromSeconds(60), cancellationToken, GitHubReleaseService.ApiHeaders())
                .ConfigureAwait(false);
            var names = ParseTree(json);
            Directory.CreateDirectory(_cacheFolder);

            // Written aside and moved in, so a cancelled write never leaves half a list that looks fresh.
            var part = file + "." + Guid.NewGuid().ToString("n") + ".part";
            try
            {
                await File.WriteAllLinesAsync(part, names, CancellationToken.None).ConfigureAwait(false);
                File.Move(part, file, overwrite: true);
            }
            finally
            {
                File.Delete(part);
            }

            return names;
        }
        catch (Exception ex) when (ex is DownloadException or FormatException or JsonException or HttpRequestException or IOException && File.Exists(file))
        {
            // An old list is better than none, and it is not asked for again until tomorrow.
            _log.Write(LogLevel.Warning, $"The Scoop {bucket} list could not be refreshed: {ex.Message}");
            try
            {
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
            }
            catch (IOException)
            {
            }

            return await File.ReadAllLinesAsync(file, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The app names in a bucket's tree: bucket/name.json.</summary>
    internal static List<string> ParseTree(string json)
    {
        using var document = JsonDocument.Parse(json);
        var names = new List<string>();
        if (!document.RootElement.TryGetProperty("tree", out var tree) || tree.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException("The Scoop bucket list has no tree.");
        }

        foreach (var item in tree.EnumerateArray())
        {
            var path = item.TryGetProperty("path", out var value) ? value.GetString() : null;
            if (path is not null && path.StartsWith("bucket/", StringComparison.Ordinal) && path.EndsWith(".json", StringComparison.Ordinal) &&
                path.IndexOf('/', 7) < 0 && ScoopApp.IsName(path[7..^5]))
            {
                names.Add(path[7..^5]);
            }
        }

        return names;
    }

    internal static List<string> Words(string query) =>
        query.ToLowerInvariant().Split([' ', '-', '_', '.', '(', ')', '+'], StringSplitOptions.RemoveEmptyEntries)
            .Take(4).ToList();

    /// <summary>0 for the exact name, then names that start with it, then names holding every word.</summary>
    internal static int? Rank(string name, IReadOnlyList<string> words)
    {
        var lower = name.ToLowerInvariant();
        var joined = string.Concat(words);
        var bare = new string(lower.Where(char.IsLetterOrDigit).ToArray());
        if (bare == joined)
        {
            return 0;
        }

        if (bare.StartsWith(joined, StringComparison.Ordinal))
        {
            return 1;
        }

        return words.All(word => lower.Contains(word, StringComparison.Ordinal)) ? 2 : null;
    }
}
