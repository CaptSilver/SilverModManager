using System.Text;
using FluentAssertions;
using SilverModManager.MnemonicDB.Abstractions.ElementComparers;
using Xunit;

namespace SilverModManager.MnemonicDB.Tests;

public unsafe class Utf8ComparerTests
{
    private static int Compare(string a, string b)
    {
        var bytesA = Encoding.UTF8.GetBytes(a);
        var bytesB = Encoding.UTF8.GetBytes(b);
        fixed (byte* ptrA = bytesA)
        fixed (byte* ptrB = bytesB)
        {
            return Utf8Comparer.Utf8CaseInsensitiveCompare(ptrA, bytesA.Length, ptrB, bytesB.Length);
        }
    }

    private static void AssertStrictWeakOrder(string[] values)
    {
        // Reflexivity & antisymmetry
        foreach (var x in values)
        {
            Compare(x, x).Should().Be(0, $"reflexivity failed for '{x}'");
            foreach (var y in values)
            {
                var xy = Math.Sign(Compare(x, y));
                var yx = Math.Sign(Compare(y, x));
                xy.Should().Be(-yx, $"antisymmetry failed for ('{x}', '{y}')");
            }
        }

        // Transitivity of < and equivalence substitutability
        foreach (var x in values)
        {
            foreach (var y in values)
            {
                var xy = Math.Sign(Compare(x, y));
                foreach (var z in values)
                {
                    var yz = Math.Sign(Compare(y, z));
                    var xz = Math.Sign(Compare(x, z));

                    if (xy < 0 && yz < 0)
                        xz.Should().BeLessThan(0, $"transitivity (<) failed for ('{x}', '{y}', '{z}')");

                    if (xy == 0)
                        xz.Should().Be(yz, $"equivalence substitutability failed for ('{x}' == '{y}') against '{z}'");
                }
            }
        }
    }

    [Fact]
    public void Utf8CaseInsensitiveCompare_LongSAndKelvinAgainstAsciiPunctuation_IsAntisymmetricAndTransitive()
    {
        // U+017F ('ſ') upper-cases to 'S'; U+212A ('K') is Kelvin sign.
        // ASCII punctuation [ \ ] ^ _ ` sits between 'S' (0x53) and 's' (0x73).
        string[] values =
        [
            "s", "S", "\u017F",
            "k", "K", "\u212A",
            "[", "\\", "]", "^", "_", "`",
            "a", "A", "z", "Z",
        ];

        AssertStrictWeakOrder(values);

        // Explicitly pin the long-s ordering relative to '_' and '[' and '`'
        Compare("s", "\u017F").Should().Be(0);
        Compare("S", "\u017F").Should().Be(0);
        Compare("_", "s").Should().BeLessThan(0);
        Compare("_", "\u017F").Should().BeLessThan(0);
        Compare("[", "\u017F").Should().BeLessThan(0);
        Compare("`", "\u017F").Should().BeLessThan(0);
        Compare("\u017F", "_").Should().BeGreaterThan(0);
    }

    [Fact]
    public void Utf8CaseInsensitiveCompare_MixedAsciiAndNonAsciiCorpus_IsStrictWeakOrder()
    {
        string[] corpus =
        [
            "",
            "0", "9", "/",
            "a", "A", "b", "B",
            "i", "I", "\u0131", // dotless i
            "k", "K", "\u212A", // Kelvin sign
            "s", "S", "\u017F", // long s
            "[", "\\", "]", "^", "_", "`",
            "data/mods", "DATA/MODS", "data/mod\u017F", "data/mod_", "data/mod[", "data/mod`",
            "data/modk", "data/mod\u212A",
            "ä", "Ä", "ö", "Ö", "é", "É",
            "ж", "Ж", "α", "Α",
            "😀",
        ];

        AssertStrictWeakOrder(corpus);
    }

    [Fact]
    public void Utf8CaseInsensitiveCompare_PureAsciiOrder_PreservesLowercaseOrdering()
    {
        Compare("abc", "ABC").Should().Be(0);
        Compare("abc", "abd").Should().BeLessThan(0);
        Compare("ABC", "abd").Should().BeLessThan(0);
        Compare("abd", "ABC").Should().BeGreaterThan(0);

        // Pure ASCII lowers A-Z to a-z, so punctuation 0x5B..0x60 sorts before 'a' (0x61).
        Compare("_", "a").Should().BeLessThan(0);
        Compare("[", "A").Should().BeLessThan(0);
        Compare("`", "a").Should().BeLessThan(0);
        Compare("a", "z").Should().BeLessThan(0);
    }

    [Fact]
    public void Utf8CaseInsensitiveCompare_NonAsciiCaseFolding_MatchesEquivalents()
    {
        Compare("äpfel", "ÄPFEL").Should().Be(0);
        Compare("café", "CAFÉ").Should().Be(0);
        Compare("мод", "МОД").Should().Be(0);
        Compare("mod\u017F", "MODS").Should().Be(0);
        Compare("prefix_ä", "PREFIX_Ä").Should().Be(0);
    }

    [Fact]
    public void Utf8CaseInsensitiveCompare_PrefixAndEmptyStrings_OrderByLength()
    {
        Compare("", "").Should().Be(0);
        Compare("", "a").Should().BeLessThan(0);
        Compare("a", "").Should().BeGreaterThan(0);
        Compare("", "\u017F").Should().BeLessThan(0);
        Compare("\u017F", "").Should().BeGreaterThan(0);
        Compare("mod", "mods").Should().BeLessThan(0);
        Compare("mods", "mod").Should().BeGreaterThan(0);
        Compare("mod", "mod\u017F").Should().BeLessThan(0);
        Compare("mod\u017F", "mod").Should().BeGreaterThan(0);
    }
}
