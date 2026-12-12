// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using CommunityToolkit.Mvvm.ComponentModel;
using CtrlZ.Core.Infrastructure;
using CtrlZ.Core.Safety;

namespace CtrlZ.App.ViewModels;

/// <summary>One personal folder on the Ready to wipe page: ticked to be copied, then followed while it is.</summary>
public sealed partial class KeepFolderRow : ObservableObject
{
    public KeepFolderRow(string id, string label, string path, bool isSelected = true)
    {
        Id = id;
        Label = label;
        Path = path;
        _isSelected = isSelected;
    }

    public string Id { get; }
    public string Label { get; }
    public string Path { get; }

    public string Glyph => Id switch
    {
        "Desktop" => "",
        "Documents" => "",
        "Downloads" => "",
        "Pictures" => "",
        "Videos" => "",
        "Music" => "",
        _ => ""
    };

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>The size of what is on this PC; null until it has been measured.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeText))]
    private long? _bytes;

    /// <summary>The size next to the largest folder, 0 to 100.</summary>
    [ObservableProperty]
    private double _share;

    /// <summary>What is known about a copy, or where the folder is when that matters; often empty.</summary>
    [ObservableProperty]
    private string _note = string.Empty;

    /// <summary>True while an unchanged copy of this folder exists.</summary>
    [ObservableProperty]
    private bool _isKept;

    /// <summary>How much of it has been copied, 0 to 100.</summary>
    [ObservableProperty]
    private double _progress;

    public string SizeText => Bytes is { } bytes ? FileUtil.FormatBytes(bytes) : "…";

    /// <summary>What screen readers announce for this row.</summary>
    public override string ToString() => Label;
}

/// <summary>One of the numbered steps along the top of the page.</summary>
public sealed partial class KeepStepRow(int number, string label) : ObservableObject
{
    public int Number { get; } = number;
    public string Label { get; } = label;

    [ObservableProperty]
    private bool _isCurrent;

    [ObservableProperty]
    private bool _isDone;

    /// <summary>What screen readers announce for this step.</summary>
    public override string ToString() => $"{Number}. {Label}";
}

/// <summary>A place the folders can be copied to: a drive, or a folder the user picked.</summary>
public sealed partial class KeepTargetRow : ObservableObject
{
    public KeepTargetRow(string path, string title, string detail, bool removable, bool isPicked = false, string warning = "")
    {
        Path = path;
        Title = title;
        Detail = detail;
        Glyph = isPicked ? "" : removable ? "" : "";
        IsPicked = isPicked;
        Warning = warning;
    }

    public string Path { get; }
    public string Title { get; }
    public string Detail { get; }
    public string Glyph { get; }

    /// <summary>Why the reinstall could erase this place too; empty for a safe one.</summary>
    public string Warning { get; }

    /// <summary>True for a folder the user picked; the drive list does not take it away again.</summary>
    public bool IsPicked { get; }

    [ObservableProperty]
    private bool _isChosen;

    /// <summary>What screen readers announce for this row.</summary>
    public override string ToString() => Title + ", " + Detail + (Warning.Length > 0 ? ". " + Warning : string.Empty);
}
