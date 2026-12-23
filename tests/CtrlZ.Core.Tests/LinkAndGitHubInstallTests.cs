// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using CtrlZ.Core.AppUpdates;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Tests;

/// <summary>Installs from GitHub releases and direct links, from the first request to the files on disk.</summary>
public class LinkAndGitHubInstallTests
{
    private const string Api = "https://api.github.com/repos/acme/tool/releases/latest";
    private static readonly byte[] Zip = MakeZip();
    private static readonly string ZipSha = Convert.ToHexString(SHA256.HashData(Zip)).ToLowerInvariant();

    private static byte[] MakeZip()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("tool.txt").Open());
            writer.Write("installed");
        }

        return memory.ToArray();
    }

    private sealed class Web : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new();
        public ConcurrentQueue<string> Asked { get; } = new();
        public bool Offline { get; set; }
        public TimeSpan Delay { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri!.AbsoluteUri;
            Asked.Enqueue(url);
            if (Offline)
            {
                throw new HttpRequestException("no internet");
            }

            await Task.Delay(Delay, cancellationToken);
            return Files.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class Setup : IDisposable
    {
        public Setup()
        {
            Paths = new AppPaths(Temp.PathOf("data"));
            Paths.EnsureCreated();
            Downloads = new DownloadService(Paths, TestFactory.Log, new HttpClient(Web)) { RetryDelay = _ => TimeSpan.Zero };
            var files = new FileInstallService(Paths, new ProcessRunner(), TestFactory.Log);
            Tracker = new GitHubReleaseTracker(Temp.PathOf("releases.json"));
            GitHub = new GitHubSourceInstaller(new GitHubReleaseService(Downloads, TestFactory.Log), Downloads, files, Tracker);
            Link = new DirectUrlSourceInstaller(Downloads, files);
            Context = new InstallContext(Paths, Sink, TestFactory.Log, isElevated: false);
        }

        public TestDirectory Temp { get; } = new();
        public Web Web { get; } = new();
        public AppPaths Paths { get; }
        public DownloadService Downloads { get; }
        public GitHubReleaseTracker Tracker { get; }
        public GitHubSourceInstaller GitHub { get; }
        public DirectUrlSourceInstaller Link { get; }
        public FakeInstallLogSink Sink { get; } = new();
        public InstallContext Context { get; }

        public bool IsInstalled => Directory.Exists(Paths.Apps) && Directory.GetFiles(Paths.Apps, "tool.txt", SearchOption.AllDirectories).Length == 1;
        public bool AskedForTheFile => Web.Asked.Any(url => url.EndsWith(".zip", StringComparison.Ordinal));

        public void Release(string tag, params (string Name, string? Digest)[] assets)
        {
            var list = assets.Select(asset =>
                $$"""{"name":"{{asset.Name}}","size":{{Zip.Length}},"browser_download_url":"{{Url(tag, asset.Name)}}"{{(asset.Digest is null ? "" : $",\"digest\":\"sha256:{asset.Digest}\"")}}}""");
            Web.Files[Api] = Encoding.UTF8.GetBytes(
                $$"""{"tag_name":"{{tag}}","html_url":"https://github.com/acme/tool/releases/{{tag}}","assets":[{{string.Join(',', list)}}]}""");
            foreach (var asset in assets)
            {
                Web.Files[Url(tag, asset.Name)] = Zip;
            }
        }

        public static string Url(string tag, string name) => $"https://github.com/acme/tool/releases/download/{tag}/{name}";
        public void Dispose() => Temp.Dispose();
    }

    private static AppEntry GitHubApp(string? sha = null) => new()
    {
        Id = "tool",
        Name = "Tool",
        Source = AppSource.GitHub,
        GitHubRepo = "acme/tool",
        GitHubAsset = "tool-1.0-win-x64.zip",
        GitHubAssetExtension = ".zip",
        GitHubAssetKind = GitHubAssetKind.PortableArchive,
        ExpectedSha256 = sha
    };

    private static AppEntry LinkApp(string? sha = null) => new()
    {
        Id = "tool",
        Name = "Tool",
        Source = AppSource.DirectUrl,
        DownloadUrl = "https://example.test/tool.zip",
        FileName = "tool.zip",
        ExpectedSha256 = sha
    };

    private static DownloadAhead Ahead(Setup setup) => new(
        setup.Paths, setup.Downloads, (_, _) => Task.FromResult<WingetData.WingetManifest?>(null), TestFactory.Log)
    {
        GitHub = new GitHubReleaseService(setup.Downloads, TestFactory.Log),
        FreeSpace = _ => long.MaxValue / 2,
        RoomCheck = TimeSpan.FromMilliseconds(10)
    };

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private static string[] Waiting(Setup setup) => Directory.GetFiles(setup.Paths.Downloads, "*.ahead");
    private static int Lookups(Setup setup) => setup.Web.Asked.Count(url => url == Api);
    private static int FileDownloads(Setup setup) => setup.Web.Asked.Count(url => url.EndsWith(".zip", StringComparison.Ordinal));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_GitHub_app_downloaded_ahead_installs_without_asking_or_downloading_again(bool hashFromGitHub)
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", hashFromGitHub ? ZipSha : null), ("SHA256SUMS", null));
        setup.Web.Files[Setup.Url("v2.0", "SHA256SUMS")] = Encoding.UTF8.GetBytes($"{ZipSha}  tool-2.0-win-x64.zip\n");
        await using var run = Ahead(setup).Start([GitHubApp()], false, default)!;
        await Until(() => Waiting(setup).Length == 1);

        setup.Context.Prepared = await run.TakeAsync(GitHubApp(), setup.Context, default);
        var result = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default);

        Assert.True(result.Success, result.Error);
        Assert.True(setup.IsInstalled);
        Assert.Equal(1, Lookups(setup));
        Assert.Equal(1, FileDownloads(setup));
        Assert.Equal("v2.0", setup.Tracker.Get("tool")!.Tag);
    }

    [Fact]
    public async Task A_GitHub_app_without_a_hash_is_left_to_its_installer_which_reuses_the_lookup()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", null));
        await using var run = Ahead(setup).Start([GitHubApp()], false, default)!;
        await Until(() => Lookups(setup) == 1);
        await Task.Delay(100);
        Assert.Empty(Waiting(setup));
        Assert.False(setup.AskedForTheFile);

        setup.Context.Prepared = await run.TakeAsync(GitHubApp(), setup.Context, default);
        Assert.Null(setup.Context.Prepared);
        var result = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, Lookups(setup));
    }

    [Fact]
    public async Task A_saved_hash_that_differs_from_the_release_is_not_downloaded_ahead_and_still_fails()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", ZipSha));
        var app = GitHubApp(new string('0', 64));
        await using var run = Ahead(setup).Start([app], false, default)!;
        await Until(() => Lookups(setup) == 1);
        await Task.Delay(100);

        setup.Context.Prepared = await run.TakeAsync(app, setup.Context, default);
        var result = await setup.GitHub.InstallAsync(app, setup.Context, default);

        Assert.False(result.Success);
        Assert.False(setup.AskedForTheFile);
    }

    [Fact]
    public async Task A_release_replaced_since_the_lookup_is_looked_up_once_more()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", null));
        await using var run = Ahead(setup).Start([GitHubApp()], false, default)!;
        await Until(() => Lookups(setup) == 1);
        await Task.Delay(100);
        setup.Web.Files.Clear();
        setup.Release("v2.1", ("tool-2.1-win-x64.zip", ZipSha));

        setup.Context.Prepared = await run.TakeAsync(GitHubApp(), setup.Context, default);
        var result = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, Lookups(setup));
        Assert.Equal("v2.1", setup.Tracker.Get("tool")!.Tag);
    }

    [Fact]
    public async Task A_file_that_does_not_match_the_newest_release_is_never_installed()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", new string('0', 64)));
        await using var run = Ahead(setup).Start([GitHubApp()], false, default)!;
        await Until(() => setup.AskedForTheFile);

        setup.Context.Prepared = await run.TakeAsync(GitHubApp(), setup.Context, default);
        var result = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default);

        Assert.False(result.Success);
        Assert.False(setup.IsInstalled);
        Assert.Equal(2, Lookups(setup));
    }

    [Fact]
    public async Task Pausing_and_resuming_does_not_ask_GitHub_about_the_same_apps_again()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", null));
        var ahead = Ahead(setup);
        for (var i = 0; i < 3; i++)
        {
            await using var run = ahead.Start([GitHubApp()], false, default)!;
            await Until(() => Lookups(setup) == 1);
            await Task.Delay(50);
            await run.TakeAsync(GitHubApp(), setup.Context, default);
            Assert.Equal("v2.0", setup.Context.Release?.TagName);
        }

        Assert.Equal(1, Lookups(setup));
    }

    [Fact]
    public async Task Retry_asks_GitHub_again_and_finds_a_file_that_was_added_later()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-linux.tar.gz", null));
        var winget = new WingetCli(new ProcessRunner(), TestFactory.Log);
        var engine = new InstallEngine(setup.Paths, [setup.GitHub], new InstallStateStore(setup.Paths.InstallStateFile, TestFactory.Log),
            new ProfileStore(setup.Paths, TestFactory.Log),
            new WingetBootstrapService(winget, setup.Downloads, new ProcessRunner(), setup.Paths, TestFactory.Log), TestFactory.Log, null, Ahead(setup));

        var state = await engine.RunAsync(engine.CreateState(new AppProfile { Apps = [GitHubApp()] }, null), setup.Sink);
        Assert.Equal(InstallStatus.NeedsManualAction, state.Items[0].Status);
        setup.Release("v2.0", ("tool-2.0-linux.tar.gz", null), ("tool-2.0-win-x64.zip", ZipSha));
        await engine.RunAsync(state, setup.Sink, retryFailed: true);

        Assert.Equal(InstallStatus.Success, state.Items[0].Status);
        Assert.True(setup.IsInstalled);
    }

    [Fact]
    public async Task An_app_whose_turn_comes_during_its_lookup_waits_for_it()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", ZipSha));
        setup.Web.Delay = TimeSpan.FromMilliseconds(400);
        await using var run = Ahead(setup).Start([GitHubApp()], false, default)!;
        await Until(() => Lookups(setup) == 1);

        setup.Context.Prepared = await run.TakeAsync(GitHubApp(), setup.Context, default);
        var result = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default);

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, Lookups(setup));
    }

    [Fact]
    public async Task Projects_without_a_release_do_not_stop_the_others()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", ZipSha));
        var apps = Enumerable.Range(0, 4).Select(i =>
        {
            var app = GitHubApp();
            app.Id = "gone" + i;
            app.GitHubRepo = "acme/gone" + i;
            return app;
        }).Append(GitHubApp()).ToList();
        await using var run = Ahead(setup).Start(apps, false, default)!;

        await Until(() => Waiting(setup).Length == 1);
    }

    [Fact]
    public async Task A_known_release_is_not_used_when_one_exact_download_is_asked_for()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", ZipSha));
        setup.Context.Release = new GitHubRelease("acme/tool", "v9", "v9", "", null, []);

        var result = await setup.GitHub.InstallAsync(
            GitHubApp(), setup.Context, default, requireHash: true, sameAs: Setup.Url("v1.0", "tool-1.0-win-x64.zip"));

        Assert.True(result.Success, result.Error);
        Assert.Equal("v2.0", setup.Tracker.Get("tool")!.Tag);
    }

    [Fact]
    public async Task GitHub_out_of_reach_is_not_asked_for_every_app()
    {
        using var setup = new Setup();
        setup.Web.Offline = true;
        var apps = Enumerable.Range(0, 30).Select(i =>
        {
            var app = GitHubApp();
            app.Id = "tool" + i;
            return app;
        }).ToList();
        await using (Ahead(setup).Start(apps, false, default))
        {
            await Task.Delay(300);
        }

        Assert.InRange(Lookups(setup), 1, 30);
        Assert.True(Lookups(setup) < 30, $"{Lookups(setup)} lookups");
    }

    [Fact]
    public async Task A_GitHub_app_is_installed_from_the_newest_release_even_when_the_file_was_renamed()
    {
        using var setup = new Setup();
        setup.Release("v2.0", ("tool-2.0-win-x64.zip", ZipSha), ("tool-2.0-linux.tar.gz", null));

        var result = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default);

        Assert.True(result.Success, result.Error);
        Assert.True(setup.IsInstalled);
        Assert.Contains(setup.Web.Asked, url => url.EndsWith("/v2.0/tool-2.0-win-x64.zip", StringComparison.Ordinal));
        Assert.Contains("v2.0", File.ReadAllText(setup.Temp.PathOf("releases.json")));
    }

    [Fact]
    public async Task A_GitHub_file_that_does_not_match_its_release_is_not_installed()
    {
        using var setup = new Setup();
        setup.Release("v1.0", ("tool-1.0-win-x64.zip", new string('0', 64)));

        var result = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default);

        Assert.Equal(InstallStatus.Failed, result.Status);
        Assert.False(setup.IsInstalled);
        Assert.False(File.Exists(setup.Temp.PathOf("releases.json")));
    }

    [Fact]
    public async Task A_saved_hash_that_differs_from_the_release_stops_before_the_download()
    {
        using var setup = new Setup();
        setup.Release("v1.0", ("tool-1.0-win-x64.zip", ZipSha));

        var result = await setup.GitHub.InstallAsync(GitHubApp(new string('1', 64)), setup.Context, default);

        Assert.Equal(InstallStatus.Failed, result.Status);
        Assert.False(setup.AskedForTheFile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_digest_the_releases_own_checksum_file_decides(bool matches)
    {
        using var setup = new Setup();
        setup.Release("v1.0", ("tool-1.0-win-x64.zip", null), ("SHA256SUMS.txt", null));
        setup.Web.Files[Setup.Url("v1.0", "SHA256SUMS.txt")] =
            Encoding.UTF8.GetBytes($"{(matches ? ZipSha : new string('0', 64))}  tool-1.0-win-x64.zip\n");

        var result = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default);

        Assert.Equal(matches, result.Success);
        Assert.Equal(matches, setup.IsInstalled);
    }

    [Fact]
    public async Task A_file_nobody_published_a_hash_for_is_refused_where_one_is_required()
    {
        using var setup = new Setup();
        setup.Release("v1.0", ("tool-1.0-win-x64.zip", null));

        var refused = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default, requireHash: true);
        Assert.Equal(InstallStatus.NeedsManualAction, refused.Status);
        Assert.False(setup.AskedForTheFile);

        var allowed = await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default);
        Assert.True(allowed.Success, allowed.Error);
    }

    [Fact]
    public async Task A_release_without_a_Windows_file_or_an_app_without_a_repository_asks_the_user()
    {
        using var setup = new Setup();
        setup.Release("v1.0", ("tool-1.0-linux.tar.gz", null));
        Assert.Equal(InstallStatus.NeedsManualAction, (await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default)).Status);

        var none = GitHubApp();
        none.GitHubRepo = " ";
        Assert.Equal(InstallStatus.NeedsManualAction, (await setup.GitHub.InstallAsync(none, setup.Context, default)).Status);
    }

    [Fact]
    public async Task Without_internet_one_app_fails_and_nothing_is_thrown()
    {
        using var setup = new Setup();
        setup.Web.Offline = true;

        Assert.Equal(InstallStatus.Failed, (await setup.GitHub.InstallAsync(GitHubApp(), setup.Context, default)).Status);
        Assert.Equal(InstallStatus.Failed, (await setup.Link.InstallAsync(LinkApp(ZipSha), setup.Context, default)).Status);
        Assert.False(setup.IsInstalled);
    }

    [Fact]
    public async Task A_pause_stops_the_queue_instead_of_failing_the_app()
    {
        using var setup = new Setup();
        using var pause = new CancellationTokenSource();
        pause.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.GitHub.InstallAsync(GitHubApp(), setup.Context, pause.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.Link.InstallAsync(LinkApp(ZipSha), setup.Context, pause.Token));
    }

    [Fact]
    public async Task A_link_installs_only_the_file_its_hash_names()
    {
        using var setup = new Setup();
        setup.Web.Files["https://example.test/tool.zip"] = Zip;

        var wrong = await setup.Link.InstallAsync(LinkApp(new string('0', 64)), setup.Context, default);
        Assert.Equal(InstallStatus.Failed, wrong.Status);
        Assert.False(setup.IsInstalled);

        var right = await setup.Link.InstallAsync(LinkApp(ZipSha), setup.Context, default);
        Assert.True(right.Success, right.Error);
        Assert.True(setup.IsInstalled);
    }

    [Fact]
    public async Task A_dead_or_missing_link_is_reported()
    {
        using var setup = new Setup();
        Assert.Equal(InstallStatus.Failed, (await setup.Link.InstallAsync(LinkApp(ZipSha), setup.Context, default)).Status);

        var none = LinkApp();
        none.DownloadUrl = null;
        Assert.Equal(InstallStatus.NeedsManualAction, (await setup.Link.InstallAsync(none, setup.Context, default)).Status);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task A_file_downloaded_ahead_is_used_and_a_changed_one_is_downloaded_again(bool changed, int requests)
    {
        using var setup = new Setup();
        setup.Web.Files["https://example.test/tool.zip"] = Zip;
        var waiting = Path.Combine(setup.Paths.Downloads, ZipSha + ".ahead");
        File.WriteAllBytes(waiting, changed ? [1, 2, 3] : Zip);
        var context = new InstallContext(setup.Paths, setup.Sink, TestFactory.Log, isElevated: false)
        {
            Prepared = new PreparedDownload(waiting, "https://example.test/tool.zip", ZipSha, null, null)
        };

        var result = await setup.Link.InstallAsync(LinkApp(ZipSha), context, default);

        Assert.True(result.Success, result.Error);
        Assert.True(setup.IsInstalled);
        Assert.Equal(requests, setup.Web.Asked.Count);
    }
}
