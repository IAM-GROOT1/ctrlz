// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Localization;

namespace CtrlZ.Core.Models;

/// <summary>A detected application before the user turns it into a profile entry.</summary>
public sealed class ScannedApp
{
    public string Name { get; set; } = string.Empty;
    public string? Publisher { get; set; }
    public string? Version { get; set; }
    public AppSource Source { get; set; } = AppSource.Winget;
    public AppCategory Category { get; set; } = AppCategory.Other;
    public string? PackageId { get; set; }
    public string? InstallLocation { get; set; }
    public string? UninstallString { get; set; }

    /// <summary>True when the app told Windows not to offer an uninstall.</summary>
    public bool NoRemove { get; set; }
    public string? IconPath { get; set; }
    public string? RegistryKey { get; set; }
    public bool IsStoreApp { get; set; }

    public WingetMatchKind MatchKind { get; set; } = WingetMatchKind.None;
    public string? MatchReason { get; set; }
    public double MatchScore { get; set; }
    public string? MatchedWingetId { get; set; }
    public string? Notes { get; set; }

    public string Id { get; set; } = Guid.NewGuid().ToString("n");

    /// <summary>Links the app's installer left in the registry (URLInfoAbout, HelpLink, URLUpdateInfo).</summary>
    public List<string> Links { get; set; } = new();

    /// <summary>A GitHub release source (owner/project) when winget has no match.</summary>
    public string? GitHubRepo { get; set; }

    public bool IsMatched => !string.IsNullOrWhiteSpace(MatchedWingetId);

    /// <summary>True when CTRL+Z knows where to install this app from: a winget id or a GitHub project.</summary>
    public bool HasSource => IsMatched || !string.IsNullOrWhiteSpace(GitHubRepo);

    /// <summary>True when the source is a GitHub project (winget has no match).</summary>
    public bool UsesGitHub => !IsMatched && !IsStoreApp && !string.IsNullOrWhiteSpace(GitHubRepo);

    /// <summary>The app's own web page from the registry, for finding a download by hand.</summary>
    public string? Website => Links.FirstOrDefault();

    /// <summary>
    /// Where the app would be installed from. A program found only in the registry has no source
    /// until it is matched, so it says so instead of showing the winget default.
    /// </summary>
    public string SourceLabel => IsStoreApp
        ? CoreText.Get("Source_Store")
        : UsesGitHub
            ? AppSource.GitHub.Display()
        : Source == AppSource.Winget && !IsMatched && string.IsNullOrWhiteSpace(PackageId)
            ? CoreText.Get("Source_NotMatched")
            : Source.Display();

    public AppEntry ToProfileEntry() => new()
    {
        Name = Name,
        Publisher = Publisher,
        Version = Version,
        Source = IsStoreApp ? AppSource.MicrosoftStore : UsesGitHub ? AppSource.GitHub : Source,
        Category = Category,
        PackageId = UsesGitHub ? null : MatchedWingetId ?? PackageId,
        GitHubRepo = UsesGitHub ? GitHubRepo : null,
        InstallLocation = InstallLocation,
        IconPath = IconPath,
        Notes = Notes ?? (MatchKind == WingetMatchKind.Weak ? "winget match needs review" : null)
    };
}

public sealed record WingetPackage(string Name, string Id, string? Version, string? AvailableVersion, string? Source = "winget");

public sealed record WingetMatch(string? PackageId, WingetMatchKind Kind, double Score, string Reason);
