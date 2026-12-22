// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.App.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CtrlZ.Core.Models;
using CtrlZ.Core.Uninstall;

namespace CtrlZ.App.ViewModels;

public sealed partial class ScanItemViewModel : ObservableObject, ISearchRow
{
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUninstall))]
    private bool _isUninstalling;

    public ScanItemViewModel(ScannedApp app)
    {
        App = app;
    }

    public ScannedApp App { get; }
    public string Name => App.Name;
    public int SearchRank { get; set; }

    public int ScoreFor(CtrlZ.Core.Services.TextSearch search, bool allowTypos) =>
        search.Score(Name, [Publisher, App.MatchedWingetId, App.ManagerId, App.GitHubRepo, App.Category.Display()], allowTypos: allowTypos);

    /// <summary>What screen readers announce for this row.</summary>
    public override string ToString() => Name;

    public string? Publisher => App.Publisher;
    public string? Version => App.Version;
    public string? IconPath => App.IconPath;
    public string? PackageId => App.MatchedWingetId ?? App.PackageId;
    public string SourceLabel => App.SourceLabel;
    public bool IsStore => App.IsStoreApp;
    public bool IsMatched => App.IsMatched;
    public bool IsWeak => App.MatchKind == WingetMatchKind.Weak;
    public bool HasSource => App.HasSource;

    /// <summary>False for apps Windows may not remove, and for CTRL+Z itself.</summary>
    public bool ShowUninstall => !IsUninstalling && AppUninstaller.IsOffered(App);
    public string UninstallName => Loc.Format("Scan_UninstallName", Name);
    public bool NeedsReview => !IsMatched || IsWeak;

    public string Meta => string.Join(" · ", new[] { App.Publisher, App.Version }
        .Where(value => !string.IsNullOrWhiteSpace(value)));

    /// <summary>True when the app has no source but other users shared one.</summary>
    public bool HasSharedSuggestion => !HasSource && App.SharedSuggestion is not null;

    public string MatchText => App.UsesGitHub ? Loc.Get("ScanItem_GitHubProject") : HasSharedSuggestion ? Loc.Get("ScanItem_SharedSuggestion") : App.MatchKind switch
    {
        WingetMatchKind.Exact => Loc.Get("ScanItem_WingetExact"),
        WingetMatchKind.Strong => Loc.Get("ScanItem_WingetStrong"),
        WingetMatchKind.Weak => Loc.Get("ScanItem_WingetReview"),
        WingetMatchKind.Manual => Loc.Get("ScanItem_WingetManual"),
        _ => Loc.Get("ScanItem_Unmatched")
    };

    public string MatchState => App.UsesGitHub ? "matched" : App.MatchKind switch
    {
        WingetMatchKind.Exact or WingetMatchKind.Strong or WingetMatchKind.Manual => "matched",
        WingetMatchKind.Weak => "weak",
        _ => "unmatched"
    };

    public string PackageLabel => App.UsesGitHub
        ? "github.com/" + App.GitHubRepo
        : HasSharedSuggestion
            ? App.SharedSuggestion!.Label
        : App.MatchedWingetId ?? App.PackageId ?? App.MatchReason ?? string.Empty;

    [ObservableProperty]
    private string _groupName = Loc.Get("ScanItem_Other");

    [ObservableProperty]
    private string _sortGroup = "1Other";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public event EventHandler? SelectionChanged;

    public void ApplyMatch(WingetPackage package)
    {
        App.GitHubRepo = null;
        App.ManagerSource = null;
        App.ManagerId = null;
        App.MatchedWingetId = package.Id;
        App.PackageId = package.Id;
        App.MatchKind = WingetMatchKind.Manual;
        App.MatchScore = 100;
        App.MatchReason = Loc.Get("ScanItem_ManuallyMatchedTo") + package.Name;
        RefreshMatch();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Uses a GitHub project the user picked as this app's source.</summary>
    public void ApplyGitHub(string repository)
    {
        App.MatchedWingetId = null;
        App.MatchKind = WingetMatchKind.None;
        App.MatchScore = 0;
        App.GitHubRepo = repository;
        App.ManagerSource = null;
        App.ManagerId = null;
        App.MatchReason = Loc.Format("ScanItem_GitHubChosen", repository);
        App.Notes = App.MatchReason;
        RefreshMatch();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Uses a Scoop app or Chocolatey package the user picked as this app's source.</summary>
    public void ApplyManager(AppSource source, string id)
    {
        App.MatchedWingetId = null;
        App.MatchKind = WingetMatchKind.None;
        App.MatchScore = 0;
        App.GitHubRepo = null;
        App.ManagerSource = source;
        App.ManagerId = id;
        App.MatchReason = Loc.Format("ScanItem_ManagerChosen", source.Display(), id);
        App.Notes = App.MatchReason;
        RefreshMatch();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshMatch()
    {
        OnPropertyChanged(nameof(HasSource));
        OnPropertyChanged(nameof(HasSharedSuggestion));
        OnPropertyChanged(nameof(SourceLabel));
        OnPropertyChanged(nameof(IsMatched));
        OnPropertyChanged(nameof(IsWeak));
        OnPropertyChanged(nameof(NeedsReview));
        OnPropertyChanged(nameof(MatchText));
        OnPropertyChanged(nameof(MatchState));
        OnPropertyChanged(nameof(PackageLabel));
    }
}
