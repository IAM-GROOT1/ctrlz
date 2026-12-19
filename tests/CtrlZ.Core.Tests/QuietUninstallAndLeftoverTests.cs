// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Models;
using CtrlZ.Core.Uninstall;
using Xunit;

namespace CtrlZ.Core.Tests;

public class QuietUninstallAndLeftoverTests
{
    private const string Guid = "{11111111-2222-3333-4444-555555555555}";
    private const string Inno = @"C:\Program Files\CPUID\CPU-Z\unins000.exe";

    [Fact]
    public void The_apps_own_quiet_command_comes_first()
    {
        var quiet = UninstallCommand.Quiet(null, "\"C:\\Program Files\\App\\uninstall.exe\" /S", false, "App", _ => true);
        Assert.Equal(new UninstallCommand(@"C:\Program Files\App\uninstall.exe", "/S", false), quiet);
    }

    [Theory]
    [InlineData("MsiExec.exe /X" + Guid, "/X" + Guid + " /passive /norestart")]
    [InlineData("MsiExec.exe /I" + Guid, "/X" + Guid + " /passive /norestart")]
    [InlineData("MsiExec.exe /X" + Guid + " /qn", "/X" + Guid + " /qn /norestart")]
    public void Windows_Installer_shows_only_a_progress_bar_and_never_restarts_by_itself(string text, string arguments)
    {
        var normal = UninstallCommand.Parse(text, false, _ => true);
        Assert.Equal(arguments, UninstallCommand.Quiet(normal, null, false, "App", _ => true)!.Arguments);
    }

    [Fact]
    public void Windows_Installer_with_a_quiet_command_of_its_own_still_never_restarts_by_itself()
    {
        var quiet = UninstallCommand.Quiet(null, "MsiExec.exe /X" + Guid + " /qn", false, "App", _ => true)!;
        Assert.Equal("/X" + Guid + " /qn /norestart", quiet.Arguments);
    }

    [Fact]
    public void Inno_Setup_uninstallers_get_their_documented_switches()
    {
        var normal = new UninstallCommand(Inno, "", false);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", UninstallCommand.Quiet(normal, null, false, @"x\CPUID CPU-Z_is1")!.Arguments);
    }

    [Theory]
    [InlineData(@"C:\Program Files\App\uninstall.exe", @"x\App_is1")]
    [InlineData(Inno, @"x\App")]
    public void Nothing_is_guessed_for_other_uninstallers(string program, string key) =>
        Assert.Null(UninstallCommand.Quiet(new UninstallCommand(program, "", false), null, false, key));

    private static readonly string[] Programs = [@"C:\Program Files", @"C:\Program Files (x86)", @"C:\Users\u\AppData\Local\Programs", @"C:\Users\u\AppData\Local"];
    private static readonly string[] Settings = [@"C:\Users\u\AppData\Roaming", @"C:\Users\u\AppData\Local"];

    private static LeftoverFinder Finder(params string[] existing) =>
        new(Programs, Settings, [@"C:\Users\u\AppData\Local\CTRL+Z"], path => existing.Contains(path, StringComparer.OrdinalIgnoreCase), _ => 42, holdsAnotherProgram: _ => false);

    private static ScannedApp App(string name, string? location, string? uninstall = null) =>
        new() { Name = name, InstallLocation = location, UninstallString = uninstall };

    [Fact]
    public void The_program_folder_is_offered_ticked_and_its_settings_unticked()
    {
        var finder = Finder(@"C:\Program Files\Notepad++", @"C:\Users\u\AppData\Roaming\Notepad++");
        var places = finder.Places(App("Notepad++ (64-bit x64)", @"C:\Program Files\Notepad++\"), null);
        var found = finder.Find(places, []);
        Assert.Equal([(@"C:\Program Files\Notepad++", false), (@"C:\Users\u\AppData\Roaming\Notepad++", true)], found.Select(item => (item.Path, item.IsSettings)));
        Assert.Equal([true, false], found.Select(item => item.TickedByDefault));
    }

    [Fact]
    public void A_folder_not_named_after_the_app_is_offered_but_never_ticked()
    {
        // A suite's vendor folder may hold a hidden part or a second tool that the scan does not list.
        var finder = Finder(@"C:\Program Files\Acme");
        var found = finder.Find(finder.Places(App("Acme Office Suite 2024", @"C:\Program Files\Acme"), null), []);
        var folder = Assert.Single(found);
        Assert.False(folder.TickedByDefault);
    }

    [Fact]
    public void A_folder_named_like_the_app_that_holds_another_program_is_not_ticked()
    {
        var finder = new LeftoverFinder(Programs, Settings, [], path => path.Equals(@"C:\Program Files\Razer", StringComparison.OrdinalIgnoreCase),
            _ => 42, holdsAnotherProgram: _ => true);
        var folder = Assert.Single(finder.Find(finder.Places(App("Razer", @"C:\Program Files\Razer"), null), []));
        Assert.True(folder.NamedAfterApp is false);
        Assert.False(folder.TickedByDefault);
    }

    [Fact]
    public void Another_programs_uninstaller_is_found_one_folder_down()
    {
        using var temp = new TestDirectory();
        temp.Write("Razer/Synapse/uninstall.exe", "x");
        temp.Write("Razer/Data/settings.json", "{}");
        temp.Write("Solo/Data/settings.json", "{}");
        var finder = new LeftoverFinder([temp.PathOf()], [], [], _ => true, _ => 1);
        Assert.False(Assert.Single(finder.Find(new LeftoverPlaces("Razer", [temp.PathOf("Razer")]), [])).TickedByDefault);
        Assert.True(Assert.Single(finder.Find(new LeftoverPlaces("Solo", [temp.PathOf("Solo")]), [])).TickedByDefault);
    }

    [Fact]
    public void A_vendor_layout_finds_the_settings_under_the_vendor()
    {
        var finder = Finder(@"C:\Program Files\CPUID\CPU-Z", @"C:\Users\u\AppData\Roaming\CPUID\CPU-Z");
        var found = finder.Find(finder.Places(App("CPU-Z", null), new UninstallCommand(Inno, "", false)), []);
        Assert.Equal([@"C:\Program Files\CPUID\CPU-Z", @"C:\Users\u\AppData\Roaming\CPUID\CPU-Z"], found.Select(item => item.Path));
    }

    [Theory]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files\Common Files\App")]
    [InlineData(@"C:\Program Files\WindowsApps\App")]
    [InlineData(@"C:\Program Files\Microsoft\Edge")]
    [InlineData(@"C:\Users\u\AppData\Local\Programs")]
    [InlineData(@"C:\Users\u\AppData\Local\Microsoft\App")]
    [InlineData(@"C:\Users\u\AppData\Local\Temp\App")]
    [InlineData(@"C:\Users\u\Documents\App")]
    [InlineData(@"D:\Games\App")]
    [InlineData(@"C:\Windows\App")]
    [InlineData(@"C:\")]
    [InlineData("App")]
    public void Shared_and_personal_folders_are_never_offered(string location)
    {
        var finder = Finder(location);
        Assert.Empty(finder.Find(finder.Places(App("App", location), null), []));
    }

    [Fact]
    public void A_folder_another_app_uses_is_never_offered()
    {
        var finder = Finder(@"C:\Program Files\Vendor", @"C:\Program Files\Vendor\Other");
        var places = finder.Places(App("Vendor Tool", @"C:\Program Files\Vendor"), null);
        var others = new List<(string, IReadOnlyList<string>)> { ("Other", finder.FoldersOf(App("Other", @"C:\Program Files\Vendor\Other"))) };
        Assert.Empty(finder.Find(places, others));
    }

    [Fact]
    public void Settings_whose_name_another_installed_app_shares_are_left_alone()
    {
        var finder = Finder(@"C:\Users\u\AppData\Roaming\Studio");
        var places = finder.Places(App("Studio", @"C:\Program Files\Studio"), null);
        var others = new List<(string, IReadOnlyList<string>)> { ("Studio Plugins", []) };
        Assert.Empty(finder.Find(places, others));
    }

    [Fact]
    public void CTRL_Zs_own_data_is_never_offered()
    {
        var finder = Finder(@"C:\Users\u\AppData\Local\CTRL+Z");
        Assert.Empty(finder.Find(finder.Places(App("CTRL+Z", @"C:\Users\u\AppData\Local\CTRL+Z"), null), []));
    }

    [Fact]
    public void A_folder_that_is_gone_or_a_link_is_not_offered()
    {
        var finder = Finder();
        Assert.Empty(finder.Find(finder.Places(App("App", @"C:\Program Files\App"), null), []));
    }

    [Fact]
    public void A_settings_folder_with_a_general_name_is_not_offered()
    {
        var finder = Finder(@"C:\Users\u\AppData\Roaming\Application");
        var found = finder.Find(finder.Places(App("Some Application", @"C:\Program Files\Vendor\Application"), null), []);
        Assert.DoesNotContain(found, item => item.IsSettings);
    }

    [Fact]
    public void Without_an_install_location_the_folder_of_the_apps_own_icon_is_used()
    {
        var finder = Finder(@"C:\Program Files\KeePassXC", @"C:\Program Files\Host");
        var app = App("KeePassXC", null);
        app.IconPath = @"C:\Program Files\KeePassXC\KeePassXC.exe";
        Assert.Equal([@"C:\Program Files\KeePassXC"], finder.Find(finder.Places(app, null), []).Select(item => item.Path));

        var addOn = App("Host Add-on Pack", null);
        addOn.IconPath = @"C:\Program Files\Host\host.exe";
        Assert.Empty(finder.Find(finder.Places(addOn, null), []));
    }
}
