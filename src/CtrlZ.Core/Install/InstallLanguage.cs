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
    public static string? LanguagePackage(string? packageId, CultureInfo culture)
    {
        if (packageId is null || IsEnglishUs(culture) || !LanguagePackages.TryGetValue(packageId, out var languages))
        {
            return null;
        }

        // The exact language and region, then the language alone, then the same language elsewhere.
        var name = culture.Name;
        var language = culture.TwoLetterISOLanguageName;
        var match = languages.FirstOrDefault(code => code.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ?? languages.FirstOrDefault(code => code.Equals(language, StringComparison.OrdinalIgnoreCase))
                    ?? languages.FirstOrDefault(code => code.StartsWith(language + "-", StringComparison.OrdinalIgnoreCase));
        return match is null ? null : $"{packageId}.{match}";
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
