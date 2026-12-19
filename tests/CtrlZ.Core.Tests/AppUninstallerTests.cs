// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Uninstall;
using Xunit;

namespace CtrlZ.Core.Tests;

public class AppUninstallerTests
{
    private const string Guid = "{11111111-2222-3333-4444-555555555555}";
    private const string Key = @"LocalMachine\Registry64\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App";

    private static readonly string System32 = Environment.SystemDirectory;

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\unins000.exe\" /LOG", "C:\\Program Files\\App\\unins000.exe", "/LOG")]
    [InlineData("C:\\Program Files\\App\\unins000.exe", "C:\\Program Files\\App\\unins000.exe", "")]
    [InlineData("C:\\Program Files\\App\\unins000.exe --uninstall x.exe", "C:\\Program Files\\App\\unins000.exe", "--uninstall x.exe")]
    [InlineData("C:\\Tools\\my.exe folder\\remove.exe /a", "C:\\Tools\\my.exe folder\\remove.exe", "/a")]
    public void The_program_is_found_with_and_without_quotes(string text, string program, string arguments)
    {
        var command = UninstallCommand.Parse(text, is32Bit: false, path => path == program);
        Assert.Equal(new UninstallCommand(program, arguments, false), command);
    }

    [Theory]
    [InlineData("MsiExec.exe /I" + Guid, "/X" + Guid)]
    [InlineData("MsiExec.exe /X" + Guid, "/X" + Guid)]
    [InlineData("msiexec /i " + Guid, "/X " + Guid)]
    public void Windows_Installer_entries_uninstall_instead_of_repair(string text, string arguments)
    {
        var command = UninstallCommand.Parse(text, is32Bit: true, _ => true)!;
        Assert.Equal(Path.Combine(System32, "msiexec.exe"), command.FileName, ignoreCase: true);
        Assert.Equal(arguments, command.Arguments);
        Assert.True(command.IsWindowsInstaller);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("\"C:\\Gone\\unins000.exe\"")]
    [InlineData("C:\\Program Files\\Gone\\unins000.exe /S")]
    [InlineData("..\\remove.exe")]
    [InlineData("\"C:\\Broken")]
    public void A_missing_or_unclear_program_is_never_started(string? text) =>
        Assert.Null(UninstallCommand.Parse(text, is32Bit: false));

    [Fact]
    public void Portable_apps_from_winget_use_the_real_winget()
    {
        var command = UninstallCommand.Parse("winget uninstall --product-code Rufus.Rufus", false, _ => true)!;
        Assert.EndsWith(@"\Microsoft\WindowsApps\winget.exe", command.FileName);
        Assert.True(Path.IsPathFullyQualified(command.FileName));
        Assert.Equal("uninstall --product-code Rufus.Rufus", command.Arguments);
    }

    [Fact]
    public void Windows_would_not_be_tricked_into_starting_C_Program_exe() =>
        Assert.Null(UninstallCommand.Parse(@"C:\Program Files\App\remove.exe", false, path => path == @"C:\Program.exe"));

    [Fact]
    public void Only_apps_that_can_be_removed_get_the_button()
    {
        Assert.True(AppUninstaller.IsOffered(App()));
        Assert.True(AppUninstaller.IsOffered(new ScannedApp { IsStoreApp = true, RegistryKey = "Family_abc" }));
        Assert.False(AppUninstaller.IsOffered(new ScannedApp { RegistryKey = Key }));
        Assert.False(AppUninstaller.IsOffered(new ScannedApp { PackageId = "Only.Winget" }));
        var locked = App();
        locked.NoRemove = true;
        Assert.False(AppUninstaller.IsOffered(locked));
        var self = App();
        self.RegistryKey = Key + @"\{0941C8F1-8BBA-4F3E-822A-7DDB6598644A}_is1";
        Assert.False(AppUninstaller.IsOffered(self));
    }

    [Fact]
    public async Task An_uninstaller_that_hands_over_to_a_copy_is_followed_until_the_app_is_gone()
    {
        var windows = new FakeWindows
        {
            // 100 starts 200 and ends; 200 removes the entry and ends.
            Ticks =
            [
                new([(100, 1)], Listed: true), new([(100, 1), (200, 100)], Listed: true), new([(200, 100)], Listed: true),
                .. Enumerable.Repeat(new Tick([(200, 100)], Listed: true), 20), new([(200, 100)], Listed: false), new([], Listed: false)
            ]
        };
        Assert.Equal(UninstallOutcome.Removed, (await RunAsync(windows)).Outcome);
    }

    [Fact]
    public async Task A_cancelled_uninstall_leaves_the_app_on_the_list()
    {
        var windows = new FakeWindows { Ticks = [new([(100, 1)], Listed: true), new([], Listed: true)] };
        Assert.Equal(UninstallOutcome.StillInstalled, (await RunAsync(windows)).Outcome);
    }

    [Fact]
    public async Task A_goodbye_page_that_stays_open_does_not_hold_things_up()
    {
        var windows = new FakeWindows { Ticks = [new([(100, 1)], Listed: false)] };
        Assert.Equal(UninstallOutcome.Removed, (await RunAsync(windows)).Outcome);
    }

    [Fact]
    public async Task An_entry_that_comes_back_is_not_called_removed()
    {
        // Windows Installer undoes everything when it fails near the end.
        var windows = new FakeWindows { Ticks = [new([(100, 1)], Listed: false), new([(100, 1)], Listed: true), new([], Listed: true)] };
        Assert.Equal(UninstallOutcome.StillInstalled, (await RunAsync(windows)).Outcome);
    }

    [Fact]
    public async Task A_restart_and_a_refused_prompt_are_reported()
    {
        var restart = new FakeWindows { Ticks = [new([], Listed: false)], ExitCode = 3010 };
        Assert.Equal(UninstallOutcome.RemovedNeedsRestart, (await RunAsync(restart)).Outcome);
        Assert.Equal(UninstallOutcome.PermissionRefused, (await RunAsync(new FakeWindows { Refused = true })).Outcome);
    }

    [Fact]
    public async Task Waiting_can_be_stopped()
    {
        using var stop = new CancellationTokenSource(50);
        var windows = new FakeWindows { Ticks = [new([(100, 1)], Listed: true)] };
        Assert.Equal(UninstallOutcome.StoppedWaiting, (await RunAsync(windows, stop.Token)).Outcome);
    }

    [Fact]
    public async Task Stopping_at_the_goodbye_page_still_counts_as_removed()
    {
        // Stops once the entry was seen gone, however slow the machine is; the patience is 20 checks.
        using var stop = new CancellationTokenSource();
        var windows = new FakeWindows { Ticks = [new([(100, 1)], Listed: false)], OnRead = count => { if (count == 3) stop.Cancel(); } };
        var uninstaller = new AppUninstaller(windows, NullAppLog.Instance, TimeSpan.FromMilliseconds(20));
        var plan = new UninstallPlan("App", false, new UninstallCommand(@"C:\App\remove.exe", "", false), null, Key);
        Assert.Equal(UninstallOutcome.Removed, (await uninstaller.RunAsync(plan, stop.Token)).Outcome);
    }

    [Fact]
    public async Task In_a_row_an_app_that_is_already_gone_counts_and_a_broken_one_does_not_throw()
    {
        var gone = new AppUninstaller(new FakeWindows { Ticks = [new([], Listed: false)] }, NullAppLog.Instance);
        Assert.True((await gone.RunNextAsync(App())).IsRemoved);

        // No ticks at all: reading the entry throws.
        var broken = new AppUninstaller(new FakeWindows(), NullAppLog.Instance);
        Assert.Equal(UninstallOutcome.Failed, (await broken.RunNextAsync(App())).Outcome);
    }

    [Fact]
    public async Task In_a_row_a_cancelled_app_is_reported_and_can_be_followed_by_the_next()
    {
        var windows = new FakeWindows { Ticks = [new([(100, 1)], Listed: true), new([(100, 1)], Listed: true), new([], Listed: true)] };
        var uninstaller = new AppUninstaller(windows, NullAppLog.Instance, TimeSpan.FromMilliseconds(1));
        Assert.Equal(UninstallOutcome.StillInstalled, (await uninstaller.RunNextAsync(App())).Outcome);
    }

    [Fact]
    public void An_app_removed_since_the_scan_is_noticed()
    {
        var plan = new AppUninstaller(new FakeWindows { Ticks = [new([], Listed: false)] }, NullAppLog.Instance).Prepare(App());
        Assert.True(plan.IsGone);
        Assert.False(plan.CanRun);
    }

    [Fact]
    public void The_list_of_running_processes_names_this_one()
    {
        var windows = new WindowsUninstallSystem(new CtrlZ.Core.Infrastructure.ProcessRunner());
        Assert.Contains(windows.Processes(), process => process.Id == Environment.ProcessId && process.ParentId > 0);
        Assert.Null(windows.ReadEntry(Key + "-that-does-not-exist"));
    }

    [Fact]
    public async Task A_program_that_was_already_running_is_not_waited_for()
    {
        // 200 was started long ago by a process whose number, 100, the uninstaller now has.
        var windows = new FakeWindows
        {
            Others = [(200, 100)],
            Ticks = [new Tick([(100, 1)], true), new Tick([], true)]
        };

        Assert.Equal(UninstallOutcome.StillInstalled, (await RunAsync(windows)).Outcome);
    }

    private static ScannedApp App() => new() { Name = "App", RegistryKey = Key, UninstallString = "MsiExec.exe /X" + Guid };

    private static Task<UninstallResult> RunAsync(FakeWindows windows, CancellationToken stop = default)
    {
        var plan = new UninstallPlan("App", false, new UninstallCommand(@"C:\App\remove.exe", "", false), null, Key);
        return new AppUninstaller(windows, NullAppLog.Instance, TimeSpan.FromMilliseconds(1)).RunAsync(plan, stop);
    }

    private sealed record Tick((int Id, int ParentId)[] Running, bool Listed);

    /// <summary>Plays one tick per look; the last one stays.</summary>
    private sealed class FakeWindows : IUninstallSystem, IUninstallProcess
    {
        private int _tick;

        public Tick[] Ticks { get; init; } = [];
        public bool Refused { get; init; }
        public Action<int>? OnRead { get; init; }
        public int Id => 100;
        public int? ExitCode { get; init; }

        /// <summary>What runs before the uninstaller is started, and all the time after.</summary>
        public (int Id, int ParentId)[] Others { get; init; } = [];

        private bool _started;

        public IUninstallProcess? Start(UninstallCommand command)
        {
            _started = true;
            return Refused ? null : this;
        }

        public IReadOnlyList<(int Id, int ParentId)> Processes() =>
            _started ? [.. Others, .. Ticks[Math.Min(_tick, Ticks.Length - 1)].Running] : Others;

        public UninstallEntry? ReadEntry(string registryKey)
        {
            var listed = Ticks[Math.Min(_tick++, Ticks.Length - 1)].Listed;
            OnRead?.Invoke(_tick);
            return listed ? new UninstallEntry("App", "MsiExec.exe /X" + Guid, false) : null;
        }

        public Task<(bool Removed, string Error)> RemoveStoreAppAsync(string packageFamily) => Task.FromResult((true, string.Empty));

        public void Dispose()
        {
        }
    }
}
