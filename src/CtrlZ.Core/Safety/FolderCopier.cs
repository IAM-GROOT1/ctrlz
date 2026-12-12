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

    /// <summary>The first files and folders that could not be copied, so the user can look at them.</summary>
    public IReadOnlyList<string> NotCopied { get; init; } = [];
}

/// <summary>A finished copy or put-back.</summary>
public sealed record FolderCopyReport(string Destination, IReadOnlyList<FolderCopyResult> Folders, bool Cancelled)
{
    public long Files => Folders.Sum(folder => folder.Files);
    public long Bytes => Folders.Sum(folder => folder.Bytes);
    public int Skipped => Folders.Sum(folder => folder.Skipped);
    public int Failed => Folders.Sum(folder => folder.Failed);
    public int OnlineOnly => Folders.Sum(folder => folder.OnlineOnly);
}

/// <summary>
/// Copies personal folders (Desktop, Documents, Pictures…) to another drive before Windows is
/// reinstalled, and puts them back afterwards. It never deletes and never overwrites: a copy goes
/// into a new folder, and putting back skips every file that already exists. Links and junctions
/// are not followed, and cloud files that are not on this PC (OneDrive "online-only") are skipped
/// rather than downloaded, because they are safe in the cloud already.
/// </summary>
public sealed class FolderCopier
{
    /// <summary>The file in a copy that says what is in it, so putting back knows the folders.</summary>
    public const string ManifestName = "ctrlz-folders.json";

    private const FileAttributes OnlineOnlyMask = (FileAttributes)0x00400000 /* RECALL_ON_DATA_ACCESS */ |
                                                  (FileAttributes)0x00040000 /* RECALL_ON_OPEN */ |
                                                  FileAttributes.Offline;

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

        var full = Path.GetFullPath(destination);
        if (string.Equals(Path.GetPathRoot(full), Path.GetPathRoot(windowsDrive), StringComparison.OrdinalIgnoreCase))
        {
            return "windows-drive";
        }

        return folders.Any(folder => IsInside(full, folder.Source)) ? "inside-source" : null;
    }

    /// <summary>
    /// How many bytes a copy of <paramref name="folder"/> would take: the files that are on this PC,
    /// without links, junctions or online-only cloud files (the same ones <see cref="Copy"/> skips).
    /// </summary>
    public static long Measure(string folder, CancellationToken cancellationToken = default)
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
                else
                {
                    total += ((FileInfo)entry).Length;
                }
            }
        }

        return total;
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
        var results = new List<FolderCopyResult>();
        var tally = new Tally(progress);
        var cancelled = false;
        try
        {
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var into = Path.Combine(target, Clean(folder.Id));
                CopyTree(folder, folder.Source, into, overwriteNothingExisting: false, tally, results, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            WriteManifest(target, computerName, results, cancelled);
        }

        return new FolderCopyReport(target, results, cancelled);
    }

    /// <summary>The folders a copy holds, from its manifest; empty if the folder is not a CTRL+Z copy.</summary>
    public static IReadOnlyList<FolderToCopy> ReadCopy(string copyFolder)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(copyFolder, ManifestName)));
            return (manifest?.Folders ?? [])
                .Where(folder => !string.IsNullOrWhiteSpace(folder.Id))
                .Select(folder => new FolderToCopy(folder.Id, folder.Label ?? folder.Id, Path.Combine(copyFolder, Clean(folder.Id))))
                .Where(folder => Directory.Exists(folder.Source))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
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
        try
        {
            foreach (var folder in ReadCopy(copyFolder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (targets.TryGetValue(folder.Id, out var into) && !string.IsNullOrWhiteSpace(into))
                {
                    CopyTree(folder, folder.Source, into, overwriteNothingExisting: true, tally, results, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        return new FolderCopyReport(copyFolder, results, cancelled);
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
        Tally tally,
        List<FolderCopyResult> results,
        CancellationToken cancellationToken)
    {
        long files = 0, bytes = 0;
        int skipped = 0, failed = 0, onlineOnly = 0;
        var notCopied = new List<string>();
        void Skip(string path)
        {
            skipped++;
            failed++;
            if (notCopied.Count < MostNotCopiedListed)
            {
                notCopied.Add(path);
            }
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
                Directory.CreateDirectory(to);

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
                    // (OneDrive files are reparse points too, but not links, so they are copied.) Not
                    // counted as skipped: Windows puts such links in Documents ("My Music"…) itself.
                    if (IsLink(entry))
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

                    var length = ((FileInfo)entry).Length;
                    if (overwriteNothingExisting && File.Exists(destination))
                    {
                        skipped++;
                        tally.FileDone(length, copied: false);
                        continue;
                    }

                    var copied = false;
                    try
                    {
                        FileCopyWithProgress.Copy(entry.FullName, destination, tally.Within, cancellationToken);
                        copied = true;
                        files++;
                        bytes += length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // One unreadable file is skipped. A full or unplugged drive stops the copy:
                        // going on would skip every file that is left and still look finished.
                        if ((ex.HResult & 0xFFFF) is DiskFull or HandleDiskFull || !Directory.Exists(to))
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
            results.Add(new FolderCopyResult(folder.Id, folder.Label, source, target, files, bytes, skipped, onlineOnly) { Failed = failed, NotCopied = notCopied });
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

    private void WriteManifest(string target, string computerName, IReadOnlyList<FolderCopyResult> results, bool cancelled)
    {
        var manifest = new Manifest
        {
            CreatedBy = "CTRL+Z",
            Computer = computerName,
            CreatedAt = _now(),
            Complete = !cancelled,
            Folders = results.Select(result => new ManifestFolder { Id = result.Id, Label = result.Label, Files = result.Files, Bytes = result.Bytes }).ToList()
        };
        try
        {
            File.WriteAllText(Path.Combine(target, ManifestName), JsonSerializer.Serialize(manifest, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The copied files are still there; only putting back from inside CTRL+Z needs this.
        }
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
    }
}
