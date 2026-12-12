// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.App.Localization;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CtrlZ.App.Services;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Safety;

namespace CtrlZ.App.ViewModels;

/// <summary>
/// The "Ready to wipe?" page: a read-only pass/warning/fail report with a re-scan button, the
/// folder copy (see KeepFiles), and a link to drift detection.
/// </summary>
public sealed partial class ReadinessViewModel : PageViewModelBase
{
    private static string NoScanSummary => Loc.Get("Readiness_NoScanSummary");

    private readonly AppServices _services;
    private readonly DialogService _dialogs;
    private readonly MainViewModel _main;
    private readonly SafetyStateStore _stateStore;
    private readonly ReadinessScanner _scanner;

    private CancellationTokenSource? _cts;

    public ReadinessViewModel(AppServices services, DialogService dialogs, MainViewModel main)
        : base(Loc.Get("Readiness_ReadyToWipe"), Loc.Get("Readiness_WhatACleanInstallWould"))
    {
        _services = services;
        _dialogs = dialogs;
        _main = main;
        _stateStore = new SafetyStateStore(
            Path.Combine(services.Paths.State, "safety-state.json"),
            services.Log);

        // The scanner logs a counts-only summary itself; the page adds nothing path-bearing.
        _scanner = new ReadinessScanner(log: services.Log);
    }

    public ObservableCollection<ReadinessRow> Rows { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanKeep))]
    private bool _isScanning;

    /// <summary>How far the check is, 0 to 100.</summary>
    [ObservableProperty]
    private double _scanProgress;

    [ObservableProperty]
    private string _statusLine = Loc.Get("Readiness_RunACheckToSee");

    [ObservableProperty]
    private string _summaryTitle = Loc.Get("Readiness_NotCheckedYet");

    [ObservableProperty]
    private string _summaryDetail = NoScanSummary;

    [ObservableProperty]
    private ReadinessStatus _overallStatus = ReadinessStatus.Pass;

    [ObservableProperty]
    private int _passCount;

    [ObservableProperty]
    private int _warningCount;

    [ObservableProperty]
    private int _failCount;

    public bool HasRows => Rows.Count > 0;

    public bool CanCancel => IsScanning;

    public string CountsText =>
        Loc.Format("Readiness_FineToCheckNeedingAction", PassCount, WarningCount, FailCount);

    public override async Task ActivateAsync()
    {
        if (Rows.Count == 0 && !IsScanning)
        {
            await ScanAsync();
        }
    }

    partial void OnIsScanningChanged(bool value) => OnPropertyChanged(nameof(CanCancel));

    partial void OnPassCountChanged(int value) => NotifyCounts();

    partial void OnWarningCountChanged(int value) => NotifyCounts();

    partial void OnFailCountChanged(int value) => NotifyCounts();

    private void NotifyCounts() => OnPropertyChanged(nameof(CountsText));

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (IsScanning)
        {
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        IsScanning = true;
        StatusLine = Loc.Get("Readiness_Scanning");
        ScanProgress = 0;
        Rows.Clear();
        OnPropertyChanged(nameof(HasRows));

        try
        {
            // The loading view has to be on screen before any work starts.
            await LetWindowDrawAsync();

            // Off the window's thread: asking Windows about its drives and folders can take seconds
            // when a hard disk is asleep.
            var token = _cts.Token;
            var request = await Task.Run(() => BuildRequestAsync(token), token);
            ShowKeepFolders(request.UserFolders);
            var progress = new Progress<ReadinessProgress>(update =>
            {
                if (IsScanning)
                {
                    StatusLine = Loc.Format("Readiness_Scanning2", update.Step, update.Index, update.Total);
                    ScanProgress = 100.0 * update.Index / Math.Max(1, update.Total);
                }
            });

            var report = await _scanner.ScanAsync(request, progress, _cts.Token);
            await ApplyReportAsync(report, _cts.Token);
            StatusLine = Loc.Get("Readiness_CheckComplete");
        }
        catch (OperationCanceledException)
        {
            StatusLine = Loc.Get("Readiness_CheckCancelled");
            Rows.Clear();
            RefreshSummary();
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Error, "The readiness check failed. " + LogPrivacy.Describe(ex));
            StatusLine = Loc.Get("Readiness_TheCheckCouldNotFinish");
            _dialogs.Error(Loc.Get("Readiness_TheCheckCouldNotFinish2") + ex.Message);
        }
        finally
        {
            IsScanning = false;
            OnPropertyChanged(nameof(HasRows));
        }
    }

    [RelayCommand]
    private void CancelScan() => _cts?.Cancel();

    [RelayCommand]
    private void OpenDrift() => _dialogs.ShowDrift(_services, _main);

    private async Task ApplyReportAsync(ReadinessReport report, CancellationToken cancellationToken)
    {
        // Drawing every card in one go holds up the window, so they are added a few at a time.
        const int cardsAtOnce = 3;
        foreach (var check in report.Checks)
        {
            Rows.Add(new ReadinessRow(check));
            if (Rows.Count % cardsAtOnce == 0)
            {
                await LetWindowDrawAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        RefreshSummary();
    }

    /// <summary>Gives the window time to draw and to handle clicks before the next piece of work.</summary>
    private static async Task LetWindowDrawAsync()
    {
        if (Dispatcher.FromThread(Thread.CurrentThread) is not null)
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
    }

    private void RefreshSummary()
    {
        PassCount = Rows.Count(row => row.Status == ReadinessStatus.Pass);
        WarningCount = Rows.Count(row => row.Status == ReadinessStatus.Warning);
        FailCount = Rows.Count(row => row.Status == ReadinessStatus.Fail);

        OverallStatus = FailCount > 0 ? ReadinessStatus.Fail
            : WarningCount > 0 ? ReadinessStatus.Warning
            : ReadinessStatus.Pass;

        if (Rows.Count == 0)
        {
            SummaryTitle = Loc.Get("Readiness_NotCheckedYet");
            SummaryDetail = NoScanSummary;
        }
        else
        {
            // Only warnings and failures need action; a passing row should not be counted as
            // something to look at, even though it still appears in the list.
            var needing = WarningCount + FailCount;
            SummaryTitle = needing == 0
                ? Loc.Format("Readiness_ReadyToWipeAllItems", Rows.Count)
                : Loc.Plural("Readiness_NeedAttention", needing);
            SummaryDetail = Loc.Get("Readiness_NothingHereIsUploadedAnd");
        }

        OnPropertyChanged(nameof(HasRows));
    }

    private async Task<ReadinessRequest> BuildRequestAsync(CancellationToken cancellationToken)
    {
        var environment = SafetyEnvironment.Detect();
        var settings = _services.State.Settings;
        var profile = _services.State.ActiveProfile;

        return new ReadinessRequest
        {
            Environment = environment,
            BackupFolder = settings.LastBackupFolder,
            BackupWarningDays = settings.BackupWarningDays,
            UserFolders = BuildUserFolders(environment),
            FolderCopies = _stateStore.Load().FolderCopies.ToList(),
            Browsers = await DetectBrowsersAsync(cancellationToken),
            ProfileUpdatedUtc = profile.UpdatedUtc,
            ProfileAppCount = profile.Apps.Count
        };
    }

    private static List<UserFolder> BuildUserFolders(SafetyEnvironment environment)
    {
        var folders = new List<UserFolder>();

        // The id stays English so folders copied earlier are still recognised after the
        // language changes; only the label is translated.
        void Add(string id, string label, string path)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                folders.Add(new UserFolder(label, path, Id: id) { Exists = Directory.Exists(path) });
            }
        }

        Add("Desktop", Loc.Get("Readiness_Desktop"), SafeFolder(Environment.SpecialFolder.Desktop));
        Add("Documents", Loc.Get("Readiness_Documents"), SafeFolder(Environment.SpecialFolder.MyDocuments));
        Add("Downloads", Loc.Get("Readiness_Downloads"), Path.Combine(environment.HomeDirectory, "Downloads"));
        Add("Pictures", Loc.Get("Readiness_Pictures"), SafeFolder(Environment.SpecialFolder.MyPictures));
        Add("Videos", Loc.Get("Readiness_Videos"), SafeFolder(Environment.SpecialFolder.MyVideos));
        Add("Music", Loc.Get("Readiness_Music"), SafeFolder(Environment.SpecialFolder.MyMusic));

        // Other fixed drives get a deliberately shallow look: listing a whole drive in full
        // is slow and the point is only to say "there is a lot here, and it is not backed up".
        var quickLook = new FolderUsageOptions
        {
            MaxDepth = 2,
            MaxFiles = 5_000,
            MaxDuration = TimeSpan.FromSeconds(5)
        };

        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? string.Empty;
        foreach (var drive in environment.FixedDrives)
        {
            var root = Path.GetPathRoot(drive) ?? drive;
            if (string.Equals(root, systemDrive, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            folders.Add(new UserFolder(Loc.Format("Readiness_Drive", root.TrimEnd('\\')), root, quickLook, Id: $"Drive {root.TrimEnd('\\')}"));
        }

        return folders;
    }

    private static string SafeFolder(Environment.SpecialFolder folder)
    {
        try
        {
            return Environment.GetFolderPath(folder);
        }
        catch
        {
            return string.Empty;
        }
    }

    private async Task<IReadOnlyList<DetectedBrowserSummary>> DetectBrowsersAsync(CancellationToken cancellationToken)
    {
        try
        {
            var detected = await _services.BrowserDetector.DetectAsync(
                _services.State.Settings.CustomBrowserUserDataPath,
                cancellationToken);
            return detected
                .Select(browser => new DetectedBrowserSummary(browser.DisplayName, browser.Profiles.Count))
                .ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _services.Log.Write(
                LogLevel.Warning,
                "Browser detection failed during the readiness check. " + LogPrivacy.Describe(ex));
            return [];
        }
    }
}
