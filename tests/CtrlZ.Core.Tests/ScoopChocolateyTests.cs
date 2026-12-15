// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using CtrlZ.Core.Models;
using CtrlZ.Core.Scoop;
using CtrlZ.Core.Services;
using Xunit;

namespace CtrlZ.Core.Tests;

public class ScoopChocolateyTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private sealed class Web(Dictionary<string, byte[]> pages) : HttpMessageHandler
    {
        public List<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Asked.Add(url);
            return Task.FromResult(pages.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public void A_manifest_with_one_portable_file_per_architecture_is_installable_without_Scoop()
    {
        var manifest = ScoopManifest.Parse("tool", $$"""
            {
              "version": "1.2.3",
              "description": "A tool",
              "architecture": {
                "64bit": { "url": "https://example.org/tool-x64.zip", "hash": "{{Hash}}" },
                "arm64": { "url": "https://example.org/tool-arm64.zip", "hash": "sha256:{{Hash.ToUpperInvariant()}}" }
              },
              "bin": "tool.exe"
            }
            """);

        Assert.Equal("1.2.3", manifest.Version);
        Assert.Equal("A tool", manifest.Description);
        Assert.Equal("https://example.org/tool-x64.zip", manifest.ChooseForDirectInstall(Architecture.X64)!.Url);
        var arm = manifest.ChooseForDirectInstall(Architecture.Arm64)!;
        Assert.Equal("https://example.org/tool-arm64.zip", arm.Url);
        Assert.Equal(Hash, arm.Sha256);
        Assert.Null(manifest.ChooseForDirectInstall(Architecture.X86));
    }

    [Fact]
    public void Arm64_falls_back_to_the_x64_file()
    {
        var manifest = ScoopManifest.Parse("tool", $$"""
            { "version": "1", "architecture": { "64bit": { "url": "https://example.org/a.exe#/tool.exe", "hash": "{{Hash}}" } } }
            """);

        var download = manifest.ChooseForDirectInstall(Architecture.Arm64)!;
        Assert.Equal("https://example.org/a.exe", download.Url);
        Assert.Equal("tool.exe", download.FileName);
    }

    [Theory]
    [InlineData("""{ "version": "1", "url": "https://example.org/a.zip", "hash": "HASH", "installer": { "script": "x" } }""")]
    [InlineData("""{ "version": "1", "url": "https://example.org/a.zip", "hash": "HASH", "architecture": { "64bit": { "post_install": "x" } } }""")]
    [InlineData("""{ "version": "1", "url": "https://example.org/a.zip", "hash": "HASH", "depends": "other" }""")]
    [InlineData("""{ "version": "1", "url": ["https://example.org/a.zip", "https://example.org/b.zip"], "hash": ["HASH", "HASH"] }""")]
    [InlineData("""{ "version": "1", "url": "https://example.org/a.zip" }""")]
    [InlineData("""{ "version": "1", "url": "https://example.org/a.zip", "hash": "sha1:da39a3ee5e6b4b0d3255bfef95601890afd80709" }""")]
    [InlineData("""{ "version": "1", "url": "https://example.org/a.msi", "hash": "HASH" }""")]
    [InlineData("""{ "version": "1", "url": "https://example.org/a.7z", "hash": "HASH" }""")]
    [InlineData("""{ "version": "1", "url": "https://example.org/setup.exe", "hash": "HASH", "innosetup": true }""")]
    [InlineData("""{ "version": "1", "architecture": { "64bit": { "url": "https://example.org/a.zip", "hash": "HASH", "extract_to": "x" } } }""")]
    public void Apps_with_scripts_dependencies_several_files_or_no_SHA256_need_Scoop(string json)
    {
        var manifest = ScoopManifest.Parse("tool", json.Replace("HASH", Hash, StringComparison.Ordinal));
        Assert.Null(manifest.ChooseForDirectInstall(Architecture.X64));
    }

    [Theory]
    [InlineData("main/7zip", "main/7zip")]
    [InlineData(" Extras/obs-studio ", "extras/obs-studio")]
    [InlineData("versions/firefox", null)]
    [InlineData("main/../x", null)]
    [InlineData("main/a b", null)]
    [InlineData("7zip", null)]
    [InlineData("main/x/y", null)]
    [InlineData(null, null)]
    public void Only_main_and_extras_apps_with_plain_names_are_accepted(string? id, string? expected) =>
        Assert.Equal(expected, ScoopApp.FromId(id)?.Id);

    [Fact]
    public void Extras_apps_are_installed_from_their_manifest_address_unless_the_bucket_is_added()
    {
        var app = ScoopApp.FromId("extras/obs-studio")!;
        Assert.Equal("extras/obs-studio", ScoopSourceInstaller.Target(app, _ => true));
        Assert.Equal("https://raw.githubusercontent.com/ScoopInstaller/Extras/master/bucket/obs-studio.json",
            ScoopSourceInstaller.Target(app, _ => false));
        Assert.Equal("main/7zip", ScoopSourceInstaller.Target(ScoopApp.FromId("main/7zip")!, _ => false));
    }

    [Fact]
    public void The_bucket_list_holds_only_app_manifests()
    {
        var names = ScoopCatalog.ParseTree("""
            { "tree": [
              { "path": "bucket/7zip.json" }, { "path": "bucket/obs-studio.json" }, { "path": "bucket" },
              { "path": "scripts/7zip/install.ps1" }, { "path": "bucket/sub/x.json" }, { "path": "README.md" } ] }
            """);
        Assert.Equal(["7zip", "obs-studio"], names);
    }

    [Theory]
    [InlineData("obs-studio", "OBS Studio", 0)]
    [InlineData("obs-studio-portable", "OBS Studio", 1)]
    [InlineData("studio-obs", "OBS Studio", 2)]
    [InlineData("7zip", "7-Zip", 0)]
    [InlineData("vlc", "OBS Studio", null)]
    public void Search_ranks_exact_names_first(string name, string query, int? rank) =>
        Assert.Equal(rank, ScoopCatalog.Rank(name, ScoopCatalog.Words(query)));

    [Theory]
    [InlineData("vlc", true)]
    [InlineData("notepadplusplus.install", true)]
    [InlineData("7zip", true)]
    [InlineData("vlc --force", false)]
    [InlineData("vlc;calc", false)]
    [InlineData("-vlc", false)]
    [InlineData("vlc\n", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_plain_Chocolatey_ids_reach_choco(string? id, bool expected) => Assert.Equal(expected, ChocolateyFeed.IsId(id));

    [Fact]
    public void Chocolatey_runs_without_prompts_or_progress()
    {
        Assert.Equal(["install", "vlc", "--yes", "--no-progress", "--limit-output"], ChocolateySourceInstaller.Arguments("vlc"));
    }

    [Fact]
    public void The_Chocolatey_feed_is_read()
    {
        var packages = ChocolateyFeed.Parse("""
            <feed xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">
              <entry>
                <title type="text">vlc</title>
                <summary type="text">Media player</summary>
                <m:properties><d:Title>VLC media player</d:Title><d:Version>3.0.21</d:Version><d:Summary></d:Summary></m:properties>
              </entry>
              <entry><title type="text">bad id; calc</title><m:properties><d:Version>1</d:Version></m:properties></entry>
            </feed>
            """);

        var vlc = Assert.Single(packages);
        Assert.Equal(new ChocolateyPackage("vlc", "VLC media player", "3.0.21", "Media player"), vlc);
    }

    [Fact]
    public async Task Without_Scoop_a_portable_app_is_downloaded_checked_and_installed()
    {
        using var temp = new TestDirectory();
        var file = Encoding.ASCII.GetBytes("MZ portable tool");
        var sha = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        var (installer, context, web) = Create(temp, new()
        {
            ["https://raw.githubusercontent.com/ScoopInstaller/Main/master/bucket/tool.json"] =
                Encoding.UTF8.GetBytes($$"""{ "version": "2.0", "url": "https://example.org/tool.exe", "hash": "{{sha}}" }"""),
            ["https://example.org/tool.exe"] = file
        });

        var result = await installer.InstallAsync(App("main/tool"), context, CancellationToken.None);

        Assert.True(result.Success, result.Error ?? result.Detail);
        Assert.Contains("https://example.org/tool.exe", web.Asked);
    }

    [Fact]
    public async Task Without_Scoop_a_download_that_does_not_match_its_SHA256_is_not_installed()
    {
        using var temp = new TestDirectory();
        var (installer, context, _) = Create(temp, new()
        {
            ["https://raw.githubusercontent.com/ScoopInstaller/Main/master/bucket/tool.json"] =
                Encoding.UTF8.GetBytes($$"""{ "version": "2.0", "url": "https://example.org/tool.exe", "hash": "{{Hash}}" }"""),
            ["https://example.org/tool.exe"] = Encoding.ASCII.GetBytes("something else")
        });

        var result = await installer.InstallAsync(App("main/tool"), context, CancellationToken.None);

        Assert.Equal(InstallStatus.Failed, result.Status);
    }

    [Fact]
    public async Task Without_Scoop_an_app_with_scripts_asks_for_Scoop_and_downloads_nothing()
    {
        using var temp = new TestDirectory();
        var (installer, context, web) = Create(temp, new()
        {
            ["https://raw.githubusercontent.com/ScoopInstaller/Extras/master/bucket/tool.json"] =
                Encoding.UTF8.GetBytes($$"""{ "version": "2.0", "url": "https://example.org/tool.zip", "hash": "{{Hash}}", "post_install": "x" }""")
        });

        var result = await installer.InstallAsync(App("extras/tool"), context, CancellationToken.None);

        Assert.Equal(InstallStatus.NeedsManualAction, result.Status);
        Assert.DoesNotContain("https://example.org/tool.zip", web.Asked);
    }

    [Fact]
    public async Task An_unexpected_reply_keeps_the_old_list_and_waits_a_day_before_asking_again()
    {
        using var temp = new TestDirectory();
        var paths = new AppPaths(temp.PathOf("data"));
        paths.EnsureCreated();
        var cache = Path.Combine(paths.Cache, "scoop");
        Directory.CreateDirectory(cache);
        foreach (var bucket in new[] { "main", "extras" })
        {
            File.WriteAllLines(Path.Combine(cache, bucket + ".txt"), [bucket == "main" ? "7zip" : "obs-studio"]);
            File.SetLastWriteTimeUtc(Path.Combine(cache, bucket + ".txt"), DateTime.UtcNow.AddDays(-2));
        }

        var web = new Web(new()
        {
            ["https://api.github.com/repos/ScoopInstaller/Main/git/trees/master?recursive=1"] = Encoding.UTF8.GetBytes("""{ "message": "odd" }"""),
            ["https://api.github.com/repos/ScoopInstaller/Extras/git/trees/master?recursive=1"] = Encoding.UTF8.GetBytes("not json")
        });
        var catalog = new ScoopCatalog(paths, new DownloadService(paths, TestFactory.Log, new HttpClient(web)) { RetryDelay = _ => TimeSpan.Zero }, TestFactory.Log);

        var found = await catalog.SearchAsync("7-Zip");
        var asked = web.Asked.Count(url => url.Contains("/git/trees/", StringComparison.Ordinal));
        await catalog.SearchAsync("OBS Studio");

        Assert.Equal("main/7zip", Assert.Single(found).Id);
        Assert.Equal(2, asked);
        Assert.Equal(asked, web.Asked.Count(url => url.Contains("/git/trees/", StringComparison.Ordinal)));
        Assert.Equal(["7zip"], File.ReadAllLines(Path.Combine(cache, "main.txt")));
        Assert.Empty(Directory.GetFiles(cache, "*.part"));
    }

    [Fact]
    public async Task A_fresh_list_replaces_the_cached_one_whole()
    {
        using var temp = new TestDirectory();
        var paths = new AppPaths(temp.PathOf("data"));
        paths.EnsureCreated();
        var web = new Web(new()
        {
            ["https://api.github.com/repos/ScoopInstaller/Main/git/trees/master?recursive=1"] = Encoding.UTF8.GetBytes("""{ "tree": [ { "path": "bucket/7zip.json" } ] }"""),
            ["https://api.github.com/repos/ScoopInstaller/Extras/git/trees/master?recursive=1"] = Encoding.UTF8.GetBytes("""{ "tree": [] }""")
        });
        var catalog = new ScoopCatalog(paths, new DownloadService(paths, TestFactory.Log, new HttpClient(web)) { RetryDelay = _ => TimeSpan.Zero }, TestFactory.Log);

        Assert.Equal("main/7zip", Assert.Single(await catalog.SearchAsync("7zip")).Id);
        var cache = Path.Combine(paths.Cache, "scoop");
        Assert.Equal(["7zip"], File.ReadAllLines(Path.Combine(cache, "main.txt")));
        Assert.Empty(Directory.GetFiles(cache, "*.part"));
    }

    [Fact]
    public async Task Without_Chocolatey_nothing_runs()
    {
        using var temp = new TestDirectory();
        var paths = new AppPaths(temp.PathOf("data"));
        var installer = new ChocolateySourceInstaller(new ProcessRunner(), TestFactory.Log, () => null);
        var context = new InstallContext(paths, new FakeInstallLogSink(), TestFactory.Log, false);

        var result = await installer.InstallAsync(
            new AppEntry { Name = "VLC", Source = AppSource.Chocolatey, PackageId = "vlc" }, context, CancellationToken.None);

        Assert.Equal(InstallStatus.NeedsManualAction, result.Status);
    }

    private static AppEntry App(string id) => new() { Name = "Tool", Source = AppSource.Scoop, PackageId = id };

    private static (ScoopSourceInstaller, InstallContext, Web) Create(TestDirectory temp, Dictionary<string, byte[]> pages)
    {
        var paths = new AppPaths(temp.PathOf("data"));
        paths.EnsureCreated();
        var web = new Web(pages);
        var downloads = new DownloadService(paths, TestFactory.Log, new HttpClient(web)) { RetryDelay = _ => TimeSpan.Zero };
        var files = new FileInstallService(paths, new ProcessRunner(), TestFactory.Log);
        var installer = new ScoopSourceInstaller(
            new ScoopCatalog(paths, downloads, TestFactory.Log), downloads, files, new ProcessRunner(), TestFactory.Log, () => null);
        return (installer, new InstallContext(paths, new FakeInstallLogSink(), TestFactory.Log, false), web);
    }
}
