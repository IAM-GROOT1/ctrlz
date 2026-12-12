// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text;

namespace CtrlZ.Core.Services;

/// <summary>
/// Cleans text that comes from outside CTRL+Z, such as other programs' registry entries. Some
/// installers write a value with the wrong length, so the real text is followed by a NUL and leftover
/// memory, which can include broken UTF-16 (a lone surrogate). Such text makes string APIs like
/// <see cref="string.Normalize()"/> throw.
/// </summary>
public static class RegistryText
{
    /// <summary>
    /// A registry string as Windows' own tools show it: cut at the first NUL, with any lone surrogate
    /// replaced by U+FFFD. Null stays null.
    /// </summary>
    public static string? Clean(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var end = value.IndexOf('\0');
        return ReplaceLoneSurrogates(end < 0 ? value : value[..end]);
    }

    /// <summary>The same text with every unpaired surrogate replaced by U+FFFD.</summary>
    public static string ReplaceLoneSurrogates(string value)
    {
        StringBuilder? builder = null;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var paired = char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]);
            if (paired)
            {
                builder?.Append(c).Append(value[i + 1]);
                i++;
                continue;
            }

            if (char.IsSurrogate(c))
            {
                builder ??= new StringBuilder(value, 0, i, value.Length);
                builder.Append('�');
                continue;
            }

            builder?.Append(c);
        }

        return builder?.ToString() ?? value;
    }
}
