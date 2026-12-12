// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Net.Http;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Tests;

/// <summary>An install must not wait long for winget when the apps also install without it.</summary>
public class WingetBootstrapGiveUpTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A server that accepts the request and never answers.</summary>
    private sealed class SilentServer : HttpMessageHandler
    {
        public int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private static WingetBootstrapService Service(TestDirectory temp, SilentServer server)
    {
        var paths = new AppPaths(temp.PathOf("data"));
        paths.EnsureCreated();
        var runner = new ProcessRunner();
        return new WingetBootstrapService(
            new WingetCli(runner, TestFactory.Log),
            new DownloadService(paths, TestFactory.Log, new HttpClient(server)),
            runner, paths, TestFactory.Log)
        {
            DownloadLimit = TimeSpan.FromMilliseconds(200)
        };
    }

    [Fact]
    public async Task A_slow_download_is_given_up_and_not_repeated_by_the_next_install()
    {
        using var temp = new TestDirectory();
        var server = new SilentServer();
        var service = Service(temp, server);

        await Assert.ThrowsAsync<WingetBootstrapException>(() => service.SetUpAsync(_ => { }, giveUpSoon: true, CancellationToken.None));
        var requests = server.Requests;
        await Assert.ThrowsAsync<WingetBootstrapException>(() => service.SetUpAsync(_ => { }, giveUpSoon: true, CancellationToken.None));

        Assert.True(requests > 0);
        Assert.Equal(requests, server.Requests);
    }

    [Fact]
    public async Task Asking_for_winget_tries_again_and_has_no_time_limit()
    {
        using var temp = new TestDirectory();
        var server = new SilentServer();
        var service = Service(temp, server);
        await Assert.ThrowsAsync<WingetBootstrapException>(() => service.SetUpAsync(_ => { }, giveUpSoon: true, CancellationToken.None));
        var requests = server.Requests;

        using var stop = new CancellationTokenSource();
        var attempt = service.SetUpAsync(_ => { }, giveUpSoon: false, stop.Token);
        await Task.Delay(600);

        Assert.False(attempt.IsCompleted);
        Assert.True(server.Requests > requests);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
    }

    [Fact]
    public async Task Pressing_cancel_is_not_remembered_as_a_failure()
    {
        using var temp = new TestDirectory();
        var service = Service(temp, new SilentServer());
        using var stop = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SetUpAsync(_ => { }, giveUpSoon: true, stop.Token));

        Assert.Null(new AppInstallerAttempts(temp.PathOf("data", "state")).NextAttempt(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_failure_pauses_attempts_for_three_days()
    {
        using var temp = new TestDirectory();
        var attempts = new AppInstallerAttempts(temp.Root);
        Assert.Null(attempts.NextAttempt(Now));

        attempts.RecordFailure(Now);

        Assert.Equal(Now.AddDays(3), attempts.NextAttempt(Now.AddDays(1)));
        Assert.Null(attempts.NextAttempt(Now.AddDays(3)));
        Assert.Null(attempts.NextAttempt(Now.AddDays(-1)));
        attempts.Clear();
        Assert.Null(attempts.NextAttempt(Now.AddDays(1)));
    }

    [Fact]
    public void A_damaged_record_only_means_another_attempt()
    {
        using var temp = new TestDirectory();
        temp.Write(AppInstallerAttempts.FileName, "garbage\0");

        Assert.Null(new AppInstallerAttempts(temp.Root).NextAttempt(Now));
    }
}
