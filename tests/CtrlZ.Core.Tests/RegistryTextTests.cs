// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Text;
using CtrlZ.Core.Services;
using Xunit;

namespace CtrlZ.Core.Tests;

public class RegistryTextTests
{
    // What the Marvel Rivals launcher writes (#92): the name, NUL padding, then leftover memory with
    // a lone high surrogate.
    private const string LoadingBayName = "Marvel Rivals\0\0\0\uDBB5鳯A";

    [Fact]
    public void A_value_with_leftover_memory_is_cut_at_the_first_NUL()
    {
        Assert.Equal("Marvel Rivals", RegistryText.Clean(LoadingBayName));
    }

    [Theory]
    [InlineData("Mozilla Firefox", "Mozilla Firefox")]
    [InlineData("", "")]
    [InlineData("\0junk", "")]
    [InlineData("Emoji 😀 app", "Emoji 😀 app")]
    public void Normal_values_are_unchanged_apart_from_the_NUL(string value, string expected)
    {
        Assert.Equal(expected, RegistryText.Clean(value));
    }

    [Fact]
    public void Null_stays_null()
    {
        Assert.Null(RegistryText.Clean(null));
    }

    // Built in the test body: xUnit mangles lone surrogates passed through [InlineData].
    [Fact]
    public void Lone_surrogates_are_replaced()
    {
        (string Value, string Expected)[] cases =
        [
            ("A\uDBB5B", "A�B"),
            ("A\uDC00", "A�"),
            ("\uD83D", "�"),
            ("\uDE00\uD83D", "��"),
        ];

        foreach (var (value, expected) in cases)
        {
            var cleaned = RegistryText.Clean(value)!;

            Assert.Equal(expected, cleaned);
            Assert.Equal(cleaned, cleaned.Normalize(NormalizationForm.FormKD));
        }
    }

    [Fact]
    public void Text_without_a_NUL_but_with_a_lone_surrogate_no_longer_breaks_Normalize()
    {
        var broken = "Marvel Rivals \uDBB5鳯";
        Assert.Throws<ArgumentException>(() => broken.Normalize(NormalizationForm.FormKD));

        var fixedText = RegistryText.ReplaceLoneSurrogates(broken);

        Assert.Equal("Marvel Rivals �鳯", fixedText);
        Assert.Equal(fixedText, fixedText.Normalize(NormalizationForm.FormKD));
    }
}
