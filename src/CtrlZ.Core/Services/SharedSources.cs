// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Scoop;

namespace CtrlZ.Core.Services;

/// <summary>A source other CTRL+Z users shared for an app: only an id from a checked catalog, never a link.</summary>
public sealed record SharedSource(string Name, string? Publisher, AppSource Source, string Id)
{
    /// <summary>How the source is written for people: "winget Foo.Bar", "GitHub owner/project".</summary>
    public string Label => $"{Source.Display()} {Id}";
}

/// <summary>
/// The public list of shared sources. Every entry is checked when it is read: an entry with an
/// unknown source, an id the source would not accept, or text that is too long is dropped.
/// A suggestion is never used by itself: the user opens Find source and chooses it.
/// </summary>
public sealed partial class SharedSourceList
{
    internal const int MaxEntries = 50_000;
    internal const int MaxTextLength = 200;
    internal const int FormatVersion = 1;

    private readonly Dictionary<string, List<SharedSource>> _byName;

    private SharedSourceList(IReadOnlyList<SharedSource> entries)
    {
        Entries = entries;
        _byName = entries
            .GroupBy(entry => WingetMatcher.NormalizeName(entry.Name), StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
    }

    public static SharedSourceList Empty { get; } = new([]);

    public IReadOnlyList<SharedSource> Entries { get; }

    /// <summary>Reads the list. Throws <see cref="JsonException"/> when it is not a list at all.</summary>
    public static SharedSourceList Parse(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("apps", out var apps) ||
            apps.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("The shared source list has no \"apps\" array.");
        }

        if (document.RootElement.TryGetProperty("version", out var version) &&
            (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number > FormatVersion))
        {
            throw new JsonException("The shared source list is in a newer format than this CTRL+Z reads.");
        }

        var entries = new List<SharedSource>();
        foreach (var item in apps.EnumerateArray())
        {
            if (entries.Count >= MaxEntries)
            {
                break;
            }

            if (FromJson(item) is { } entry)
            {
                entries.Add(entry);
            }
        }

        return new SharedSourceList(entries);
    }

    /// <summary>One entry, or null when anything about it is wrong.</summary>
    internal static SharedSource? FromJson(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var name = Text(item, "name");
        var publisher = Text(item, "publisher");
        if (publisher is null && item.TryGetProperty("publisher", out var given) && given.ValueKind != JsonValueKind.Null)
        {
            return null; // A publisher that cannot be read must not turn into "any publisher".
        }

        if (name is null || name.Length > MaxTextLength || publisher?.Length > MaxTextLength ||
            WingetMatcher.NormalizeName(name).Length == 0)
        {
            return null;
        }

        return Create(name, publisher, Text(item, "source"), Text(item, "id"));
    }

    /// <summary>An entry with a checked id, or null. The source is "winget", "scoop", "chocolatey" or "github".</summary>
    public static SharedSource? Create(string name, string? publisher, string? source, string? id)
    {
        id = id?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        switch (source?.Trim().ToLowerInvariant())
        {
            case "winget" when WingetIdPattern().IsMatch(id):
                return new SharedSource(name, publisher, AppSource.Winget, id);
            case "scoop" when ScoopApp.FromId(id) is { } app:
                return new SharedSource(name, publisher, AppSource.Scoop, app.Id);
            case "chocolatey" when ChocolateyFeed.IsId(id):
                return new SharedSource(name, publisher, AppSource.Chocolatey, id);
            case "github" when !id.Contains("://", StringComparison.Ordinal) && !HasDotSegment(id) &&
                               GitHubReleaseService.TryParseRepository(id, out var repository, out _) &&
                               !HasDotSegment(repository) && repository.Count(c => c == '/') == 1:
                return new SharedSource(name, publisher, AppSource.GitHub, repository);
            default:
                return null;
        }
    }

    private static bool HasDotSegment(string path) => path.Split('/').Any(segment => segment.Trim('.').Length == 0);

    /// <summary>The name this source has in the list's JSON.</summary>
    public static string? SourceKey(AppSource source) => source switch
    {
        AppSource.Winget => "winget",
        AppSource.Scoop => "scoop",
        AppSource.Chocolatey => "chocolatey",
        AppSource.GitHub => "github",
        _ => null
    };

    /// <summary>
    /// The shared source for an app with the same name. When both have a publisher it must be the
    /// same one, so two different apps called "Notes" are not mixed up.
    /// </summary>
    public SharedSource? Find(string? name, string? publisher)
    {
        if (!_byName.TryGetValue(WingetMatcher.NormalizeName(name), out var candidates))
        {
            return null;
        }

        var wanted = PublisherKey(publisher);
        SharedSource? withoutPublisher = null;
        foreach (var candidate in candidates)
        {
            var theirs = PublisherKey(candidate.Publisher);
            if (wanted.Length > 0 && theirs.Length > 0)
            {
                if (theirs == wanted)
                {
                    return candidate;
                }
            }
            else
            {
                withoutPublisher ??= candidate;
            }
        }

        return withoutPublisher;
    }

    /// <summary>
    /// Adds a suggestion to every app that has no source yet. Returns how many got one. Apps that
    /// have a source, and Store apps, are left alone.
    /// </summary>
    public int Suggest(IEnumerable<ScannedApp> apps)
    {
        var count = 0;
        foreach (var app in apps)
        {
            app.SharedSuggestion = null;
            if (app.HasSource || app.IsStoreApp || Find(app.Name, app.Publisher) is not { } suggestion)
            {
                continue;
            }

            app.SharedSuggestion = suggestion;
            count++;
        }

        return count;
    }

    /// <summary>
    /// A publisher for comparing: lower case, letters and digits only. Unlike app names, words such
    /// as "Microsoft" or "Inc" are kept, so two publishers never both become empty and match.
    /// </summary>
    internal static string PublisherKey(string? publisher) =>
        new string((publisher ?? string.Empty).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static string? Text(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString()?.Trim() is { Length: > 0 } text && !text.Any(char.IsControl)
            ? text
            : null;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._+-]{0,127}\z")]
    private static partial Regex WingetIdPattern();
}

/// <summary>
/// Downloads the shared source list from the CTRL+Z repository on GitHub, at most once a day.
/// Only the list is downloaded: nothing about the user or their apps is sent.
/// </summary>
public sealed class SharedSourceService
{
    internal const string MainUrl = "https://raw.githubusercontent.com/IAM-GROOT1/ctrlz/main/community/shared-sources.json";
    internal const string DevUrl = "https://raw.githubusercontent.com/IAM-GROOT1/ctrlz/dev/community/shared-sources.json";
    internal const int MaxBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan CacheMaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly string _cacheFile;
    private readonly Func<string, CancellationToken, Task<string>> _download;
    private readonly IAppLog _log;
    private readonly string _url;

    public SharedSourceService(AppPaths paths, DownloadService downloads, IAppLog log, bool preRelease)
        : this(Path.Combine(paths.Cache, "shared-sources.json"),
            (url, token) => downloads.GetStringAsync(url, Timeout, token, maxBytes: MaxBytes), log, preRelease ? DevUrl : MainUrl)
    {
    }

    internal SharedSourceService(string cacheFile, Func<string, CancellationToken, Task<string>> download, IAppLog log, string url)
    {
        _cacheFile = cacheFile;
        _download = download;
        _log = log;
        _url = url;
    }

    /// <summary>
    /// The list: the copy on this PC when it is less than a day old, else a fresh one. When the
    /// download fails, the old copy is used, or an empty list. Never throws, except when cancelled.
    /// </summary>
    public async Task<SharedSourceList> LoadAsync(CancellationToken cancellationToken = default)
    {
        var cached = TryLoadCache(out var age);
        if (cached is not null && age >= TimeSpan.Zero && age < CacheMaxAge)
        {
            return cached;
        }

        try
        {
            var json = await _download(_url, cancellationToken).ConfigureAwait(false);
            if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
            {
                throw new InvalidDataException("The shared source list is too big.");
            }

            var list = SharedSourceList.Parse(json);
            _log.Write(LogLevel.Info, $"Refreshed the shared source list: {list.Entries.Count} apps.");
            try
            {
                FileUtil.AtomicWriteAllText(_cacheFile, json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A full disk must not throw away a good list.
                _log.Write(LogLevel.Warning, "Could not save the shared source list on this PC.", ex);
            }

            return list;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Write(LogLevel.Warning, "Could not refresh the shared source list.", ex);
            return cached ?? SharedSourceList.Empty;
        }
    }

    private SharedSourceList? TryLoadCache(out TimeSpan age)
    {
        age = TimeSpan.MaxValue;
        try
        {
            if (!File.Exists(_cacheFile))
            {
                return null;
            }

            age = DateTime.UtcNow - File.GetLastWriteTimeUtc(_cacheFile);
            return SharedSourceList.Parse(File.ReadAllText(_cacheFile));
        }
        catch (Exception ex)
        {
            _log.Write(LogLevel.Warning, "The saved shared source list could not be read.", ex);
            return null;
        }
    }
}

/// <summary>
/// The GitHub page a user opens to share a source: a new issue in the CTRL+Z repository, filled in
/// with the app's name, its publisher and the source. The user sends it from their own account.
/// </summary>
public static class SharedSourceShare
{
    internal const string NewIssueUrl = "https://github.com/IAM-GROOT1/ctrlz/issues/new";

    /// <summary>The link, or null when this kind of source cannot be shared.</summary>
    public static string? Link(string name, string? publisher, AppSource source, string id)
    {
        var cleanName = Clean(name);
        if (cleanName.Length == 0 || SharedSourceList.SourceKey(source) is not { } key ||
            SharedSourceList.Create(cleanName, Clean(publisher) is { Length: > 0 } cleanPublisher ? cleanPublisher : null, key, id) is not { } entry)
        {
            return null;
        }

        var json = JsonSerializer.Serialize(new { name = entry.Name, publisher = entry.Publisher, source = key, id = entry.Id });
        var body = new StringBuilder()
            .AppendLine("A source for the shared source list.")
            .AppendLine()
            .AppendLine($"- App: {entry.Name}")
            .AppendLine($"- Publisher: {entry.Publisher ?? "not known"}")
            .AppendLine($"- Source: {entry.Label}")
            .AppendLine()
            .AppendLine("```json")
            .AppendLine(json)
            .AppendLine("```")
            .ToString();
        return $"{NewIssueUrl}?title={Uri.EscapeDataString("Shared source: " + entry.Name)}&body={Uri.EscapeDataString(body)}";
    }

    private static string Clean(string? text)
    {
        var clean = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length > SharedSourceList.MaxTextLength ? clean[..SharedSourceList.MaxTextLength] : clean;
    }
}
