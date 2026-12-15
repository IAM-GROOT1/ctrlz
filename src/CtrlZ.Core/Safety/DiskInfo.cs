// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CtrlZ.Core.Safety;

/// <summary>Where a path really is. Only asks Windows; needs no administrator rights.</summary>
internal static class DiskInfo
{
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint GetVolumeDiskExtents = 0x00560000;
    private const uint StorageQueryProperty = 0x002D1400;
    private const int FileBackedVirtual = 15;

    /// <summary>
    /// The path after following links, junctions and "subst" letters; the path itself when it cannot
    /// be opened or Windows has no drive letter for it.
    /// </summary>
    public static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        using var handle = CreateFile(full, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return full;
        }

        var buffer = new char[32 * 1024];
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length)
        {
            return full;
        }

        var real = new string(buffer, 0, (int)length);
        return real.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + real[8..]
            : real.StartsWith(@"\\?\", StringComparison.Ordinal) && real.Length > 5 && real[5] == ':' ? real[4..]
            : full;
    }

    /// <summary>The numbers of the physical disks a drive letter is on; empty when Windows does not say.</summary>
    public static HashSet<int> DisksOf(string root)
    {
        // VOLUME_DISK_EXTENTS: a count, then per extent a disk number, an offset and a length.
        const int first = 8, size = 24, most = 32;
        var found = new HashSet<int>();
        if (Ask(root, GetVolumeDiskExtents, [], first + (most * size)) is { } answer)
        {
            var count = Math.Min(BitConverter.ToInt32(answer, 0), most);
            for (var i = 0; i < count; i++)
            {
                found.Add(BitConverter.ToInt32(answer, first + (i * size)));
            }
        }

        return found;
    }

    /// <summary>True for a mounted virtual disk (VHD, VHDX): its content is a file on another drive.</summary>
    public static bool IsDiskInAFile(string root)
    {
        // STORAGE_DEVICE_DESCRIPTOR: the bus type is the 32-bit value at offset 28.
        const int busType = 28;
        return Ask(root, StorageQueryProperty, new byte[12], 1024) is { } answer && BitConverter.ToInt32(answer, busType) == FileBackedVirtual;
    }

    private static byte[]? Ask(string root, uint question, byte[] input, int answerSize)
    {
        using var volume = CreateFile(@"\\.\" + root.TrimEnd('\\'), 0, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (volume.IsInvalid)
        {
            return null;
        }

        var answer = new byte[answerSize];
        return DeviceIoControl(volume, question, input, (uint)input.Length, answer, (uint)answer.Length, out _, IntPtr.Zero) ? answer : null;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle device, uint code, byte[] input, uint inputLength, [Out] byte[] output, uint outputLength, out uint returned, IntPtr overlapped);
}
