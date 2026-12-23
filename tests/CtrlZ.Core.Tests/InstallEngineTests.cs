// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Install;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Tests;

public class InstallEngineTests
{
    private static (InstallEngine Engine, InstallStateStore StateStore, AppPaths Paths) CreateEngine(TestDirectory temp, ISourceInstaller installer)
    {
        var paths = new AppPaths(temp.PathOf("data"));
        paths.EnsureCreated();
        var stateStore = new InstallStateStore(paths.InstallStateFile, TestFactory.Log);
        var profiles = new ProfileStore(paths, TestFactory.Log);
        var download = new DownloadService(paths, TestFactory.Log);
        var winget = new WingetCli(new ProcessRunner(), TestFactory.Log);
        var bootstrap = new WingetBootstrapService(winget, download, new ProcessRunner(), paths, TestFactory.Log);
        var engine = new InstallEngine(paths, [installer], stateStore, profiles, bootstrap, TestFactory.Log);
        return (engine, stateStore, paths);
    }

    [Fact]
    public async Task Successful_install_marks_item_complete()
    {
        using var temp = new TestDirectory();
        var installer = new FakeInstaller(AppSource.LocalFile);
        var (engine, stateStore, _) = CreateEngine(temp, installer);
        var profile = new AppProfile { Name = "Fresh PC" };
        profile.Apps.Add(new AppEntry { Name = "App One", Source = AppSource.LocalFile, LocalPath = "missing.exe" });

        var state = engine.CreateState(profile, null);
        var result = await engine.RunAsync(state, new FakeInstallLogSink());

        Assert.Equal(InstallStatus.Success, result.Items[0].Status);
        Assert.True(result.IsFinished);
        Assert.Equal(1, result.CompletedCount);
        Assert.NotNull(stateStore.Load());
    }

    [Fact]
    public async Task One_failure_does_not_stop_later_apps()
    {
        using var temp = new TestDirectory();
        var installer = new FakeInstaller(AppSource.LocalFile, app => app.Name == "Broken" ? 99 : 0);
        var (engine, _, _) = CreateEngine(temp, installer);
        var profile = new AppProfile { Name = "Mixed" };
        profile.Apps.Add(new AppEntry { Name = "Broken", Source = AppSource.LocalFile, LocalPath = "missing.exe" });
        profile.Apps.Add(new AppEntry { Name = "Works", Source = AppSource.LocalFile, LocalPath = "missing.exe" });

        var result = await engine.RunAsync(engine.CreateState(profile, null), new FakeInstallLogSink());

        Assert.Equal(InstallStatus.Failed, result.Items[0].Status);
        Assert.Equal(InstallStatus.Success, result.Items[1].Status);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(1, result.CompletedCount);
    }

    [Fact]
    public async Task Retry_failed_runs_only_unsuccessful_items()
    {
        using var temp = new TestDirectory();
        var installer = new FakeInstaller(AppSource.LocalFile, app => app.Name == "Flaky" ? 1 : 0);
        var (engine, _, _) = CreateEngine(temp, installer);
        var profile = new AppProfile { Name = "Retry" };
        profile.Apps.Add(new AppEntry { Name = "Flaky", Source = AppSource.LocalFile, LocalPath = "missing.exe" });
        profile.Apps.Add(new AppEntry { Name = "Stable", Source = AppSource.LocalFile, LocalPath = "missing.exe" });

        var state = engine.CreateState(profile, null);
        await engine.RunAsync(state, new FakeInstallLogSink());
        Assert.Equal(InstallStatus.Failed, state.Items[0].Status);
        Assert.Equal(InstallStatus.Success, state.Items[1].Status);

        await engine.RunAsync(state, new FakeInstallLogSink(), retryFailed: true);
        Assert.Equal(InstallStatus.Success, state.Items[0].Status);
        Assert.Equal(2, installer.Installed.Count);
    }

    /// <summary>One app whose command fails until <c>ready.txt</c> exists, and one app that fails to install once.</summary>
    private static async Task<(InstallEngine Engine, InstallState State, FakeInstaller Installer, string Ready)> RunWithFailedCommand(TestDirectory temp)
    {
        var ready = temp.PathOf("ready.txt");
        var installer = new FakeInstaller(AppSource.LocalFile, app => app.Name == "Flaky" ? 1 : 0);
        var (engine, _, paths) = CreateEngine(temp, installer);
        var profile = new AppProfile { Name = "Commands" };
        profile.Apps.Add(new AppEntry
        {
            Name = "Tool",
            Source = AppSource.LocalFile,
            LocalPath = "missing.exe",
            PostInstall = new PostInstallCommand { Id = "c1", Executable = "cmd.exe", Arguments = ["/c", "type", ready], Enabled = true, TimeoutSeconds = 30 }
        });
        profile.Apps.Add(new AppEntry { Name = "Flaky", Source = AppSource.LocalFile, LocalPath = "missing.exe" });
        ProfileOriginRecorder.RecordCreated(new ProfileOriginStore(Path.Combine(paths.State, "profile-origins.json"), TestFactory.Log), profile);

        var state = await engine.RunAsync(engine.CreateState(profile, null), new FakeInstallLogSink());
        Assert.Equal(InstallStatus.PostInstallFailed, state.Items[0].Status);
        Assert.Equal(["Tool"], installer.Installed);
        return (engine, state, installer, ready);
    }

    [Fact]
    public async Task Retry_runs_only_the_failed_command_and_does_not_install_the_app_again()
    {
        using var temp = new TestDirectory();
        var (engine, state, installer, ready) = await RunWithFailedCommand(temp);

        await engine.RunAsync(state, new FakeInstallLogSink(), retryFailed: true);
        Assert.Equal(InstallStatus.PostInstallFailed, state.Items[0].Status);
        Assert.NotNull(state.Items[0].Error);
        Assert.Equal(1, state.AttentionCount);

        File.WriteAllText(ready, "now it works");
        await engine.RunAsync(state, new FakeInstallLogSink(), retryFailed: true);
        Assert.Equal(InstallStatus.Success, state.Items[0].Status);
        Assert.Null(state.Items[0].Error);
        Assert.Equal(0, state.AttentionCount);
        Assert.Null(state.LastError);
        Assert.Equal(["Tool", "Flaky"], installer.Installed);
    }

    [Fact]
    public async Task Resuming_leaves_a_failed_command_alone()
    {
        using var temp = new TestDirectory();
        var (engine, state, installer, ready) = await RunWithFailedCommand(temp);
        File.WriteAllText(ready, "now it works");

        await engine.RunAsync(state, new FakeInstallLogSink());

        Assert.Equal(InstallStatus.PostInstallFailed, state.Items[0].Status);
        Assert.Equal(["Tool"], installer.Installed);
    }

    [Fact]
    public async Task Retry_still_asks_whether_the_command_may_run()
    {
        using var temp = new TestDirectory();
        var (engine, state, installer, ready) = await RunWithFailedCommand(temp);
        File.WriteAllText(ready, "now it works");
        // Without a known origin the gate refuses every command.
        foreach (var file in Directory.GetFiles(temp.PathOf("data"), "profile-origins.json", SearchOption.AllDirectories))
        {
            File.Delete(file);
        }

        var sink = new FakeInstallLogSink();
        await engine.RunAsync(state, sink, retryFailed: true);

        Assert.DoesNotContain(sink.Lines, line => line.Contains("post-install command ok", StringComparison.Ordinal));
        Assert.Equal(InstallStatus.PostInstallFailed, state.Items[0].Status);
        Assert.Contains("not run", state.Items[0].Error);
        Assert.Equal(["Tool", "Flaky"], installer.Installed);
    }

    private static AppEntry WithCommand(string name, params string[] arguments) => new()
    {
        Name = name,
        Source = AppSource.LocalFile,
        LocalPath = "missing.exe",
        PostInstall = new PostInstallCommand { Id = "c-" + name, Executable = "cmd.exe", Arguments = ["/c", .. arguments], Enabled = true, TimeoutSeconds = 60 }
    };

    private static void MakeLocal(AppPaths paths, AppProfile profile) =>
        ProfileOriginRecorder.RecordCreated(new ProfileOriginStore(Path.Combine(paths.State, "profile-origins.json"), TestFactory.Log), profile);

    [Fact]
    public async Task Pausing_a_retry_stops_its_command_and_does_not_start_the_others()
    {
        using var temp = new TestDirectory();
        var installer = new FakeInstaller(AppSource.LocalFile);
        var (engine, store, paths) = CreateEngine(temp, installer);
        var started = temp.PathOf("second-ran.txt");
        // The first waits about 30 seconds unless it is stopped; the second leaves a file behind.
        var profile = new AppProfile { Name = "Pause", Apps = [WithCommand("First", "ping", "-n", "30", "127.0.0.1"), WithCommand("Second", "mkdir", started)] };
        MakeLocal(paths, profile);
        var state = engine.CreateState(profile, null);
        foreach (var item in state.Items)
        {
            item.Status = InstallStatus.PostInstallFailed;
        }

        using var pause = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(state, new FakeInstallLogSink(), retryFailed: true, pause.Token));

        Assert.False(Directory.Exists(started));
        Assert.All(store.Load()!.Items, item => Assert.Equal(InstallStatus.PostInstallFailed, item.Status));
        Assert.Contains("you paused", store.Load()!.Items[0].Error);
        Assert.Empty(installer.Installed);

        state.Items.RemoveAt(0);
        profile.Apps.RemoveAt(0);
        state.ProfileSnapshot!.Apps.RemoveAt(0);
        MakeLocal(paths, state.ProfileSnapshot);
        await engine.RunAsync(state, new FakeInstallLogSink(), retryFailed: true);
        Assert.True(Directory.Exists(started));
    }

    [Fact]
    public async Task Pausing_while_an_app_installs_keeps_its_command_for_later()
    {
        using var temp = new TestDirectory();
        using var pause = new CancellationTokenSource();
        // An installer that is already running finishes; the pause takes effect after it.
        var installer = new FakeInstaller(AppSource.LocalFile, _ =>
        {
            pause.Cancel();
            return 0;
        });
        var (engine, store, paths) = CreateEngine(temp, installer);
        var ran = temp.PathOf("ran.txt");
        var profile = new AppProfile { Name = "Pause", Apps = [WithCommand("Tool", "mkdir", ran)] };
        MakeLocal(paths, profile);

        var state = engine.CreateState(profile, null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(state, new FakeInstallLogSink(), cancellationToken: pause.Token));
        Assert.False(Directory.Exists(ran));
        Assert.Equal(InstallStatus.PostInstallFailed, store.Load()!.Items[0].Status);

        await engine.RunAsync(store.Load()!, new FakeInstallLogSink(), retryFailed: true);
        Assert.True(Directory.Exists(ran));
        Assert.Equal(InstallStatus.Success, store.Load()!.Items[0].Status);
        Assert.Equal(["Tool"], installer.Installed);
    }

    [Fact]
    public async Task Pausing_does_not_flag_a_command_that_was_not_allowed_anyway()
    {
        using var temp = new TestDirectory();
        using var pause = new CancellationTokenSource();
        var installer = new FakeInstaller(AppSource.LocalFile, _ =>
        {
            pause.Cancel();
            return 0;
        });
        var (engine, _, _) = CreateEngine(temp, installer);
        var ran = temp.PathOf("ran.txt");
        // No origin is recorded, so the gate refuses the command.
        var state = engine.CreateState(new AppProfile { Name = "Pause", Apps = [WithCommand("Tool", "mkdir", ran)] }, null);

        await engine.RunAsync(state, new FakeInstallLogSink(), cancellationToken: pause.Token);

        Assert.Equal(InstallStatus.Success, state.Items[0].Status);
        Assert.False(Directory.Exists(ran));
    }

    private sealed class RebootInstaller : ISourceInstaller
    {
        public int Installs { get; private set; }
        public bool CanHandle(AppSource source) => true;

        public Task<InstallResult> InstallAsync(AppEntry app, InstallContext context, CancellationToken cancellationToken)
        {
            Installs++;
            return Task.FromResult(InstallResult.Reboot("restart"));
        }
    }

    [Fact]
    public async Task A_failed_command_does_not_hide_that_a_restart_is_needed()
    {
        using var temp = new TestDirectory();
        var installer = new RebootInstaller();
        var (engine, _, paths) = CreateEngine(temp, installer);
        var profile = new AppProfile { Name = "Restart", Apps = [WithCommand("Tool", "exit", "3")] };
        MakeLocal(paths, profile);

        var state = await engine.RunAsync(engine.CreateState(profile, null), new FakeInstallLogSink());
        await engine.RunAsync(state, new FakeInstallLogSink(), retryFailed: true);

        Assert.True(state.RebootRequested);
        Assert.Equal(1, state.AttentionCount);
        Assert.False(state.HasUnfinishedWork);
        Assert.Equal(1, installer.Installs);
    }

    [Fact]
    public void State_roundtrips_profile_snapshot()
    {
        using var temp = new TestDirectory();
        var installer = new FakeInstaller(AppSource.LocalFile);
        var (engine, stateStore, _) = CreateEngine(temp, installer);
        var profile = new AppProfile { Name = "Snapshot" };
        profile.Apps.Add(new AppEntry { Name = "One", Source = AppSource.LocalFile, LocalPath = "one.exe" });
        var state = engine.CreateState(profile, null);

        var loaded = stateStore.Load();
        Assert.NotNull(loaded);
        Assert.Equal("Snapshot", loaded!.ProfileName);
        Assert.Equal("One", loaded.ProfileSnapshot!.Apps[0].Name);
    }
}
