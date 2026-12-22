// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Collections.ObjectModel;
using System.Windows.Data;
using CtrlZ.App.ViewModels;
using CtrlZ.Core.Models;
using CtrlZ.Core.Services;
using Xunit;

namespace CtrlZ.App.Tests;

/// <summary>What the lists on Scan, My Apps and Catalog show while something is typed in their search box.</summary>
public class SearchListTests
{
    private readonly ObservableCollection<ProfileAppRow> _rows = [];
    private readonly ListCollectionView _view;
    private string _query = string.Empty;

    public SearchListTests()
    {
        string[] names = ["Zoom", "GitHub Desktop", "Lazygit", "Discord", "Git", "Mozilla Firefox"];
        for (var i = 0; i < names.Length; i++)
        {
            _rows.Add(new ProfileAppRow(new AppEntry { Name = names[i] }, i, _ => { }) { GroupName = i % 2 == 0 ? "A" : "B" });
        }

        _view = new ListCollectionView(_rows) { Filter = row => SearchList.Shows((ProfileAppRow)row, _query) };
        _view.GroupDescriptions!.Add(new PropertyGroupDescription(nameof(ProfileAppRow.GroupName)));
    }

    private string[] Search(string query)
    {
        _query = query;
        SearchList.Refresh(_view, _rows, query, nameof(ProfileAppRow.Order));
        return _view.Cast<ProfileAppRow>().Select(row => row.Name).ToArray();
    }

    [Fact]
    public void The_best_match_and_its_group_come_first()
    {
        // Git and Lazygit are in group A, GitHub Desktop is in B.
        Assert.Equal(["Git", "Lazygit", "GitHub Desktop"], Search("git"));
        Assert.Equal("A", ((CollectionViewGroup)_view.Groups![0]).Name);
        Assert.Equal(["GitHub Desktop"], Search("desktop github"));
        Assert.Equal("B", ((CollectionViewGroup)_view.Groups![0]).Name);
    }

    [Fact]
    public void Typos_are_forgiven_only_when_nothing_else_matches()
    {
        Assert.Equal(["Discord"], Search("discrod"));
        _rows.Add(new ProfileAppRow(new AppEntry { Name = "Discrod Tools" }, 6, _ => { }) { GroupName = "A" });
        Assert.Equal(["Discrod Tools"], Search("discrod"));
        Assert.Empty(Search("nothing like this"));
    }

    [Fact]
    public void Clearing_the_search_brings_back_every_app_in_the_order_of_the_profile()
    {
        var before = Search("");
        Search("git");
        Search("fire");
        Assert.Equal(before, Search("  "));
        Assert.Equal(6, before.Length);
        Assert.Empty(_view.SortDescriptions);
    }

    /// <summary>A scan sets every app's group after adding it, and the category filter changes without a search.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("git")]
    public void New_groups_and_filters_show_with_and_without_a_search(string query)
    {
        Search(query);
        foreach (var row in _rows)
        {
            row.GroupName = "New " + row.Name[0];
        }

        Search(query);
        Assert.All(_view.Groups!.Cast<CollectionViewGroup>(), group => Assert.StartsWith("New ", (string)group.Name));

        var onlyGit = false;
        _view.Filter = row => SearchList.Shows((ProfileAppRow)row, _query) && (!onlyGit || ((ProfileAppRow)row).Name == "Git");
        Assert.True(Search(query).Length > 1);
        onlyGit = true;
        Assert.Equal(["Git"], Search(query));
    }

    [Fact]
    public void The_lists_own_order_is_kept_after_a_search()
    {
        _view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(ProfileAppRow.Name), System.ComponentModel.ListSortDirection.Ascending));
        _query = "git";
        SearchList.Refresh(_view, _rows, "git");
        SearchList.Refresh(_view, _rows, "git");
        Assert.Equal(2, _view.SortDescriptions.Count);
        SearchList.Refresh(_view, _rows, "");
        Assert.Equal(nameof(ProfileAppRow.Name), Assert.Single(_view.SortDescriptions).PropertyName);
    }

    [Fact]
    public void Scan_and_catalog_rows_are_searched_by_their_details_too()
    {
        var scanned = new ScanItemViewModel(new ScannedApp { Name = "Some Tool", Publisher = "Contoso", GitHubRepo = "owner/project" });
        var listed = new CatalogItemViewModel(new WinUtilCatalogItem("x", "Some Tool", "Utilities", "Contoso.Tool", null, "Copies files quickly.", null, true));

        foreach (var query in new[] { "contoso tool", "owner project" })
        {
            Assert.True(scanned.ScoreFor(TextSearch.Create(query)!, false) > 0, query);
        }

        foreach (var query in new[] { "contoso tool", "files copies", "utilities" })
        {
            Assert.True(listed.ScoreFor(TextSearch.Create(query)!, false) > 0, query);
        }
    }
}
