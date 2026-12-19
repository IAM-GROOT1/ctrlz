// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Models;

namespace CtrlZ.Core.Uninstall;

/// <summary>A folder an uninstaller left behind.</summary>
/// <param name="IsSettings">The app's settings in AppData, which a reinstall would use again.</param>
/// <param name="NamedAfterApp">The folder has exactly the app's name, so it is not a vendor folder that other programs may share.</param>
public sealed record Leftover(string AppName, string Path, bool IsSettings, long Bytes, bool NamedAfterApp = false)
{
    /// <summary>
    /// Ticked in the list without the user doing anything: only the app's own program folder. Settings
    /// would be used again by a reinstall, and a folder with another name may hold other programs.
    /// </summary>
    public bool TickedByDefault => !IsSettings && NamedAfterApp;
}

/// <summary>Where an app's files were, looked up before it is removed.</summary>
public sealed record LeftoverPlaces(string AppName, IReadOnlyList<string> ProgramFolders);

/// <summary>
/// Finds folders an uninstaller left behind. Only folders that clearly belonged to the removed app are
/// offered: its own program folder below Program Files or a user's program folder, and a settings
/// folder in AppData with the same name. Anything that another installed app uses, anything of
/// Windows', and CTRL+Z's own folders are never offered.
/// </summary>
public sealed class LeftoverFinder
{
    // Folders of Windows and of shared parts, never one app's own.
    private static readonly HashSet<string> Shared = new(StringComparer.OrdinalIgnoreCase)
    {
        "Common Files", "WindowsApps", "ModifiableWindowsApps", "Windows Defender", "Windows Defender Advanced Threat Protection",
        "Windows NT", "Windows Mail", "Windows Media Player", "Windows Photo Viewer", "Windows Sidebar", "Windows Security",
        "WindowsPowerShell", "Internet Explorer", "dotnet", "Reference Assemblies", "MSBuild", "Microsoft.NET", "Microsoft",
        "Package Cache", "Packages", "Programs", "Temp", "CrashDumps", "D3DSCache", "Uninstall Information", "Installer",
        "Microsoft Update Health Tools", "PowerShell", "Mozilla Maintenance Service"
    };

    // A program's own folder for its uninstaller; the program folder is the one above it.
    private static readonly HashSet<string> UninstallerFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "uninst", "uninstall", "uninstaller", "_uninst", "uninstallers", "bin"
    };

    // Too general to say which app a folder belongs to.
    private static readonly HashSet<string> GeneralNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "application", "apps", "bin", "current", "program", "programs", "data", "files", "tools", "x64", "x86", "arm64"
    };

    private readonly IReadOnlyList<string> _programRoots;
    private readonly IReadOnlyList<string> _settingsRoots;
    private readonly IReadOnlyList<string> _protected;
    private readonly Func<string, bool> _isPlainFolder;
    private readonly Func<string, long> _size;
    private readonly Func<string, bool> _holdsAnotherProgram;

    /// <param name="programRoots">Where programs are installed, such as Program Files.</param>
    /// <param name="settingsRoots">Where programs keep settings, such as AppData.</param>
    /// <param name="protectedFolders">Never offered, and nothing that holds them either.</param>
    /// <param name="isPlainFolder">True for a folder that exists and is not a link to somewhere else.</param>
    /// <param name="holdsAnotherProgram">True for a folder with another program's uninstaller inside.</param>
    public LeftoverFinder(
        IEnumerable<string> programRoots,
        IEnumerable<string> settingsRoots,
        IEnumerable<string> protectedFolders,
        Func<string, bool>? isPlainFolder = null,
        Func<string, long>? size = null,
        Func<string, bool>? holdsAnotherProgram = null)
    {
        _holdsAnotherProgram = holdsAnotherProgram ?? HoldsAnotherProgram;
        _programRoots = programRoots.Select(Clean).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _settingsRoots = settingsRoots.Select(Clean).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _protected = protectedFolders.Select(Clean).OfType<string>().ToList();
        _isPlainFolder = isPlainFolder ?? IsPlainFolder;
        _size = size ?? SizeOf;
    }

    public static LeftoverFinder ForThisPc(params string[] protectedFolders)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] programs =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetEnvironmentVariable("ProgramW6432") ?? string.Empty,
            Path.Combine(local, "Programs"),
            local
        ];
        string[] settings = [Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), local];
        return new LeftoverFinder(
            programs.Where(path => path.Length > 0),
            settings.Where(path => path.Length > 0),
            protectedFolders.Append(Environment.GetFolderPath(Environment.SpecialFolder.Windows)).Append(AppContext.BaseDirectory));
    }

    /// <summary>The app's program folders, read before it is removed, while its uninstaller is still there.</summary>
    public LeftoverPlaces Places(ScannedApp app, UninstallCommand? uninstaller) =>
        new(app.Name, ProgramFolders(app.Name, app.InstallLocation, uninstaller, app.IconPath));

    /// <summary>The program folders of an app that stays: none of them, and nothing in or around them, is offered.</summary>
    public IReadOnlyList<string> FoldersOf(ScannedApp app) =>
        app.IsStoreApp ? [] : ProgramFolders(app.Name, app.InstallLocation, UninstallCommand.Parse(app.UninstallString, is32Bit: false), app.IconPath);

    /// <summary>What is still there after the app was removed.</summary>
    /// <param name="others">The apps that are still installed, with their program folders.</param>
    public IReadOnlyList<Leftover> Find(LeftoverPlaces places, IReadOnlyList<(string Name, IReadOnlyList<string> Folders)> others)
    {
        var used = others.SelectMany(other => other.Folders).Concat(_protected).ToList();
        var found = new List<Leftover>();
        foreach (var folder in places.ProgramFolders)
        {
            if (_isPlainFolder(folder) && !Overlaps(folder, used) && !found.Any(item => Overlaps(folder, [item.Path])))
            {
                // A vendor folder can have the app's name and still hold other programs: then it is offered, never ticked.
                var ownFolder = IsNamedAfter(Path.GetFileName(folder), places.AppName) && !_holdsAnotherProgram(folder);
                found.Add(new Leftover(places.AppName, folder, false, _size(folder), ownFolder));
            }
        }

        foreach (var folder in SettingsFolders(places))
        {
            var leaf = Path.GetFileName(folder);
            var anotherUsesTheName = others.Any(other => BelongsTo(leaf, other.Name));
            if (!anotherUsesTheName && IsOwnFolder(folder, _settingsRoots) && _isPlainFolder(folder) && !Overlaps(folder, used) && !found.Any(item => Overlaps(folder, [item.Path])))
            {
                found.Add(new Leftover(places.AppName, folder, true, _size(folder)));
            }
        }

        return found;
    }

    private IReadOnlyList<string> ProgramFolders(string appName, string? installLocation, UninstallCommand? uninstaller, string? iconPath)
    {
        var folders = new List<string>();
        Add(installLocation);

        // Many Windows Installer apps do not say where they are; their icon is often their own program.
        // Only a folder named after the app counts, never the folder of another program's icon.
        if (folders.Count == 0 && Path.GetExtension(iconPath ?? string.Empty).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            Clean(Path.GetDirectoryName(iconPath!)) is { } iconFolder && IsNamedAfter(Path.GetFileName(iconFolder), appName))
        {
            Add(iconFolder);
        }

        if (uninstaller is { IsWindowsInstaller: false })
        {
            var folder = Path.GetDirectoryName(uninstaller.FileName);
            if (folder is not null && UninstallerFolders.Contains(Path.GetFileName(folder)))
            {
                folder = Path.GetDirectoryName(folder);
            }

            Add(folder);
        }

        return folders;

        void Add(string? path)
        {
            if (Clean(path) is { } clean && IsOwnFolder(clean, _programRoots) &&
                !folders.Any(known => known.Equals(clean, StringComparison.OrdinalIgnoreCase)))
            {
                folders.Add(clean);
            }
        }
    }

    /// <summary>AppData\Name or AppData\Vendor\Name for a program folder ...\Name or ...\Vendor\Name.</summary>
    private IEnumerable<string> SettingsFolders(LeftoverPlaces places)
    {
        foreach (var folder in places.ProgramFolders)
        {
            var leaf = Path.GetFileName(folder);
            if (!BelongsTo(leaf, places.AppName))
            {
                continue;
            }

            var vendor = _programRoots.Any(root => IsDirectlyBelow(Path.GetDirectoryName(folder), root)) ? Path.GetFileName(Path.GetDirectoryName(folder)) : null;
            foreach (var root in _settingsRoots)
            {
                yield return Path.Combine(root, leaf);
                if (vendor is not null && !Shared.Contains(vendor))
                {
                    yield return Path.Combine(root, vendor, leaf);
                }
            }
        }
    }

    /// <summary>A folder name that says it is this app's: "Notepad++" for "Notepad++ (64-bit x64)".</summary>
    private static bool BelongsTo(string folderName, string appName)
    {
        var folder = Letters(folderName);
        return folder.Length >= 3 && !GeneralNames.Contains(folderName) && Letters(appName).Contains(folder, StringComparison.Ordinal);
    }

    /// <summary>
    /// Exactly the app's name, apart from a version and 32/64-bit: "KeePassXC" for "KeePassXC 2.7.9",
    /// but not "Host" for "Host Add-on Pack".
    /// </summary>
    private static bool IsNamedAfter(string folderName, string appName)
    {
        var bare = System.Text.RegularExpressions.Regex.Replace(
            appName, @"\([^)]*\)|\b(v?\d+(\.\d+)*|x64|x86|arm64|64-bit|32-bit)\b", " ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var folder = Letters(folderName);
        return folder.Length >= 3 && !GeneralNames.Contains(folderName) && folder == Letters(bare);
    }

    /// <summary>
    /// The removed app's uninstaller is gone, so an uninstaller still in a folder below belongs to
    /// another program, as in "Razer\Synapse\uninstall.exe" after removing "Razer".
    /// </summary>
    private static bool HoldsAnotherProgram(string folder)
    {
        try
        {
            return Directory.EnumerateDirectories(folder)
                .Where(sub => (File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                .Any(sub => Directory.EnumerateFiles(sub, "unins*.exe").Any() ||
                            Directory.EnumerateFiles(sub, "uninstall*.exe").Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable: do not tick it.
            return true;
        }
    }

    private static string Letters(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>Strictly inside one of the roots, and not one of the shared folders there.</summary>
    private static bool IsOwnFolder(string path, IReadOnlyList<string> roots)
    {
        // The closest root counts: LocalAppData\Programs is a root of its own inside LocalAppData.
        var root = roots.Where(root => IsInside(path, root)).OrderByDescending(root => root.Length).FirstOrDefault();
        if (root is null)
        {
            return false;
        }

        var first = path[(root.Length + 1)..].Split('\\')[0];
        return !Shared.Contains(first) && !first.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) && !GeneralNames.Contains(first);
    }

    /// <summary>The same folder, one inside the other, or the other way round.</summary>
    private static bool Overlaps(string folder, IEnumerable<string> others) =>
        others.Any(other => other.Equals(folder, StringComparison.OrdinalIgnoreCase) || IsInside(other, folder) || IsInside(folder, other));

    private static bool IsInside(string path, string folder) =>
        path.Length > folder.Length + 1 && path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectlyBelow(string? path, string root) =>
        path is not null && IsInside(path, root) && !path[(root.Length + 1)..].Contains('\\');

    private static string? Clean(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var trimmed = path.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(trimmed))
            {
                return null;
            }

            var full = Path.GetFullPath(trimmed);
            return full.Length > 3 ? full.TrimEnd('\\', '/') : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsPlainFolder(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists)
            {
                return false;
            }

            // A link, or a folder inside one, could lead anywhere.
            for (var current = info; current is not null; current = current.Parent)
            {
                if (current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static long SizeOf(string path)
    {
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            return new DirectoryInfo(path).EnumerateFiles("*", options).Sum(file => file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
