// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CtrlZ.App.Localization;
using CtrlZ.Core.Safety;

namespace CtrlZ.App.ViewModels;

/// <summary>Something besides a folder that a reinstall removes, on the Ready to wipe page.</summary>
public sealed class ReadinessRow
{
    public ReadinessRow(ReadinessCheck check)
    {
        Id = check.Id;
        Title = check.Title;
        Status = check.Status;
        // A reminder's summary only says "confirm this yourself", which its advice says better.
        Summary = Id.StartsWith(ReadinessReminders.IdPrefix, StringComparison.Ordinal) ? string.Empty : check.Summary;
        WhatItMeans = check.WhatItMeans;
        SuggestedAction = check.SuggestedAction;
        Details = check.Details;
        LinksToDrift = check.LinksToDrift;
        LinksToBrowsers = Id.StartsWith("browser.", StringComparison.Ordinal);
    }

    public string Id { get; }
    public string Title { get; }

    /// <summary>What screen readers announce for this row.</summary>
    public override string ToString() => Summary.Length == 0 ? Title : Title + ", " + Summary;

    public ReadinessStatus Status { get; }
    public string Summary { get; }
    public string WhatItMeans { get; }
    public string SuggestedAction { get; }
    public IReadOnlyList<string> Details { get; }
    public bool LinksToDrift { get; }
    public bool LinksToBrowsers { get; }

    public bool HasDetails => Details.Count > 0;
    public bool HasSuggestedAction => !string.IsNullOrWhiteSpace(SuggestedAction);

    public string StatusGlyph => Status switch
    {
        ReadinessStatus.Fail => "",   // error badge
        ReadinessStatus.Warning => "", // warning
        _ => ""                        // check
    };

    public string StatusLabel => Status switch
    {
        ReadinessStatus.Fail => Loc.Get("ReadinessRow_ActionNeeded"),
        ReadinessStatus.Warning => Loc.Get("ReadinessRow_CheckThis"),
        _ => Loc.Get("ReadinessRow_LooksFine")
    };
}
