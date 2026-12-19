// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Diagnostics;
using System.Text.Json.Nodes;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;

namespace CtrlZ.Core.Tests;

/// <summary>
/// Uses the real Windows, winget and browsers, and writes into real browser profiles. Only for a
/// throw-away GitHub runner: .github/workflows/e2e-arm64.yml asks for it with CTRLZ_LIVE=1.
/// </summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("CTRLZ_LIVE") != "1" || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Skip = "Runs on a throw-away GitHub runner only.";
        }
    }
}

public class LiveMachineTests
{
    private static WingetCli Winget() => new(new ProcessRunner(), TestFactory.Log);

    [LiveFact]
    public async Task The_scan_lists_this_pcs_programs_and_Store_apps_and_finds_sources()
    {
        var runner = new ProcessRunner();
        var registry = new RegistryAppScanner(TestFactory.Log);
        var store = new StoreAppScanner(runner, TestFactory.Log);
        var programs = registry.Scan();
        Assert.NotEmpty(programs);
        Assert.All(programs, app => Assert.False(string.IsNullOrWhiteSpace(app.Name)));

        var storeApps = await store.ScanAsync();
        Assert.All(storeApps, app => Assert.True(app.IsStoreApp));

        var steps = new List<ScanProgress>();
        var result = await new AppScanner(Winget(), registry, store, TestFactory.Log).ScanAsync(new Direct<ScanProgress>(steps.Add));
        Assert.True(result.Apps.Count >= programs.Count / 2, $"{result.Apps.Count} apps from {programs.Count} programs");
        Assert.True(result.MatchedCount > 0, string.Join(" / ", result.Warnings));
        Assert.Contains(steps, step => step.IsComplete);
    }

    [LiveFact]
    public async Task Winget_answers_every_question_the_app_asks()
    {
        var winget = Winget();
        Assert.True(await winget.IsAvailableAsync());
        Assert.True(await winget.HasOnlyBuiltInSourcesAsync());
        Assert.Equal(0, (await winget.RefreshCatalogAsync()).ExitCode);
        Assert.NotEmpty(await winget.ListInstalledAsync());
        Assert.Contains(await winget.SearchAsync("7zip.7zip"), package => package.Id == "7zip.7zip");
        _ = await winget.ListUpgradesAsync();
    }

    [LiveFact]
    public Task Chrome_profile_survives_a_backup_and_restore() => ChromiumRoundTrip("chrome");

    [LiveFact]
    public Task Edge_profile_survives_a_backup_and_restore() => ChromiumRoundTrip("edge");

    private static async Task ChromiumRoundTrip(string id)
    {
        using var temp = new TestDirectory();
        var processes = new BrowserProcessService(TestFactory.Log);
        var found = await Find(id);
        await Open(processes, found, Headless(found, "--profile-directory=Default", "--dump-dom", "about:blank"));
        var browser = await Find(id);
        Assert.True(browser.CanBackup, "the browser made no profile");
        File.WriteAllText(Path.Combine(browser.UserDataPath!, "Default", "Bookmarks"), """
            {"roots":{"bookmark_bar":{"children":[{"id":"5","name":"CTRL+Z test","type":"url","url":"https://example.com/kept"}],"id":"1","name":"Bookmarks bar","type":"folder"},
            "other":{"children":[],"id":"2","name":"Other bookmarks","type":"folder"},"synced":{"children":[],"id":"3","name":"Mobile bookmarks","type":"folder"}},"version":1}
            """);

        var backup = await Backup(temp, processes, browser, browser.Profiles.Where(profile => profile.DirectoryName == "Default").ToList());
        var restored = Assert.Single((await Restore(temp, processes, browser, backup, "Default")).RestoredProfiles);
        Assert.NotEqual("Default", restored);

        // The browser itself has to accept the profile and keep its bookmark.
        await Open(processes, browser, Headless(browser, "--profile-directory=" + restored, "--dump-dom", "about:blank"));
        Assert.Contains("https://example.com/kept", File.ReadAllText(Path.Combine(browser.UserDataPath!, restored, "Bookmarks")));
        var state = JsonNode.Parse(File.ReadAllText(Path.Combine(browser.UserDataPath!, "Local State")));
        Assert.NotNull(state?["profile"]?["info_cache"]?[restored]);
    }

    [LiveFact]
    public async Task Firefox_profile_survives_a_backup_and_restore()
    {
        using var temp = new TestDirectory();
        var processes = new BrowserProcessService(TestFactory.Log);
        var installed = await Find("firefox");
        await Open(processes, installed, "-headless", "-CreateProfile", "ctrlz-test");
        await Open(processes, installed, "-headless", "-P", "ctrlz-test", "--screenshot", temp.PathOf("before.png"), "data:text/html,ok");
        var browser = await Find("firefox");
        var source = browser.Profiles.Single(profile => profile.DirectoryPath.EndsWith("ctrlz-test", StringComparison.OrdinalIgnoreCase));
        File.AppendAllText(Path.Combine(source.DirectoryPath, "prefs.js"), "\nuser_pref(\"ctrlz.test.kept\", true);\n");

        var backup = await Backup(temp, processes, browser, [source]);
        var restored = Assert.Single((await Restore(temp, processes, browser, backup, source.DirectoryName)).RestoredProfiles);

        var after = (await Find("firefox")).Profiles.Single(profile =>
            profile.DirectoryPath != source.DirectoryPath && File.Exists(Path.Combine(profile.DirectoryPath, "prefs.js")) &&
            File.ReadAllText(Path.Combine(profile.DirectoryPath, "prefs.js")).Contains("ctrlz.test.kept", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(after.DirectoryPath, "places.sqlite")), $"no history in {restored}");

        // Firefox itself has to open the profile, keep the setting and not set the history aside as damaged.
        await Open(processes, browser, "-headless", "-profile", after.DirectoryPath, "--screenshot", temp.PathOf("after.png"), "data:text/html,ok");
        Assert.True(File.Exists(temp.PathOf("after.png")), "Firefox did not open the restored profile");
        Assert.Contains("ctrlz.test.kept", File.ReadAllText(Path.Combine(after.DirectoryPath, "prefs.js")));
        Assert.Empty(Directory.GetFiles(after.DirectoryPath, "*.corrupt"));
    }

    [LiveFact]
    public async Task A_browser_that_is_open_is_not_backed_up()
    {
        using var temp = new TestDirectory();
        var processes = new BrowserProcessService(TestFactory.Log);
        var found = await Find("chrome");
        await Open(processes, found, Headless(found, "--dump-dom", "about:blank"));
        var browser = await Find("chrome");
        using var open = Process.Start(new ProcessStartInfo(browser.ExecutablePath!, Headless(browser, "about:blank")) { UseShellExecute = false })!;
        try
        {
            await Until(() => processes.IsRunning(browser), "the browser starts");
            await Assert.ThrowsAsync<BrowserRunningException>(() => Backup(temp, processes, browser, browser.Profiles));
        }
        finally
        {
            open.Kill(entireProcessTree: true);
            await Until(() => !processes.IsRunning(browser), "the browser closes");
        }
    }

    /// <summary>Names the user's own folder: without a window, Chrome otherwise uses a temporary one.</summary>
    private static string[] Headless(DetectedBrowser browser, params string[] more) =>
        ["--headless=new", "--disable-gpu", "--no-first-run",
         "--user-data-dir=" + (browser.UserDataPath ?? ChromiumBrowserCatalog.ExpandPaths(browser.Definition.UserDataCandidates).First()), .. more];

    private static async Task<DetectedBrowser> Find(string id) =>
        (await new BrowserDetector(TestFactory.Log).DetectAsync()).Single(browser => browser.Id == id);

    private static Task<BrowserBackupResult> Backup(TestDirectory temp, BrowserProcessService processes, DetectedBrowser browser, IReadOnlyList<BrowserProfile> profiles)
    {
        var paths = new AppPaths(temp.PathOf("data"));
        paths.EnsureCreated();
        return new BrowserBackupService(paths, TestFactory.Log, processes)
            .BackupAsync(new BrowserBackupRequest(browser, profiles, temp.PathOf("backups"), Password: "correct horse"));
    }

    private static Task<BrowserRestoreResult> Restore(TestDirectory temp, BrowserProcessService processes, DetectedBrowser browser, BrowserBackupResult backup, string profile) =>
        new BrowserRestoreService(new AppPaths(temp.PathOf("data")), TestFactory.Log, processes, new BrowserArchiveReader())
            .RestoreAsync(new BrowserRestoreRequest(backup.ArchivePath, "correct horse", browser, [profile], RestoreAsNewProfiles: true));

    /// <summary>Runs the browser without a window until it has closed again, with its helpers.</summary>
    private static async Task Open(BrowserProcessService processes, DetectedBrowser browser, params string[] arguments)
    {
        // Edge keeps itself running in the background on a new PC; this runner's copy may be closed.
        await Close(processes, browser);
        using var process = Process.Start(new ProcessStartInfo(browser.ExecutablePath!, arguments) { UseShellExecute = false })!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"{browser.DisplayName} did not close: {string.Join(' ', arguments)}");
        }

        await Close(processes, browser);
    }

    private static async Task Close(BrowserProcessService processes, DetectedBrowser browser)
    {
        for (var i = 0; i < 20 && processes.IsRunning(browser); i++)
        {
            await Task.Delay(250);
        }

        if (processes.IsRunning(browser))
        {
            await processes.CloseAsync(browser, force: true);
        }

        await Until(() => !processes.IsRunning(browser), "the browser closes");
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 80 && !condition(); i++)
        {
            await Task.Delay(250);
        }

        Assert.True(condition(), what);
    }

    private sealed class Direct<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
