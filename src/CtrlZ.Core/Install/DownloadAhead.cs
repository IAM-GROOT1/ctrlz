// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Localization;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using CtrlZ.Core.WingetData;

namespace CtrlZ.Core.Install;

/// <summary>
/// Downloads the installers of the next apps while one app installs. Installing itself stays one app at a
/// time. Only files with a known SHA-256 are downloaded ahead (apps from winget's catalog, and links saved
/// with one); every other app, and any download that fails here, is simply downloaded when its turn comes.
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

    private static bool CanPrepare(AppEntry app, bool catalogBlocked) => app.Source switch
    {
        AppSource.Winget or AppSource.MicrosoftStore =>
            !catalogBlocked && !string.IsNullOrWhiteSpace(app.PackageId) && !WingetSourceInstaller.IsStoreProduct(app),
        // Without a SHA-256 there is nothing to check the file against after it has waited on disk, and without
        // a file name the real one is only known from the server's answer.
        AppSource.DirectUrl => !string.IsNullOrWhiteSpace(app.DownloadUrl) && !string.IsNullOrWhiteSpace(app.ExpectedSha256) &&
                               Path.HasExtension(app.FileName),
        _ => false
    };

    internal sealed class Job(AppEntry app)
    {
        public AppEntry App { get; } = app;
        public bool Started { get; set; }

        /// <summary>Its turn came, or it is not needed: never start it.</summary>
        public bool Claimed { get; set; }

        public long Bytes { get; set; }
        public double? Fraction { get; set; }
        public TaskCompletionSource<PreparedDownload?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The downloads of one install run. Disposing stops them and removes the files nobody used.</summary>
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

        /// <summary>
        /// The app's file if it was downloaded ahead. A download already under way is waited for, with its
        /// progress reported; one that has not started is left to the installer.
        /// </summary>
        public async Task<PreparedDownload?> TakeAsync(AppEntry app, InstallContext context, CancellationToken cancellationToken)
        {
            Job? job;
            lock (_gate)
            {
                job = _jobs.FirstOrDefault(candidate => candidate.App.Id == app.Id);
                if (job is null)
                {
                    return null;
                }

                job.Claimed = true;
                if (!job.Started)
                {
                    return null;
                }
            }

            while (!job.Result.Task.IsCompleted)
            {
                context.Report(app, InstallStatus.Downloading, CoreText.Get("DirectUrlSourceInstaller_DownloadingInstaller"), job.Fraction);
                await Task.WhenAny(job.Result.Task, Task.Delay(250, cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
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

        /// <summary>The app will not be installed in this run: its file no longer counts as waiting.</summary>
        public void Drop(AppEntry app)
        {
            lock (_gate)
            {
                if (_jobs.FirstOrDefault(candidate => candidate.App.Id == app.Id) is { } job)
                {
                    job.Claimed = true;
                    job.Bytes = 0;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _work.ConfigureAwait(false);
            _stop.Dispose();
            foreach (var file in Leftovers())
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

        private IReadOnlyList<string> Leftovers()
        {
            try
            {
                // Also what a run that was cut off (a crash, a power cut) left behind.
                return Directory.Exists(_owner._paths.Downloads)
                    ? Directory.GetFiles(_owner._paths.Downloads, "*" + Suffix + "*")
                        .Where(file => IsOurs(Path.GetFileName(file))).ToList()
                    : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }

        /// <summary>A SHA-256 followed by our suffix, with or without the endings of an unfinished download.</summary>
        private static bool IsOurs(string name) =>
            name.Length >= 64 + Suffix.Length && name[..64].All(char.IsAsciiHexDigit) &&
            name[64..] is Suffix or Suffix + ".part" or Suffix + ".part.meta";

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
            if (_jobs.All(job => job.App.Source == AppSource.DirectUrl))
            {
                return;
            }

            IReadOnlyCollection<string> installed;
            try
            {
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
                foreach (var job in _jobs.Where(job => job.App.Source != AppSource.DirectUrl && ids.Contains(job.App.PackageId!)))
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
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // The installer tries again itself, and reports a real problem on the app's own row.
                    _owner._log.Write(LogLevel.Warning, $"{job.App.Name} could not be downloaded ahead: {ex.Message}");
                }
                finally
                {
                    if (prepared is null)
                    {
                        lock (_gate)
                        {
                            job.Bytes = 0;
                        }
                    }

                    job.Result.TrySetResult(prepared);
                }
            }
        }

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
                if (!_hashes.Add(sha256))
                {
                    return null;
                }
            }

            var name = sha256 + Suffix;
            var file = Path.Combine(_owner._paths.Downloads, name);
            using var tooLarge = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var checkedSpace = false;
            await _owner._downloads.DownloadAsync(url, name, sha256, new Direct(progress =>
            {
                lock (_gate)
                {
                    job.Bytes = Math.Max(progress.TotalBytes ?? 0, progress.DownloadedBytes);
                    job.Fraction = progress.Fraction;
                }

                if (!checkedSpace && progress.TotalBytes is { } total)
                {
                    checkedSpace = true;
                    if (_owner.FreeSpace(_owner._paths.Downloads) is { } free && free + progress.DownloadedBytes - total < _owner.KeepFreeBytes)
                    {
                        tooLarge.Cancel();
                    }
                }
            }), tooLarge.Token).ConfigureAwait(false);

            return new PreparedDownload(file, url, sha256, packageId, version, () =>
            {
                _useless = true;
                _owner._log.Write(LogLevel.Warning, "winget did not use a file that was downloaded ahead; no more are downloaded ahead in this run.");
            });
        }
    }

    /// <summary>Reports at once on the download's own thread; Progress&lt;T&gt; may deliver late and out of order.</summary>
    private sealed class Direct(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => report(value);
    }
}
