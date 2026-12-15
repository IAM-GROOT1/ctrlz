// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Services;
using Microsoft.Win32;

namespace CtrlZ.Core.Uninstall;

/// <summary>What Windows has on record for one installed app.</summary>
/// <param name="QuietCommand">The app's own command for removing it without questions, when it has one.</param>
public sealed record UninstallEntry(string Name, string? Command, bool Is32Bit, string? QuietCommand = null);

/// <summary>A running uninstaller.</summary>
public interface IUninstallProcess : IDisposable
{
    int Id { get; }

    /// <summary>Null while it runs, or when Windows does not say.</summary>
    int? ExitCode { get; }
}

/// <summary>The parts of Windows an uninstall needs, so the waiting can be tested without removing anything.</summary>
public interface IUninstallSystem
{
    /// <summary>Null when Windows no longer lists the app.</summary>
    UninstallEntry? ReadEntry(string registryKey);

    /// <summary>Starts the uninstaller in its own window. Null when the user said no to Windows' permission prompt.</summary>
    IUninstallProcess? Start(UninstallCommand command);

    /// <summary>Every running process with the process that started it.</summary>
    IReadOnlyList<(int Id, int ParentId)> Processes();

    /// <summary>Removes a Store app for this user; true when it is gone.</summary>
    Task<(bool Removed, string Error)> RemoveStoreAppAsync(string packageFamily);
}

public sealed class WindowsUninstallSystem : IUninstallSystem
{
    private const int PermissionRefused = 1223;
    private readonly ProcessRunner _runner;

    public WindowsUninstallSystem(ProcessRunner runner)
    {
        _runner = runner;
    }

    public UninstallEntry? ReadEntry(string registryKey)
    {
        // Written by RegistryAppScanner as hive\view\path.
        var parts = registryKey.Split('\\', 3);
        if (parts.Length != 3 || !Enum.TryParse<RegistryHive>(parts[0], out var hive) || !Enum.TryParse<RegistryView>(parts[1], out var view))
        {
            return null;
        }

        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var key = root.OpenSubKey(parts[2]);
        var name = RegistryText.Clean(key?.GetValue("DisplayName") as string);
        return string.IsNullOrWhiteSpace(name)
            ? null
            : new UninstallEntry(
                name,
                RegistryText.Clean(key!.GetValue("UninstallString") as string),
                view == RegistryView.Registry32,
                RegistryText.Clean(key.GetValue("QuietUninstallString") as string));
    }

    public IUninstallProcess? Start(UninstallCommand command)
    {
        var start = new ProcessStartInfo(command.FileName, command.Arguments)
        {
            // Through the shell, so Windows asks for permission when the uninstaller needs it.
            UseShellExecute = true,

            // Not the app's own folder: a folder that is in use cannot be deleted.
            WorkingDirectory = Environment.SystemDirectory
        };
        try
        {
            return Process.Start(start) is { } process
                ? new RunningProcess(process)
                : throw new InvalidOperationException("Windows did not start the uninstaller.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == PermissionRefused)
        {
            return null;
        }
    }

    public IReadOnlyList<(int Id, int ParentId)> Processes()
    {
        var found = new List<(int, int)>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == InvalidHandle)
        {
            throw new Win32Exception();
        }

        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
            {
                found.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return found;
    }

    public async Task<(bool Removed, string Error)> RemoveStoreAppAsync(string packageFamily)
    {
        // The family name travels as a variable, never as part of the script.
        const string script = """
            $ErrorActionPreference = 'Stop'
            $family = $env:CTRLZ_PACKAGE_FAMILY
            Get-AppxPackage | Where-Object { $_.PackageFamilyName -eq $family } | Remove-AppxPackage
            if (Get-AppxPackage | Where-Object { $_.PackageFamilyName -eq $family }) { exit 3 }
            """;
        var result = await _runner.RunAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script],
            new ProcessRunOptions
            {
                Timeout = TimeSpan.FromMinutes(10),
                Environment = new Dictionary<string, string> { ["CTRLZ_PACKAGE_FAMILY"] = packageFamily }
            }).ConfigureAwait(false);
        return (result.ExitCode == 0, result.StandardError.Trim());
    }

    private sealed class RunningProcess(Process process) : IUninstallProcess
    {
        public int Id { get; } = process.Id;

        public int? ExitCode
        {
            get
            {
                try
                {
                    return process.HasExited ? process.ExitCode : null;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    return null;
                }
            }
        }

        public void Dispose() => process.Dispose();
    }

    private const uint SnapProcess = 0x2;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
