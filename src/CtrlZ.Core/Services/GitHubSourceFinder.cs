// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text.Json;
using System.Text.RegularExpressions;
using CtrlZ.Core.Logging;

namespace CtrlZ.Core.Services;

/// <summary>A GitHub project found by name.</summary>
public sealed record GitHubRepoMatch(string Repository, string? Description, int Stars);

/// <summary>GitHub refused the search because the hourly or per-minute limit was reached.</summary>
public sealed class GitHubSearchLimitException : Exception
{
    public GitHubSearchLimitException(Exception? inner = null)
        : base("GitHub's search limit was reached. Wait a minute and try again, or set GITHUB_TOKEN.", inner) { }
}

/// <summary>
/// Finds a GitHub release source for an app that winget does not know: first from the links the
/// app's own installer wrote to the registry (no network), then, on request, by searching GitHub
/// for the app's name. Nothing found here is used without the user seeing it in the scan list.
/// </summary>
public sealed partial class GitHubSourceFinder
{
    // First path segments on github.com that are GitHub's own pages, not an owner.
    private static readonly HashSet<string> ReservedOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "apps", "codespaces", "collections", "contact", "customer-stories", "enterprise",
        "events", "explore", "features", "issues", "join", "login", "marketplace", "new",
        "notifications", "orgs", "pricing", "pulls", "readme", "resources", "search", "security",
        "settings", "site", "solutions", "sponsors", "team", "topics", "trending", "users"
    };

    private readonly DownloadService _downloads;
    private readonly IAppLog _log;

    public GitHubSourceFinder(DownloadService downloads, IAppLog log)
    {
        _downloads = downloads;
        _log = log;
    }

    /// <summary>The first github.com/owner/project among <paramref name="links"/>, or null.</summary>
    public static string? RepoFromLinks(IEnumerable<string?> links)
    {
        foreach (var link in links)
        {
            if (string.IsNullOrWhiteSpace(link) ||
                !Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                !(uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                  uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2 || ReservedOwners.Contains(segments[0]))
            {
                continue;
            }

            if (GitHubReleaseService.TryParseRepository($"{segments[0]}/{segments[1]}", out var repository, out _))
            {
                return repository;
            }
        }

        return null;
    }

    /// <summary>The app's name without versions, architectures and bracketed extras, for searching.</summary>
    public static string SearchText(string appName)
    {
        var text = Regex.Replace(appName ?? string.Empty, @"\([^)]*\)|\[[^\]]*\]", " ");
        text = Regex.Replace(text, @"\bv?\d+(\.\d+)+[a-z0-9.-]*\b", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\b(x64|x86|amd64|arm64|win64|win32|64-bit|32-bit|64 bit|32 bit|setup|version)\b", " ",
            RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s+-\s*$|^\s*-\s+", " ");
        text = Regex.Replace(text, @"\s+", " ").Trim(' ', '-', '_', '.');
        return text.Length > 0 ? text : (appName ?? string.Empty).Trim();
    }

    /// <summary>
    /// Searches GitHub for projects named like <paramref name="query"/>. Projects whose name equals
    /// the search come first, then by stars. Throws <see cref="GitHubSearchLimitException"/> when
    /// GitHub's rate limit is reached.
    /// </summary>
    public async Task<IReadOnlyList<GitHubRepoMatch>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var text = SearchText(query);
        if (text.Length == 0)
        {
            return Array.Empty<GitHubRepoMatch>();
        }

        var url = "https://api.github.com/search/repositories?q=" +
                  Uri.EscapeDataString($"{text} in:name archived:false") +
                  "&sort=stars&order=desc&per_page=10";
        string json;
        try
        {
            json = await _downloads.GetStringAsync(url, TimeSpan.FromSeconds(30), cancellationToken,
                GitHubReleaseService.ApiHeaders()).ConfigureAwait(false);
        }
        catch (DownloadException ex) when (ex.StatusCode is 403 or 429)
        {
            _log.Write(LogLevel.Warning, "GitHub search limit reached.");
            throw new GitHubSearchLimitException(ex);
        }

        var results = Parse(json);
        _log.Write(LogLevel.Info, $"GitHub search for '{text}': {results.Count} projects.");
        return Rank(results, text);
    }

    internal static List<GitHubRepoMatch> Parse(string json)
    {
        var results = new List<GitHubRepoMatch>();
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var item in items.EnumerateArray())
        {
            var name = item.TryGetProperty("full_name", out var fullName) ? fullName.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) ||
                !GitHubReleaseService.TryParseRepository(name, out var repository, out _) ||
                (item.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.True))
            {
                continue;
            }

            var description = item.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                ? d.GetString()
                : null;
            var stars = item.TryGetProperty("stargazers_count", out var s) && s.TryGetInt32(out var count) ? count : 0;
            results.Add(new GitHubRepoMatch(repository, description, stars));
        }

        return results;
    }

    internal static IReadOnlyList<GitHubRepoMatch> Rank(IEnumerable<GitHubRepoMatch> results, string searchText)
    {
        var wanted = Squash(searchText);
        return results
            .OrderByDescending(match => Squash(match.Repository[(match.Repository.IndexOf('/') + 1)..]) == wanted)
            .ThenByDescending(match => match.Stars)
            .ToArray();
    }

    private static string Squash(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
