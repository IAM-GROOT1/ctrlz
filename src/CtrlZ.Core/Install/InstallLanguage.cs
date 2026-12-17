// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Globalization;
using System.Runtime.InteropServices;

namespace CtrlZ.Core.Install;

/// <summary>
/// Which language apps are installed in: Windows' display language unless the user picked another
/// one, for all apps or for one app in its profile.
/// </summary>
public static class InstallLanguage
{
    public const string English = "en-US";

    /// <summary>Languages offered in Settings, besides "same as Windows".</summary>
    public static readonly IReadOnlyList<string> Offered =
    [
        "en-US", "en-GB", "ar-SA", "cs-CZ", "da-DK", "de-DE", "el-GR", "es-ES", "es-MX", "fi-FI", "fr-FR", "he-IL",
        "hu-HU", "it-IT", "ja-JP", "ko-KR", "nb-NO", "nl-NL", "pl-PL", "pt-BR", "pt-PT", "ro-RO", "ru-RU", "sv-SE",
        "tr-TR", "uk-UA", "zh-CN", "zh-TW"
    ];

    // Apps that ship one winget package per language; the base package is English (US).
    // Their names in winget's catalog (manifests/m/Mozilla/...), checked 2026-12-14.
    private static readonly Dictionary<string, string[]> LanguagePackages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Mozilla.Firefox"] =
        [
            "ach", "af", "an", "ar", "ast", "az", "be", "bg", "bn", "br", "bs", "ca-valencia", "ca", "cak", "cs", "cy", "da", "de",
            "dsb", "el", "en-CA", "en-GB", "eo", "es-AR", "es-CL", "es-ES", "es-MX", "et", "eu", "fa", "ff", "fi", "fr", "fur",
            "fy-NL", "ga-IE", "gd", "gl", "gn", "gu-IN", "he", "hi-IN", "hr", "hsb", "hu", "hy-AM", "ia", "id", "is", "it", "ja",
            "ka", "kab", "kk", "km", "kn", "ko", "lij", "lt", "lv", "mk", "mr", "ms", "my", "nb-NO", "ne-NP", "nl", "nn-NO", "oc",
            "pa-IN", "pl", "pt-BR", "pt-PT", "rm", "ro", "ru", "sc", "sco", "si", "sk", "sl", "son", "sq", "sr", "sv-SE", "szl",
            "ta", "te", "tg", "th", "tl", "tr", "trs", "uk", "ur", "uz", "vi", "xh", "zh-CN", "zh-TW"
        ],
        ["Mozilla.Thunderbird"] =
        [
            "af", "ar", "ast", "be", "bg", "br", "ca", "cak", "cs", "cy", "da", "de", "dsb", "el", "en-CA", "en-GB", "es-AR",
            "es-ES", "es-MX", "et", "eu", "fi", "fr", "fy-NL", "ga-IE", "gd", "gl", "he", "hr", "hsb", "hu", "hy-AM", "id", "is",
            "it", "ja", "ka", "kab", "kk", "ko", "lt", "lv", "ms", "nb-NO", "nl", "nn-NO", "pa-IN", "pl", "pt-BR", "pt-PT", "rm",
            "ro", "ru", "sk", "sl", "sq", "sr", "sv-SE", "th", "tr", "uk", "uz", "vi", "zh-CN", "zh-TW"
        ]
    };

    // The name each app shows in Windows' list of installed programs, in any language.
    private static readonly Dictionary<string, string> InstalledNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Mozilla.Firefox"] = "Mozilla Firefox",
        ["Mozilla.Thunderbird"] = "Mozilla Thunderbird"
    };

    // Regions whose language variant is not the first one listed: Hong Kong and Macao read
    // Traditional Chinese, and Australia and New Zealand spell like Britain.
    private static readonly Dictionary<string, string[]> CloserVariants = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh-HK"] = ["zh-TW"], ["zh-MO"] = ["zh-TW"], ["zh-SG"] = ["zh-CN"],
        ["en-AU"] = ["en-GB"], ["en-NZ"] = ["en-GB"], ["en-IE"] = ["en-GB"], ["en-IN"] = ["en-GB"], ["en-ZA"] = ["en-GB"],
        ["pt-AO"] = ["pt-PT"], ["pt-MZ"] = ["pt-PT"]
    };

    /// <summary>The language for this app: its own choice, else the Settings choice, else Windows'.</summary>
    /// <param name="appChoice">From the profile; null or empty follows <paramref name="settingsChoice"/>.</param>
    /// <param name="settingsChoice">From Settings; null or empty follows Windows.</param>
    public static CultureInfo For(string? appChoice, string? settingsChoice, CultureInfo? windows = null)
    {
        foreach (var choice in new[] { appChoice, settingsChoice })
        {
            if (TryCulture(choice) is { } culture)
            {
                return culture;
            }
        }

        return windows ?? WindowsDisplayLanguage();
    }

    /// <summary>The language Windows shows its own menus in, which CTRL+Z's own language does not change.</summary>
    public static CultureInfo WindowsDisplayLanguage()
    {
        try
        {
            return CultureInfo.GetCultureInfo(GetUserDefaultUILanguage());
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InstalledUICulture;
        }
    }

    public static bool IsEnglishUs(CultureInfo culture) => culture.Name.Equals(English, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The package of an app in this language, such as Mozilla.Firefox.de for Mozilla.Firefox, or null
    /// when the app has no packages per language or none in this language.
    /// </summary>
    /// <param name="isInstalled">
    /// True when the app is already installed under this name. Its language package is then not
    /// used: winget would install it over the copy that is there and change its language unasked.
    /// </param>
    public static string? LanguagePackage(string? packageId, CultureInfo culture, Func<string, bool>? isInstalled = null)
    {
        if (packageId is null || IsEnglishUs(culture) ||
            !LanguagePackages.TryGetValue(packageId, out var languages) ||
            (InstalledNames.TryGetValue(packageId, out var installedName) && (isInstalled ?? IsInstalled)(installedName)))
        {
            return null;
        }

        // The exact language and region, then a closer variant, then the language alone, then the same language elsewhere.
        var name = culture.Name;
        var language = culture.TwoLetterISOLanguageName;
        var closer = CloserVariants.TryGetValue(name, out var variants) ? variants : [];
        var match = languages.FirstOrDefault(code => code.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ?? languages.FirstOrDefault(code => closer.Contains(code, StringComparer.OrdinalIgnoreCase))
                    ?? languages.FirstOrDefault(code => code.Equals(language, StringComparison.OrdinalIgnoreCase))
                    ?? languages.FirstOrDefault(code => code.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase));

        // winget's --exact compares case, so the id is written as the catalog writes it.
        var catalogId = LanguagePackages.Keys.First(key => key.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        return match is null ? null : $"{catalogId}.{match}";
    }

    /// <summary>
    /// Whether a name in Windows' list of installed programs is this program: the name alone or followed by
    /// its details, as in "Mozilla Firefox (x64 de)". "Mozilla Firefox ESR" and "Firefox Nightly" are other programs.
    /// </summary>
    public static bool IsSameProgram(string shown, string displayName)
    {
        var name = shown.Trim();
        return name.Equals(displayName, StringComparison.OrdinalIgnoreCase) ||
               (name.StartsWith(displayName, StringComparison.OrdinalIgnoreCase) &&
                name.Length > displayName.Length + 1 &&
                name[displayName.Length] == ' ' &&
                (name[displayName.Length + 1] == '(' || char.IsDigit(name[displayName.Length + 1])));
    }

    /// <summary>Whether Windows' list of installed programs has this program (see <see cref="IsSameProgram"/>).</summary>
    public static bool IsInstalled(string displayName)
    {
        foreach (var (hive, view) in new[]
                 {
                     (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64),
                     (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32),
                     (Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default)
                 })
        {
            try
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                foreach (var name in uninstall?.GetSubKeyNames() ?? [])
                {
                    using var entry = uninstall!.OpenSubKey(name);
                    if (entry?.GetValue("DisplayName") is string shown && IsSameProgram(shown, displayName))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
            }
        }

        return false;
    }

    private static CultureInfo? TryCulture(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        try
        {
            var culture = CultureInfo.GetCultureInfo(name.Trim());
            return culture.Equals(CultureInfo.InvariantCulture) ? null : culture;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();
}
