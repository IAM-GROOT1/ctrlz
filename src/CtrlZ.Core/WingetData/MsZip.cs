// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Runtime.InteropServices;

namespace CtrlZ.Core.WingetData;

/// <summary>
/// Unpacks the MSZIP-compressed ".mszyml" files of winget's catalog with Windows' own Compression
/// API (cabinet.dll), the same one winget uses. Files that are not compressed come back unchanged.
/// </summary>
public static class MsZip
{
    private const uint CompressAlgorithmMsZip = 2;

    // Compression API buffers start with this signature ("0A 51 E5 C0").
    private static ReadOnlySpan<byte> Signature => [0x0A, 0x51, 0xE5, 0xC0];

    public static bool IsCompressed(ReadOnlySpan<byte> data) => data.StartsWith(Signature);

    /// <summary>The decompressed bytes, or <paramref name="data"/> itself when it is not compressed.</summary>
    /// <exception cref="InvalidDataException">The data is damaged.</exception>
    public static byte[] Decompress(byte[] data, int maxSize = 64 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!IsCompressed(data))
        {
            return data;
        }

        if (!CreateDecompressor(CompressAlgorithmMsZip, IntPtr.Zero, out var handle))
        {
            throw new InvalidDataException($"Could not start the MSZIP decompressor (error {Marshal.GetLastWin32Error()}).");
        }

        try
        {
            // The first call reports the size; it fails with ERROR_INSUFFICIENT_BUFFER by design.
            Decompress(handle, data, (nuint)data.Length, null, 0, out var size);
            if (size == 0 || size > (nuint)maxSize)
            {
                throw new InvalidDataException($"Compressed winget data has an unexpected size ({size} bytes).");
            }

            var output = new byte[(int)size];
            if (!Decompress(handle, data, (nuint)data.Length, output, size, out var written))
            {
                throw new InvalidDataException($"Compressed winget data is damaged (error {Marshal.GetLastWin32Error()}).");
            }

            return written == size ? output : output[..(int)written];
        }
        finally
        {
            CloseDecompressor(handle);
        }
    }

    [DllImport("cabinet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDecompressor(uint algorithm, IntPtr allocationRoutines, out IntPtr handle);

    [DllImport("cabinet.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Decompress(IntPtr handle, byte[] compressed, nuint compressedSize, byte[]? output, nuint outputSize, out nuint written);

    [DllImport("cabinet.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDecompressor(IntPtr handle);
}
