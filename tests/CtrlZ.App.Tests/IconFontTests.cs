// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;
using Xunit;

namespace CtrlZ.App.Tests;

/// <summary>
/// Windows 10 has no Segoe Fluent Icons, so every icon showed as an empty box there (issue #98).
/// The icon font falls back to Segoe MDL2 Assets, which must hold every icon the app uses.
/// </summary>
public partial class IconFontTests
{
    private const string Windows10Font = "Segoe MDL2 Assets";

    private static string RepoFile(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CTRL+Z.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return Path.Combine([dir!, .. parts]);
    }

    [Fact]
    public void The_icon_font_falls_back_to_the_Windows_10_font()
    {
        var typography = File.ReadAllText(RepoFile("src", "CtrlZ.App", "Themes", "Typography.xaml"));
        var family = Regex.Match(typography, @"<FontFamily x:Key=""Font.Icons"">([^<]+)</FontFamily>").Groups[1].Value;
        var fonts = family.Split(',', StringSplitOptions.TrimEntries);
        Assert.Equal(["Segoe Fluent Icons", Windows10Font], fonts);
    }

    [Fact]
    public void Every_icon_the_app_uses_exists_in_the_Windows_10_font()
    {
        var fontFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts", "segmdl2.ttf");
        Assert.True(File.Exists(fontFile), "Segoe MDL2 Assets is part of every Windows 10 and 11.");
        var font = new GlyphTypeface(new Uri(fontFile));

        var source = RepoFile("src", "CtrlZ.App");
        var used = new SortedSet<int>();
        foreach (var file in Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
                     .Where(path => path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                     .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            foreach (Match match in IconCode().Matches(File.ReadAllText(file)))
            {
                used.Add(Convert.ToInt32(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value, 16));
            }
        }

        Assert.NotEmpty(used);
        var missing = used.Where(code => !font.CharacterToGlyphMap.ContainsKey(code)).Select(code => code.ToString("X4")).ToList();
        Assert.Empty(missing);
    }

    // Icons live in the Private Use Area: &#xE710; in XAML, "" in C#.
    [GeneratedRegex(@"&#x([EF][0-9A-Fa-f]{3});|\\u([EF][0-9A-Fa-f]{3})")]
    private static partial Regex IconCode();
}
