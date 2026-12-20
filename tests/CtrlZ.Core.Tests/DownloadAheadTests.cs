// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using CtrlZ.Core.WingetData;

namespace CtrlZ.Core.Tests;

public class DownloadAheadTests
{
    /// <summary>Serves each path's own name as the file, when the test lets it.</summary>
    private sealed class FileServer : HttpMessageHandler
    {
        private int _now;
        public int MostAtOnce { get; private set; }
        public ConcurrentQueue<string> Asked { get; } = new();
        public TaskCompletionSource Gate { get; init; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Enqueue(request.RequestUri!.AbsolutePath);
            lock (this)
            {
                MostAtOnce = Math.Max(MostAtOnce, ++_now);
            }

            try
            {
                await Gate.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Body(request.RequestUri.AbsolutePath)) };
            }
            finally
            {
                lock (this)
                {
                    _now--;
                }
            }
        }
    }

    private static byte[] Body(string path) => Encoding.UTF8.GetBytes("file " + path);
    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(Body(path))).ToLowerInvariant();

    private static FileServer OpenServer()
    {
        var server = new FileServer();
        server.Gate.SetResult();
        return server;
    }

    private static AppEntry Link(string id, string? sha = null) => new()
    {
        Id = id,
        Name = id,
        Source = AppSource.DirectUrl,
        DownloadUrl = $"https://example.test/{id}.exe",
        FileName = id + ".exe",
        ExpectedSha256 = sha ?? Sha($"/{id}.exe")
    };

    private static AppEntry Winget(string id) => new() { Id = id, Name = id, Source = AppSource.Winget, PackageId = id };

    private static WingetManifest Manifest(string id, string type = "exe") => WingetManifest.Parse($"""
        PackageIdentifier: {id}
        PackageVersion: 1.2
        Installers:
        - Architecture: neutral
          InstallerType: {type}
          InstallerUrl: https://example.test/{id}.exe
          InstallerSha256: {Sha($"/{id}.exe")}
        """);

    private static AppPaths Paths(TestDirectory temp)
    {
        var paths = new AppPaths(temp.PathOf("data"));
        paths.EnsureCreated();
        return paths;
    }

    private static DownloadAhead Ahead(AppPaths paths, HttpMessageHandler server, int parallel = 3, long? free = null, long? most = null,
        Func<string, WingetManifest?>? find = null, string[]? installed = null, bool blocked = false) =>
        new(paths, new DownloadService(paths, TestFactory.Log, new HttpClient(server)) { RetryDelay = _ => TimeSpan.Zero },
            (id, _) => Task.FromResult((find ?? (name => Manifest(name)))(id)), TestFactory.Log, () => parallel)
        {
            FreeSpace = _ => free ?? long.MaxValue / 2,
            MostWaitingBytes = most ?? 1_000_000,
            RoomCheck = TimeSpan.FromMilliseconds(10),
            IsCatalogBlocked = () => blocked,
            InstalledIds = _ => Task.FromResult<IReadOnlyCollection<string>>(installed ?? [])
        };

    private static InstallContext Context(AppPaths paths, IInstallLogSink? sink = null) =>
        new(paths, sink ?? new FakeInstallLogSink(), TestFactory.Log, isElevated: false);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private static int Ready(AppPaths paths) => Directory.GetFiles(paths.Downloads, "*.ahead").Length;

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task Downloads_no_more_at_once_than_chosen(int parallel)
    {
        using var temp = new TestDirectory();
        var server = new FileServer();
        var paths = Paths(temp);
        var apps = Enumerable.Range(0, 8).Select(i => Link("app" + i)).ToList();
        await using var run = Ahead(paths, server, parallel).Start(apps, false, default)!;

        await Until(() => server.Asked.Count == parallel);
        await Task.Delay(50);
        Assert.Equal(parallel, server.Asked.Count);
        server.Gate.SetResult();
        await Until(() => Ready(paths) == 8);

        Assert.Equal(parallel, server.MostAtOnce);
    }

    [Fact]
    public void Off_or_nothing_to_check_against_starts_nothing()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);

        Assert.Null(Ahead(paths, OpenServer(), parallel: 0).Start([Link("a")], false, default));
        Assert.Null(Ahead(paths, OpenServer()).Start([Link("a", sha: "")], false, default));
        Assert.Null(Ahead(paths, OpenServer(), blocked: true).Start([Winget("A.B")], false, default));
        Assert.Null(Ahead(paths, OpenServer()).Start(
            [new AppEntry { Id = "s", Name = "s", Source = AppSource.MicrosoftStore, PackageId = "9NT1R1C2HH7J" }], false, default));
    }

    [Fact]
    public async Task A_waiting_app_gets_the_download_already_under_way_instead_of_a_second_one()
    {
        using var temp = new TestDirectory();
        var server = new FileServer();
        var paths = Paths(temp);
        await using var run = Ahead(paths, server).Start([Link("a")], false, default)!;
        await Until(() => server.Asked.Count == 1);

        var sink = new FakeInstallLogSink();
        var taking = run.TakeAsync(Link("a"), Context(paths, sink), default);
        Assert.False(taking.IsCompleted);
        server.Gate.SetResult();
        var prepared = await taking;
        var file = await prepared!.TakeAsync(Sha("/a.exe"), paths.Downloads, "a.exe", default);

        Assert.True(file!.HashVerified);
        Assert.Equal("a.exe", Path.GetFileName(file.Path));
        Assert.Single(server.Asked);
        Assert.Contains(sink.ProgressEvents, progress => progress.Status == InstallStatus.Downloading);
    }

    [Fact]
    public async Task An_app_whose_turn_comes_first_is_left_to_its_installer()
    {
        using var temp = new TestDirectory();
        var server = new FileServer();
        var paths = Paths(temp);
        await using var run = Ahead(paths, server, parallel: 1).Start([Link("a"), Link("b")], false, default)!;
        await Until(() => server.Asked.Count == 1);

        Assert.Null(await run.TakeAsync(Link("b"), Context(paths), default));
        server.Gate.SetResult();
        await Until(() => Ready(paths) == 1);
        await Task.Delay(50);

        Assert.Equal(["/a.exe"], server.Asked);
    }

    [Fact]
    public async Task A_file_that_does_not_match_is_never_handed_over()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        await using var run = Ahead(paths, OpenServer()).Start([Link("a", sha: new string('0', 64))], false, default)!;
        await Until(() => Directory.GetFiles(paths.Downloads).Length == 0);

        Assert.Null(await run.TakeAsync(Link("a"), Context(paths), default));
    }

    [Fact]
    public async Task A_file_changed_while_it_waited_is_refused()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        await using var run = Ahead(paths, OpenServer()).Start([Link("a")], false, default)!;
        await Until(() => Ready(paths) == 1);
        var prepared = await run.TakeAsync(Link("a"), Context(paths), default);
        File.WriteAllText(prepared!.Path, "something else");

        Assert.Null(await prepared.TakeAsync(Sha("/a.exe"), paths.Downloads, "a.exe", default));
        Assert.Empty(Directory.GetFiles(paths.Downloads));
    }

    [Fact]
    public async Task Installed_apps_and_msix_packages_are_not_downloaded_ahead()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var server = OpenServer();
        await using var run = Ahead(paths, server, installed: ["here.already"], find: id => Manifest(id, id == "Is.Msix" ? "msix" : "exe"))
            .Start([Winget("Here.Already"), Winget("Is.Msix"), Winget("New.App")], false, default)!;
        await Until(() => Ready(paths) == 1);
        await Task.Delay(50);

        Assert.Equal(["/New.App.exe"], server.Asked);
    }

    [Fact]
    public async Task Waits_when_enough_is_waiting_and_goes_on_when_it_is_used()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var server = OpenServer();
        await using var run = Ahead(paths, server, parallel: 1, most: 1).Start([Link("a"), Link("b")], false, default)!;
        await Until(() => Ready(paths) == 1);
        await Task.Delay(80);
        Assert.Single(server.Asked);

        Assert.NotNull(await run.TakeAsync(Link("a"), Context(paths), default));
        await Until(() => server.Asked.Count == 2);
    }

    [Fact]
    public async Task Never_uses_up_the_drive()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var server = OpenServer();
        await using var run = Ahead(paths, server, free: 1000).Start([Link("a")], false, default)!;
        await Task.Delay(100);

        Assert.Empty(server.Asked);
        Assert.Null(await run.TakeAsync(Link("a"), Context(paths), default));
    }

    [Fact]
    public async Task Ending_the_run_removes_what_was_not_used_and_nothing_else()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var mine = Path.Combine(paths.Downloads, "notes.ahead.txt");
        File.WriteAllText(mine, "keep");
        var crashed = Path.Combine(paths.Downloads, new string('a', 64) + ".ahead.part");
        File.WriteAllText(crashed, "from a run that was cut off");
        var run = Ahead(paths, OpenServer()).Start([Link("a"), Link("b")], false, default)!;
        await Until(() => Ready(paths) == 2);
        run.Finished = true;
        await run.DisposeAsync();

        Assert.Equal([mine], Directory.GetFiles(paths.Downloads));
    }

    [Fact]
    public async Task Pausing_while_waiting_for_a_download_stops_at_once()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var server = new FileServer();
        using var pause = new CancellationTokenSource();
        await using var run = Ahead(paths, server).Start([Link("a")], false, pause.Token)!;
        await Until(() => server.Asked.Count == 1);
        var taking = run.TakeAsync(Link("a"), Context(paths), pause.Token);
        pause.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taking);
    }

    [Fact]
    public async Task Winget_finds_the_file_where_it_keeps_its_own_downloads()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        await using var run = Ahead(paths, OpenServer()).Start([Winget("New.App")], false, default)!;
        await Until(() => Ready(paths) == 1);
        var prepared = await run.TakeAsync(Winget("New.App"), Context(paths), default);
        await prepared!.GiveToWingetAsync(temp.PathOf("temp"));

        var expected = Path.Combine(temp.PathOf("temp"), "WinGet", "New.App.1.2", Sha("/New.App.exe"));
        Assert.Equal(Body("/New.App.exe"), File.ReadAllBytes(expected));
        prepared.Discard();
        Assert.False(Directory.Exists(Path.GetDirectoryName(expected)));
    }

    [Fact]
    public async Task When_winget_ignores_a_file_no_more_are_downloaded()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var server = OpenServer();
        await using var run = Ahead(paths, server, parallel: 1, most: 1).Start([Winget("A.A"), Winget("B.B")], false, default)!;
        await Until(() => Ready(paths) == 1);
        var ignored = (await run.TakeAsync(Winget("A.A"), Context(paths), default))!;
        ignored.Ignored();
        ignored.Ignored();
        var asked = server.Asked.Count;
        await Task.Delay(80);

        Assert.InRange(server.Asked.Count, asked, asked + 1); // one may have started in between
        Assert.True(asked <= 2);
    }

    [Fact]
    public async Task A_stalled_download_is_left_to_the_installer()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var server = new FileServer(); // accepts the request and never answers
        var ahead = new DownloadAhead(paths, new DownloadService(paths, TestFactory.Log, new HttpClient(server)),
            (id, _) => Task.FromResult<WingetManifest?>(Manifest(id)), TestFactory.Log) { GiveUpAfter = TimeSpan.FromMilliseconds(300), FreeSpace = _ => null };
        await using var run = ahead.Start([Link("a")], false, default)!;
        await Until(() => server.Asked.Count == 1);

        Assert.Null(await run.TakeAsync(Link("a"), Context(paths), default).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>Finishes a kept part, and never answers the clean download that follows its wrong SHA-256.</summary>
    private sealed class SilentAfterResume : HttpMessageHandler
    {
        private int _requests;
        public int Requests => _requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requests) > 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            var body = Body(request.RequestUri!.AbsolutePath);
            var from = (int)request.Headers.Range!.Ranges.First().From!.Value;
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body[from..]) };
            response.Content.Headers.ContentRange = new(from, body.Length - 1, body.Length);
            response.Headers.ETag = new("\"v1\"");
            return response;
        }
    }

    [Fact]
    public async Task A_stall_after_a_damaged_file_is_left_to_the_installer_too()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var part = Path.Combine(paths.Downloads, Sha("/a.exe") + ".ahead.part");
        File.WriteAllText(part, "bad!");
        PartialDownload.Save(part, new Uri("https://example.test/a.exe"), "\"v1\"");
        var server = new SilentAfterResume();
        var ahead = new DownloadAhead(paths, new DownloadService(paths, TestFactory.Log, new HttpClient(server)),
            (id, _) => Task.FromResult<WingetManifest?>(Manifest(id)), TestFactory.Log) { GiveUpAfter = TimeSpan.FromMilliseconds(300), FreeSpace = _ => null };
        await using var run = ahead.Start([Link("a")], false, default)!;
        await Until(() => server.Requests == 2);

        Assert.Null(await run.TakeAsync(Link("a"), Context(paths), default).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_lookup_still_running_is_not_waited_for()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var asked = new TaskCompletionSource();
        var never = new TaskCompletionSource<WingetManifest?>();
        var ahead = new DownloadAhead(paths, new DownloadService(paths, TestFactory.Log, new HttpClient(OpenServer())),
            async (_, token) => { asked.TrySetResult(); return await never.Task.WaitAsync(token); }, TestFactory.Log) { FreeSpace = _ => null };
        await using var run = ahead.Start([Winget("A.A")], false, default)!;
        await asked.Task;

        Assert.Null(await run.TakeAsync(Winget("A.A"), Context(paths), default).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task An_unreachable_catalog_is_not_asked_for_every_app()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var asked = 0;
        var ahead = Ahead(paths, OpenServer(), parallel: 1, find: _ => { asked++; throw new WingetCatalogException("offline"); });
        await using var run = ahead.Start(Enumerable.Range(0, 10).Select(i => Winget("App." + i)).ToList(), false, default)!;
        await Until(() => asked == 2);
        await Task.Delay(80);

        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task A_catalog_that_does_not_answer_in_time_is_not_asked_for_every_app()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var asked = 0;
        var ahead = Ahead(paths, OpenServer(), parallel: 1, find: _ => { asked++; throw new TaskCanceledException("timed out"); });
        await using var run = ahead.Start(Enumerable.Range(0, 10).Select(i => Winget("App." + i)).ToList(), false, default)!;
        await Until(() => asked == 2);
        await Task.Delay(80);

        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task A_pc_with_its_own_sources_downloads_nothing_ahead_from_the_public_list()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var server = OpenServer();
        var ahead = new DownloadAhead(paths, new DownloadService(paths, TestFactory.Log, new HttpClient(server)),
            (id, _) => Task.FromResult<WingetManifest?>(Manifest(id)), TestFactory.Log) { UsesPublicCatalog = _ => Task.FromResult(false), FreeSpace = _ => null };
        await using var run = ahead.Start([Winget("A.A"), Link("b")], false, default)!;
        await Until(() => Ready(paths) == 1);
        await Task.Delay(50);

        Assert.Equal(["/b.exe"], server.Asked);
    }

    [Fact]
    public async Task Downloads_that_only_fit_one_by_one_do_not_fill_the_drive_together()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var files = new[] { Link("a"), Link("b"), Link("c") };
        using var server = new StreamServer(400_000);
        var ahead = new DownloadAhead(paths, new DownloadService(paths, TestFactory.Log, new HttpClient(server)) { RetryDelay = _ => TimeSpan.Zero },
            (id, _) => Task.FromResult<WingetManifest?>(Manifest(id)), TestFactory.Log)
        { FreeSpace = _ => 1_000_000, KeepFreeBytes = 500_000 };
        await using var run = ahead.Start(files, false, default)!;

        // 1,000,000 free with 500,000 kept leaves room for one file of 400,000, not for three.
        await Until(() => server.Cut >= 2);
        await Task.Delay(100);
        Assert.Equal(2, server.Cut);
    }

    [Fact]
    public async Task A_dropped_app_frees_its_room_and_its_file()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var server = OpenServer();
        await using var run = Ahead(paths, server, parallel: 1, most: 1).Start([Link("a"), Link("b")], false, default)!;
        await Until(() => Ready(paths) == 1);
        await Task.Delay(50);
        run.Drop(Link("a"));
        await Until(() => server.Asked.Count == 2);
        await Until(() => File.Exists(Path.Combine(paths.Downloads, Sha("/b.exe") + ".ahead")));

        Assert.Equal(1, Ready(paths));
    }

    [Fact]
    public async Task Resuming_a_paused_run_uses_what_was_already_downloaded()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var first = Ahead(paths, OpenServer()).Start([Link("a")], false, default)!;
        await Until(() => Ready(paths) == 1);
        await first.DisposeAsync();
        Assert.Equal(1, Ready(paths));

        var server = OpenServer();
        await using var second = Ahead(paths, server).Start([Link("a"), Link("b")], false, default)!;
        await Until(() => Ready(paths) == 2);
        Assert.NotNull(await second.TakeAsync(Link("a"), Context(paths), default));
        Assert.Equal(["/b.exe"], server.Asked);
    }

    [Fact]
    public async Task Discarding_a_paused_session_removes_its_downloads()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var ahead = Ahead(paths, OpenServer());
        var run = ahead.Start([Link("a")], false, default)!;
        await Until(() => Ready(paths) == 1);
        await run.DisposeAsync();
        ahead.RemoveFiles(finished: true);

        Assert.Empty(Directory.GetFiles(paths.Downloads));
    }

    private const string Public = """{"Arg":"https://cdn.winget.microsoft.com/cache","Data":"x","Identifier":"x","Name":"winget","Type":"Microsoft.PreIndexed.Package"}""";
    private const string Store = """{"Arg":"https://storeedgefd.dsx.mp.microsoft.com/v9.0","Data":"","Identifier":"StoreEdgeFD","Name":"msstore","Type":"Microsoft.Rest"}""";
    private const string Company = """{"Arg":"https://apps.contoso.test/api","Data":"","Identifier":"c","Name":"contoso","Type":"Microsoft.Rest"}""";
    private const string Renamed = """{"Arg":"https://apps.contoso.test/cache","Data":"","Identifier":"c","Name":"winget","Type":"Microsoft.PreIndexed.Package"}""";

    [Theory]
    [InlineData(Public + "\r\n" + Store + "\r\n", true)]
    [InlineData(Public, true)]
    [InlineData(Public + "\n" + Company, false)]
    [InlineData(Renamed, false)]
    [InlineData(Store, false)]
    [InlineData("", false)]
    [InlineData("{broken", false)]
    public void Only_microsofts_own_sources_count_as_built_in(string export, bool expected) =>
        Assert.Equal(expected, WingetCli.AreBuiltInSources(export));

    /// <summary>Sends files slowly, and counts the ones the app stopped.</summary>
    private sealed class StreamServer(int length) : HttpMessageHandler
    {
        private int _cut;
        public int Cut => Volatile.Read(ref _cut);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(new SlowStream(this, length), 4096);
            content.Headers.ContentLength = length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private sealed class SlowStream(StreamServer server, int length) : MemoryStream(new byte[length])
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                try
                {
                    // The first bytes come after the app's first progress report is due.
                    await Task.Delay(Position == 0 ? 200 : 2000, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref server._cut);
                    throw;
                }

                return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 1000)], cancellationToken);
            }
        }
    }

    [Theory]
    [InlineData("A.B", "1.0", "A.B.1.0")]
    [InlineData("A.B", "1.0/2", "A.B.1.0_2")]
    [InlineData("..\\x", "1", ".._x.1")]
    [InlineData("A.B", "1.", "A.B.1_")]
    public void The_folder_name_stays_inside_wingets_folder(string id, string version, string expected) =>
        Assert.Equal(expected, PreparedDownload.FolderName(id, version));

    [Fact]
    public async Task The_engine_installs_one_at_a_time_from_files_downloaded_ahead()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var server = OpenServer();
        var installer = new TakingInstaller();
        var downloads = new DownloadService(paths, TestFactory.Log);
        var winget = new WingetCli(new ProcessRunner(), TestFactory.Log);
        var engine = new InstallEngine(paths, [installer], new InstallStateStore(paths.InstallStateFile, TestFactory.Log),
            new ProfileStore(paths, TestFactory.Log), new WingetBootstrapService(winget, downloads, new ProcessRunner(), paths, TestFactory.Log),
            TestFactory.Log, null, Ahead(paths, server));
        var profile = new AppProfile { Apps = [Link("a"), Link("b"), Link("c")] };

        var result = await engine.RunAsync(engine.CreateState(profile, null), new FakeInstallLogSink());

        Assert.All(result.Items, item => Assert.Equal(InstallStatus.Success, item.Status));
        Assert.Equal(1, installer.MostAtOnce);
        Assert.True(installer.Ready >= 2); // the first may be left to its installer
        Assert.Empty(Directory.GetFiles(paths.Downloads, "*.ahead*"));
    }

    [Fact]
    public void Discarding_leaves_the_files_of_another_running_install_alone()
    {
        using var temp = new TestDirectory();
        var paths = Paths(temp);
        var winget = new WingetCli(new ProcessRunner(), TestFactory.Log);
        var engine = new InstallEngine(paths, [], new InstallStateStore(paths.InstallStateFile, TestFactory.Log),
            new ProfileStore(paths, TestFactory.Log),
            new WingetBootstrapService(winget, new DownloadService(paths, TestFactory.Log), new ProcessRunner(), paths, TestFactory.Log),
            TestFactory.Log, null, Ahead(paths, OpenServer()));
        File.WriteAllText(Path.Combine(paths.Downloads, Sha("/a.exe") + ".ahead"), "waiting");
        var name = @"Local\CtrlZ.Test." + Guid.NewGuid().ToString("n");

        using (InstallLock.TryAcquire(name))
        {
            engine.DiscardDownloads(name);
            Assert.Equal(1, Ready(paths));
        }

        engine.DiscardDownloads(name);
        Assert.Equal(0, Ready(paths));
    }

    [Fact]
    public async Task A_winget_that_hangs_is_asked_for_its_sources_once_per_run()
    {
        using var temp = new TestDirectory();
        var asked = temp.PathOf("asked.txt");
        var script = temp.PathOf("winget.cmd");
        File.WriteAllText(script, $"@echo off\r\nif \"%2\"==\"update\" exit /b 0\r\necho x>>\"{asked}\"\r\nping -n 60 127.0.0.1 >nul\r\n");
        var winget = new WingetCli(new ProcessRunner(), TestFactory.Log) { Executable = script, SourcesTimeout = TimeSpan.FromSeconds(8) };

        Assert.False(await winget.HasOnlyBuiltInSourcesAsync());
        Assert.False(await winget.HasOnlyBuiltInSourcesAsync());
        Assert.Single(File.ReadAllLines(asked));

        await winget.RefreshCatalogAsync(); // the next run starts with this
        Assert.False(await winget.HasOnlyBuiltInSourcesAsync());
        Assert.Equal(2, File.ReadAllLines(asked).Length);
    }

    private sealed class TakingInstaller : ISourceInstaller
    {
        private int _now;
        public int MostAtOnce { get; private set; }
        public int Ready { get; private set; }
        public bool CanHandle(AppSource source) => source == AppSource.DirectUrl;

        public async Task<InstallResult> InstallAsync(AppEntry app, InstallContext context, CancellationToken cancellationToken)
        {
            MostAtOnce = Math.Max(MostAtOnce, ++_now);
            if (context.Prepared is { } prepared &&
                await prepared.TakeAsync(app.ExpectedSha256, context.Paths.Downloads, app.FileName!, cancellationToken) is not null)
            {
                Ready++;
            }

            await Task.Delay(200, cancellationToken);
            _now--;
            return InstallResult.Ok("ok");
        }
    }
}

public class EverydayFirstTests
{
    private static AppEntry App(string id, AppCategory category = AppCategory.Other, params string[] after) => new()
    {
        Id = id,
        Name = id,
        Source = AppSource.Winget,
        PackageId = id,
        Category = category,
        AfterAppIds = after.ToList()
    };

    private static string[] Order(bool everydayFirst, params AppEntry[] apps) =>
        new InstallOrderPlanner(everydayFirst: everydayFirst).Plan(new AppProfile { Apps = [.. apps] }).Ordered.Select(app => app.Id).ToArray();

    [Fact]
    public void Browsers_come_first_and_large_apps_last_and_equals_keep_their_order()
    {
        var apps = new[]
        {
            App("Microsoft.VisualStudio.2022.Community", AppCategory.Development), App("Valve.Steam", AppCategory.Gaming),
            App("B.Tool"), App("A.Tool"), App("Microsoft.VisualStudioCode", AppCategory.Development), App("Mozilla.Firefox", AppCategory.Browser)
        };

        Assert.Equal(
            ["Mozilla.Firefox", "B.Tool", "A.Tool", "Valve.Steam", "Microsoft.VisualStudioCode", "Microsoft.VisualStudio.2022.Community"],
            Order(true, apps));
        Assert.Equal(apps.Select(app => app.Id), Order(false, apps));
    }

    [Fact]
    public void Install_after_still_wins()
    {
        Assert.Equal(
            ["Docker.DockerDesktop", "My.Browser", "Z.Tool"],
            Order(true, App("Z.Tool"), App("My.Browser", AppCategory.Browser, "Docker.DockerDesktop"), App("Docker.DockerDesktop")));
    }
}
