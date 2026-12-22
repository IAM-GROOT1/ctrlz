// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Globalization;
using System.Text;

namespace CtrlZ.Core.Services;

/// <summary>
/// What the user typed in a search box, ready to compare with the apps in a list. Words may come in
/// any order, and spaces, dashes, capitals and accents do not matter. "+" and "#" do, so "c++" is
/// not the same as "c". Small typos are forgiven only when the caller asks for it.
/// </summary>
public sealed class TextSearch
{
    private const int MaxQueryLength = 200;

    private readonly string _raw;
    private readonly string[] _terms;
    private readonly string _compact;

    private TextSearch(string raw)
    {
        _raw = raw;
        _terms = Words(raw).Distinct(StringComparer.Ordinal).ToArray();
        _compact = string.Concat(Words(raw));
    }

    /// <summary>The search, or null when nothing was typed.</summary>
    public static TextSearch? Create(string? query)
    {
        var raw = query?.Trim();
        return string.IsNullOrEmpty(raw) ? null : new TextSearch(raw.Length > MaxQueryLength ? raw[..MaxQueryLength] : raw);
    }

    /// <summary>
    /// How well an app fits: 0 when it does not, higher is better. Every word typed must be found.
    /// A name counts most, then <paramref name="details"/> (publisher, id, category), then the description.
    /// </summary>
    public int Score(string? name, IReadOnlyList<string?> details, string? description = null, bool allowTypos = false)
    {
        if (_terms.Length == 0)
        {
            // Only signs, such as ".": look for exactly that.
            return Has(name) ? 3 : details.Any(Has) ? 2 : Has(description) ? 1 : 0;
        }

        var nameWords = Words(name);
        var detailWords = details.Select(Words).ToArray();
        var descriptionWords = Words(description);
        var total = 0;
        foreach (var term in _terms)
        {
            var best = Math.Max(
                TermScore(term, nameWords, allowTypos) * 10,
                detailWords.Length == 0 ? 0 : detailWords.Max(words => TermScore(term, words, allowTypos)) * 3);
            if (best == 0)
            {
                // Only from the start of a word: "git" is not a match for "digital".
                best = StartsAtWord(descriptionWords, term) ? TermScore(term, descriptionWords, allowTypos: false) : 0;
            }

            if (best == 0)
            {
                return 0;
            }

            total += best;
        }

        // The whole search together: the app called exactly that comes before the ones that only contain it.
        var compactName = string.Concat(nameWords);
        var whole = compactName == _compact ? 5000
            : compactName.StartsWith(_compact, StringComparison.Ordinal) ? 3000
            : StartsAtWord(nameWords, _compact) ? 2000
            : 0;
        return whole + total / _terms.Length;

        bool Has(string? text) => text?.Contains(_raw, StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>0 to 100: how well one typed word fits these words.</summary>
    private static int TermScore(string term, string[] words, bool allowTypos)
    {
        var best = 0;
        foreach (var word in words)
        {
            var score = word == term ? 100
                : word.StartsWith(term, StringComparison.Ordinal) ? 80
                // One letter inside a word would match nearly everything.
                : term.Length > 1 && word.Contains(term, StringComparison.Ordinal) ? 40
                : 0;
            best = Math.Max(best, score);
        }

        if (best == 0 && term.Length > 1 && StartsAtWord(words, term))
        {
            best = 60; // "7zip" for "7-Zip".
        }

        if (best == 0 && allowTypos && words.Any(word => IsTypo(term, word)))
        {
            best = 10;
        }

        return best;
    }

    /// <summary>True when the words, joined without spaces, contain the text from the start of one of them.</summary>
    private static bool StartsAtWord(string[] words, string text)
    {
        for (var i = 0; i < words.Length; i++)
        {
            var at = 0;
            for (var j = i; j < words.Length && at < text.Length; j++)
            {
                var length = Math.Min(words[j].Length, text.Length - at);
                if (string.CompareOrdinal(words[j], 0, text, at, length) != 0)
                {
                    break;
                }

                at += length;
            }

            if (at == text.Length)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the typed word is the start of the other word with one letter wrong, missing, extra or
    /// swapped with its neighbour (two from eight letters on). Short words and numbers must be right.
    /// </summary>
    private static bool IsTypo(string term, string word)
    {
        if (term.Length < 4 || term.Any(char.IsDigit) || (term.Length < 6 && term[0] != word[0]))
        {
            return false;
        }

        var allowed = term.Length < 8 ? 1 : 2;
        if (word.Length < term.Length - allowed)
        {
            return false;
        }

        // Only the start of a long word can matter.
        var width = Math.Min(word.Length, term.Length + allowed);
        var beforeLast = new int[width + 1];
        var last = new int[width + 1];
        var row = new int[width + 1];
        for (var j = 0; j <= width; j++)
        {
            last[j] = j;
        }

        for (var i = 1; i <= term.Length; i++)
        {
            row[0] = i;
            for (var j = 1; j <= width; j++)
            {
                var cost = term[i - 1] == word[j - 1] ? 0 : 1;
                row[j] = Math.Min(Math.Min(last[j] + 1, row[j - 1] + 1), last[j - 1] + cost);
                if (i > 1 && j > 1 && term[i - 1] == word[j - 2] && term[i - 2] == word[j - 1])
                {
                    row[j] = Math.Min(row[j], beforeLast[j - 2] + 1);
                }
            }

            (beforeLast, last, row) = (last, row, beforeLast);
        }

        return last.Min() <= allowed;
    }

    /// <summary>The words of a text: lower case, without accents, split at everything but letters, digits, "+" and "#".</summary>
    internal static string[] Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string decomposed;
        try
        {
            decomposed = text.Normalize(NormalizationForm.FormD);
        }
        catch (ArgumentException)
        {
            decomposed = text; // Broken characters, as some installers write to the registry.
        }

        var folded = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var lower = char.ToLowerInvariant(c);
            switch (lower)
            {
                case 'ß': folded.Append("ss"); break;
                case 'æ': folded.Append("ae"); break;
                case 'œ': folded.Append("oe"); break;
                case 'ø': folded.Append('o'); break;
                case 'ł': folded.Append('l'); break;
                case 'ı': folded.Append('i'); break;
                default:
                    folded.Append(char.IsLetterOrDigit(lower) || char.IsSurrogate(lower) || lower is '+' or '#' ? lower : ' ');
                    break;
            }
        }

        return folded.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
}
