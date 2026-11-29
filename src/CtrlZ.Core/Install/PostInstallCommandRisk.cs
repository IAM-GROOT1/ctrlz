// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Localization;
using System.Text.RegularExpressions;
using CtrlZ.Core.Models;

namespace CtrlZ.Core.Install;

/// <summary>
/// Heuristic scan for command shapes that deserve a strong warning. It is deliberately blunt and
/// will produce false positives: the UI says so, and the result only ever adds a confirmation, it
/// never silently allows something.
/// </summary>
public static class PostInstallCommandRisk
{
    private sealed record Rule(Func<string> Label, Regex Pattern);

    // Each match has a time limit, so a very long argument list in an imported profile cannot stall
    // the review screen. A pattern that runs out of time counts as a hit: the scan fails closed.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private static Rule R(Func<string> label, string pattern) =>
        new(label, new Regex("(?i)" + pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout));

    // Program names are matched with or without ".exe", a full path and a closing quote, so
    // "C:\Windows\System32\reg.exe add ..." is caught as well as "reg add ...". Labels are looked
    // up on every scan so they always follow the current language.
    private const string Exe = @"(\.exe)?""?\s+";
    private const string Hive = @"\b(hklm|hkcu|hkcr|hku|hkey_[a-z_]+)(:|\\)";

    private static readonly Rule[] Rules =
    {
        R(() => CoreText.Get("PostInstallCommandRisk_DownloadsAndRunsRemoteContent"),
            @"\b(curl|wget|invoke-webrequest|iwr|invoke-restmethod|irm|downloadstring|downloadfile|start-bitstransfer|bitsadmin)\b" +
            @"|\bcertutil\b.*[-/](urlcache|verifyctl)\b" +
            @"|\b(msiexec|mshta)\b.*\bhttps?://|\brundll32\b.*\burl\.dll\b"),
        R(() => CoreText.Get("PostInstallCommandRisk_RunsAnEncodedOrHidden"),
            // PowerShell accepts any unambiguous prefix of a parameter: -e, -ec, -enc, -win and so on.
            @"(-encodedcommand|-enc\s|\s-w[a-z]*\s+hidden\b)|\b(powershell|pwsh)\b.*\s-(e|ec|en[a-z]*)\s"),
        R(() => CoreText.Get("PostInstallCommandRisk_DeletesOrWritesOutsideYour"),
            @"\b(remove-item|del|erase|rmdir|rd|format|takeown|icacls)\b.*\b[a-z]:\\" +
            @"|\bvssadmin" + Exe + @"(delete|resize)\b|\bwmic\b.*\bshadowcopy\b.*\bdelete\b|\bwin32_shadowcopy\b.*\bdelete\b" +
            @"|\bwbadmin" + Exe + @"delete\b"),
        R(() => CoreText.Get("PostInstallCommandRisk_ChangesTheRegistryServicesOr"),
            @"\b(reg" + Exe + @"(add|delete|copy|load|restore)|regedit|new-service|set-service|schtasks|new-scheduledtask|register-scheduledtask)\b" +
            @"|\bsc" + Exe + @"(\\\\\S+\s+)?(create|config|delete|sdset|failure)\b" +
            @"|\b(set|new|remove|rename)-itemproperty\b|\b(new-item|remove-item|set-item|sp|ni|ri|si)\b.*" + Hive +
            @"|\bmicrosoft\.win32\.registry\b.*\b(setvalue|createsubkey|deletesubkey|deletevalue)\b"),
        R(() => CoreText.Get("PostInstallCommandRisk_ChangesStartupEntries"), @"(\\run\b|\\runonce\b|\\startup(\\|""|\s|$))"),
        R(() => CoreText.Get("PostInstallCommandRisk_WeakensSecuritySettings"),
            @"\b(set-mppreference|add-mppreference|disableantispyware|disableantivirus|defender\s+disable)\b" +
            @"|\bnetsh\b.*\b(advfirewall|firewall)\b.*\s(set|add|delete)(\s|$)" +
            @"|\b(set-netfirewallprofile|new-netfirewallrule|set-netfirewallrule|disable-netfirewallrule|new-localuser|add-localgroupmember)\b" +
            @"|\bnet1?" + Exe + @"(user|localgroup)\b.*\/add\b|\bbcdedit\b" +
            @"|\bset-executionpolicy\b.*\b(bypass|unrestricted)\b")
    };

    /// <summary>
    /// Runs every pattern once on a short text, so the one-time cost of preparing a compiled
    /// pattern is paid here and never counts against the time limit of a real check.
    /// </summary>
    static PostInstallCommandRisk()
    {
        foreach (var rule in Rules)
        {
            try
            {
                _ = rule.Pattern.IsMatch("warm-up.exe /quiet");
            }
            catch (RegexMatchTimeoutException)
            {
                // A slow first run here is exactly what this avoids later.
            }
        }
    }

    /// <summary>Risky patterns found in the command, as plain-language labels.</summary>
    public static IReadOnlyList<string> Scan(PostInstallCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Executable))
        {
            return Array.Empty<string>();
        }

        var text = command.Describe();
        var hits = new List<string>();

        foreach (var rule in Rules)
        {
            if (Matches(rule.Pattern, text) && rule.Label() is var label && !hits.Contains(label, StringComparer.Ordinal))
            {
                hits.Add(label);
            }
        }

        return hits;
    }

    private static bool Matches(Regex pattern, string text) => Matches(text, pattern.IsMatch);

    /// <summary>
    /// Runs a match, and once more if it ran out of time. A match can be slow for a reason that
    /// has nothing to do with the text (a busy or slow PC), which could mark a harmless command as
    /// risky. A second timeout means the text really is too long to check in time, and it counts
    /// as risky rather than as safe.
    /// </summary>
    internal static bool Matches(string text, Func<string, bool> isMatch)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return isMatch(text);
            }
            catch (RegexMatchTimeoutException)
            {
                // Try once more; see above.
            }
        }

        return true;
    }
}
