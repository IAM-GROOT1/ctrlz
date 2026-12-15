// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CtrlZ.Core.Safety;

/// <summary>
/// Copies one file with Windows' own copy function, the one <see cref="File.Copy(string, string)"/>
/// uses, so dates and attributes are kept. Unlike it, this says how far a large file has got and
/// can stop in the middle of one; Windows then removes the half-written copy.
/// </summary>
internal static class FileCopyWithProgress
{
    private const uint FailIfExists = 0x00000001;

    /// <summary>A file encrypted by Windows can also go to a drive that cannot keep the encryption.</summary>
    private const uint AllowDecrypted = 0x00000008;
    private const uint ProgressContinue = 0;
    private const uint ProgressCancel = 1;
    private const int RequestAborted = 1235;

    private delegate uint ProgressRoutine(
        long totalSize, long transferred, long streamSize, long streamTransferred,
        uint streamNumber, uint reason, IntPtr source, IntPtr destination, IntPtr data);

    /// <summary>Copies a file. It never replaces one: an existing <paramref name="destination"/> is an error.</summary>
    /// <param name="onBytes">Called with the bytes of this file copied so far.</param>
    public static void Copy(string source, string destination, Action<long>? onBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ProgressRoutine routine = (_, transferred, _, _, _, _, _, _, _) =>
        {
            onBytes?.Invoke(transferred);
            return cancellationToken.IsCancellationRequested ? ProgressCancel : ProgressContinue;
        };

        var copied = CopyFileEx(Extended(source), Extended(destination), routine, IntPtr.Zero, IntPtr.Zero, FailIfExists | AllowDecrypted);
        var error = copied ? 0 : Marshal.GetLastPInvokeError();
        GC.KeepAlive(routine);
        if (copied)
        {
            return;
        }

        if (error == RequestAborted)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        throw new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000) | error);
    }

    /// <summary>The form of a path Windows accepts when it is longer than 260 characters.</summary>
    internal static string Extended(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length < 248 || full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    [DllImport("kernel32.dll", EntryPoint = "CopyFileExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileEx(
        string existing, string target, ProgressRoutine routine, IntPtr data, IntPtr cancel, uint flags);
}
