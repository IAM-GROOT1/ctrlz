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
using CtrlZ.Core.Services;

namespace CtrlZ.App.Views;

/// <summary>One search result: a winget package or a GitHub project.</summary>
public sealed record SourceResult(string Title, string Id, string? Detail, string? Right, WingetPackage? Package)
{
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);

    /// <summary>What screen readers announce for this row.</summary>
    public override string ToString() => string.Join(", ", new[] { Title, Id, Detail, Right }.Where(text => !string.IsNullOrWhiteSpace(text)));
}

/// <summary>
/// Finds an install source for a scanned app that has none (or a doubtful one): search winget,
/// search GitHub, open the app's own website, or hand it to Add App.
/// </summary>
public partial class SourceFinderWindow : Window
{
    private readonly AppServices _services;
    private readonly ScannedApp _app;
    private bool _gitHubMode;
    private bool _busy;

    public SourceFinderWindow(AppServices services, ScannedApp app)
    {
        _services = services;
        _app = app;
        InitializeComponent();
        TextScale.Apply(this);
        AppNameText.Text = app.Name;
        SearchBox.Text = GitHubSourceFinder.SearchText(app.Name);
        WebsiteButton.Visibility = app.Website is null ? Visibility.Collapsed : Visibility.Visible;
        WebsiteButton.ToolTip = app.Website;
        Loaded += async (_, _) =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            var useGitHub = app.UsesGitHub || !await _services.Winget.IsAvailableAsync();
            await SetModeAsync(useGitHub);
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

    /// <summary>True when the user chose to add the app by hand on the Add App page.</summary>
    public bool AddByHandRequested { get; private set; }

    private async Task SetModeAsync(bool gitHub)
    {
        _gitHubMode = gitHub;
        WingetTab.IsChecked = !gitHub;
        GitHubTab.IsChecked = gitHub;
        IdLabel.Text = gitHub ? Loc.Get("SourceFinder_GitHubProject") : Loc.Get("WingetMatch_PackageId");
        AutomationProperties.SetName(SearchBox, gitHub ? Loc.Get("SourceFinder_SearchGitHub") : Loc.Get("WingetMatch_SearchWinget"));
        AutomationProperties.SetName(PackageIdBox, IdLabel.Text);

        // The other tab's results must not be picked here, not even while a search is still running.
        Results.Clear();
        PackageIdBox.Text = gitHub && _app.UsesGitHub ? "github.com/" + _app.GitHubRepo : string.Empty;
        await SearchAsync();
    }

    private async Task SearchAsync()
    {
        if (_busy)
        {
            return;
        }

        bool searchedGitHub;
        do
        {
            // The tab was switched while the other search ran: its results do not belong here.
            searchedGitHub = _gitHubMode;
            await SearchOnceAsync();
        }
        while (searchedGitHub != _gitHubMode);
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
            if (_gitHubMode)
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

    private async void WingetTab_Click(object sender, RoutedEventArgs e) => await SetModeAsync(false);

    private async void GitHubTab_Click(object sender, RoutedEventArgs e) => await SetModeAsync(true);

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
            SearchStatus.Text = _gitHubMode ? Loc.Get("SourceFinder_EnterGitHubProject") : Loc.Get("WingetMatch_SelectAResultOrPaste");
            return;
        }

        if (!_gitHubMode)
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
