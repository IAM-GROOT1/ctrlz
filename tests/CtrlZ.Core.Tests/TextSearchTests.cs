// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Tests;

/// <summary>The search boxes: any word order, no fuss about spaces, dashes and accents, best match first, typos last.</summary>
public class TextSearchTests
{
    private static int Score(string query, string name, string? detail = null, string? description = null, bool typos = false) =>
        TextSearch.Create(query)!.Score(name, [detail], description, typos);

    [Theory]
    [InlineData("notepad ++", "Notepad++")]
    [InlineData("note pad", "Notepad++")]
    [InlineData("7zip", "7-Zip")]
    [InlineData("7 zip", "7-Zip")]
    [InlineData("player vlc", "VLC (Video Player)")]
    [InlineData("code visual studio", "Microsoft Visual Studio Code")]
    [InlineData("visualstudio", "Microsoft Visual Studio Code")]
    [InlineData("STUDIO  obs", "OBS Studio")]
    [InlineData("cafe", "Café Manager")]
    [InlineData("café", "Cafe Manager")]
    [InlineData("strasse", "Straße Navigator")]
    [InlineData("zilla", "Mozilla Firefox")]
    [InlineData("battle.n", "Battle.net")]
    [InlineData(".", "Battle.net")]
    [InlineData("ёлка", "Елка")]
    [InlineData("احمد", "أحمد")]
    public void Finds(string query, string name) => Assert.True(Score(query, name) > 0);

    [Theory]
    [InlineData("c++", "Cemu")]
    [InlineData("vlc firefox", "VLC (Video Player)")]
    [InlineData("i", "VLC")]
    [InlineData("i", "Git")]
    [InlineData("!", "Git")]
    public void DoesNotFind(string query, string name) => Assert.Equal(0, Score(query, name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NothingTypedIsNoSearch(string? query) => Assert.Null(TextSearch.Create(query));

    [Theory]
    [InlineData("firefix", "Mozilla Firefox")]
    [InlineData("chorme", "Google Chrome")]
    [InlineData("chorm", "Google Chrome")]
    [InlineData("discrod", "Discord")]
    [InlineData("spotfy", "Spotify")]
    [InlineData("telegramm", "Telegram Desktop")]
    [InlineData("nozilla", "Mozilla Firefox")]
    [InlineData("visul stduio", "Visual Studio 2026")]
    public void TyposAreForgivenOnlyWhenAsked(string query, string name)
    {
        Assert.Equal(0, Score(query, name));
        Assert.True(Score(query, name, typos: true) > 0);
    }

    [Theory]
    [InlineData("gti", "Git")] // Too short to guess.
    [InlineData("office2016", "Office2019")] // Numbers must be right.
    [InlineData("chrome", "Discord")]
    [InlineData("steam", "Stream Deck Tools", false)]
    public void TyposDoNotMatchEverything(string query, string name, bool typos = true) =>
        Assert.Equal(0, Score(query, name, typos: typos));

    [Fact]
    public void BetterMatchesScoreHigher()
    {
        int[] scores =
        [
            Score("git", "Git"),
            Score("git", "Git Extensions"),
            Score("git", "Tower for Git"),
            Score("git", "Lazygit"),
            Score("git", "Tower", detail: "Fournova.GitTower"),
            Score("git", "Tower", description: "A client for git."),
        ];

        Assert.Equal(scores.OrderByDescending(score => score), scores);
        Assert.Equal(scores.Length, scores.Distinct().Count());
        Assert.True(scores[^1] > 0);
    }

    [Fact]
    public void DescriptionsMatchFromTheStartOfAWord()
    {
        Assert.Equal(0, Score("git", "Itch.io", description: "A digital distribution platform."));
        Assert.True(Score("git", "Lazy", description: "Terminal UI for git commands.") > 0);
        Assert.True(Score("distrib", "Itch.io", description: "A digital distribution platform.") > 0);
    }

    [Fact]
    public void BrokenAndHugeTextIsHandled()
    {
        Assert.True(Score("app", "App \ud800 broken") > 0);
        Assert.Equal(0, Score("\udc00\ud800 x", "App"));
        Assert.Equal(0, Score(new string('a', 100_000), new string('b', 100_000), typos: true));
    }

    [Fact]
    public void EveryCatalogAppIsFirstForItsOwnName()
    {
        var root = Path.Combine(Path.GetTempPath(), "ctrlz-search-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        var items = new WinUtilCatalogService(paths, new DownloadService(paths, NullAppLog.Instance), NullAppLog.Instance).LoadBundled().Items;
        Assert.True(items.Count > 200);

        foreach (var item in items)
        {
            var words = TextSearch.Words(item.Name);
            Assert.NotEmpty(words);
            foreach (var query in new[] { item.Name, item.Name.ToUpperInvariant(), string.Concat(words), string.Join(' ', words) })
            {
                Assert.True(IsBest(query, item), $"\"{query}\" does not put {item.Name} first.");
            }

            var reversed = TextSearch.Create(string.Join(' ', words.Reverse()))!;
            Assert.True(reversed.Score(item.Name, [item.WingetId], item.Description) > 0, $"{item.Name} is not found with its words reversed.");
        }

        bool IsBest(string query, WinUtilCatalogItem item)
        {
            var search = TextSearch.Create(query)!;
            return items.Max(other => search.Score(other.Name, [other.WingetId, other.CategoryLabel], other.Description)) ==
                   search.Score(item.Name, [item.WingetId, item.CategoryLabel], item.Description);
        }
    }
}
