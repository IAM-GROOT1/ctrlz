// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.ComponentModel;
using CtrlZ.Core.Services;

namespace CtrlZ.App.ViewModels;

/// <summary>A row in a list with a search box.</summary>
public interface ISearchRow
{
    /// <summary>How well the row fits the current search; 0 hides it. Set by <see cref="SearchList"/>.</summary>
    int SearchRank { get; set; }

    int ScoreFor(TextSearch search, bool allowTypos);
}

/// <summary>Runs a page's search: ranks the rows, puts the best match first and refreshes the list.</summary>
public static class SearchList
{
    /// <summary>
    /// Searches the rows. Typos are forgiven only when no row matches what was typed, so a close
    /// guess never stands between real matches. <paramref name="tieBreaker"/> is the row property
    /// that orders equal matches, for lists that are not sorted otherwise.
    /// </summary>
    public static void Refresh(ICollectionView view, IReadOnlyCollection<ISearchRow> rows, string? query, string? tieBreaker = null)
    {
        var search = TextSearch.Create(query);
        if (search is not null && !Rank(rows, search, allowTypos: false))
        {
            Rank(rows, search, allowTypos: true);
        }

        var sorts = view.SortDescriptions;
        var sorted = sorts.Count > 0 && sorts[0].PropertyName == nameof(ISearchRow.SearchRank);
        if (search is null && !sorted)
        {
            // DeferRefresh refreshes only when the sorting changed; filters and groups need it too.
            view.Refresh();
            return;
        }

        // Taking the rank out or putting it in changes the sorting: one refresh, when the using ends.
        using (view.DeferRefresh())
        {
            if (sorted)
            {
                sorts.RemoveAt(0);
                if (tieBreaker is not null)
                {
                    sorts.RemoveAt(0);
                }
            }

            if (search is not null)
            {
                if (tieBreaker is not null)
                {
                    sorts.Insert(0, new SortDescription(tieBreaker, ListSortDirection.Ascending));
                }

                sorts.Insert(0, new SortDescription(nameof(ISearchRow.SearchRank), ListSortDirection.Descending));
            }
        }
    }

    /// <summary>True when the row belongs in the list for this search text.</summary>
    public static bool Shows(ISearchRow row, string? query) => string.IsNullOrWhiteSpace(query) || row.SearchRank > 0;

    private static bool Rank(IEnumerable<ISearchRow> rows, TextSearch search, bool allowTypos)
    {
        var any = false;
        foreach (var row in rows)
        {
            row.SearchRank = row.ScoreFor(search, allowTypos);
            any |= row.SearchRank > 0;
        }

        return any;
    }
}
