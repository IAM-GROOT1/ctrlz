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

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri!.AbsoluteUri;
            Asked.Enqueue(url);
            if (Offline)
            {
                throw new HttpRequestException("no internet");
            }

            return Task.FromResult(Files.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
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
