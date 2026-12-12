// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Globalization;

namespace CtrlZ.Core.Services;

/// <summary>
/// Remembers that App Installer could not be set up on this PC, so the next installs do not
/// download over 200 MB again only to fail the same way. A lost or damaged file only means
/// one more attempt.
/// </summary>
internal sealed class AppInstallerAttempts
{
    public const string FileName = "app-installer-failed.txt";

    /// <summary>How long installs go on without winget before trying again.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromDays(3);

    private readonly string _file;

    public AppInstallerAttempts(string stateFolder) => _file = Path.Combine(stateFolder, FileName);

    /// <summary>When the next attempt is due, or null when one may be made now.</summary>
    public DateTimeOffset? NextAttempt(DateTimeOffset now)
    {
        try
        {
            if (!File.Exists(_file) ||
                !DateTimeOffset.TryParse(File.ReadAllText(_file).Trim(), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var failed))
            {
                return null;
            }

            // A time in the future means the clock was changed; do not wait on it.
            return failed <= now && now - failed < Pause ? failed + Pause : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void RecordFailure(DateTimeOffset now)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file, now.ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only costs another attempt next time.
        }
    }

    public void Clear()
    {
        try
        {
            File.Delete(_file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The entry expires on its own.
        }
    }
}
