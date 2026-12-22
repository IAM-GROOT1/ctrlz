// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Tests;

/// <summary>The shared source list: only checked ids get in, suggestions match carefully, and sharing builds a safe page link.</summary>
public class SharedSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ctrlz-shared-" + Guid.NewGuid().ToString("N"));

    public SharedSourceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private const string Sample = """
        {
          "version": 1,
          "apps": [
            { "name": "Good Winget", "publisher": "Good Co", "source": "winget", "id": "GoodCo.GoodWinget" },
            { "name": "Good Scoop", "source": "scoop", "id": "extras/goodscoop" },
            { "name": "Good Choco", "source": "chocolatey", "id": "goodchoco" },
            { "name": "Good GitHub", "source": "github", "id": "owner/project" },
            { "name": "Bad link", "source": "github", "id": "https://evil.example/owner/project" },
            { "name": "Bad bucket", "source": "scoop", "id": "evilbucket/app" },
            { "name": "Bad winget", "source": "winget", "id": "a b; rm -rf" },
            { "name": "Direct link", "source": "directurl", "id": "https://example.com/setup.exe" },
            { "name": "Local file", "source": "localfile", "id": "C:\\setup.exe" },
            { "name": "No id", "source": "winget" },
            { "source": "winget", "id": "No.Name" },
            { "name": "Bad\u0007name", "source": "winget", "id": "Bad.Name" },
            "not an object",
            { "name": "Notes", "publisher": "First Co", "source": "winget", "id": "FirstCo.Notes" },
            { "name": "Notes", "publisher": "Second Co", "source": "winget", "id": "SecondCo.Notes" }
          ]
        }
        """;

    [Fact]
    public void OnlyCheckedIdsAreKept()
    {
        var list = SharedSourceList.Parse(Sample);

        Assert.Equal(
            ["GoodCo.GoodWinget", "extras/goodscoop", "goodchoco", "owner/project", "FirstCo.Notes", "SecondCo.Notes"],
            list.Entries.Select(entry => entry.Id));
        Assert.All(list.Entries, entry => Assert.Contains(entry.Source,
            new[] { AppSource.Winget, AppSource.Scoop, AppSource.Chocolatey, AppSource.GitHub }));
    }

    [Fact]
    public void ListWithoutAppsIsRejected()
    {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => SharedSourceList.Parse("""{ "version": 1 }"""));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => SharedSourceList.Parse("[]"));
    }

    [Fact]
    public void PublisherMustMatchWhenBothHaveOne()
    {
        var list = SharedSourceList.Parse(Sample);

        Assert.Equal("SecondCo.Notes", list.Find("Notes", "Second Co")?.Id);
        Assert.Equal("FirstCo.Notes", list.Find("notes", "FIRST CO")?.Id);
        Assert.Null(list.Find("Notes", "Third Co"));
        Assert.Null(list.Find("Good Winget", "Other Co"));
        Assert.Equal("GoodCo.GoodWinget", list.Find("Good Winget", null)?.Id);
        Assert.Equal("extras/goodscoop", list.Find("Good Scoop", "Anyone")?.Id);
        Assert.Null(list.Find("Unknown app", null));
    }

    [Fact]
    public void SuggestOnlyTouchesAppsWithoutASource()
    {
        var list = SharedSourceList.Parse(Sample);
        var none = new ScannedApp { Name = "Good Choco" };
        var matched = new ScannedApp { Name = "Good Winget", MatchedWingetId = "Other.Id" };
        var store = new ScannedApp { Name = "Good Scoop", IsStoreApp = true };
        var unknown = new ScannedApp { Name = "Something else", SharedSuggestion = new SharedSource("x", null, AppSource.Winget, "Old.Id") };

        var count = list.Suggest([none, matched, store, unknown]);

        Assert.Equal(1, count);
        Assert.Equal("goodchoco", none.SharedSuggestion?.Id);
        Assert.Null(matched.SharedSuggestion);
        Assert.Null(store.SharedSuggestion);
        Assert.Null(unknown.SharedSuggestion);

        // A suggestion is not a source: the app still needs Find source.
        Assert.False(none.HasSource);
        Assert.Equal(AppSource.Winget, none.ToProfileEntry().Source);
        Assert.Null(none.ToProfileEntry().PackageId);
    }

    [Fact]
    public void ShareLinkHoldsOnlyNamePublisherAndSource()
    {
        var link = SharedSourceShare.Link("My App\u0007", "My Co", AppSource.Scoop, "extras/myapp");

        Assert.NotNull(link);
        Assert.StartsWith("https://github.com/IAM-GROOT1/ctrlz/issues/new?title=", link);
        var body = Uri.UnescapeDataString(link![(link.IndexOf("&body=", StringComparison.Ordinal) + 6)..]);
        Assert.Contains("- App: My App", body);
        Assert.Contains("- Publisher: My Co", body);
        Assert.Contains("- Source: Scoop extras/myapp", body);
        Assert.Contains("""{"name":"My App","publisher":"My Co","source":"scoop","id":"extras/myapp"}""", body);
        Assert.DoesNotContain(body, c => c == '\u0007');

        // The JSON block in the page is an entry the list accepts as it is.
        var json = body.Split('\n').Single(line => line.StartsWith('{')).Trim();
        var parsed = SharedSourceList.Parse($$"""{ "apps": [ {{json}} ] }""");
        Assert.Equal("extras/myapp", Assert.Single(parsed.Entries).Id);
    }

    [Theory]
    [InlineData(AppSource.DirectUrl, "https://example.com/setup.exe")]
    [InlineData(AppSource.LocalFile, "C:\\setup.exe")]
    [InlineData(AppSource.MicrosoftStore, "9NBLGGH4NNS1")]
    [InlineData(AppSource.Winget, "bad id")]
    [InlineData(AppSource.GitHub, "https://github.com/owner/project")]
    public void LinksAndBadIdsCannotBeShared(AppSource source, string id) =>
        Assert.Null(SharedSourceShare.Link("App", null, source, id));

    [Fact]
    public void UnknownPublisherIsSaidSo()
    {
        var link = SharedSourceShare.Link("App", "  ", AppSource.Winget, "Some.App");
        Assert.Contains("- Publisher: not known", Uri.UnescapeDataString(link!));
    }

    [Fact]
    public async Task DownloadsOnceADayAndKeepsTheOldCopyWhenOffline()
    {
        var cache = Path.Combine(_root, "shared-sources.json");
        var requests = 0;
        var online = true;
        var service = new SharedSourceService(cache, (url, _) =>
        {
            requests++;
            Assert.Equal(SharedSourceService.MainUrl, url);
            return online ? Task.FromResult(Sample) : throw new HttpRequestException("offline");
        }, new NullAppLog(), SharedSourceService.MainUrl);

        Assert.Equal(6, (await service.LoadAsync()).Entries.Count);
        Assert.Equal(6, (await service.LoadAsync()).Entries.Count);
        Assert.Equal(1, requests);

        // A day later and offline: the old copy is still used.
        File.SetLastWriteTimeUtc(cache, DateTime.UtcNow.AddDays(-2));
        online = false;
        Assert.Equal(6, (await service.LoadAsync()).Entries.Count);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task ABrokenOrHugeListIsNotSaved()
    {
        var cache = Path.Combine(_root, "shared-sources.json");
        var reply = "not json";
        var service = new SharedSourceService(cache, (_, _) => Task.FromResult(reply), new NullAppLog(), SharedSourceService.MainUrl);

        Assert.Empty((await service.LoadAsync()).Entries);
        Assert.False(File.Exists(cache));

        reply = """{ "apps": [] }""" + new string(' ', SharedSourceService.MaxBytes);
        Assert.Empty((await service.LoadAsync()).Entries);
        Assert.False(File.Exists(cache));
    }

    [Fact]
    public async Task CancellingStopsTheLoad()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var service = new SharedSourceService(Path.Combine(_root, "s.json"),
            (_, token) => Task.FromCanceled<string>(token), new NullAppLog(), SharedSourceService.MainUrl);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LoadAsync(cancel.Token));
    }

    [Fact]
    public void AnUnreadablePublisherDropsTheEntry()
    {
        var list = SharedSourceList.Parse("""
            { "apps": [
              { "name": "Tool", "publisher": 42, "source": "winget", "id": "Bad.Tool" },
              { "name": "Tool", "publisher": "Bad\u0007Co", "source": "winget", "id": "Bad.Tool2" },
              { "name": "Tool", "publisher": null, "source": "winget", "id": "Good.Tool" }
            ] }
            """);

        Assert.Equal("Good.Tool", Assert.Single(list.Entries).Id);
    }

    [Fact]
    public void CompanyWordsDoNotMakeEveryPublisherMatch()
    {
        var list = SharedSourceList.Parse("""
            { "apps": [ { "name": "Notes", "publisher": "Microsoft Corporation", "source": "winget", "id": "Microsoft.Notes" } ] }
            """);

        Assert.Null(list.Find("Notes", "XYZ Software Inc."));
        Assert.Equal("Microsoft.Notes", list.Find("Notes", "microsoft corporation")?.Id);
    }

    [Theory]
    [InlineData("../..")]
    [InlineData("owner/..")]
    [InlineData("./project")]
    [InlineData("owner/project/extra")]
    public void GitHubIdsMustBeOwnerAndProject(string id) =>
        Assert.Null(SharedSourceList.Create("App", null, "github", id));

    [Fact]
    public void ANewerListFormatIsRefused() =>
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => SharedSourceList.Parse("""{ "version": 2, "apps": [] }"""));

    [Fact]
    public async Task ACacheDatedInTheFutureIsRefreshed()
    {
        var cache = Path.Combine(_root, "shared-sources.json");
        File.WriteAllText(cache, """{ "apps": [] }""");
        File.SetLastWriteTimeUtc(cache, DateTime.UtcNow.AddDays(30));
        var service = new SharedSourceService(cache, (_, _) => Task.FromResult(Sample), new NullAppLog(), SharedSourceService.MainUrl);

        Assert.Equal(6, (await service.LoadAsync()).Entries.Count);
    }

    [Fact]
    public async Task AGoodListIsUsedEvenWhenItCannotBeSaved()
    {
        // A folder where the cache file should be: writing it fails, like a full disk.
        var cache = Path.Combine(_root, "blocked");
        Directory.CreateDirectory(cache);
        var service = new SharedSourceService(cache, (_, _) => Task.FromResult(Sample), new NullAppLog(), SharedSourceService.MainUrl);

        Assert.Equal(6, (await service.LoadAsync()).Entries.Count);
    }

    /// <summary>Sends a reply of a set size, with or without saying its length first.</summary>
    private sealed class SizedHandler(int size, bool sayLength) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = new byte[size];
            Array.Fill(body, (byte)' ');
            HttpContent content = sayLength
                ? new ByteArrayContent(body)
                : new StreamContent(new MemoryStream(body));
            if (!sayLength)
            {
                content.Headers.ContentLength = null;
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReplyLongerThanTheLimitIsRefused(bool sayLength)
    {
        var paths = new CtrlZ.Core.Infrastructure.AppPaths(_root);
        paths.EnsureCreated();
        var downloads = new DownloadService(paths, new NullAppLog(), new HttpClient(new SizedHandler(5000, sayLength)));

        await Assert.ThrowsAsync<DownloadException>(() =>
            downloads.GetStringAsync("https://example.test/list.json", TimeSpan.FromSeconds(5), maxBytes: 4096));
        Assert.Equal(5000, (await downloads.GetStringAsync("https://example.test/list.json", TimeSpan.FromSeconds(5), maxBytes: 5000)).Length);
    }

    [Fact]
    public void TheListInTheRepositoryIsValid()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CTRL+Z.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        var json = File.ReadAllText(Path.Combine(dir!, "community", "shared-sources.json"));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var written = document.RootElement.GetProperty("apps").GetArrayLength();
        Assert.Equal(written, SharedSourceList.Parse(json).Entries.Count);
    }
}
