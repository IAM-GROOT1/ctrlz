// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Runtime.InteropServices;

namespace CtrlZ.Core.Uninstall;

/// <summary>Moves folders to the Recycle Bin, so they can still be put back.</summary>
public static class RecycleBin
{
    private const uint Delete = 0x3;
    private const ushort AllowUndo = 0x40;
    private const ushort NoConfirmation = 0x10;
    private const ushort WarnIfNotRecycled = 0x4000;

    /// <summary>
    /// Uses Windows' own file operation. It shows its progress, asks for permission when a folder
    /// needs it, and asks before anything that cannot go to the Recycle Bin is deleted for good.
    /// </summary>
    /// <param name="owner">The window its questions belong to.</param>
    /// <returns>The folders that are still there.</returns>
    public static IReadOnlyList<string> Move(IReadOnlyList<string> folders, IntPtr owner)
    {
        // A folder that is already gone would make Windows show an error.
        folders = folders.Where(Directory.Exists).ToList();
        if (folders.Count == 0)
        {
            return [];
        }

        var operation = new FileOperation
        {
            Owner = owner,
            Function = Delete,
            From = string.Concat(folders.Select(folder => folder + '\0')) + '\0',
            Flags = AllowUndo | NoConfirmation | WarnIfNotRecycled
        };

        // The result says little: a "no" to a question counts as an error. Looking again tells the truth.
        _ = SHFileOperation(ref operation);
        return folders.Where(Directory.Exists).ToList();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperation
    {
        public IntPtr Owner;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool AnyAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref FileOperation operation);
}
