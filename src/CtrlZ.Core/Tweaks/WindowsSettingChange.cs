// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CtrlZ.Core.Tweaks;

/// <summary>
/// Tells open windows that a Windows setting changed, as Windows Settings does after you change
/// it there. Without this, a registry change such as dark mode is only picked up by the taskbar
/// and open apps after you sign out.
/// </summary>
public static class WindowsSettingChange
{
    /// <summary>The area name Windows Settings uses for light and dark mode.</summary>
    public const string ColorSet = "ImmersiveColorSet";

    /// <summary>
    /// File Explorer's view settings (file extensions, hidden files). Open folder windows do not
    /// watch the registry for these; they change only through the shell's own settings call,
    /// which is what Windows Settings uses.
    /// </summary>
    public const string FolderView = "CtrlZ.FolderView";

    private const int Broadcast = 0xFFFF;
    private const uint SettingChangeMessage = 0x001A;
    private const uint AbortIfHung = 0x0002;
    private const uint TimeoutMs = 1000;

    private const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const uint ShowAllObjects = 0x1;  // SSF_SHOWALLOBJECTS / fShowAllObjects
    private const uint ShowExtensions = 0x2;  // SSF_SHOWEXTENSIONS / fShowExtensions

    /// <summary>
    /// Sends the notice to every top-level window. It runs off the caller's thread: a window
    /// that does not answer only delays the notice, never the app.
    /// </summary>
    public static void Announce(string area)
    {
        if (area == FolderView)
        {
            ApplyFolderView();
            return;
        }

        _ = Task.Run(() => SendMessageTimeout(
            Broadcast, SettingChangeMessage, IntPtr.Zero, area, AbortIfHung, TimeoutMs, out _));
    }

    /// <summary>
    /// The shell flags that match the registry values: extensions shown when HideFileExt is 0,
    /// hidden files shown when Hidden is 1. Missing values mean the Windows defaults (both off).
    /// </summary>
    public static uint FolderViewFlags(object? hideFileExt, object? hidden)
    {
        var flags = 0u;
        if (hideFileExt is int hide && hide == 0)
        {
            flags |= ShowExtensions;
        }

        if (hidden is int show && show == 1)
        {
            flags |= ShowAllObjects;
        }

        return flags;
    }

    /// <summary>
    /// Hands the values CTRL+Z just wrote to the shell, which saves the same values and redraws
    /// open folder windows at once.
    /// </summary>
    private static void ApplyFolderView()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Advanced);
        var state = new ShellState { Flags1 = FolderViewFlags(key?.GetValue("HideFileExt"), key?.GetValue("Hidden")) };
        SHGetSetSettings(ref state, ShowAllObjects | ShowExtensions, true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShellState
    {
        public uint Flags1;
        public uint Win95Unused;
        public uint Win95Unused2;
        public int ParamSort;
        public int SortDirection;
        public uint Version;
        public uint NotUsed;
        public uint Flags2;
    }

    [DllImport("shell32.dll")]
    private static extern void SHGetSetSettings(ref ShellState state, uint mask, [MarshalAs(UnmanagedType.Bool)] bool set);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr window, uint message, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
}
