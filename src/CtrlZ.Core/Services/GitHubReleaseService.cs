// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text.Json;
using System.Text.RegularExpressions;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;

namespace CtrlZ.Core.Services;

public sealed record GitHubAsset(
    string Name,
    string DownloadUrl,
    long Size,
    string? ContentType,
    string? Sha256)
{
    public string Extension => Path.GetExtension(Name).ToLowerInvariant();
    public string SizeLabel => Infrastructure.FileUtil.FormatBytes(Size);
}

public sealed record GitHubRelease(
    string Repository,
    string TagName,
    string Title,
    string HtmlUrl,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<GitHubAsset> Assets);

public sealed partial class GitHubReleaseService
{
    private static readonly string[] UnsupportedSuffixes =
    [
        ".sha256", ".sha1", ".md5", ".sig", ".asc", ".json", ".txt", ".yml", ".yaml",
        ".blockmap", ".pdb", ".nupkg", ".snupkg", ".dmg", ".pkg", ".deb", ".rpm",
        ".appimage", ".apk", ".7z", ".tar", ".gz", ".xz", ".bz2", ".iso", ".msi.sha256"
    ];

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoSegmentRegex();

    private readonly DownloadService _downloads;
    private readonly IAppLog _log;

    public GitHubReleaseService(DownloadService downloads, IAppLog log)
    {
        _downloads = downloads;
        _log = log;
    }

    /// <summary>Headers for GitHub's REST API; adds GITHUB_TOKEN when the user set one.</summary>
    internal static Dictionary<string, string> ApiHeaders()
    {
        var headers = new Dictionary<string, string>
        {
            ["Accept"] = "application/vnd.github+json",
            ["X-GitHub-Api-Version"] = "2022-11-28"
        };
        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (!string.IsNullOrWhiteSpace(token))
        {
            headers["Authorization"] = "Bearer " + token.Trim();
        }

        return headers;
    }

    public static bool TryParseRepository(string? input, out string repository, out string error)
    {
        repository = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Enter a GitHub repository, for example github.com/owner/project.";
            return false;
        }

        var value = input.Trim().TrimEnd('/');
        if (value.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
        {
            value = "https://github.com/" + value["git@github.com:".Length..];
        }

        if (!value.Contains("://", StringComparison.Ordinal) && value.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase))
        {
            value = "https://" + value;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
                !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
            {
                error = "Only github.com repositories are supported.";
                return false;
            }

            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2)
            {
                error = "The URL does not contain an owner and repository.";
                return false;
            }

            value = $"{segments[0]}/{segments[1]}";
        }

        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            error = "Use the form github.com/owner/project or owner/project.";
            return false;
        }

        var owner = parts[0];
        var name = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? parts[1][..^4]
            : parts[1];
        if (!RepoSegmentRegex().IsMatch(owner) || !RepoSegmentRegex().IsMatch(name))
        {
            error = "The repository owner or name contains unsupported characters.";
            return false;
        }

        repository = $"{owner}/{name}";
        return true;
    }

    public async Task<GitHubRelease> GetLatestAsync(string repository, CancellationToken cancellationToken = default)
    {
        if (!TryParseRepository(repository, out var normalized, out var error))
        {
            throw new ArgumentException(error, nameof(repository));
        }

        var url = $"https://api.github.com/repos/{normalized}/releases/latest";
        var headers = ApiHeaders();

        string json;
        try
        {
            json = await _downloads.GetStringAsync(url, TimeSpan.FromSeconds(30), cancellationToken, headers)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"Could not reach GitHub for {normalized}. Check the repository name and network connection.", ex);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("message", out var message))
            {
                throw new InvalidOperationException($"GitHub: {message.GetString()}");
            }

            var tag = GetString(root, "tag_name") ?? "latest";
            var title = GetString(root, "name") ?? tag;
            var htmlUrl = GetString(root, "html_url") ?? $"https://github.com/{normalized}/releases";
            DateTimeOffset? published = null;
            if (root.TryGetProperty("published_at", out var publishedElement) &&
                publishedElement.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(publishedElement.GetString(), out var parsed))
            {
                published = parsed;
            }

            var assets = new List<GitHubAsset>();
            if (root.TryGetProperty("assets", out var assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsElement.EnumerateArray())
                {
                    var name = GetString(asset, "name");
                    var downloadUrl = GetString(asset, "browser_download_url");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(downloadUrl))
                    {
                        continue;
                    }

                    long size = asset.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var parsedSize)
                        ? parsedSize
                        : 0;
                    var digest = GetString(asset, "digest");
                    assets.Add(new GitHubAsset(
                        name,
                        downloadUrl,
                        size,
                        GetString(asset, "content_type"),
                        ParseDigest(digest)));
                }
            }

            _log.Write(LogLevel.Info, $"GitHub {normalized}: release {tag} with {assets.Count} assets.");
            return new GitHubRelease(normalized, tag, title, htmlUrl, published, assets);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("GitHub returned an unexpected response.", ex);
        }
    }

    /// <summary>
    /// The SHA-256 a release's own checksum file gives for <paramref name="asset"/>, and that file's
    /// name; null when the release publishes none or does not list the asset. A file that cannot be
    /// fetched also gives null (the install then has no published hash, as before). A file that lists
    /// the asset with two different hashes throws <see cref="FormatException"/>.
    /// </summary>
    public async Task<(string Sha256, string FileName)?> GetPublishedChecksumAsync(
        GitHubRelease release,
        GitHubAsset asset,
        CancellationToken cancellationToken = default)
    {
        // A few candidates at most: a list that covers other platforms does not end the search.
        foreach (var checksum in ReleaseChecksums.CandidatesFor(release, asset).Take(MaxChecksumFiles))
        {
            byte[] bytes;
            try
            {
                bytes = await _downloads.GetBytesAsync(checksum.DownloadUrl, TimeSpan.FromSeconds(20), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _log.Write(LogLevel.Warning, $"Could not fetch {checksum.Name}: {LogPrivacy.Describe(ex)}");
                continue;
            }

            if (bytes.Length > ReleaseChecksums.MaxFileBytes)
            {
                continue;
            }

            var hash = ReleaseChecksums.Parse(
                ReleaseChecksums.Decode(bytes), asset.Name, ReleaseChecksums.IsForAsset(checksum, asset));
            if (hash is not null)
            {
                return (hash, checksum.Name);
            }
        }

        return null;
    }

    private const int MaxChecksumFiles = 3;

    public IReadOnlyList<GitHubAsset> RankWindowsAssets(GitHubRelease release)
    {
        return release.Assets
            .Where(IsSupportedAsset)
            .Select(asset => (Asset: asset, Score: Score(asset)))
            .Where(pair => pair.Score > 0)
            .OrderByDescending(pair => pair.Score)
            .ThenByDescending(pair => pair.Asset.Size)
            .Select(pair => pair.Asset)
            .ToArray();
    }

    public GitHubAsset? ChooseInstallAsset(GitHubRelease release, AppEntry app)
    {
        if (!string.IsNullOrWhiteSpace(app.GitHubAsset))
        {
            var exact = release.Assets.FirstOrDefault(a =>
                a.Name.Equals(app.GitHubAsset, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        var ranked = RankWindowsAssets(release);
        if (!string.IsNullOrWhiteSpace(app.GitHubAssetExtension))
        {
            var extensionMatch = ranked.FirstOrDefault(a =>
                a.Extension.Equals(app.GitHubAssetExtension, StringComparison.OrdinalIgnoreCase));
            if (extensionMatch is not null)
            {
                return extensionMatch;
            }
        }

        return ranked.FirstOrDefault();
    }

    /// <summary>
    /// The newest release's version of one known download, or null. A repository can publish several
    /// products (an app, its command line, a server), so apart from version numbers both the release
    /// tag and the file name must be the same as in <paramref name="knownUrl"/>.
    /// </summary>
    public static GitHubAsset? SameDownload(GitHubRelease release, string knownUrl)
    {
        // https://github.com/owner/repo/releases/download/TAG/FILE; a tag may contain slashes.
        var parts = Uri.UnescapeDataString(new Uri(knownUrl).AbsolutePath).Split("/releases/download/", 2);
        var slash = parts.Length == 2 ? parts[1].LastIndexOf('/') : -1;
        if (slash <= 0)
        {
            return null;
        }

        var knownTag = parts[1][..slash];
        if (WithoutVersion(release.TagName, release.TagName) != WithoutVersion(knownTag, knownTag))
        {
            return null;
        }

        var wanted = WithoutVersion(parts[1][(slash + 1)..], knownTag);
        var same = release.Assets.Where(asset => WithoutVersion(asset.Name, release.TagName) == wanted).Take(2).ToList();
        return same.Count == 1 ? same[0] : null;
    }

    private static string WithoutVersion(string text, string tag)
    {
        // The tag's own version first: a file may write it without dots, or stuck to its name.
        var version = VersionNumber().Match(tag).Value;
        if (version.Length > 2)
        {
            text = text.Replace(version, "#", StringComparison.Ordinal)
                .Replace(version.Replace(".", string.Empty, StringComparison.Ordinal), "#", StringComparison.Ordinal);
        }

        return LooseVersion().Replace(text.ToLowerInvariant(), "#");
    }

    [GeneratedRegex(@"\d+(?:[._]\d+)+|\d{3,}")]
    private static partial Regex VersionNumber();

    /// <summary>A version number, but not the 32, 64 and 86 that name a kind of processor, nor a digit in a word.</summary>
    [GeneratedRegex(@"(?<![a-z0-9])v?(?!(?:32|64|86)(?![0-9]|[._]\d))(?:\d+(?:[._]\d+)*|#)")]
    private static partial Regex LooseVersion();

    public static GitHubAssetKind SuggestAssetKind(GitHubAsset asset)
    {
        return asset.Extension switch
        {
            ".zip" => GitHubAssetKind.PortableArchive,
            ".exe" => GitHubAssetKind.Installer,
            _ => GitHubAssetKind.Installer
        };
    }

    public static string? ParseDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        var index = digest.IndexOf(':');
        if (index >= 0 && digest[..index].Equals("sha256", StringComparison.OrdinalIgnoreCase))
        {
            return DownloadService.NormalizeHash(digest[(index + 1)..]);
        }

        return digest.Length == 64 ? DownloadService.NormalizeHash(digest) : null;
    }

    private static bool IsSupportedAsset(GitHubAsset asset)
    {
        var lower = asset.Name.ToLowerInvariant();
        if (lower.Contains("source code", StringComparison.Ordinal))
        {
            return false;
        }

        if (UnsupportedSuffixes.Any(suffix => lower.EndsWith(suffix, StringComparison.Ordinal)))
        {
            return false;
        }

        return asset.Extension is ".exe" or ".msi" or ".zip" or ".msix" or ".appx" or ".msixbundle";
    }

    private static int Score(GitHubAsset asset) =>
        Score(asset, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture);

    internal static int Score(GitHubAsset asset, System.Runtime.InteropServices.Architecture osArchitecture)
    {
        var name = asset.Name.ToLowerInvariant();
        var score = asset.Extension switch
        {
            ".exe" => 60,
            ".msi" => 58,
            ".zip" => 42,
            ".msix" or ".appx" or ".msixbundle" => 35,
            _ => 0
        };

        if (name.Contains("setup", StringComparison.Ordinal) ||
            name.Contains("installer", StringComparison.Ordinal) ||
            name.Contains("install", StringComparison.Ordinal))
        {
            score += 12;
        }

        if (name.Contains("x64", StringComparison.Ordinal) ||
            name.Contains("amd64", StringComparison.Ordinal) ||
            name.Contains("win64", StringComparison.Ordinal) ||
            name.Contains("windows", StringComparison.Ordinal))
        {
            score += 8;
        }

        if (name.Contains("arm64", StringComparison.Ordinal) ||
            name.Contains("aarch64", StringComparison.Ordinal))
        {
            // Ahead of the x64 file on an ARM64 PC, and never chosen on another one.
            score += osArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? 10 : -1000;
        }

        if (name.Contains("windows", StringComparison.Ordinal) ||
            name.Contains("win", StringComparison.Ordinal) ||
            name.Contains("win32", StringComparison.Ordinal))
        {
            score += 5;
        }

        if (name.Contains("mac", StringComparison.Ordinal) ||
            name.Contains("darwin", StringComparison.Ordinal) ||
            name.Contains("linux", StringComparison.Ordinal) ||
            name.Contains("symbols", StringComparison.Ordinal) ||
            name.Contains("debug", StringComparison.Ordinal))
        {
            score -= 80;
        }

        if (name.Contains("portable", StringComparison.Ordinal))
        {
            score += 3;
        }

        return score;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
