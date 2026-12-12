// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text.RegularExpressions;

namespace CtrlZ.Core.Uninstall;

/// <summary>The program that removes an app, with a full path so nothing else can be started instead.</summary>
public sealed record UninstallCommand(string FileName, string Arguments, bool IsWindowsInstaller)
{
    private static readonly Regex ProgramEnd = new(@"\.(exe|com|cmd|bat)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex InstallSwitch = new(@"/I(?=\s*""?\{[0-9A-F-]{36}\})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads the command an app left in the registry. Returns null when it names no program that is
    /// really there.
    /// </summary>
    /// <param name="is32Bit">True for an entry of a 32-bit program, whose helpers are in SysWOW64.</param>
    public static UninstallCommand? Parse(string? text, bool is32Bit, Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        var command = Environment.ExpandEnvironmentVariables(text ?? string.Empty).Trim();
        if (command.Length == 0)
        {
            return null;
        }

        if (command[0] == '"')
        {
            var close = command.IndexOf('"', 1);
            return close < 0 ? null : Create(command[1..close], command[(close + 1)..], is32Bit, fileExists);
        }

        // Many apps forget the quotes around "C:\Program Files\...". Windows would then try
        // C:\Program.exe first; only a path that ends where a program name ends is used here.
        foreach (Match end in ProgramEnd.Matches(command))
        {
            var split = end.Index + end.Length;
            if (Create(command[..split], command[split..], is32Bit, fileExists) is { } found)
            {
                return found;
            }
        }

        // "MsiExec /X{...}" without the extension. Never for a path, or "C:\Program Files\..." would
        // become C:\Program.exe.
        var space = command.IndexOf(' ');
        return space > 0 && !command[..space].Contains('\\') ? Create(command[..space] + ".exe", command[space..], is32Bit, fileExists) : null;
    }

    private static UninstallCommand? Create(string program, string arguments, bool is32Bit, Func<string, bool> fileExists)
    {
        program = program.Trim();
        arguments = arguments.Trim();
        if (program.Length == 0)
        {
            return null;
        }

        if (!program.Contains('\\') && !program.Contains('/'))
        {
            // A bare name is only ever a Windows tool, or winget for the portable apps it installed.
            // Looking it up in PATH could start something else.
            if (!Path.HasExtension(program))
            {
                program += ".exe";
            }

            var folder = program.Equals("winget.exe", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps")
                : is32Bit && !IsWindowsInstallerName(program)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.SystemX86)
                    : Environment.SystemDirectory;
            program = Path.Combine(folder, program);
        }

        if (!Path.IsPathFullyQualified(program) || !fileExists(program))
        {
            return null;
        }

        var isWindowsInstaller = IsWindowsInstallerName(Path.GetFileName(program));
        if (isWindowsInstaller)
        {
            // Many entries say /I, which opens "change or repair". /X is the same entry's uninstall.
            arguments = InstallSwitch.Replace(arguments, "/X", 1);
        }

        return new UninstallCommand(program, arguments, isWindowsInstaller);
    }

    private static bool IsWindowsInstallerName(string fileName) =>
        fileName.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase);
}
