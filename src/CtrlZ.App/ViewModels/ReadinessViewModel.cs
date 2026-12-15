// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CtrlZ.App.Localization;
using CtrlZ.App.Services;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Safety;

namespace CtrlZ.App.ViewModels;

/// <summary>
/// The "Ready to wipe" page. Its main part copies personal folders to a drive that stays, in three
/// steps (see KeepFiles). Below that it lists what else a reinstall removes: browsers, the app list,
/// games, keys. This file is the check that finds all of it; it only reads.
/// </summary>
public sealed partial class ReadinessViewModel : PageViewModelBase
{
    private readonly AppServices _services;
    private readonly DialogService _dialogs;
    private readonly MainViewModel _main;
    private readonly SafetyStateStore _stateStore;
    private readonly ReadinessScanner _scanner;

    private CancellationTokenSource? _cts;
    private bool _isChecking;

    public ReadinessViewModel(AppServices services, DialogService dialogs, MainViewModel main)
        : base(Loc.Get("Main_ReadyToWipe"), Loc.Get("Readiness_WhatACleanInstallWould"))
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

    /// <summary>What a reinstall removes besides the folders.</summary>
    public ObservableCollection<ReadinessRow> Rows { get; } = new();

    public bool HasRows => Rows.Count > 0;

    /// <summary>True while the check the user is waiting for runs; the loading view covers the page.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanKeep), nameof(ShowSteps), nameof(ShowNotChecked))]
    private bool _isScanning;

    /// <summary>How far the check is, 0 to 100.</summary>
    [ObservableProperty]
    private double _scanProgress;

    [ObservableProperty]
    private string _statusLine = Loc.Get("Readiness_RunACheckToSee");

    public override async Task ActivateAsync()
    {
        if (Rows.Count == 0 && !_isChecking)
        {
            await ScanAsync();
        }
    }

    [RelayCommand]
    private Task ScanAsync() => CheckAsync(showLoading: true);

    [RelayCommand]
    private void CancelScan() => _cts?.Cancel();

    [RelayCommand]
    private void OpenDrift() => _dialogs.ShowDrift(_services, _main);

    [RelayCommand]
    private Task OpenBrowsersAsync() => _main.NavigateToAsync("browsers");

    /// <param name="showLoading">False after a copy, when only the notes on the page change.</param>
    private async Task CheckAsync(bool showLoading)
    {
        if (_isChecking)
        {
            return;
        }

        _isChecking = true;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        StatusLine = Loc.Get("Readiness_Scanning");
        ScanProgress = 0;
        IsScanning = showLoading;

        try
        {
            // The loading view has to be on screen before any work starts.
            await LetWindowDrawAsync();

            // Off the window's thread: asking Windows about its drives and folders can take seconds
            // when a hard disk is asleep.
            var request = await Task.Run(() => BuildRequestAsync(token), token);
            if (showLoading)
            {
                ShowKeepFolders(request.UserFolders);
            }

            var progress = new Progress<ReadinessProgress>(update =>
            {
                if (_isChecking)
                {
                    StatusLine = Loc.Format("Readiness_Scanning2", update.Step, update.Index, update.Total);
                    ScanProgress = 100.0 * update.Index / Math.Max(1, update.Total);
                }
            });

            var report = await _scanner.ScanAsync(request, progress, token);
            ShowCopiesMade(request, report);
            IsScanning = false;
            await ShowOthersAsync(report, token);
        }
        catch (OperationCanceledException)
        {
            StatusLine = Loc.Get("Readiness_CheckCancelled");
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Error, "The readiness check failed. " + LogPrivacy.Describe(ex));
            StatusLine = Loc.Get("Readiness_TheCheckCouldNotFinish");
            _dialogs.Error(Loc.Get("Readiness_TheCheckCouldNotFinish2") + ex.Message);
        }
        finally
        {
            _isChecking = false;
            IsScanning = false;
        }

        if (showLoading && !token.IsCancellationRequested)
        {
            await MeasureFoldersAsync();
        }
    }

    private async Task ShowOthersAsync(ReadinessReport report, CancellationToken cancellationToken)
    {
        // Drawing every row in one go holds up the window, so they are added a few at a time.
        const int rowsAtOnce = 3;
        Rows.Clear();
        var others = report.Checks
            .Where(check => !check.Id.StartsWith("folder.", StringComparison.Ordinal))
            .OrderByDescending(check => check.Status);
        foreach (var check in others)
        {
            Rows.Add(new ReadinessRow(check));
            OnPropertyChanged(nameof(HasRows));
            if (Rows.Count % rowsAtOnce == 0)
            {
                await LetWindowDrawAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>Gives the window time to draw and to handle clicks before the next piece of work.</summary>
    private static async Task LetWindowDrawAsync()
    {
        if (Dispatcher.FromThread(Thread.CurrentThread) is not null)
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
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

        // The id stays English so folders copied earlier are still recognised after the language
        // changes; only the label is translated.
        void Add(string id, string label, string path)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                var exists = Directory.Exists(path);
                var erased = !exists || CopyDrives.IsOnWindowsDrive(path, Environment.SystemDirectory);
                folders.Add(new UserFolder(label, path, Id: id)
                {
                    Exists = exists,
                    OnWindowsDrive = erased,
                    Risk = erased ? CopyRisk.None : CopyDrives.RiskOf(path, Environment.SystemDirectory)
                });
            }
        }

        Add("Desktop", Loc.Get("Readiness_Desktop"), SafeFolder(Environment.SpecialFolder.Desktop));
        Add("Documents", Loc.Get("Readiness_Documents"), SafeFolder(Environment.SpecialFolder.MyDocuments));
        Add("Downloads", Loc.Get("Readiness_Downloads"), environment.Downloads);
        Add("Pictures", Loc.Get("Readiness_Pictures"), SafeFolder(Environment.SpecialFolder.MyPictures));
        Add("Videos", Loc.Get("Readiness_Videos"), SafeFolder(Environment.SpecialFolder.MyVideos));
        Add("Music", Loc.Get("Readiness_Music"), SafeFolder(Environment.SpecialFolder.MyMusic));
        return folders;
    }

    private static string SafeFolder(Environment.SpecialFolder folder)
    {
        try
        {
            // Also when its drive is not connected: the page then says the folder was not found.
            return Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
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
