// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Net;
using System.Net.NetworkInformation;

namespace CtrlZ.Core.Safety;

/// <summary>Whether reinstalling Windows could also erase a place.</summary>
public enum CopyRisk
{
    /// <summary>Another disk, a USB drive or another computer.</summary>
    None,

    /// <summary>Another partition of the disk Windows is on: gone when all partitions are deleted.</summary>
    SameDisk,

    /// <summary>A virtual disk, a cloud drive or a share of this PC: its files may really be on the Windows drive.</summary>
    Unknown
}

/// <summary>A drive folders can be copied to before Windows is reinstalled.</summary>
public sealed record CopyDrive(string Root, string Name, long FreeBytes, long TotalBytes, bool Removable, CopyRisk Risk = CopyRisk.None);

/// <summary>Lists the disks and USB drives that stay when the Windows drive is erased.</summary>
public static class CopyDrives
{
    /// <summary>
    /// Every ready disk and USB drive except the Windows one: the safe ones first, and USB drives
    /// before disks. Network drives are left out: asking about one that is disconnected can take
    /// Windows twenty seconds. Can still wait for a sleeping disk, so do not call it on the window's
    /// thread.
    /// </summary>
    public static IReadOnlyList<CopyDrive> Find(string windowsFolder)
    {
        var found = new List<CopyDrive>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                var removable = drive.DriveType == DriveType.Removable;
                if ((removable || drive.DriveType == DriveType.Fixed) && drive.IsReady && !IsOnWindowsDrive(drive.Name, windowsFolder))
                {
                    found.Add(new CopyDrive(
                        drive.Name, drive.VolumeLabel, drive.AvailableFreeSpace, drive.TotalSize, removable, RiskOf(drive.Name, windowsFolder)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A drive that is pulled out while it is being read is not a place to copy to.
            }
        }

        return found.OrderBy(drive => drive.Risk).ThenByDescending(drive => drive.Removable)
            .ThenBy(drive => drive.Root, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// True when <paramref name="path"/> is really on the drive that holds Windows, so a clean
    /// install erases it, also when it gets there through a link or a made-up drive letter.
    /// </summary>
    public static bool IsOnWindowsDrive(string path, string windowsFolder) =>
        SameRoot(Path.GetPathRoot(DiskInfo.RealPath(path)), Path.GetPathRoot(windowsFolder));

    /// <summary>Whether the reinstall could erase a place that is not on the Windows drive itself.</summary>
    public static CopyRisk RiskOf(string path, string windowsFolder)
    {
        var root = Path.GetPathRoot(DiskInfo.RealPath(path));
        if (string.IsNullOrEmpty(root))
        {
            return CopyRisk.Unknown;
        }

        if (root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return IsThisComputer(root.TrimStart('\\').Split('\\')[0]) ? CopyRisk.Unknown : CopyRisk.None;
        }

        var disks = DiskInfo.DisksOf(root);
        if (disks.Count == 0 || DiskInfo.IsDiskInAFile(root))
        {
            return CopyRisk.Unknown;
        }

        return disks.Overlaps(DiskInfo.DisksOf(Path.GetPathRoot(windowsFolder)!)) ? CopyRisk.SameDisk : CopyRisk.None;
    }

    /// <summary>The largest file a drive can hold, when its format has such a limit (FAT32: 4 GB).</summary>
    public static long? LargestFile(string path)
    {
        try
        {
            var root = Path.GetPathRoot(DiskInfo.RealPath(path));
            return !string.IsNullOrEmpty(root) && !root.StartsWith(@"\\", StringComparison.Ordinal) &&
                   new DriveInfo(root).DriveFormat.StartsWith("FAT", StringComparison.OrdinalIgnoreCase)
                ? uint.MaxValue
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsThisComputer(string host) =>
        host is "." or "::1" || host.StartsWith("127.", StringComparison.Ordinal) ||
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        host.Split('.')[0].Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var address) && IsOwnAddress(address));

    private static bool IsOwnAddress(IPAddress address)
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(network => network.GetIPProperties().UnicastAddresses)
                .Any(own => own.Address.Equals(address));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    private static bool SameRoot(string? one, string? other) =>
        string.Equals(one?.TrimEnd('\\'), other?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
