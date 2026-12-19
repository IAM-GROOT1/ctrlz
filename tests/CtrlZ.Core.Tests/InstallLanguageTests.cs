// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Globalization;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using Xunit;

namespace CtrlZ.Core.Tests;

public class InstallLanguageTests
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    [Theory]
    [InlineData(null, null, "de-DE")]
    [InlineData("", " ", "de-DE")]
    [InlineData(null, "en-US", "en-US")]
    [InlineData("fr-FR", "en-US", "fr-FR")]
    [InlineData("not a language", "es-ES", "es-ES")]
    public void The_apps_choice_beats_Settings_which_beats_Windows(string? app, string? settings, string expected) =>
        Assert.Equal(expected, InstallLanguage.For(app, settings, German).Name);

    [Theory]
    [InlineData("Mozilla.Firefox", "de-DE", "Mozilla.Firefox.de")]
    [InlineData("Mozilla.Firefox", "es-ES", "Mozilla.Firefox.es-ES")]
    [InlineData("Mozilla.Firefox", "pt-BR", "Mozilla.Firefox.pt-BR")]
    [InlineData("Mozilla.Firefox", "sv-SE", "Mozilla.Firefox.sv-SE")]
    [InlineData("Mozilla.Firefox", "ar-EG", "Mozilla.Firefox.ar")]
    [InlineData("Mozilla.Firefox", "es-US", "Mozilla.Firefox.es-AR")]
    [InlineData("mozilla.thunderbird", "ru-RU", "Mozilla.Thunderbird.ru")]
    [InlineData("Mozilla.Firefox", "zh-HK", "Mozilla.Firefox.zh-TW")]
    [InlineData("Mozilla.Firefox", "en-AU", "Mozilla.Firefox.en-GB")]
    [InlineData("Mozilla.Firefox", "en-GB", "Mozilla.Firefox.en-GB")]
    public void Apps_with_a_package_per_language_get_the_right_one(string id, string culture, string expected) =>
        Assert.Equal(expected, InstallLanguage.LanguagePackage(id, CultureInfo.GetCultureInfo(culture), _ => false));

    [Theory]
    [InlineData("Mozilla.Firefox", "en-US")]
    [InlineData("Mozilla.Firefox", "sw-KE")]
    [InlineData("Notepad++.Notepad++", "de-DE")]
    [InlineData(null, "de-DE")]
    public void Other_apps_and_languages_keep_their_package(string? id, string culture) =>
        Assert.Null(InstallLanguage.LanguagePackage(id, CultureInfo.GetCultureInfo(culture), _ => false));

    [Fact]
    public void An_installed_copy_keeps_its_language()
    {
        var asked = new List<string>();
        Assert.Null(InstallLanguage.LanguagePackage("Mozilla.Firefox", German, name => { asked.Add(name); return true; }));
        Assert.Equal(["Mozilla Firefox"], asked);
    }

    [Fact]
    public void Every_offered_language_is_a_real_one()
    {
        foreach (var code in InstallLanguage.Offered)
        {
            Assert.Equal(code, CultureInfo.GetCultureInfo(code).Name, ignoreCase: true);
        }
    }

    [Theory]
    [InlineData(unchecked((int)0x8A150010), "", true)]
    [InlineData(1, "No applicable installer found; see logs for more details.", true)]
    [InlineData(0, "No applicable installer", false)]
    [InlineData(1, "Installer failed", false)]
    public void winget_saying_no_installer_fits_is_recognised(int exitCode, string output, bool expected) =>
        Assert.Equal(expected, WingetSourceInstaller.IsNoInstallerForLanguage(new ProcessResult(exitCode, output, string.Empty, false)));

    [Theory]
    [InlineData(unchecked((int)0x8A150014), "", true)]
    [InlineData(1, "No package found matching input criteria.", true)]
    [InlineData(1, "Installer failed", false)]
    public void winget_saying_the_package_is_missing_is_recognised(int exitCode, string output, bool expected) =>
        Assert.Equal(expected, WingetSourceInstaller.IsNotFound(new ProcessResult(exitCode, output, string.Empty, false)));

    [Theory]
    [InlineData("Mozilla Firefox (x64 de)", true)]
    [InlineData("Mozilla Firefox", true)]
    [InlineData("Mozilla Firefox 115.0 (x64 en-US)", true)]
    [InlineData("Mozilla Firefox ESR (x64 en-US)", false)]
    [InlineData("Mozilla Firefox Developer Edition", false)]
    [InlineData("Mozilla Firefox Nightly (x64 en-US)", false)]
    public void Only_the_same_program_counts_as_installed(string shown, bool same)
    {
        Assert.Equal(same, InstallLanguage.IsSameProgram(shown, "Mozilla Firefox"));
    }
}
