// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using Xunit;

namespace CtrlZ.Core.Tests;

public class GitHubSourceFinderTests
{
    [Theory]
    [InlineData("https://github.com/ShareX/ShareX", "ShareX/ShareX")]
    [InlineData("https://github.com/obsproject/obs-studio/releases/latest", "obsproject/obs-studio")]
    [InlineData("http://www.github.com/owner/project.git", "owner/project")]
    [InlineData("https://github.com/owner/project/issues/12", "owner/project")]
    public void Finds_the_project_in_a_github_link(string link, string expected)
    {
        Assert.Equal(expected, GitHubSourceFinder.RepoFromLinks([link]));
    }

    [Theory]
    [InlineData("https://github.com/sponsors/someone")]
    [InlineData("https://github.com/orgs/someorg/repositories")]
    [InlineData("https://github.com/owner")]
    [InlineData("https://gitlab.com/owner/project")]
    [InlineData("https://github.com.evil.example/owner/project")]
    [InlineData("https://owner.github.io/project")]
    [InlineData("ftp://github.com/owner/project")]
    [InlineData("not a link")]
    public void Ignores_links_that_are_not_a_project(string link)
    {
        Assert.Null(GitHubSourceFinder.RepoFromLinks([link]));
    }

    [Fact]
    public void Takes_the_first_project_among_several_links()
    {
        Assert.Equal("a/b", GitHubSourceFinder.RepoFromLinks([null, "https://example.com", "https://github.com/a/b", "https://github.com/c/d"]));
    }

    [Theory]
    [InlineData("ShareX 17.0.0", "ShareX")]
    [InlineData("OBS Studio (64-bit)", "OBS Studio")]
    [InlineData("Some Tool v2.3.1 x64", "Some Tool")]
    [InlineData("PowerToys (Preview) x64", "PowerToys")]
    [InlineData("7-Zip 24.08 (x64)", "7-Zip")]
    public void Search_text_drops_versions_and_architectures(string name, string expected)
    {
        Assert.Equal(expected, GitHubSourceFinder.SearchText(name));
    }

    [Fact]
    public void Parses_search_results_and_skips_archived_projects()
    {
        const string json = """
            {"total_count":3,"items":[
              {"full_name":"fans/sharex-theme","description":"A theme","stargazers_count":12,"archived":false},
              {"full_name":"ShareX/ShareX","description":"Screen capture","stargazers_count":30000,"archived":false},
              {"full_name":"old/sharex","description":null,"stargazers_count":5,"archived":true},
              {"full_name":"bad name/x","stargazers_count":1}
            ]}
            """;

        var results = GitHubSourceFinder.Rank(GitHubSourceFinder.Parse(json), "ShareX");

        Assert.Equal(["ShareX/ShareX", "fans/sharex-theme"], results.Select(r => r.Repository));
        Assert.Equal(30000, results[0].Stars);
        Assert.Null(GitHubSourceFinder.Parse("""{"items":[{"full_name":"a/b"}]}""")[0].Description);
    }

    [Fact]
    public void Exact_project_name_comes_before_more_stars()
    {
        var results = GitHubSourceFinder.Rank(
            [new GitHubRepoMatch("big/obs-plugins", null, 9000), new GitHubRepoMatch("obsproject/obs-studio", null, 60000), new GitHubRepoMatch("x/OBSStudio", null, 3)],
            "OBS Studio");

        // "obs-studio" and "OBSStudio" both equal the name once spaces and dashes are ignored.
        Assert.Equal(["obsproject/obs-studio", "x/OBSStudio", "big/obs-plugins"], results.Select(r => r.Repository));
    }

    [Fact]
    public void Registry_links_keep_only_web_addresses()
    {
        var links = RegistryAppScanner.WebLinks("https://getsharex.com/", "github.com/ShareX/ShareX", "mailto:a@b.c", null, "https://getsharex.com/", "C:\\readme.txt");

        Assert.Equal(["https://getsharex.com/", "https://github.com/ShareX/ShareX"], links);
    }

    [Fact]
    public void A_github_source_goes_into_the_profile_as_github()
    {
        var app = new ScannedApp { Name = "ShareX", GitHubRepo = "ShareX/ShareX", Links = ["https://getsharex.com/"] };

        Assert.True(app.HasSource);
        Assert.True(app.UsesGitHub);
        var entry = app.ToProfileEntry();
        Assert.Equal(AppSource.GitHub, entry.Source);
        Assert.Equal("ShareX/ShareX", entry.GitHubRepo);
        Assert.Null(entry.PackageId);
        Assert.Equal("https://getsharex.com/", app.Website);
    }

    [Fact]
    public void A_winget_match_wins_over_a_github_link()
    {
        var app = new ScannedApp { Name = "ShareX", GitHubRepo = "ShareX/ShareX", MatchedWingetId = "ShareX.ShareX" };

        Assert.False(app.UsesGitHub);
        var entry = app.ToProfileEntry();
        Assert.Equal(AppSource.Winget, entry.Source);
        Assert.Equal("ShareX.ShareX", entry.PackageId);
        Assert.Null(entry.GitHubRepo);
    }

    [Fact]
    public void An_app_with_no_winget_match_and_no_link_has_no_source()
    {
        Assert.False(new ScannedApp { Name = "Mystery" }.HasSource);
    }
}
