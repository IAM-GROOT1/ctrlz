// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Install;
using CtrlZ.Core.Models;
using CtrlZ.Core.WingetData;
using Microsoft.Data.Sqlite;

namespace CtrlZ.Core.Tests;

public class WingetCatalogTests
{
    private const string Manifest = """
        PackageIdentifier: Example.App
        PackageVersion: 2.0.0
        PackageUrl: https://example.org/app
        InstallerType: inno
        InstallerSwitches:
          Custom: /MERGETASKS=!runcode
        Installers:
        - Architecture: x86
          InstallerUrl: https://example.org/app-2.0.0-x86.exe
          InstallerSha256: 1111111111111111111111111111111111111111111111111111111111111111
        - Architecture: x64
          InstallerUrl: https://example.org/app-2.0.0-x64.exe
          InstallerSha256: 2222222222222222222222222222222222222222222222222222222222222222
          InstallerSwitches:
            Silent: /VERYSILENT
        - Architecture: arm64
          InstallerUrl: https://example.org/app-2.0.0-arm64.exe
          InstallerSha256: 3333333333333333333333333333333333333333333333333333333333333333
        ManifestType: merged
        ManifestVersion: 1.10.0
        """;

    [Fact]
    public void A_manifest_gives_each_installer_the_top_level_defaults()
    {
        var manifest = WingetManifest.Parse(Manifest);

        Assert.Equal("Example.App", manifest.PackageId);
        Assert.Equal("2.0.0", manifest.Version);
        Assert.Equal("https://example.org/app", manifest.Homepage);
        Assert.Equal(3, manifest.Installers.Count);
        Assert.All(manifest.Installers, i => Assert.Equal("inno", i.Type));
        Assert.All(manifest.Installers, i => Assert.Equal("/MERGETASKS=!runcode", i.CustomSwitch));
        Assert.Equal("/VERYSILENT", manifest.Installers[1].SilentSwitch);
        Assert.Null(manifest.Installers[0].SilentSwitch);
    }

    [Theory]
    [InlineData(Architecture.X64, "x64")]
    [InlineData(Architecture.Arm64, "arm64")]
    [InlineData(Architecture.X86, "x86")]
    public void The_installer_for_this_PC_is_chosen(Architecture os, string expected)
    {
        Assert.Equal(expected, WingetManifest.Parse(Manifest).Choose(os, CultureInfo.InvariantCulture)?.Architecture);
    }

    [Fact]
    public void An_arm64_PC_uses_an_x64_installer_when_there_is_no_arm64_one()
    {
        var manifest = WingetManifest.Parse(Manifest.Replace("- Architecture: arm64", "- Architecture: arm"));

        Assert.Equal("x64", manifest.Choose(Architecture.Arm64, CultureInfo.InvariantCulture)?.Architecture);
    }

    [Theory]
    [InlineData("de-DE", "de")]
    [InlineData("fr-FR", "en-US")]
    [InlineData("en-GB", "en-US")]
    public void The_installer_in_the_users_language_is_preferred(string culture, string expected)
    {
        var manifest = WingetManifest.Parse("""
            PackageIdentifier: Mozilla.Firefox
            PackageVersion: "162.0"
            InstallerType: nullsoft
            Installers:
            - Architecture: x64
              InstallerLocale: en-US
              InstallerUrl: https://example.org/en.exe
              InstallerSha256: 1111111111111111111111111111111111111111111111111111111111111111
            - Architecture: x64
              InstallerLocale: de
              InstallerUrl: https://example.org/de.exe
              InstallerSha256: 2222222222222222222222222222222222222222222222222222222222222222
            """);

        Assert.Equal(expected, manifest.Choose(Architecture.X64, new CultureInfo(culture))?.Locale);
    }

    [Fact]
    public void Store_only_plain_http_and_unpacked_zip_installers_are_not_used()
    {
        var manifest = WingetManifest.Parse("""
            PackageIdentifier: Example.Odd
            PackageVersion: 1.0
            Installers:
            - Architecture: x64
              InstallerType: msstore
              InstallerUrl: https://example.org/store
              InstallerSha256: 1111111111111111111111111111111111111111111111111111111111111111
            - Architecture: x64
              InstallerType: exe
              InstallerUrl: http://example.org/insecure.exe
              InstallerSha256: 2222222222222222222222222222222222222222222222222222222222222222
            - Architecture: x64
              InstallerType: zip
              InstallerUrl: https://example.org/files.zip
              InstallerSha256: 3333333333333333333333333333333333333333333333333333333333333333
            """);

        Assert.Equal(2, manifest.Installers.Count); // the http one is dropped when read
        Assert.Null(manifest.Choose(Architecture.X64, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("")]
    [InlineData("PackageVersion: 1.0")]
    [InlineData("Installers: [")]
    public void Text_that_is_not_a_manifest_is_refused(string yaml)
    {
        Assert.Throws<FormatException>(() => WingetManifest.Parse(yaml));
    }

    /// <summary>
    /// A list that contains itself, used as a key, ended the whole program in YamlDotNet before 18.1.2
    /// (GHSA-r5w3-c3gf-w53h). A stack overflow cannot be caught, so a failure here stops the test run.
    /// </summary>
    [Theory]
    [InlineData("? &a [*a]\n: 1\n")]
    [InlineData("PackageIdentifier: A.B\n? &a [x, *a]\n: 1\n")]
    [InlineData("? &a {k: *a}\n: 1\n")]
    public void A_manifest_that_contains_itself_does_not_end_the_app(string yaml)
    {
        Assert.ThrowsAny<Exception>(() => WingetManifest.Parse(yaml));
        Assert.ThrowsAny<Exception>(() => WingetCatalog.PickVersion(yaml, "1.0"));
    }

    [Fact]
    public void MSZIP_data_from_the_catalog_is_unpacked_and_plain_text_passes_through()
    {
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("sV: 1.0\nvD:\n- v: 1.0\n", 200)));

        Assert.Equal(text, MsZip.Decompress(TestCompressor.MsZip(text)));
        Assert.Same(text, MsZip.Decompress(text));
        Assert.Throws<InvalidDataException>(() => MsZip.Decompress([0x0A, 0x51, 0xE5, 0xC0, 1, 2, 3, 4, 5, 6, 7, 8]));
    }

    [Fact]
    public async Task A_package_is_found_through_the_checked_chain()
    {
        using var temp = new TestDirectory();
        var feed = new FakeFeed(temp);

        var manifest = await feed.Catalog().FindAsync("example.app", CancellationToken.None);

        Assert.NotNull(manifest);
        Assert.Equal("2.0.0", manifest!.Version);
        Assert.Contains(WingetCatalog.BaseUrl + "source2.msix", feed.Requested);
    }

    [Fact]
    public async Task An_unknown_package_is_null()
    {
        using var temp = new TestDirectory();

        Assert.Null(await new FakeFeed(temp).Catalog().FindAsync("No.Such.App", CancellationToken.None));
    }

    [Theory]
    [InlineData(SignatureStatus.Unsigned, true)]
    [InlineData(SignatureStatus.Broken, true)]
    [InlineData(SignatureStatus.Untrusted, true)]
    [InlineData(SignatureStatus.Valid, false)] // valid, but not Microsoft's root
    public async Task A_catalog_file_not_signed_by_Microsoft_is_refused(SignatureStatus status, bool microsoftChain)
    {
        using var temp = new TestDirectory();
        var feed = new FakeFeed(temp)
        {
            Signature = new SignatureCheck(status, "Microsoft Corporation", 0),
            MicrosoftChain = microsoftChain
        };

        await Assert.ThrowsAsync<WingetCatalogException>(() => feed.Catalog().FindAsync("Example.App", CancellationToken.None));
    }

    [Fact]
    public async Task An_old_catalog_file_is_refused()
    {
        using var temp = new TestDirectory();
        var old = DateTime.UtcNow - WingetCatalog.MaxCatalogAge - TimeSpan.FromDays(2);
        var feed = new FakeFeed(temp, catalogVersion: $"{old.Year}.{old.Month}{old.Day:00}.1200.1");

        var error = await Assert.ThrowsAsync<WingetCatalogException>(() => feed.Catalog().FindAsync("Example.App", CancellationToken.None));
        Assert.Contains("too old", error.Message);
    }

    [Fact]
    public async Task The_index_is_downloaded_once_and_reused()
    {
        using var temp = new TestDirectory();
        var feed = new FakeFeed(temp);
        var catalog = feed.Catalog();

        await catalog.FindAsync("Example.App", CancellationToken.None);
        await catalog.FindAsync("No.Such.App", CancellationToken.None);

        Assert.Single(feed.Requested, url => url.EndsWith("source2.msix", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("2026.1211.2147.47", 2026, 12, 11)]
    [InlineData("2027.105.900.1", 2027, 1, 5)]
    [InlineData("2026.1311.1.1", 0, 0, 0)]
    [InlineData("1.0.0.0", 0, 0, 0)]
    [InlineData(null, 0, 0, 0)]
    public void The_catalog_build_date_is_read_from_its_version(string? version, int year, int month, int day)
    {
        var expected = year == 0 ? (DateTime?)null : new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(expected, WingetCatalog.BuildDate(version));
    }

    [Theory]
    [InlineData("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US", true)]
    [InlineData("CN=Microsoft Corporation Fake, O=Microsoft Corporation", false)]
    [InlineData("CN=Microsoft Corporation, O=Not Microsoft Corporation", false)]
    [InlineData("CN=Microsoft Corporation", false)]
    public void Only_Microsoft_Corporation_is_accepted_as_signer(string subject, bool expected)
    {
        Assert.Equal(expected, MicrosoftSignature.IsMicrosoftCorporation(new System.Security.Cryptography.X509Certificates.X500DistinguishedName(subject)));
    }

    [Fact]
    public void A_version_that_looks_like_a_number_stays_text()
    {
        Assert.Equal("1.10", WingetManifest.Parse("PackageIdentifier: A.B\nPackageVersion: 1.10\n").Version);
    }

    [Fact]
    public void An_installer_the_publisher_rules_out_for_this_PC_is_not_chosen()
    {
        var manifest = WingetManifest.Parse("""
            PackageIdentifier: A.B
            PackageVersion: 1.0
            InstallerType: inno
            Installers:
            - Architecture: x64
              InstallerUrl: https://example.org/x64.exe
              InstallerSha256: aa
              UnsupportedOSArchitectures:
              - arm64
            - Architecture: x86
              InstallerUrl: https://example.org/x86.exe
              InstallerSha256: bb
              ElevationRequirement: elevationProhibited
            """);

        Assert.EndsWith("x64.exe", manifest.Choose(Architecture.X64)!.Url);
        Assert.EndsWith("x86.exe", manifest.Choose(Architecture.Arm64)!.Url);
        Assert.Null(manifest.Choose(Architecture.Arm64, asAdministrator: true));
    }

    private const string Releases = "https://github.com/o/r/releases/download/";

    [Theory]
    [InlineData("v1.2.0/App-1.2.0-x64.exe", "v1.3", "App-1.3-x64.exe", "App-1.3-x64.exe")]
    [InlineData("25.01/7z2501-x64.exe", "26.00", "7z2600.exe|7z2600-x64.exe|7z2600-arm64.exe", "7z2600-x64.exe")]
    [InlineData("v1.0/App-Setup.exe", "v2.0", "App-Setup.exe|App-Portable.zip", "App-Setup.exe")]
    [InlineData("desktop-v2026.10.0/App-Installer-2026.10.0.exe", "web-v2026.11.3", "web-2026.11.3.zip", null)]
    [InlineData("desktop-v2026.10.0/App-Installer-2026.10.0.exe", "cli-v2026.11.0", "App-Installer-2026.11.0.exe", null)]
    [InlineData("v1.0/App-1.0.exe", "v2.0", "Other-2.0.exe|app-2.0-x64.zip", null)]
    [InlineData("v1.0/App-win-32.exe", "v2.0", "App-win-64.exe", null)]
    public void Only_the_new_version_of_the_same_download_replaces_a_dead_link(string known, string tag, string files, string? expected)
    {
        var assets = files.Split('|').Select(name => new CtrlZ.Core.Services.GitHubAsset(name, Releases + tag + "/" + name, 1, null, null)).ToList();
        var release = new CtrlZ.Core.Services.GitHubRelease("o/r", tag, tag, "https://github.com/o/r", null, assets);

        Assert.Equal(expected, CtrlZ.Core.Services.GitHubReleaseService.SameDownload(release, Releases + known)?.Name);
    }

    [Theory]
    [InlineData("RubyInstallerTeam.Ruby.3.2", true)]
    [InlineData("Microsoft.DotNet.SDK.9", true)]
    [InlineData("EclipseAdoptium.Temurin.17.JDK", true)]
    [InlineData("7zip.7zip", false)]
    [InlineData("Notepad++.Notepad++", false)]
    public void A_package_id_that_names_a_version_is_never_replaced_by_the_newest_release(string id, bool expected) =>
        Assert.Equal(expected, CtrlZ.Core.Install.WingetDirectInstaller.NamesAVersion(id));

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("EnableAppInstaller", true, true)]
    [InlineData("EnableWindowsPackageManagerCommandLineInterfaces", true, true)]
    [InlineData("EnableDefaultSource", false, true)]
    public async Task An_administrators_winget_policy_is_seen_even_without_winget(string? turnedOff, bool winget, bool catalog)
    {
        var cli = new CtrlZ.Core.Services.WingetCli(new CtrlZ.Core.Infrastructure.ProcessRunner(), TestFactory.Log) { ReadPolicy = name => name == turnedOff ? 0 : null };
        Assert.Equal(winget, cli.IsBlockedByPolicy);
        if (winget)
        {
            Assert.False(await cli.IsAvailableAsync());
        }

        Assert.Equal(catalog, cli.IsCatalogBlockedByPolicy);
    }

    [Fact]
    public void An_ARM64_PC_gets_the_ARM64_file()
    {
        static int Score(string name, Architecture pc) =>
            CtrlZ.Core.Services.GitHubReleaseService.Score(new(name, "https://example.org", 1, null, null), pc);

        Assert.True(Score("app-win-arm64.exe", Architecture.Arm64) > Score("app-win-x64.exe", Architecture.Arm64));
        Assert.True(Score("app-win-x64.exe", Architecture.X64) > 0);
        Assert.True(Score("app-setup-windows-arm64.msi", Architecture.X64) < 0);
        Assert.True(Score("app-win-arm64.exe", Architecture.X64) < Score("app-win-x64.exe", Architecture.X64));
    }

    [Fact]
    public void Only_something_named_like_an_installer_is_run_from_a_ZIP()
    {
        using var temp = new TestDirectory();
        temp.Write("app/Tool.exe", "x");
        temp.Write("app/uninstall.exe", "x");
        Assert.Null(CtrlZ.Core.Install.FileInstallService.FindBundledInstaller(temp.PathOf("app")));
        temp.Write("marked/AcmeTool_x64.exe", "MZ ... Inno Setup Setup Data");
        Assert.NotNull(CtrlZ.Core.Install.FileInstallService.FindBundledInstaller(temp.PathOf("marked")));
        var setup = temp.Write("app/sub/Tool-Setup.exe", "x");
        Assert.Equal(setup, CtrlZ.Core.Install.FileInstallService.FindBundledInstaller(temp.PathOf("app")), ignoreCase: true);
    }

    [Fact]
    public void A_long_download_name_keeps_its_extension()
    {
        var name = CtrlZ.Core.Infrastructure.FileUtil.SafeFileName(new string('a', 120) + ".msi");
        Assert.EndsWith(".msi", name);
        Assert.Equal(80, name.Length);
    }

    [Fact]
    public async Task A_changed_version_list_is_refused()
    {
        using var temp = new TestDirectory();
        var feed = new FakeFeed(temp);
        feed.Files[feed.VersionsUrl] = Encoding.UTF8.GetBytes("sV: 1.0\nvD: []\n");

        var error = await Assert.ThrowsAsync<WingetCatalogException>(() => feed.Catalog().FindAsync("Example.App", CancellationToken.None));
        Assert.Contains("SHA-256", error.Message);
    }

    [Fact]
    public async Task A_changed_manifest_is_refused()
    {
        using var temp = new TestDirectory();
        var feed = new FakeFeed(temp);
        feed.Files[WingetCatalog.BaseUrl + FakeFeed.ManifestPath] = Encoding.UTF8.GetBytes(Manifest.Replace("example.org", "evil.example"));

        var error = await Assert.ThrowsAsync<WingetCatalogException>(() => feed.Catalog().FindAsync("Example.App", CancellationToken.None));
        Assert.Contains("SHA-256", error.Message);
    }

    [Fact]
    public async Task A_version_list_pointing_outside_the_catalog_is_refused()
    {
        using var temp = new TestDirectory();
        var feed = new FakeFeed(temp, manifestPath: "manifests/../../evil");

        await Assert.ThrowsAsync<WingetCatalogException>(() => feed.Catalog().FindAsync("Example.App", CancellationToken.None));
    }

    [Fact]
    public void The_latest_version_is_picked_from_the_version_list()
    {
        const string list = """
            sV: 1.0
            vD:
            - v: 2.0.0
              rP: manifests/e/Example/App/2.0.0/aaaa
              s256H: aa
            - v: 1.0.0
              rP: manifests/e/Example/App/1.0.0/bbbb
              s256H: bb
            """;

        Assert.Equal(("manifests/e/Example/App/1.0.0/bbbb", "bb"), WingetCatalog.PickVersion(list, "1.0.0"));
        // A version the signed index does not name is never guessed.
        Assert.Throws<WingetCatalogException>(() => WingetCatalog.PickVersion(list, "9.9"));
    }

    [Theory]
    [InlineData("inno", null, null, "/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART")]
    [InlineData("nullsoft", null, "/D=C:\\Apps", "/S /D=C:\\Apps")]
    [InlineData("wix", null, null, "/quiet /norestart")]
    [InlineData("exe", "--silent", null, "--silent")]
    [InlineData("exe", null, null, null)]
    public void Switches_come_from_the_manifest_or_winget_defaults(string type, string? silent, string? custom, string? expected)
    {
        var installer = new WingetInstaller("https://example.org/a.exe", "aa", type, "x64", null, null, silent, custom, null, null);

        var (app, kind) = WingetDirectInstaller.Plan(new AppEntry { Name = "App", PackageId = "Example.App" }, installer);

        Assert.Equal(expected, app.SilentArgs);
        Assert.Equal(GitHubAssetKind.Installer, kind);
    }

    [Fact]
    public void A_switch_saved_for_winget_is_not_passed_to_the_installer()
    {
        var installer = new WingetInstaller("https://example.org/a.exe", "aa", "inno", "x64", null, null, "/VERYSILENT", null, null, null);

        var (app, _) = WingetDirectInstaller.Plan(new AppEntry { Name = "App", SilentArgs = "--accept-package-agreements" }, installer);

        Assert.Equal("/VERYSILENT", app.SilentArgs);
    }

    [Theory]
    [InlineData("portable", null, GitHubAssetKind.PortableExecutable)]
    [InlineData("zip", "portable", GitHubAssetKind.PortableArchive)]
    [InlineData("zip", "inno", GitHubAssetKind.Installer)]
    public void Portable_apps_are_copied_instead_of_run(string type, string? nested, GitHubAssetKind expected)
    {
        var installer = new WingetInstaller("https://example.org/a.zip", "aa", type, "x64", null, null, null, null, nested, null);

        Assert.Equal(expected, WingetDirectInstaller.Plan(new AppEntry { Name = "App" }, installer).Kind);
    }

    [Theory]
    [InlineData("msi", "https://example.org/download?id=5", "Example.App-2.0.0.msi")]
    [InlineData("wix", "https://example.org/app-setup.msi", "app-setup.msi")]
    [InlineData("burn", "https://example.org/app%20setup.exe", "app_setup.exe")]
    [InlineData("msix", "https://example.org/app.msixbundle", "app.msixbundle")]
    [InlineData("zip", "https://example.org/latest", "Example.App-2.0.0.zip")]
    public void Downloads_are_named_so_the_right_install_method_is_used(string type, string url, string expected)
    {
        var manifest = new WingetManifest("Example.App", "2.0.0", null, null, []);
        var installer = new WingetInstaller(url, "aa", type, "x64", null, null, null, null, null, null);

        Assert.Equal(expected, WingetDirectInstaller.FileName(manifest, installer));
    }

    [Theory]
    [InlineData("https://github.com/keepassxreboot/keepassxc/releases/download/2.7.9/KeePassXC-2.7.9-Win64.msi", "keepassxreboot/keepassxc")]
    [InlineData("https://github.com/owner/repo/archive/main.zip", null)]
    [InlineData("https://example.org/owner/repo/releases/download/x.exe", null)]
    public void GitHub_release_links_give_the_repository(string url, string? expected)
    {
        Assert.Equal(expected, WingetDirectInstaller.GitHubRepo(url));
    }

    [Theory]
    [InlineData(0x8A150008u, true)]  // download failed
    [InlineData(0x8A150011u, true)]  // installer hash mismatch
    [InlineData(0x8A150014u, true)]  // no package found
    [InlineData(0x8A15000Fu, true)]  // source data missing
    [InlineData(0x8A150001u, true)]  // internal error
    [InlineData(0xC0000135u, true)]  // winget could not start (missing DLL)
    [InlineData(0x8A150005u, false)] // Ctrl+C
    [InlineData(0x8A15010Cu, false)] // cancelled by the person
    [InlineData(0x800704C7u, false)] // UAC declined
    [InlineData(0x8A15003Au, false)] // blocked by policy
    [InlineData(0x8A15010Fu, false)] // install blocked by policy
    [InlineData(0x8A150006u, false)] // the installer ran and failed
    [InlineData(0x8A150109u, false)] // restart needed
    [InlineData(0x8A15010Du, false)] // already installed
    [InlineData(0x8A15002Du, false)] // refused by a security check
    [InlineData(0x8A150060u, false)] // malware scan failed
    [InlineData(0x8A15004Fu, false)] // a newer version is installed
    [InlineData(0x80073D02u, false)] // the app is open
    [InlineData(1602u, false)]
    [InlineData(1u, false)]
    public void The_direct_download_follows_only_failures_before_an_installer_ran(uint exitCode, bool expected)
    {
        Assert.Equal(expected, WingetSourceInstaller.ShouldInstallDirectly(unchecked((int)exitCode)));
    }

    [Theory]
    [InlineData(0x8A150109u, true)]
    [InlineData(0x8A15010Bu, true)]
    [InlineData(0x8A15010Au, false)] // failed, restart and retry: not a success
    public void Winget_restart_codes_count_as_installed(uint exitCode, bool expected)
    {
        Assert.Equal(expected, WingetSourceInstaller.IsRebootNeeded(unchecked((int)exitCode)));
    }

    /// <summary>A fake cdn.winget.microsoft.com with one package, Example.App 2.0.0.</summary>
    private sealed class FakeFeed : IWingetCatalogClient, IInstallerSignatureVerifier
    {
        public const string ManifestPath = "manifests/e/Example/App/2.0.0/abcd";
        private readonly AppPaths _paths;

        public FakeFeed(TestDirectory temp, string manifestPath = ManifestPath, string? catalogVersion = null)
        {
            var now = DateTime.UtcNow;
            catalogVersion ??= $"{now.Year}.{now.Month}{now.Day:00}.1200.1";
            _paths = new AppPaths(temp.PathOf("data"));
            _paths.EnsureCreated();
            var manifest = Encoding.UTF8.GetBytes(Manifest);
            var versions = Encoding.UTF8.GetBytes($"sV: 1.0\nvD:\n- v: 2.0.0\n  rP: {manifestPath}\n  s256H: {Hex(manifest)}\n");
            var hash = SHA256.HashData(versions);
            VersionsUrl = $"{WingetCatalog.BaseUrl}packages/Example.App/{Convert.ToHexString(hash)[..8].ToLowerInvariant()}/versionData.mszyml";
            Files[WingetCatalog.BaseUrl + "source2.msix"] = Package(temp, hash, catalogVersion);
            Files[VersionsUrl] = versions;
            Files[WingetCatalog.BaseUrl + manifestPath] = manifest;
        }

        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
        public List<string> Requested { get; } = [];
        public string VersionsUrl { get; }
        public SignatureCheck Signature { get; init; } = new(SignatureStatus.Valid, "Microsoft Corporation", 0);
        public bool MicrosoftChain { get; init; } = true;

        public WingetCatalog Catalog() => new(_paths, this, TestFactory.Log, this, _ => MicrosoftChain);

        public Task<byte[]> GetBytesAsync(string url, CancellationToken cancellationToken)
        {
            Requested.Add(url);
            return Files.TryGetValue(url, out var bytes)
                ? Task.FromResult(bytes)
                : throw new HttpRequestException("404 " + url);
        }

        public SignatureCheck Check(string path) => Signature;

        private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        private static byte[] Package(TestDirectory temp, byte[] versionsHash, string catalogVersion)
        {
            var db = temp.PathOf("index.db");
            using (var connection = new SqliteConnection($"Data Source={db};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE packages(rowid INTEGER PRIMARY KEY, id TEXT NOT NULL, name TEXT NOT NULL, moniker TEXT,
                      latest_version TEXT NOT NULL, arp_min_version TEXT, arp_max_version TEXT, hash BLOB);
                    INSERT INTO packages(id, name, latest_version, hash) VALUES ('Example.App', 'Example', '2.0.0', $hash);
                    """;
                command.Parameters.AddWithValue("$hash", versionsHash);
                command.ExecuteNonQuery();
            }

            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                zip.CreateEntryFromFile(db, "Public/index.db");
                using var manifest = new StreamWriter(zip.CreateEntry("AppxManifest.xml").Open());
                manifest.Write($"<Package><Identity Name=\"Microsoft.Winget.Source\" Version=\"{catalogVersion}\" /></Package>");
            }

            return buffer.ToArray();
        }
    }

    /// <summary>Windows' MSZIP compressor, to make catalog-style test data.</summary>
    private static class TestCompressor
    {
        public static byte[] MsZip(byte[] data)
        {
            Assert.True(CreateCompressor(2, IntPtr.Zero, out var handle));
            try
            {
                var output = new byte[data.Length + 4096];
                Assert.True(Compress(handle, data, (nuint)data.Length, output, (nuint)output.Length, out var written));
                return output[..(int)written];
            }
            finally
            {
                CloseCompressor(handle);
            }
        }

        [DllImport("cabinet.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateCompressor(uint algorithm, IntPtr routines, out IntPtr handle);

        [DllImport("cabinet.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Compress(IntPtr handle, byte[] data, nuint size, byte[] output, nuint outputSize, out nuint written);

        [DllImport("cabinet.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseCompressor(IntPtr handle);
    }

    private const string VcRuntimeApp = """
        PackageIdentifier: Example.NeedsRuntime
        PackageVersion: 1.0.0
        InstallerType: exe
        MinimumOSVersion: 10.0.19041.0
        InstallerSuccessCodes:
        - 3011
        ExpectedReturnCodes:
        - InstallerReturnCode: 1638
          ReturnResponse: alreadyInstalled
        - InstallerReturnCode: 1641
          ReturnResponse: rebootRequiredToFinish
        - InstallerReturnCode: 5000
          ReturnResponse: rebootRequiredForInstall
        Dependencies:
          PackageDependencies:
          - PackageIdentifier: Microsoft.VCRedist.2015+.x64
          - PackageIdentifier: "bad id; rm"
        Installers:
        - Architecture: x64
          InstallerUrl: https://example.org/app.exe
          InstallerSha256: 4444444444444444444444444444444444444444444444444444444444444444
        ManifestType: merged
        ManifestVersion: 1.10.0
        """;

    [Fact]
    public void Minimum_Windows_return_codes_and_dependencies_are_read()
    {
        var installer = Assert.Single(WingetManifest.Parse(VcRuntimeApp).Installers);
        Assert.Equal(new Version(10, 0, 19041, 0), installer.MinimumWindows);
        Assert.Equal([3011], installer.SuccessCodes);
        Assert.Equal([1638], installer.AlreadyInstalledCodes);
        Assert.Equal([1641], installer.RestartCodes);
        Assert.Equal([5000], installer.RestartFirstCodes);
        Assert.Equal(["Microsoft.VCRedist.2015+.x64"], installer.PackageDependencies);
    }

    [Fact]
    public void An_installer_for_a_newer_Windows_is_not_chosen_and_the_reason_says_so()
    {
        var manifest = WingetManifest.Parse(VcRuntimeApp);
        Assert.Null(manifest.Choose(Architecture.X64, CultureInfo.InvariantCulture, windows: new Version(10, 0, 17763, 0)));
        Assert.NotNull(manifest.Choose(Architecture.X64, CultureInfo.InvariantCulture, windows: new Version(10, 0, 26100, 0)));
        Assert.Contains("10.0.19041.0", WingetDirectInstaller.WhyNone(manifest, new Version(10, 0, 17763, 0)));
    }

    [Theory]
    [InlineData(3011, false, InstallStatus.Success)]
    [InlineData(1638, false, InstallStatus.Success)]
    [InlineData(1641, false, InstallStatus.RebootRequired)]
    [InlineData(1603, false, InstallStatus.Failed)]
    [InlineData(5000, false, InstallStatus.Failed)]
    [InlineData(1638, true, InstallStatus.Success)]
    public void The_manifests_exit_codes_decide_the_result(int code, bool dependency, InstallStatus expected)
    {
        var installer = WingetManifest.Parse(VcRuntimeApp).Installers[0];
        Assert.Equal(expected, WingetDirectInstaller.WithManifestCodes(InstallResult.Fail("x", code), installer, dependency).Status);
    }

    [Fact]
    public void An_MSIX_exit_code_is_PowerShells_and_is_never_mapped()
    {
        var msix = WingetManifest.Parse(VcRuntimeApp).Installers[0] with { Type = "msix" };
        Assert.Equal(InstallStatus.Failed, WingetDirectInstaller.WithManifestCodes(InstallResult.Fail("x", 3011), msix, false).Status);
    }

    [Fact]
    public void A_dependency_may_be_newer_already_but_the_app_itself_may_not()
    {
        var plain = WingetManifest.Parse(Manifest).Installers[0];
        Assert.Equal(InstallStatus.Failed, WingetDirectInstaller.WithManifestCodes(InstallResult.Fail("x", 1638), plain, isDependency: false).Status);
        Assert.Equal(InstallStatus.Success, WingetDirectInstaller.WithManifestCodes(InstallResult.Fail("x", 1638), plain, isDependency: true).Status);
    }
}
