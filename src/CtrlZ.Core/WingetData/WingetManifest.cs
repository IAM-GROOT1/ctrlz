// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Globalization;
using System.Runtime.InteropServices;
using YamlDotNet.Serialization;

namespace CtrlZ.Core.WingetData;

/// <summary>One installer from a winget manifest, with the manifest's top-level defaults applied.</summary>
public sealed record WingetInstaller(
    string Url,
    string Sha256,
    string Type,
    string? Architecture,
    string? Scope,
    string? Locale,
    string? SilentSwitch,
    string? CustomSwitch,
    string? NestedType,
    string? NestedFile)
{
    /// <summary>Processors the publisher says this installer does not work on, although Windows could emulate it.</summary>
    public IReadOnlyList<string> NotFor { get; init; } = [];

    /// <summary>The installer refuses to run as administrator.</summary>
    public bool NotAsAdministrator { get; init; }

    /// <summary>The oldest Windows the installer runs on (MinimumOSVersion), or null for any.</summary>
    public Version? MinimumWindows { get; init; }

    /// <summary>Exit codes that mean success besides 0 (InstallerSuccessCodes).</summary>
    public IReadOnlyList<int> SuccessCodes { get; init; } = [];

    /// <summary>Exit codes that mean the app is already there (ExpectedReturnCodes: alreadyInstalled, downgrade).</summary>
    public IReadOnlyList<int> AlreadyInstalledCodes { get; init; } = [];

    /// <summary>Exit codes that mean installed, but Windows needs a restart (rebootRequiredToFinish, rebootInitiated).</summary>
    public IReadOnlyList<int> RestartCodes { get; init; } = [];

    /// <summary>Exit codes that mean nothing was installed until Windows restarts (rebootRequiredForInstall).</summary>
    public IReadOnlyList<int> RestartFirstCodes { get; init; } = [];

    /// <summary>Other winget packages to install first (Dependencies: PackageDependencies).</summary>
    public IReadOnlyList<string> PackageDependencies { get; init; } = [];
}

/// <summary>The parts of a merged winget manifest that CTRL+Z needs to install an app without winget.</summary>
public sealed partial record WingetManifest(
    string PackageId,
    string Version,
    string? PackageUrl,
    string? PublisherUrl,
    IReadOnlyList<WingetInstaller> Installers)
{
    /// <summary>Installer types CTRL+Z can run itself. "msstore" and unknown types are left to winget.</summary>
    public static readonly IReadOnlySet<string> SupportedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "msi", "wix", "nullsoft", "inno", "burn", "exe", "msix", "appx", "portable", "zip"
    };

    /// <summary>The page to send people to when nothing can be installed automatically.</summary>
    public string? Homepage => PackageUrl ?? PublisherUrl;

    /// <summary>Reads a merged (singleton) manifest as served by winget's catalog.</summary>
    /// <exception cref="FormatException">The text is not a usable manifest.</exception>
    public static WingetManifest Parse(string yaml)
    {
        object? root;
        try
        {
            root = new DeserializerBuilder().Build().Deserialize<object>(yaml);
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new FormatException("The winget manifest is not valid YAML.", ex);
        }

        if (root is not IDictionary<object, object> map)
        {
            throw new FormatException("The winget manifest is empty.");
        }

        var id = Text(map, "PackageIdentifier") ?? throw new FormatException("The winget manifest has no PackageIdentifier.");
        var version = Text(map, "PackageVersion") ?? throw new FormatException("The winget manifest has no PackageVersion.");
        var installers = new List<WingetInstaller>();
        if (map.TryGetValue("Installers", out var list) && list is IList<object> items)
        {
            foreach (var item in items.OfType<IDictionary<object, object>>())
            {
                if (Build(map, item) is { } installer)
                {
                    installers.Add(installer);
                }
            }
        }

        return new WingetManifest(id, version, Url(Text(map, "PackageUrl")), Url(Text(map, "PublisherUrl")), installers);
    }

    /// <summary>
    /// The installer to use on this PC, or null. Order: an architecture this PC runs natively, then
    /// neutral, then one it emulates; within that, the user's language, then English, then any.
    /// </summary>
    /// <param name="asAdministrator">True when the installer would run as administrator.</param>
    /// <param name="windows">This PC's Windows version; installers that need a newer one are left out.</param>
    public WingetInstaller? Choose(Architecture? osArchitecture = null, CultureInfo? culture = null, bool asAdministrator = false, Version? windows = null)
    {
        var thisWindows = windows ?? Environment.OSVersion.Version;
        var thisPc = osArchitecture ?? RuntimeInformation.OSArchitecture;
        var architectures = ArchitectureOrder(thisPc);
        var languages = LanguageOrder(culture ?? CultureInfo.CurrentUICulture);
        return Installers
            .Where(i => SupportedTypes.Contains(i.Type) && Rank(architectures, i.Architecture) >= 0)
            .Where(i => !i.NotFor.Contains(thisPc.ToString(), StringComparer.OrdinalIgnoreCase))
            .Where(i => !asAdministrator || !i.NotAsAdministrator)
            .Where(i => i.MinimumWindows is null || thisWindows >= i.MinimumWindows)
            .Where(i => !i.Type.Equals("zip", StringComparison.OrdinalIgnoreCase) || i.NestedType is not null)
            .OrderBy(i => Rank(architectures, i.Architecture))
            .ThenBy(i => LanguageRank(languages, i.Locale))
            .FirstOrDefault();
    }

    private static WingetInstaller? Build(IDictionary<object, object> root, IDictionary<object, object> item)
    {
        string? Get(string key) => Text(item, key) ?? Text(root, key);
        var url = Url(Get("InstallerUrl"));
        var sha = Get("InstallerSha256");
        var type = Get("InstallerType");
        if (url is null || string.IsNullOrWhiteSpace(sha) || string.IsNullOrWhiteSpace(type))
        {
            return null;
        }

        // winget merges switches field by field: an installer's own Silent keeps the top-level Custom.
        var ownSwitches = Map(item, "InstallerSwitches");
        var rootSwitches = Map(root, "InstallerSwitches");
        string? Switch(string key) =>
            (ownSwitches is null ? null : Text(ownSwitches, key)) ?? (rootSwitches is null ? null : Text(rootSwitches, key));
        var nestedFiles = (item.TryGetValue("NestedInstallerFiles", out var nested) ? nested
            : root.TryGetValue("NestedInstallerFiles", out var rootNested) ? rootNested : null) as IList<object>;
        var nestedFile = nestedFiles?.OfType<IDictionary<object, object>>().Select(f => Text(f, "RelativeFilePath")).FirstOrDefault(p => p is not null);
        return new WingetInstaller(
            url,
            sha.Trim(),
            type.Trim().ToLowerInvariant(),
            Get("Architecture")?.ToLowerInvariant(),
            Get("Scope")?.ToLowerInvariant(),
            Get("InstallerLocale"),
            Switch("Silent"),
            Switch("Custom"),
            Get("NestedInstallerType")?.ToLowerInvariant(),
            nestedFile)
        {
            NotFor = List(item, "UnsupportedOSArchitectures") ?? List(root, "UnsupportedOSArchitectures") ?? [],
            NotAsAdministrator = string.Equals(Get("ElevationRequirement"), "elevationProhibited", StringComparison.OrdinalIgnoreCase),
            MinimumWindows = System.Version.TryParse(Get("MinimumOSVersion"), out var minimum) && minimum > new System.Version(10, 0) ? minimum : null,
            SuccessCodes = Codes(List(item, "InstallerSuccessCodes") ?? List(root, "InstallerSuccessCodes")),
            AlreadyInstalledCodes = ReturnCodes(item, root, response => response is "alreadyinstalled" or "downgrade"),
            RestartCodes = ReturnCodes(item, root, response => response is "rebootrequiredtofinish" or "rebootinitiated"),
            RestartFirstCodes = ReturnCodes(item, root, response => response == "rebootrequiredforinstall"),
            PackageDependencies = DependencyIds(Map(item, "Dependencies") ?? Map(root, "Dependencies"))
        };
    }

    private static int[] Codes(IEnumerable<string>? values) =>
        values?.Select(value => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? (int?)code : null)
            .OfType<int>().Where(code => code != 0).ToArray() ?? [];

    private static int[] ReturnCodes(IDictionary<object, object> item, IDictionary<object, object> root, Func<string, bool> wanted)
    {
        var entries = (item.TryGetValue("ExpectedReturnCodes", out var own) ? own
            : root.TryGetValue("ExpectedReturnCodes", out var shared) ? shared : null) as IList<object>;
        return Codes(entries?.OfType<IDictionary<object, object>>()
            .Where(entry => Text(entry, "ReturnResponse") is { } response && wanted(response.ToLowerInvariant()))
            .Select(entry => Text(entry, "InstallerReturnCode"))
            .OfType<string>());
    }

    private static string[] DependencyIds(IDictionary<object, object>? dependencies) =>
        dependencies is not null && dependencies.TryGetValue("PackageDependencies", out var list) && list is IList<object> items
            ? items.OfType<IDictionary<object, object>>().Select(entry => Text(entry, "PackageIdentifier")?.Trim())
                .OfType<string>().Where(id => WingetIdPattern().IsMatch(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];

    [System.Text.RegularExpressions.GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._+-]{0,127}\z")]
    private static partial System.Text.RegularExpressions.Regex WingetIdPattern();

    private static List<string>? List(IDictionary<object, object> map, string key) =>
        map.TryGetValue(key, out var value) && value is IList<object> items ? items.OfType<string>().ToList() : null;

    private static string[] ArchitectureOrder(Architecture os) => os switch
    {
        System.Runtime.InteropServices.Architecture.Arm64 => ["arm64", "neutral", "x64", "x86"],
        System.Runtime.InteropServices.Architecture.X86 => ["x86", "neutral"],
        _ => ["x64", "neutral", "x86"]
    };

    private static int Rank(string[] order, string? architecture) =>
        Array.IndexOf(order, string.IsNullOrWhiteSpace(architecture) ? "neutral" : architecture);

    private static string[] LanguageOrder(CultureInfo culture) =>
        [culture.Name.ToLowerInvariant(), culture.TwoLetterISOLanguageName.ToLowerInvariant(), "en-us", "en"];

    private static int LanguageRank(string[] order, string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale))
        {
            return order.Length;
        }

        var value = locale.ToLowerInvariant();
        for (var i = 0; i < order.Length; i++)
        {
            if (value == order[i] || value.StartsWith(order[i] + "-", StringComparison.Ordinal))
            {
                return i;
            }
        }

        return order.Length + 1;
    }

    private static string? Text(IDictionary<object, object> map, string key) =>
        map.TryGetValue(key, out var value) && value is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static IDictionary<object, object>? Map(IDictionary<object, object> map, string key) =>
        map.TryGetValue(key, out var value) ? value as IDictionary<object, object> : null;

    /// <summary>Only https links are used; anything else is treated as missing.</summary>
    private static string? Url(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
}
