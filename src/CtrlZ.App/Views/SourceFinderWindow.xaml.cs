// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.App.Localization;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using CtrlZ.App.Services;
using CtrlZ.Core.Logging;
using CtrlZ.Core.Models;
using CtrlZ.Core.Scoop;
using CtrlZ.Core.Services;

namespace CtrlZ.App.Views;

/// <summary>Where the Find source window searches.</summary>
public enum SourceFinderMode
{
    Winget,
    GitHub,
    Scoop,
    Chocolatey
}

/// <summary>One search result: a winget package, a GitHub project, a Scoop app or a Chocolatey package.</summary>
public sealed record SourceResult(string Title, string Id, string? Detail, string? Right, WingetPackage? Package)
{
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);

    /// <summary>What screen readers announce for this row.</summary>
    public override string ToString() => string.Join(", ", new[] { Title, Id, Detail, Right }.Where(text => !string.IsNullOrWhiteSpace(text)));
}

/// <summary>
/// Finds an install source for a scanned app that has none (or a doubtful one): search winget,
/// search GitHub, Scoop or Chocolatey, open the app's own website, or hand it to Add App.
/// </summary>
public partial class SourceFinderWindow : Window
{
    private readonly AppServices _services;
    private readonly ScannedApp _app;
    private SourceFinderMode _mode;
    private bool _busy;

    /// <summary>A source other users shared for this app: shown first, used only when the user presses Use.</summary>
    private readonly SharedSource? _suggestion;

    public SourceFinderWindow(AppServices services, ScannedApp app)
    {
        _services = services;
        _app = app;
        InitializeComponent();
        TextScale.Apply(this);
        AppNameText.Text = app.Name;
        _suggestion = app.HasSource ? null : app.SharedSuggestion;
        SearchBox.Text = _suggestion is { } shared ? SuggestionSearchText(shared) : GitHubSourceFinder.SearchText(app.Name);
        SuggestionNote.Visibility = _suggestion is null ? Visibility.Collapsed : Visibility.Visible;
        if (_suggestion is { } note)
        {
            SuggestionNote.Text = Loc.Format("SourceFinder_SharedSuggestionNote", note.Label);
        }

        WebsiteButton.Visibility = app.Website is null ? Visibility.Collapsed : Visibility.Visible;
        WebsiteButton.ToolTip = app.Website;
        Loaded += async (_, _) =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            var mode = _suggestion is { } shared && (shared.Source != AppSource.Winget || await _services.Winget.IsAvailableAsync())
                ? ModeFor(shared.Source)
                : app.UsesManager ? (app.ManagerSource == AppSource.Scoop ? SourceFinderMode.Scoop : SourceFinderMode.Chocolatey)
                : app.UsesGitHub || !await _services.Winget.IsAvailableAsync() ? SourceFinderMode.GitHub
                : SourceFinderMode.Winget;
            await SetModeAsync(mode);
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
            }
        };
    }

    public ObservableCollection<SourceResult> Results { get; } = new();

    /// <summary>The winget package chosen, if any.</summary>
    public WingetPackage? SelectedPackage { get; private set; }

    /// <summary>The GitHub project (owner/project) chosen, if any.</summary>
    public string? SelectedRepo { get; private set; }

    /// <summary>The Scoop app or Chocolatey package chosen, if any.</summary>
    public (AppSource Source, string Id)? SelectedManager { get; private set; }

    /// <summary>True when the user chose to add the app by hand on the Add App page.</summary>
    public bool AddByHandRequested { get; private set; }

    private async Task SetModeAsync(SourceFinderMode mode)
    {
        _mode = mode;
        WingetTab.IsChecked = mode == SourceFinderMode.Winget;
        GitHubTab.IsChecked = mode == SourceFinderMode.GitHub;
        ScoopTab.IsChecked = mode == SourceFinderMode.Scoop;
        ChocolateyTab.IsChecked = mode == SourceFinderMode.Chocolatey;
        IdLabel.Text = mode switch
        {
            SourceFinderMode.GitHub => Loc.Get("SourceFinder_GitHubProject"),
            SourceFinderMode.Scoop => Loc.Get("SourceFinder_ScoopApp"),
            SourceFinderMode.Chocolatey => Loc.Get("SourceFinder_ChocolateyPackage"),
            _ => Loc.Get("WingetMatch_PackageId")
        };
        AutomationProperties.SetName(SearchBox, mode switch
        {
            SourceFinderMode.GitHub => Loc.Get("SourceFinder_SearchGitHub"),
            SourceFinderMode.Scoop => Loc.Get("SourceFinder_SearchScoop"),
            SourceFinderMode.Chocolatey => Loc.Get("SourceFinder_SearchChocolatey"),
            _ => Loc.Get("WingetMatch_SearchWinget")
        });
        AutomationProperties.SetName(PackageIdBox, IdLabel.Text);
        ManagerNote.Text = mode switch
        {
            SourceFinderMode.Scoop => ScoopLocation.Command() is null ? Loc.Get("SourceFinder_ScoopNoteMissing") : Loc.Get("SourceFinder_ScoopNote"),
            SourceFinderMode.Chocolatey => ChocolateySourceInstaller.Command() is null ? Loc.Get("SourceFinder_ChocolateyNoteMissing") : Loc.Get("SourceFinder_ChocolateyNote"),
            _ => string.Empty
        };
        ManagerNote.Visibility = ManagerNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        // The shared source's id is searched only on its own tab; the other tabs search the app's name.
        if (_suggestion is { } suggested)
        {
            var searchText = ModeFor(suggested.Source) == mode ? SuggestionSearchText(suggested) : GitHubSourceFinder.SearchText(_app.Name);
            if (SearchBox.Text != searchText && (SearchBox.Text == SuggestionSearchText(suggested) || SearchBox.Text == GitHubSourceFinder.SearchText(_app.Name)))
            {
                SearchBox.Text = searchText;
            }
        }

        // The other tab's results must not be picked here, not even while a search is still running.
        Results.Clear();
        PackageIdBox.Text = mode switch
        {
            SourceFinderMode.GitHub when _app.UsesGitHub => "github.com/" + _app.GitHubRepo,
            SourceFinderMode.Scoop when _app is { UsesManager: true, ManagerSource: AppSource.Scoop } => _app.ManagerId!,
            SourceFinderMode.Chocolatey when _app is { UsesManager: true, ManagerSource: AppSource.Chocolatey } => _app.ManagerId!,
            _ when _suggestion is { } shared && ModeFor(shared.Source) == mode =>
                shared.Source == AppSource.GitHub ? "github.com/" + shared.Id : shared.Id,
            _ => string.Empty
        };
        await SearchAsync();
    }

    private static SourceFinderMode ModeFor(AppSource source) => source switch
    {
        AppSource.GitHub => SourceFinderMode.GitHub,
        AppSource.Scoop => SourceFinderMode.Scoop,
        AppSource.Chocolatey => SourceFinderMode.Chocolatey,
        _ => SourceFinderMode.Winget
    };

    /// <summary>What to search for so the shared source shows in the results: its id, or its name.</summary>
    private static string SuggestionSearchText(SharedSource shared) => shared.Source switch
    {
        AppSource.Scoop or AppSource.GitHub => shared.Id[(shared.Id.IndexOf('/') + 1)..],
        _ => shared.Id
    };

    private async Task SearchAsync()
    {
        if (_busy)
        {
            return;
        }

        SourceFinderMode searched;
        do
        {
            // The tab was switched while the other search ran: its results do not belong here.
            searched = _mode;
            await SearchOnceAsync();
        }
        while (searched != _mode);
    }

    private async Task SearchOnceAsync()
    {
        if (_busy)
        {
            return;
        }

        Results.Clear();
        ResultsList.ItemsSource = null;
        var query = SearchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            SearchStatus.Text = string.Empty;
            return;
        }

        _busy = true;
        EmptyResults.Visibility = Visibility.Collapsed;
        try
        {
            if (_mode == SourceFinderMode.Scoop)
            {
                SearchStatus.Text = Loc.Get("SourceFinder_SearchingScoop");
                foreach (var app in await _services.Scoop.SearchAsync(query))
                {
                    Results.Add(new SourceResult(app.Name, app.Id, app.Description, app.Version, null));
                }

                SearchStatus.Text = Results.Count == 0
                    ? Loc.Get("SourceFinder_NoScoopResults")
                    : Loc.Format("SourceFinder_ManagerResults", Results.Count);
            }
            else if (_mode == SourceFinderMode.Chocolatey)
            {
                SearchStatus.Text = Loc.Get("SourceFinder_SearchingChocolatey");
                foreach (var package in await _services.Chocolatey.SearchAsync(query))
                {
                    Results.Add(new SourceResult(package.Title, package.Id, package.Summary, package.Version, null));
                }

                SearchStatus.Text = Results.Count == 0
                    ? Loc.Get("SourceFinder_NoChocolateyResults")
                    : Loc.Format("SourceFinder_ManagerResults", Results.Count);
            }
            else if (_mode == SourceFinderMode.GitHub)
            {
                SearchStatus.Text = Loc.Get("SourceFinder_SearchingGitHub");
                var matches = await _services.GitHubFinder.SearchAsync(query);
                foreach (var match in matches)
                {
                    Results.Add(new SourceResult(match.Repository[(match.Repository.IndexOf('/') + 1)..],
                        "github.com/" + match.Repository, match.Description, "★ " + match.Stars.ToString("N0"), null));
                }

                SearchStatus.Text = Results.Count == 0
                    ? Loc.Get("SourceFinder_NoGitHubResults")
                    : Loc.Format("SourceFinder_GitHubResults", Results.Count);
            }
            else
            {
                if (!await _services.Winget.IsAvailableAsync())
                {
                    SearchStatus.Text = Loc.Get("SourceFinder_WingetMissing");
                    return;
                }

                SearchStatus.Text = Loc.Get("WingetMatch_SearchingWinget");
                foreach (var package in await _services.Winget.SearchAsync(query))
                {
                    Results.Add(new SourceResult(package.Name, package.Id, null, package.Version, package));
                }

                SearchStatus.Text = Results.Count == 0
                    ? Loc.Get("WingetMatch_NoMatchesYouCanPaste")
                    : Loc.Plural("WingetMatch_Results", Results.Count);
            }

            ResultsList.ItemsSource = Results;
            EmptyResults.Visibility = Results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (GitHubSearchLimitException)
        {
            SearchStatus.Text = Loc.Get("SourceFinder_GitHubLimit");
        }
        catch (Exception ex)
        {
            SearchStatus.Text = Loc.Get("WingetMatch_SearchFailed") + ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private async void WingetTab_Click(object sender, RoutedEventArgs e) => await SetModeAsync(SourceFinderMode.Winget);

    private async void GitHubTab_Click(object sender, RoutedEventArgs e) => await SetModeAsync(SourceFinderMode.GitHub);

    private async void ScoopTab_Click(object sender, RoutedEventArgs e) => await SetModeAsync(SourceFinderMode.Scoop);

    private async void ChocolateyTab_Click(object sender, RoutedEventArgs e) => await SetModeAsync(SourceFinderMode.Chocolatey);

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SearchAsync();
        }
    }

    private void ResultsList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItem is SourceResult result)
        {
            PackageIdBox.Text = result.Id;
        }
    }

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Use_Click(sender, e);

    private async void Use_Click(object sender, RoutedEventArgs e)
    {
        var id = PackageIdBox.Text.Trim();
        if (_busy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            SearchStatus.Text = _mode == SourceFinderMode.GitHub ? Loc.Get("SourceFinder_EnterGitHubProject") : Loc.Get("WingetMatch_SelectAResultOrPaste");
            return;
        }

        if (_mode == SourceFinderMode.Scoop)
        {
            if (ScoopApp.FromId(id) is not { } scoopApp)
            {
                SearchStatus.Text = Loc.Get("SourceFinder_BadScoopId");
                return;
            }

            SelectedManager = (AppSource.Scoop, scoopApp.Id);
            DialogResult = true;
            Close();
            return;
        }

        if (_mode == SourceFinderMode.Chocolatey)
        {
            if (!ChocolateyFeed.IsId(id))
            {
                SearchStatus.Text = Loc.Get("SourceFinder_BadChocolateyId");
                return;
            }

            SelectedManager = (AppSource.Chocolatey, id);
            DialogResult = true;
            Close();
            return;
        }

        if (_mode == SourceFinderMode.Winget)
        {
            SelectedPackage = Results.FirstOrDefault(r => r.Package is not null && r.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Package
                              ?? new WingetPackage(SearchBox.Text.Trim(), id, null, null);
            DialogResult = true;
            Close();
            return;
        }

        if (!GitHubReleaseService.TryParseRepository(id, out var repository, out var error))
        {
            SearchStatus.Text = error;
            return;
        }

        // Only accept a project CTRL+Z can actually install from: its latest release must have a
        // Windows download.
        _busy = true;
        UseButton.IsEnabled = false;
        SearchStatus.Text = Loc.Get("SourceFinder_CheckingRelease");
        try
        {
            var release = await _services.GitHub.GetLatestAsync(repository);
            if (_services.GitHub.RankWindowsAssets(release).Count == 0)
            {
                SearchStatus.Text = Loc.Get("SourceFinder_NoWindowsDownload");
                return;
            }

            SelectedRepo = repository;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Info, $"Source finder: {repository} has no usable release: {ex.Message}");
            SearchStatus.Text = Loc.Format("SourceFinder_NoReleases", ex.Message);
        }
        finally
        {
            _busy = false;
            UseButton.IsEnabled = true;
        }
    }

    private void Website_Click(object sender, RoutedEventArgs e)
    {
        if (_app.Website is not { } url)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _services.Log.Write(LogLevel.Warning, "Could not open the app's website.", ex);
        }
    }

    private void AddByHand_Click(object sender, RoutedEventArgs e)
    {
        AddByHandRequested = true;
        DialogResult = true;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
