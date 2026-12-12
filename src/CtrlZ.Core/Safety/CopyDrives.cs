// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

namespace CtrlZ.Core.Safety;

/// <summary>A drive folders can be copied to before Windows is reinstalled.</summary>
public sealed record CopyDrive(string Root, string Name, long FreeBytes, long TotalBytes, bool Removable);

/// <summary>Lists the disks and USB drives that stay when the Windows drive is erased.</summary>
public static class CopyDrives
{
    /// <summary>
    /// Every ready disk and USB drive except the Windows one, USB drives first. Network drives are
    /// left out: asking about one that is disconnected can take Windows twenty seconds. Can still
    /// wait for a sleeping disk, so do not call it on the window's thread.
    /// </summary>
    public static IReadOnlyList<CopyDrive> Find(string windowsFolder)
    {
        var windows = Path.GetPathRoot(windowsFolder);
        var found = new List<CopyDrive>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                var removable = drive.DriveType == DriveType.Removable;
                if ((removable || drive.DriveType == DriveType.Fixed) && !SameRoot(drive.Name, windows) && drive.IsReady)
                {
                    found.Add(new CopyDrive(drive.Name, drive.VolumeLabel, drive.AvailableFreeSpace, drive.TotalSize, removable));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A drive that is pulled out while it is being read is not a place to copy to.
            }
        }

        return found.OrderByDescending(drive => drive.Removable).ThenBy(drive => drive.Root, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>True when <paramref name="path"/> is on the drive that holds Windows, so a clean install erases it.</summary>
    public static bool IsOnWindowsDrive(string path, string windowsFolder) =>
        SameRoot(Path.GetPathRoot(path), Path.GetPathRoot(windowsFolder));

    private static bool SameRoot(string? one, string? other) =>
        string.Equals(one?.TrimEnd('\\'), other?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
