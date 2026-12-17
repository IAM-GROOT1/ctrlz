// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text.Json;

namespace CtrlZ.Core.Safety;

/// <summary>One folder to copy: a fixed id (Desktop, Documents…), what to call it, and where it is.</summary>
public sealed record FolderToCopy(string Id, string Label, string Source);

/// <summary>
/// Progress of a copy, counted over all its folders. <paramref name="Bytes"/> is everything dealt
/// with so far, files that were skipped included, so it reaches the measured total at the end.
/// <paramref name="FolderBytes"/> is the same for the folder being copied now.
/// </summary>
public sealed record FolderCopyProgress(string Id, string Label, long Files, long Bytes, long FolderBytes);

/// <summary>What one copy did, per folder.</summary>
public sealed record FolderCopyResult(string Id, string Label, string Source, string Target, long Files, long Bytes, int Skipped, int OnlineOnly)
{
    /// <summary>
    /// How many of <see cref="Skipped"/> could not be copied. The rest, only when putting back, were
    /// left alone because they are already there.
    /// </summary>
    public int Failed { get; init; }

    /// <summary>How many of <see cref="Failed"/> are larger than the drive's format allows (FAT32: 4 GB).</summary>
    public int TooLarge { get; init; }

    /// <summary>Links to other folders or files. They are not followed, so what they point to is not in the copy.</summary>
    public int Links { get; init; }

    /// <summary>Copied, but encrypted by Windows with a key that a reinstall erases.</summary>
    public int Encrypted { get; init; }

    /// <summary>Encrypted by Windows on this PC, but a normal file anyone can read in the copy.</summary>
    public int Readable { get; init; }

    /// <summary>Putting back: files left alone although the one in the copy has another size.</summary>
    public int Different { get; init; }

    /// <summary>The first files and folders that need a look: not copied, links, encrypted or different.</summary>
    public IReadOnlyList<string> NotCopied { get; init; } = [];

    /// <summary>True when nothing about this folder needs the user's eyes before Windows is erased.</summary>
    public bool IsClean => Failed == 0 && Links == 0 && Encrypted == 0 && Different == 0;
}

/// <summary>A finished copy or put-back.</summary>
public sealed record FolderCopyReport(string Destination, IReadOnlyList<FolderCopyResult> Folders, bool Cancelled)
{
    public long Files => Folders.Sum(folder => folder.Files);
    public long Bytes => Folders.Sum(folder => folder.Bytes);
    public int Skipped => Folders.Sum(folder => folder.Skipped);
    public int Failed => Folders.Sum(folder => folder.Failed);
    public int OnlineOnly => Folders.Sum(folder => folder.OnlineOnly);
    public int TooLarge => Folders.Sum(folder => folder.TooLarge);
    public int Links => Folders.Sum(folder => folder.Links);
    public int Encrypted => Folders.Sum(folder => folder.Encrypted);
    public int Readable => Folders.Sum(folder => folder.Readable);
    public int Different => Folders.Sum(folder => folder.Different);

    /// <summary>Putting back: the copy was stopped, broke off or missed files when it was made.</summary>
    public bool CopyWasIncomplete { get; init; }

    /// <summary>Putting back: folders in the copy that have no place on this PC.</summary>
    public IReadOnlyList<string> NoPlace { get; init; } = [];

    public bool IsClean => !Cancelled && !CopyWasIncomplete && NoPlace.Count == 0 && Folders.All(folder => folder.IsClean);
}

/// <summary>
/// Copies personal folders (Desktop, Documents, Pictures…) to another drive before Windows is
/// reinstalled, and puts them back afterwards. It never deletes and never overwrites: a copy goes
/// into a new folder, and putting back skips every file that already exists. Links and junctions
/// are not followed but counted, so the user hears about them, and cloud files that are not on this PC (OneDrive "online-only") are skipped
/// rather than downloaded, because they are safe in the cloud already.
/// </summary>
public sealed class FolderCopier
{
    /// <summary>The file in a copy that says what is in it, so putting back knows the folders.</summary>
    public const string ManifestName = "ctrlz-folders.json";

    private const FileAttributes OnlineOnlyMask = (FileAttributes)0x00400000 /* RECALL_ON_DATA_ACCESS */ |
                                                  (FileAttributes)0x00040000 /* RECALL_ON_OPEN */ |
                                                  FileAttributes.Offline;

    /// <summary>
    /// What a file is called while it is being written. It gets its own name when it is whole, so a
    /// copy that is cut off by a crash or a power cut never leaves half a file that looks finished.
    /// </summary>
    internal const string PartName = "~ctrlz-copying.part";

    private const int MostNotCopiedListed = 50;
    private const int DiskFull = 112;
    private const int HandleDiskFull = 39;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly Func<DateTimeOffset> _now;

    public FolderCopier(Func<DateTimeOffset>? now = null) => _now = now ?? (() => DateTimeOffset.Now);

    /// <summary>
    /// Why this destination is not safe for a copy, or null when it is: it must exist, must not be
    /// on the Windows drive (that drive is what gets wiped), and must not be inside a folder being
    /// copied.
    /// </summary>
    public static string? ProblemWith(string destination, IEnumerable<FolderToCopy> folders, string windowsDrive)
    {
        if (string.IsNullOrWhiteSpace(destination) || !Directory.Exists(destination))
        {
            return "missing";
        }

        var full = DiskInfo.RealPath(destination);
        if (CopyDrives.IsOnWindowsDrive(full, windowsDrive))
        {
            return "windows-drive";
        }

        return folders.Any(folder => IsInside(full, DiskInfo.RealPath(folder.Source))) ? "inside-source" : null;
    }

    /// <summary>
    /// How many bytes a copy of <paramref name="folder"/> would take: the files that are on this PC,
    /// without links, junctions or online-only cloud files (the same ones <see cref="Copy"/> skips).
    /// </summary>
    /// <param name="notIn">Leaves out files that already exist in this folder, as putting back does.</param>
    public static long Measure(string folder, CancellationToken cancellationToken = default, string? notIn = null)
    {
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                var attributes = entry.Attributes;
                if ((attributes & OnlineOnlyMask) != 0 || IsLink(entry))
                {
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    pending.Push(entry.FullName);
                }
                else if (notIn is null || !File.Exists(Path.Combine(notIn, Path.GetRelativePath(folder, entry.FullName))))
                {
                    total += LengthOf((FileInfo)entry);
                }
            }
        }

        return total;
    }

    /// <summary>
    /// The files in <paramref name="folder"/> bigger than <paramref name="limit"/> bytes, biggest first,
    /// counting only the files <see cref="Copy"/> would copy. Used to warn before copying to a FAT32 drive.
    /// </summary>
    public static IReadOnlyList<(string Path, long Bytes)> FilesLargerThan(
        string folder, long limit, CancellationToken cancellationToken = default)
    {
        var found = new List<(string Path, long Bytes)>();
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if ((entry.Attributes & OnlineOnlyMask) != 0 || IsLink(entry))
                {
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    pending.Push(entry.FullName);
                }
                else if (LengthOf((FileInfo)entry) is var length && length > limit)
                {
                    found.Add((entry.FullName, length));
                }
            }
        }

        return found.OrderByDescending(file => file.Bytes).ToList();
    }

    /// <summary>The name of the new folder a copy goes into, e.g. "CTRL+Z folders HOME-PC 2026-11-29 1530".</summary>
    public string NewCopyFolderName(string computerName) =>
        $"CTRL+Z folders {Clean(computerName)} {_now():yyyy-MM-dd HHmm}";

    /// <summary>Copies each folder into a new folder under <paramref name="destinationRoot"/>.</summary>
    public FolderCopyReport Copy(
        IReadOnlyList<FolderToCopy> folders,
        string destinationRoot,
        string computerName,
        IProgress<FolderCopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var target = UniqueFolder(Path.Combine(destinationRoot, NewCopyFolderName(computerName)));
        Directory.CreateDirectory(target);
        var largest = CopyDrives.LargestFile(target);
        var results = new List<FolderCopyResult>();

        // Written before the first file and only marked complete at the very end, so a copy that a
        // crash, a full drive or a pulled plug cut short never passes for a whole one.
        WriteManifest(target, computerName, folders.Select(folder => new FolderCopyResult(folder.Id, folder.Label, folder.Source, target, 0, 0, 0, 0)).ToList(), complete: false);
        var tally = new Tally(progress);
        var cancelled = false;
        try
        {
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var into = Path.Combine(target, Clean(folder.Id));
                CopyTree(folder, folder.Source, into, overwriteNothingExisting: false, largest, tally, results, cancellationToken);
            }

            TryWriteManifest(target, computerName, results, complete: true);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        return new FolderCopyReport(target, results, cancelled);
    }

    /// <summary>The folders a copy holds, from its manifest; empty if the folder is not a CTRL+Z copy.</summary>
    public static IReadOnlyList<FolderToCopy> ReadCopy(string copyFolder) =>
        (ReadManifest(copyFolder)?.Folders ?? [])
            .Where(folder => !string.IsNullOrWhiteSpace(folder?.Id))
            .Select(folder => new FolderToCopy(folder.Id, folder.Label ?? folder.Id, Path.Combine(copyFolder, Clean(folder.Id))))
            .Where(folder => Directory.Exists(folder.Source))
            .ToList();

    /// <summary>True when the copy ran to its end and nothing in its folders was left out.</summary>
    public static bool IsWholeCopy(string copyFolder) =>
        ReadManifest(copyFolder) is { Complete: true, Folders: { } folders } && folders.All(folder => folder is { LeftOut: 0 } &&
            (folder.Files == 0 || (folder.Id is { } id && Directory.Exists(Path.Combine(copyFolder, Clean(id))))));

    private static Manifest? ReadManifest(string copyFolder)
    {
        try
        {
            return JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(copyFolder, ManifestName)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Puts a copy back: each folder in it goes into the matching folder on this PC
    /// (<paramref name="targets"/>, by id). A file that already exists there is skipped, never replaced.
    /// </summary>
    public FolderCopyReport PutBack(
        string copyFolder,
        IReadOnlyDictionary<string, string> targets,
        IProgress<FolderCopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<FolderCopyResult>();
        var tally = new Tally(progress);
        var cancelled = false;
        var noPlace = new List<string>();
        try
        {
            foreach (var folder in ReadCopy(copyFolder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (targets.TryGetValue(folder.Id, out var into) && !string.IsNullOrWhiteSpace(into))
                {
                    CopyTree(folder, folder.Source, into, overwriteNothingExisting: true, null, tally, results, cancellationToken);
                }
                else
                {
                    noPlace.Add(folder.Label);
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        return new FolderCopyReport(copyFolder, results, cancelled) { CopyWasIncomplete = !IsWholeCopy(copyFolder), NoPlace = noPlace };
    }

    /// <summary>
    /// Copies one folder and adds what happened to <paramref name="results"/>, also when it is
    /// stopped half-way, so the report and the manifest name the files that did get copied.
    /// </summary>
    private static void CopyTree(
        FolderToCopy folder,
        string source,
        string target,
        bool overwriteNothingExisting,
        long? largestFile,
        Tally tally,
        List<FolderCopyResult> results,
        CancellationToken cancellationToken)
    {
        long files = 0, bytes = 0;
        int skipped = 0, failed = 0, onlineOnly = 0, tooLarge = 0, links = 0, encrypted = 0, readable = 0, different = 0;
        var notCopied = new List<string>();
        void Name(string path)
        {
            if (notCopied.Count < MostNotCopiedListed)
            {
                notCopied.Add(path);
            }
        }

        void Skip(string path)
        {
            skipped++;
            failed++;
            Name(path);
        }

        var pending = new Stack<(string From, string To)>();
        pending.Push((source, target));
        tally.Start(folder);

        try
        {
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (from, to) = pending.Pop();
                try
                {
                    Directory.CreateDirectory(to);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file is in the way, or the name is not allowed there. Only that folder is left out.
                    if (EndsTheCopy(ex, Path.GetPathRoot(to), 0))
                    {
                        throw;
                    }

                    Skip(from);
                    continue;
                }

                List<FileSystemInfo> entries;
                try
                {
                    entries = new DirectoryInfo(from).EnumerateFileSystemInfos().ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Skip(from);
                    continue;
                }

                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var attributes = entry.Attributes;

                    // Links and junctions point somewhere else (often back up the tree): never follow.
                    // (OneDrive files are reparse points too, but not links, so they are copied.) The
                    // user is told, except about the hidden ones Windows itself puts in Documents
                    // ("My Music"…).
                    if (IsLink(entry))
                    {
                        const FileAttributes windowsOwn = FileAttributes.Hidden | FileAttributes.System;
                        if ((attributes & windowsOwn) != windowsOwn)
                        {
                            links++;
                            Name(entry.FullName);
                        }

                        continue;
                    }

                    if (entry.Name.Equals(PartName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var destination = Path.Combine(to, entry.Name);
                    if (entry is DirectoryInfo)
                    {
                        pending.Push((entry.FullName, destination));
                        continue;
                    }

                    if ((attributes & OnlineOnlyMask) != 0)
                    {
                        onlineOnly++;
                        continue;
                    }

                    var length = LengthOf((FileInfo)entry);
                    if (overwriteNothingExisting && File.Exists(destination))
                    {
                        skipped++;
                        if (!IsWindowsOwnFile(entry.Name) && LengthOf(new FileInfo(destination)) != length)
                        {
                            different++;
                            Name(destination);
                        }

                        tally.FileDone(length, copied: false);
                        continue;
                    }

                    if (length > largestFile)
                    {
                        tooLarge++;
                        Skip(entry.FullName);
                        tally.FileDone(length, copied: false);
                        continue;
                    }

                    var copied = false;
                    try
                    {
                        var part = Path.Combine(to, PartName);
                        RemovePart(part);
                        FileCopyWithProgress.Copy(entry.FullName, part, tally.Within, cancellationToken);
                        // Windows keeps the encryption on NTFS and FAT32 drives, but not on every drive.
                        var wasEncrypted = (attributes & FileAttributes.Encrypted) != 0;
                        var staysEncrypted = wasEncrypted && (File.GetAttributes(part) & FileAttributes.Encrypted) != 0;
                        File.Move(part, destination);
                        copied = true;
                        files++;
                        bytes += length;
                        if (wasEncrypted && !staysEncrypted && !overwriteNothingExisting)
                        {
                            readable++;
                        }

                        if (staysEncrypted && !overwriteNothingExisting)
                        {
                            encrypted++;
                            Name(entry.FullName);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // One unreadable file is skipped. A full or unplugged drive stops the copy:
                        // going on would skip every file that is left and still look finished.
                        if (EndsTheCopy(ex, to, length))
                        {
                            throw;
                        }

                        Skip(entry.FullName);
                    }

                    tally.FileDone(length, copied);
                }
            }
        }
        finally
        {
            tally.Report();
            results.Add(new FolderCopyResult(folder.Id, folder.Label, source, target, files, bytes, skipped, onlineOnly)
            {
                Failed = failed, TooLarge = tooLarge, Links = links, Encrypted = encrypted, Readable = readable, Different = different, NotCopied = notCopied
            });
        }
    }

    /// <summary>
    /// True when the drive is full or gone. Windows also says "full" for one file that is too large
    /// for the drive's format; with room left for it, only that file is left out.
    /// </summary>
    private static bool EndsTheCopy(Exception ex, string? folder, long length)
    {
        if (!Directory.Exists(folder))
        {
            return true;
        }

        if ((ex.HResult & 0xFFFF) is not (DiskFull or HandleDiskFull))
        {
            return false;
        }

        try
        {
            return length <= uint.MaxValue || new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace < length;
        }
        catch (Exception other) when (other is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>Clears away what an interrupted copy of our own left behind in this folder.</summary>
    private static void RemovePart(string part)
    {
        if (File.Exists(part))
        {
            File.SetAttributes(part, FileAttributes.Normal);
            File.Delete(part);
        }
    }

    /// <summary>Folder settings and thumbnails: a new Windows makes its own, so they always differ.</summary>
    private static bool IsWindowsOwnFile(string name) =>
        name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase);

    /// <summary>The size, or 0 for a file that went away since the folder was listed.</summary>
    private static long LengthOf(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Adds up a copy over its folders and reports it, at most about ten times a second.</summary>
    private sealed class Tally(IProgress<FolderCopyProgress>? progress)
    {
        private const long ReportEveryMilliseconds = 100;

        private FolderToCopy? _folder;
        private long _files, _bytes, _folderBytes, _within, _lastReport;

        public void Start(FolderToCopy folder)
        {
            _folder = folder;
            _folderBytes = 0;
            _within = 0;
            Report();
        }

        /// <summary>The bytes copied so far of the file being copied now.</summary>
        public void Within(long bytes)
        {
            _within = bytes;
            ReportSometimes();
        }

        public void FileDone(long length, bool copied)
        {
            _within = 0;
            _bytes += length;
            _folderBytes += length;
            _files += copied ? 1 : 0;
            ReportSometimes();
        }

        public void Report()
        {
            _lastReport = Environment.TickCount64;
            progress?.Report(new FolderCopyProgress(_folder!.Id, _folder.Label, _files, _bytes + _within, _folderBytes + _within));
        }

        private void ReportSometimes()
        {
            if (Environment.TickCount64 - _lastReport >= ReportEveryMilliseconds)
            {
                Report();
            }
        }
    }

    private void TryWriteManifest(string target, string computerName, IReadOnlyList<FolderCopyResult> results, bool complete)
    {
        try
        {
            WriteManifest(target, computerName, results, complete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The first one still lists the folders and says "not complete", which is the safe side.
        }
    }

    private void WriteManifest(string target, string computerName, IReadOnlyList<FolderCopyResult> results, bool complete)
    {
        var manifest = new Manifest
        {
            CreatedBy = "CTRL+Z",
            Computer = computerName,
            CreatedAt = _now(),
            Complete = complete,
            Folders = results.Select(result => new ManifestFolder { Id = result.Id, Label = result.Label, Files = result.Files, Bytes = result.Bytes, LeftOut = result.Failed + result.Links }).ToList()
        };
        File.WriteAllText(Path.Combine(target, ManifestName), JsonSerializer.Serialize(manifest, Json));
    }

    /// <summary>A symbolic link or junction (not a cloud file, which is also a reparse point).</summary>
    private static bool IsLink(FileSystemInfo entry)
    {
        try
        {
            return entry.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string UniqueFolder(string path)
    {
        var candidate = path;
        for (var i = 2; Directory.Exists(candidate) || File.Exists(candidate); i++)
        {
            candidate = $"{path} ({i})";
        }

        return candidate;
    }

    private static bool IsInside(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        var fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        return string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase) ||
               fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Keeps a name safe as one folder name.</summary>
    private static string Clean(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        return cleaned.Length == 0 ? "PC" : cleaned;
    }

    private sealed class Manifest
    {
        public string? CreatedBy { get; set; }
        public string? Computer { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public bool Complete { get; set; }
        public List<ManifestFolder> Folders { get; set; } = [];
    }

    private sealed class ManifestFolder
    {
        public string Id { get; set; } = string.Empty;
        public string? Label { get; set; }
        public long Files { get; set; }
        public long Bytes { get; set; }

        /// <summary>Files, folders and links that are not in the copy.</summary>
        public int LeftOut { get; set; }
    }
}
