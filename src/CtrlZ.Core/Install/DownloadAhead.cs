// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Collections.Concurrent;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Localization;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using CtrlZ.Core.WingetData;

namespace CtrlZ.Core.Install;

/// <summary>
/// Downloads the installers of the next apps while one app installs. Installing itself stays one app at a
/// time. Only files with a known SHA-256 are downloaded ahead (apps from winget's catalog, GitHub releases that
/// publish one, and links saved with one); every other app, and any download that fails here, is simply
/// downloaded when its turn comes.
/// </summary>
public sealed class DownloadAhead
{
    public const int DefaultParallel = 3;
    public const int MaxParallel = 10;
    private const string Suffix = ".ahead";

    private readonly AppPaths _paths;
    private readonly DownloadService _downloads;
    private readonly Func<string, CancellationToken, Task<WingetManifest?>> _findManifest;
    private readonly IAppLog _log;
    private readonly Func<int> _parallel;

    public DownloadAhead(
        AppPaths paths,
        DownloadService downloads,
        Func<string, CancellationToken, Task<WingetManifest?>> findManifest,
        IAppLog log,
        Func<int>? parallel = null)
    {
        _paths = paths;
        _downloads = downloads;
        _findManifest = findManifest;
        _log = log;
        _parallel = parallel ?? (() => DefaultParallel);
    }

    /// <summary>The Settings choice of install language; null or empty follows Windows.</summary>
    public Func<string?> Language { get; init; } = () => null;

    /// <summary>True when an administrator blocked winget's app list: nothing from it is downloaded.</summary>
    public Func<bool> IsCatalogBlocked { get; init; } = () => false;

    /// <summary>Winget ids already on this PC. They are not downloaded ahead: winget may have nothing to do for them.</summary>
    public Func<CancellationToken, Task<IReadOnlyCollection<string>>> InstalledIds { get; init; } =
        _ => Task.FromResult<IReadOnlyCollection<string>>([]);

    /// <summary>False when this PC has app sources of its own: winget may then choose another file than the public list names.</summary>
    public Func<CancellationToken, Task<bool>> UsesPublicCatalog { get; init; } = _ => Task.FromResult(true);

    /// <summary>Finds GitHub releases. Null leaves GitHub apps to their installer.</summary>
    public GitHubReleaseService? GitHub { get; init; }

    /// <summary>
    /// How long a release that was looked up is used again, so that pausing and resuming does not ask GitHub
    /// about every app once more. The installer looks again by itself when the release's file is gone.
    /// </summary>
    internal TimeSpan KeepReleases { get; init; } = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, (GitHubRelease Release, long At)> _releases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For an app that is tried again: its project may have published something else since.</summary>
    public void ForgetRelease(AppEntry app)
    {
        if (app.GitHubRepo is { } repository)
        {
            _releases.TryRemove(repository, out _);
        }
    }

    private GitHubRelease? KnownRelease(string repository) =>
        _releases.TryGetValue(repository, out var known) && Environment.TickCount64 - known.At < KeepReleases.TotalMilliseconds
            ? known.Release
            : null;

    /// <summary>An app whose turn came stops waiting for a download that received nothing for this long.</summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>No new download starts while this many bytes are downloaded or downloading and not yet installed.</summary>
    public long MostWaitingBytes { get; init; } = 4L * 1024 * 1024 * 1024;

    /// <summary>Space on the drive that downloading ahead never uses up.</summary>
    public long KeepFreeBytes { get; init; } = 10L * 1024 * 1024 * 1024;

    internal Func<string, long?> FreeSpace { get; init; } = folder =>
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null; // a network folder, for example
        }
    };

    /// <summary>Wait between looks at whether there is room again. Replaceable for tests.</summary>
    internal TimeSpan RoomCheck { get; init; } = TimeSpan.FromSeconds(1);

    public static int Clamp(int parallel) => Math.Clamp(parallel, 0, MaxParallel);

    /// <summary>Starts on <paramref name="apps"/>, given in install order. Null when it is off or there is nothing to do.</summary>
    public Run? Start(IEnumerable<AppEntry> apps, bool asAdministrator, CancellationToken cancellationToken)
    {
        var parallel = Clamp(_parallel());
        if (parallel == 0)
        {
            return null;
        }

        var blocked = IsCatalogBlocked();
        var jobs = apps.Where(app => CanPrepare(app, blocked)).DistinctBy(app => app.Id, StringComparer.Ordinal)
            .Select(app => new Job(app)).ToList();
        return jobs.Count == 0 ? null : new Run(this, jobs, parallel, asAdministrator, cancellationToken);
    }

    private bool CanPrepare(AppEntry app, bool catalogBlocked) => app.Source switch
    {
        AppSource.Winget or AppSource.MicrosoftStore =>
            !catalogBlocked && !string.IsNullOrWhiteSpace(app.PackageId) && !WingetSourceInstaller.IsStoreProduct(app),
        // Without a SHA-256 there is nothing to check the file against after it has waited on disk, and without
        // a file name the real one is only known from the server's answer.
        AppSource.DirectUrl => !string.IsNullOrWhiteSpace(app.DownloadUrl) && !string.IsNullOrWhiteSpace(app.ExpectedSha256) &&
                               Path.HasExtension(app.FileName),
        AppSource.GitHub => GitHub is not null && !string.IsNullOrWhiteSpace(app.GitHubRepo),
        _ => false
    };

    private static bool IsFromWinget(Job job) => job.App.Source is AppSource.Winget or AppSource.MicrosoftStore;

    /// <summary>
    /// Removes files downloaded ahead that nobody used, also those of a run that was cut off by a crash.
    /// Never call it with true while a run is active.
    /// </summary>
    /// <param name="finished">False keeps complete files, for a paused run that may be resumed.</param>
    public void RemoveFiles(bool finished)
    {
        try
        {
            if (!Directory.Exists(_paths.Downloads))
            {
                return;
            }

            foreach (var file in Directory.GetFiles(_paths.Downloads, "*" + Suffix + "*")
                         .Where(file => IsOurs(Path.GetFileName(file)) && (finished || !file.EndsWith(Suffix, StringComparison.Ordinal))))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The next run tries again.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The same.
        }
    }

    /// <summary>True when files downloaded ahead are on disk, finished or not.</summary>
    internal bool HasFiles()
    {
        try
        {
            return Directory.Exists(_paths.Downloads) &&
                   Directory.EnumerateFiles(_paths.Downloads, "*" + Suffix + "*").Any(file => IsOurs(Path.GetFileName(file)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A SHA-256 followed by our suffix, with or without the endings of an unfinished download.</summary>
    private static bool IsOurs(string name) =>
        name.Length >= 64 + Suffix.Length && name[..64].All(char.IsAsciiHexDigit) &&
        name[64..] is Suffix or Suffix + ".part" or Suffix + ".part.meta";

    internal sealed class Job(AppEntry app)
    {
        public AppEntry App { get; } = app;
        public bool Started { get; set; }

        /// <summary>
        /// The GitHub release that was looked up, whether its file could be downloaded or not. The installer
        /// uses it instead of asking again: without a token GitHub answers only 60 such questions an hour.
        /// </summary>
        public GitHubRelease? Release { get; set; }

        /// <summary>Its turn came, or it is not needed: never start it.</summary>
        public bool Claimed { get; set; }

        /// <summary>Nobody wants its file any more.</summary>
        public bool Abandoned { get; set; }

        /// <summary>Past the catalog lookup: bytes are being asked for.</summary>
        public bool Downloading { get; set; }

        /// <summary>All bytes are here and the SHA-256 is being computed: that takes a while and is not a stall.</summary>
        public bool Verifying { get; set; }

        public long Bytes { get; set; }
        public long StillNeeded { get; set; }
        public double? Fraction { get; set; }
        public long LastByteAt { get; set; } = Environment.TickCount64;
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource<PreparedDownload?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The downloads of one install run. Disposing stops them.</summary>
    public sealed class Run : IAsyncDisposable
    {
        private readonly DownloadAhead _owner;
        private readonly List<Job> _jobs;
        private readonly bool _asAdministrator;
        private readonly CancellationTokenSource _stop;
        private readonly HashSet<string> _hashes = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();
        private readonly Task _work;
        private volatile bool _useless;
        private int _ignored;
        private int _failedLookups;
        private int _failedReleaseLookups;

        internal Run(DownloadAhead owner, List<Job> jobs, int parallel, bool asAdministrator, CancellationToken cancellationToken)
        {
            _owner = owner;
            _jobs = jobs;
            _asAdministrator = asAdministrator;
            Parallel = parallel;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _work = Task.Run(() => WorkAsync(_stop.Token), CancellationToken.None);
        }

        public int Parallel { get; }

        /// <summary>Set when the run reached its end. A paused run keeps its finished files, so resuming does not download them again.</summary>
        public bool Finished { get; set; }

        /// <summary>
        /// The app's file if it was downloaded ahead. A download already under way is waited for, with its
        /// progress reported, unless it stalls; one that has not started is left to the installer. A GitHub
        /// release that was looked up is put into <paramref name="context"/> either way.
        /// </summary>
        public async Task<PreparedDownload?> TakeAsync(AppEntry app, InstallContext context, CancellationToken cancellationToken)
        {
            Job? job;
            lock (_gate)
            {
                job = _jobs.FirstOrDefault(candidate => candidate.App.Id == app.Id);
            }

            if (job is null)
            {
                return null;
            }

            try
            {
                return await TakeAsync(job, context, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    context.Release = job.App.Source == AppSource.GitHub ? job.Release ?? _owner.KnownRelease(job.App.GitHubRepo!) : null;
                }
            }
        }

        private async Task<PreparedDownload?> TakeAsync(Job job, InstallContext context, CancellationToken cancellationToken)
        {
            var app = job.App;
            var since = Environment.TickCount64;
            while (IsLookingUpRelease(job) && Environment.TickCount64 - since < _owner.GiveUpAfter.TotalMilliseconds)
            {
                // Asking a second time would use up GitHub's hourly limit.
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }

            lock (_gate)
            {
                job.Claimed = true;
                if (!job.Started)
                {
                    return null;
                }

                if (!job.Downloading && !job.Result.Task.IsCompleted)
                {
                    // Still reading the catalog: the installer is at least as fast.
                    Abandon(job);
                    return null;
                }

                job.LastByteAt = Math.Max(job.LastByteAt, Environment.TickCount64 - (long)(_owner.GiveUpAfter.TotalMilliseconds / 2));
            }

            while (!job.Result.Task.IsCompleted)
            {
                context.Report(app, InstallStatus.Downloading, CoreText.Get("DirectUrlSourceInstaller_DownloadingInstaller"), job.Fraction);
                await Task.WhenAny(job.Result.Task, Task.Delay(250, cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (!job.Result.Task.IsCompleted && !job.Verifying && Environment.TickCount64 - job.LastByteAt > _owner.GiveUpAfter.TotalMilliseconds)
                    {
                        Abandon(job);
                        _owner._log.Write(LogLevel.Warning, $"The download ahead for {app.Name} stalled; its installer downloads it instead.");
                        return null;
                    }
                }
            }

            var prepared = await job.Result.Task.ConfigureAwait(false);
            lock (_gate)
            {
                job.Bytes = 0;
            }

            if (prepared is not null)
            {
                context.Line(CoreText.Format("DownloadAhead_Ready", app.Name));
            }

            return prepared;
        }

        private bool IsLookingUpRelease(Job job)
        {
            lock (_gate)
            {
                job.Claimed = true;
                return job.App.Source == AppSource.GitHub && job.Started && job.Release is null && !job.Result.Task.IsCompleted;
            }
        }

        /// <summary>The app will not be installed in this run: its file no longer counts as waiting.</summary>
        public void Drop(AppEntry app)
        {
            lock (_gate)
            {
                if (_jobs.FirstOrDefault(candidate => candidate.App.Id == app.Id) is { } job)
                {
                    Abandon(job);
                    if (job.Result.Task is { IsCompletedSuccessfully: true, Result: { } prepared })
                    {
                        prepared.Discard();
                    }
                }
            }
        }

        /// <summary>Call inside the lock.</summary>
        private static void Abandon(Job job)
        {
            job.Claimed = true;
            job.Abandoned = true;
            job.Bytes = 0;
            job.StillNeeded = 0;
            job.Stop.CancelAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _work.ConfigureAwait(false);
            _stop.Dispose();
            _owner.RemoveFiles(finished: Finished);
        }

        private async Task WorkAsync(CancellationToken cancellationToken)
        {
            try
            {
                await SkipInstalledAsync(cancellationToken).ConfigureAwait(false);
                await Task.WhenAll(Enumerable.Range(0, Parallel).Select(_ => WorkerAsync(cancellationToken))).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The run ended or was paused.
            }
            catch (Exception ex)
            {
                _owner._log.Write(LogLevel.Warning, "Downloading ahead stopped; each app is downloaded when its turn comes.", ex);
            }
            finally
            {
                // Nobody may wait for a download that will never come.
                foreach (var job in _jobs)
                {
                    job.Result.TrySetResult(null);
                }
            }
        }

        private async Task SkipInstalledAsync(CancellationToken cancellationToken)
        {
            if (!_jobs.Any(IsFromWinget))
            {
                return;
            }

            IReadOnlyCollection<string> installed;
            try
            {
                if (!await _owner.UsesPublicCatalog(cancellationToken).ConfigureAwait(false))
                {
                    lock (_gate)
                    {
                        foreach (var job in _jobs.Where(IsFromWinget))
                        {
                            job.Claimed = true;
                        }
                    }

                    return;
                }

                installed = await _owner.InstalledIds(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _owner._log.Write(LogLevel.Warning, $"Installed apps could not be listed before downloading ahead: {ex.Message}");
                return;
            }

            var ids = installed.ToHashSet(StringComparer.OrdinalIgnoreCase);
            lock (_gate)
            {
                foreach (var job in _jobs.Where(job => IsFromWinget(job) && ids.Contains(job.App.PackageId!)))
                {
                    job.Claimed = true;
                }
            }
        }

        private async Task WorkerAsync(CancellationToken cancellationToken)
        {
            while (!_useless)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Job? job = null;
                var room = HasRoom();
                lock (_gate)
                {
                    var next = _jobs.FirstOrDefault(candidate => !candidate.Started && !candidate.Claimed);
                    if (next is null)
                    {
                        return;
                    }

                    if (room)
                    {
                        job = next;
                        job.Started = true;
                    }
                }

                if (job is null)
                {
                    await Task.Delay(_owner.RoomCheck, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                PreparedDownload? prepared = null;
                try
                {
                    prepared = await PrepareAsync(job, cancellationToken).ConfigureAwait(false);
                    lock (_gate)
                    {
                        _failedLookups = 0;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    // Abandoned, too large for the drive, or the catalog did not answer in time.
                    lock (_gate)
                    {
                        if (!job.Downloading && !job.Abandoned && ++_failedLookups >= 2)
                        {
                            _useless = true;
                        }
                    }
                }
                catch (WingetCatalogException ex)
                {
                    _owner._log.Write(LogLevel.Warning, $"{job.App.Name} could not be looked up for downloading ahead: {ex.Message}");
                    lock (_gate)
                    {
                        if (++_failedLookups >= 2)
                        {
                            _useless = true; // the catalog is out of reach; do not ask it for every app
                        }
                    }
                }
                catch (Exception ex)
                {
                    // The installer tries again itself, and reports a real problem on the app's own row.
                    _owner._log.Write(LogLevel.Warning, $"{job.App.Name} could not be downloaded ahead: {ex.Message}");
                    lock (_gate)
                    {
                        if (job.App.Source == AppSource.GitHub && job.Release is null && !IsAboutThisRepository(ex) && ++_failedReleaseLookups >= 2)
                        {
                            // Out of reach or over its hourly limit: keep what is left of it for the installers.
                            foreach (var other in _jobs.Where(other => other.App.Source == AppSource.GitHub && !other.Started))
                            {
                                other.Claimed = true;
                            }
                        }
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        job.StillNeeded = 0;
                        if (prepared is null || job.Abandoned)
                        {
                            job.Bytes = 0;
                        }

                        job.Result.TrySetResult(prepared);
                        if (job.Abandoned)
                        {
                            prepared?.Discard();
                        }
                    }
                }
            }
        }

        /// <summary>No such project, no release in it, or a name that is not one: says nothing about the other apps.</summary>
        private static bool IsAboutThisRepository(Exception ex) =>
            ex is ArgumentException || ex.InnerException is DownloadException { StatusCode: 404 };

        private bool HasRoom()
        {
            lock (_gate)
            {
                if (_jobs.Sum(job => job.Bytes) >= _owner.MostWaitingBytes)
                {
                    return false;
                }
            }

            return _owner.FreeSpace(_owner._paths.Downloads) is not { } free || free > _owner.KeepFreeBytes;
        }

        private async Task<PreparedDownload?> PrepareAsync(Job job, CancellationToken cancellationToken)
        {
            var app = job.App;
            string url, sha256;
            string? packageId = null, version = null;
            if (app.Source == AppSource.DirectUrl)
            {
                (url, sha256) = (app.DownloadUrl!, app.ExpectedSha256!);
            }
            else if (app.Source == AppSource.GitHub)
            {
                if (await FindAssetAsync(job, cancellationToken).ConfigureAwait(false) is not { } found)
                {
                    return null;
                }

                (url, sha256) = found;
            }
            else
            {
                // The same choices WingetSourceInstaller and WingetDirectInstaller make.
                var culture = InstallLanguage.For(app.InstallLanguage, _owner.Language());
                var manifest = InstallLanguage.LanguagePackage(app.PackageId!, culture) is { } localized
                    ? await _owner._findManifest(localized, cancellationToken).ConfigureAwait(false)
                    : null;
                manifest ??= await _owner._findManifest(app.PackageId!, cancellationToken).ConfigureAwait(false);

                // winget streams MSIX packages instead of downloading them first.
                if (manifest?.Choose(culture: culture, asAdministrator: _asAdministrator) is not { } installer || installer.Type is "msix" or "appx")
                {
                    return null;
                }

                (url, sha256, packageId, version) = (installer.Url, installer.Sha256, manifest.PackageId, manifest.Version);
            }

            sha256 = DownloadService.NormalizeHash(sha256);
            if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit))
            {
                return null;
            }

            lock (_gate)
            {
                // Two entries for the same file would write to the same place at the same time.
                if (job.Abandoned || !_hashes.Add(sha256))
                {
                    return null;
                }

                job.Downloading = true;
                job.Verifying = true; // a file kept from a paused run is checked first
                job.LastByteAt = Environment.TickCount64;
            }

            var name = sha256 + Suffix;
            var file = Path.Combine(_owner._paths.Downloads, name);
            if (await IsCompleteAsync(file, sha256, cancellationToken).ConfigureAwait(false))
            {
                // Left by a run that was paused or cut off.
                lock (_gate)
                {
                    job.Bytes = new FileInfo(file).Length;
                }
            }
            else
            {
                lock (_gate)
                {
                    job.Verifying = false;
                    job.LastByteAt = Environment.TickCount64;
                }

                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, job.Stop.Token);
                var sized = false;
                await _owner._downloads.DownloadAsync(url, name, sha256, new Direct(progress =>
                {
                    lock (_gate)
                    {
                        if (job.Abandoned)
                        {
                            return;
                        }

                        job.LastByteAt = Environment.TickCount64;
                        job.Bytes = Math.Max(progress.TotalBytes ?? 0, progress.DownloadedBytes);
                        job.StillNeeded = Math.Max(0, job.Bytes - progress.DownloadedBytes);
                        job.Fraction = progress.Fraction;
                        job.Verifying = progress.Fraction >= 1;

                        // What every running download still has to write counts, not only this one's part.
                        var free = _owner.FreeSpace(_owner._paths.Downloads);
                        var fits = free is null || (sized
                            ? free > _owner.KeepFreeBytes / 2
                            : free - _jobs.Sum(other => other.StillNeeded) >= _owner.KeepFreeBytes);
                        sized |= progress.TotalBytes is not null;
                        if (!fits)
                        {
                            job.StillNeeded = 0;
                            job.Stop.CancelAsync();
                        }
                    }
                }), stop.Token).ConfigureAwait(false);
            }

            return new PreparedDownload(file, url, sha256, packageId, version, () =>
            {
                // Once can be a newer version behind the same link; twice means winget looks somewhere else.
                if (Interlocked.Increment(ref _ignored) == 2)
                {
                    _useless = true;
                    _owner._log.Write(LogLevel.Warning, "winget did not use files that were downloaded ahead; no more are downloaded ahead in this run.");
                }
            });
        }

        /// <summary>The same choices GitHubSourceInstaller makes; null when it would have nothing to check the file against, or refuse it.</summary>
        private async Task<(string Url, string Sha256)?> FindAssetAsync(Job job, CancellationToken cancellationToken)
        {
            var github = _owner.GitHub!;
            var repository = job.App.GitHubRepo!;
            var release = _owner.KnownRelease(repository);
            if (release is null)
            {
                release = await github.GetLatestAsync(repository, cancellationToken).ConfigureAwait(false);
                _owner._releases[repository] = (release, Environment.TickCount64);
            }

            lock (_gate)
            {
                job.Release = release;
                _failedReleaseLookups = 0;
            }

            if (github.ChooseInstallAsset(release, job.App) is not { } asset)
            {
                return null;
            }

            var published = !string.IsNullOrWhiteSpace(asset.Sha256)
                ? asset.Sha256
                : (await github.GetPublishedChecksumAsync(release, asset, cancellationToken).ConfigureAwait(false))?.Sha256;
            var saved = string.IsNullOrWhiteSpace(job.App.ExpectedSha256) ? null : DownloadService.NormalizeHash(job.App.ExpectedSha256);
            if (published is not null && saved is not null && !saved.Equals(published, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return (published ?? saved) is { } sha256 ? (asset.DownloadUrl, sha256) : null;
        }

        private static async Task<bool> IsCompleteAsync(string file, string sha256, CancellationToken cancellationToken)
        {
            try
            {
                return File.Exists(file) &&
                       (await FileUtil.Sha256Async(file, cancellationToken).ConfigureAwait(false)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>Reports at once on the download's own thread; Progress&lt;T&gt; may deliver late and out of order.</summary>
    private sealed class Direct(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => report(value);
    }
}
