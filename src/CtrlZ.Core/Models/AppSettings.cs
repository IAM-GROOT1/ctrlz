// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

namespace CtrlZ.Core.Models;

public sealed class AppSettings
{
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public string? ActiveProfileId { get; set; }
    public string? LastBackupFolder { get; set; }
    public string? LastRestoreArchive { get; set; }
    public string? CustomBrowserUserDataPath { get; set; }
    public bool AutoRefreshCatalog { get; set; } = true;

    /// <summary>Suggest sources other users shared, from a public list on GitHub. Off until the user turns it on.</summary>
    public bool UseSharedSources { get; set; }

    /// <summary>Offer to open a GitHub page to share a source the user chose. Off until the user turns it on.</summary>
    public bool OfferToShareSources { get; set; }
    public double WindowWidth { get; set; } = 1180;
    public double WindowHeight { get; set; } = 760;
    public bool HasCompletedOnboarding { get; set; }

    /// <summary>Language code for the app's text (for example "de"); null follows Windows.</summary>
    public string? Language { get; set; }

    // ---- Ready-to-wipe checklist ----------------------------------------------------
    /// <summary>Warn when a browser backup is at least this many days old. Zero disables it.</summary>
    public int BackupWarningDays { get; set; } = 14;

    // ---- Notes -------------------------------------------------------------------------
    /// <summary>Include per-app notes in exports (through NotesPrivacy.ForExport). Off by default. Notes are never logged.</summary>
    public bool IncludeNotesInReports { get; set; }

    // ---- Installing ------------------------------------------------------------------
    /// <summary>Show the preview as a final confirmation before an install run starts.</summary>
    public bool ShowInstallPreview { get; set; } = true;

    /// <summary>Add a Start menu shortcut ("CTRL+Z apps") when a portable app is installed.</summary>
    public bool CreatePortableShortcuts { get; set; } = true;

    /// <summary>Language to install apps in, such as "de-DE"; null follows Windows' display language.</summary>
    public string? InstallLanguage { get; set; }

    /// <summary>How many installers are downloaded at the same time while apps install; 0 downloads each one when its turn comes.</summary>
    public int ParallelDownloads { get; set; } = CtrlZ.Core.Install.DownloadAhead.DefaultParallel;

    /// <summary>Install small, everyday apps first and large ones last; off keeps the profile's own order.</summary>
    public bool EverydayAppsFirst { get; set; } = true;

    // ---- Updates -------------------------------------------------------------------
    /// <summary>Check GitHub for a newer release in the background at startup.</summary>
    public bool AutoCheckForUpdates { get; set; } = true;

    /// <summary>Stable ignores pre-releases; PreRelease offers whichever is newest.</summary>
    public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Stable;

    /// <summary>Version the user asked never to be prompted about again.</summary>
    public string? SkippedUpdateVersion { get; set; }

    /// <summary>Last completed check, for the Settings page.</summary>
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    /// <summary>"Remind me later" suppresses prompts until this moment.</summary>
    public DateTimeOffset? UpdateRemindAfterUtc { get; set; }
}
