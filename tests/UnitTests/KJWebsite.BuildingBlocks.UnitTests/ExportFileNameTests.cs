using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using KJWebsite.BuildingBlocks.Exports;

namespace KJWebsite.BuildingBlocks.UnitTests;

/// <summary>
/// Invisible and control characters are written as {HEX} placeholders (for example {200D} for a zero width joiner) and expanded by <see cref="T"/>, so the source never
/// contains an invisible character.
/// </summary>
public sealed partial class ExportFileNameTests
{
    private const string Bengali = "বিদ্যালয় পরিদর্শন";
    private const string Conjunct = "ক্ষ";
    private const string Strict = "strict UTF-8 must accept the stem";

    [GeneratedRegex(@"\{([0-9A-F]{4,6})\}")]
    private static partial Regex Placeholder();

    private static string T(string template) => Placeholder().Replace(template, m =>
    {
        var value = int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return value is >= 0xD800 and <= 0xDFFF ? ((char)value).ToString() : char.ConvertFromUtf32(value);
    });

    private static string Stem(string? name, int max = 150) => ExportFileName.Stem(name is null ? null : T(name), max);

    private static int Bytes(string text) => Encoding.UTF8.GetByteCount(text);

    [Fact]
    public void ABengaliNameKeepsItsVowelSignsAndConjunctsAndJoinsWordsWithOneDash()
    {
        Stem(Bengali).Should().Be("বিদ্যালয়-পরিদর্শন");
        Stem("ক্ষমা ও শিক্ষা").Should().Be("ক্ষমা-ও-শিক্ষা");
        Stem("বাংলাদেশ").Should().Be("বাংলাদেশ", "the anusvara (a spacing mark) stays");
        Stem("১২৩ বছর").Should().Be("১২৩-বছর", "Bengali digits are digits");
    }

    [Fact]
    public void ComposedAndDecomposedFormsOfTheSameNameGiveTheSameStem()
    {
        var composed = "বো ছোট café".Normalize(NormalizationForm.FormC);
        var decomposed = composed.Normalize(NormalizationForm.FormD);
        decomposed.Should().NotBe(composed, "the two forms differ before the helper runs");
        Stem(decomposed).Should().Be(Stem(composed)).And.Be("বো-ছোট-café");
    }

    [Fact]
    public void JoinersAreKeptOnlyBetweenTwoKeptCharacters()
    {
        Stem("র{200D}্য").Should().Be(T("র{200D}্য"), "the standard Bengali ra-zophola has the joiner before the virama");
        Stem("র্{200D}য").Should().Be(T("র্{200D}য"), "and the joiner after the virama is kept too");
        Stem("می{200C}خواهم").Should().Be(T("می{200C}خواهم"), "a non-joiner between Persian letters is kept");
        Stem("a {200D} b").Should().Be("a-b");
        Stem("ab{200D}").Should().Be("ab");
        Stem("{200D}ab").Should().Be("ab");
        Stem("a{200D}{200D}b").Should().Be("a-b", "two joiners in a row are not between two letters");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("---")]
    [InlineData("!!! ??? ...")]
    [InlineData("{200D}")]
    [InlineData("{09CD}")]
    [InlineData(" {0301}{0301} ")]
    [InlineData("{202E}{2066}")]
    [InlineData("\r\n\t{0000}")]
    [InlineData("{1F600} {1F389}")]
    public void ANameWithNothingLeftIsCalledReport(string? name) => Stem(name).Should().Be("report");

    [Fact]
    public void AMarkWithNothingBeforeItIsDroppedButTheLetterAfterItStays()
    {
        Stem(" {0301}a").Should().Be("a");
        Stem("!{09BE}ক").Should().Be("ক");
    }

    [Fact]
    public void PathSeparatorsWindowsForbiddenControlAndBidiCharactersNeverSurvive()
    {
        Stem("a/b\\c:d*e?f\"g<h>i|j").Should().Be("a-b-c-d-e-f-g-h-i-j");
        Stem("..\\..\\windows\\system32").Should().Be("windows-system32");
        Stem("a\r\nContent-Type: x{0000}b").Should().Be("a-content-type-x-b");
        Stem("a{202E}b{2066}c{200E}d{200F}e{061C}f").Should().Be("a-b-c-d-e-f", "bidi and other format characters are not text");
        Stem("a{0007}b{007F}c{0085}d{2028}e{2029}f").Should().Be("a-b-c-d-e-f");

        var hostile = Stem("x\"; filename=evil.exe\r\nSet-Cookie: a=b");
        hostile.Should().NotContainAny("\r", "\n", "\"", ";", "=", ":", " ");
    }

    [Fact]
    public void DashesAreCollapsedAndTrimmedAndTheStemIsLowerCase()
    {
        Stem("  --Hello,   World!!  ").Should().Be("hello-world");
        Stem("A - B -- C").Should().Be("a-b-c");
        Stem("ÉCOLE Привет").Should().Be("école-привет");
    }

    [Theory]
    [InlineData("Sessions report", "sessions-report")]
    [InlineData("Impact monthly", "impact-monthly")]
    [InlineData("Monthly money", "monthly-money")]
    [InlineData("Monthly Report 2026", "monthly-report-2026")]
    [InlineData("KJ & Co. (Q3)", "kj-co-q3")]
    [InlineData("Impact - Q3", "impact-q3")]
    [InlineData("Finance_2026", "finance-2026")]
    [InlineData("Café", "café")]
    [InlineData("x", "x")]
    public void OrdinaryLatinNamesAreLowerCasedPunctuationRunsBecomeOneDashAndAccentedLettersAreKept(string name, string expected) => Stem(name).Should().Be(expected);

    [Theory]
    [InlineData("a{FFFE}b")]
    [InlineData("a{FFFF}b")]
    [InlineData("a{FDD0}b")]
    [InlineData("a{FDEF}b")]
    [InlineData("a{1FFFE}b")]
    [InlineData("a{10FFFF}b")]
    [InlineData("a{10FFFE}b")]
    public void ANoncharacterIsASeparatorAndNeverThrows(string name) => Stem(name).Should().Be("a-b");

    [Theory]
    [InlineData("{3164}")]
    [InlineData("{115F}{1160}")]
    [InlineData("{FFA0}")]
    [InlineData("{034F}")]
    [InlineData("{200B}{2060}")]
    [InlineData("{FE0F}{FE00}")]
    [InlineData("{E0100}{E01EF}")]
    public void InvisibleDefaultIgnorableCharactersAloneGiveReport(string name) => Stem(name).Should().Be("report");

    [Fact]
    public void InvisibleDefaultIgnorableCharactersAreSeparatorsBetweenLetters()
    {
        Stem("a{3164}b").Should().Be("a-b");
        Stem("a{200B}b{2060}c{FE0F}d{E0100}e{034F}f{FFA0}g{1160}h{115F}i").Should().Be("a-b-c-d-e-f-g-h-i");
        Stem("র{200D}্য").Should().Be(T("র{200D}্য"), "the Bengali joiner handling is unchanged");
    }

    [Fact]
    public void NoCodePointMakesTheHelperThrowOrReturnSomethingUnsafe()
    {
        var points = new System.Collections.Generic.List<int>();
        for (var plane = 0; plane <= 0x10; plane++)
        {
            var start = plane * 0x10000;
            points.AddRange([start, start + 1, start + 0x7F, start + 0xFFFD, start + 0xFFFE, start + 0xFFFF]);
        }

        points.AddRange(Enumerable.Range(0xFDD0, 0x20));
        points.AddRange(Enumerable.Range(0, 0x20));
        points.AddRange(Enumerable.Range(0x7F, 0x21));
        points.AddRange(Enumerable.Range(0x2000, 0x70));
        points.AddRange(Enumerable.Range(0xFFF0, 0x10));
        points.AddRange(Enumerable.Range(0xE0000, 0x200));
        points.AddRange(Enumerable.Range(0xFE00, 0x10));
        points.AddRange(new[] { 0x2F, 0x5C, 0x3A, 0x2A, 0x3F, 0x22, 0x3C, 0x3E, 0x7C, 0x3164, 0x115F, 0x1160, 0xFFA0, 0x034F, 0x0130 });
        points = [.. points.Where(p => p is < 0xD800 or > 0xDFFF).Where(p => p <= 0x10FFFF).Distinct()];

        var texts = points.Select(char.ConvertFromUtf32).ToList();
        texts.AddRange(["\uD800", "\uDC00", "\uDBFF", "\uDFFF", "a\uD800b", "\uDC00\uD800"]);
        foreach (var text in texts.SelectMany(t => new[] { t, "a" + t + "b", t + t, "ক" + t + "ক্ষ" }))
        {
            foreach (var cap in new[] { 6, 7, 20, 150 })
            {
                var stem = ExportFileName.Stem(text, cap);
                var label = string.Concat(text.EnumerateRunes().Take(3).Select(r => "U+" + r.Value.ToString("X4", CultureInfo.InvariantCulture) + " "));
                stem.Should().NotBeNullOrEmpty(label);
                Bytes(stem).Should().BeLessThanOrEqualTo(cap, label);
                stem.Should().NotContainAny(["\\", "/", ":", "*", "?", "\"", "<", ">", "|", " ", ";", "="], label);
                foreach (var rune in stem.EnumerateRunes())
                {
                    var category = Rune.GetUnicodeCategory(rune);
                    category.Should().NotBe(UnicodeCategory.Control, label);
                    if (rune.Value is not (0x200C or 0x200D))
                    {
                        category.Should().NotBe(UnicodeCategory.Format, label + " (bidi and other format characters; only the joiners between letters may stay)");
                    }

                    category.Should().NotBe(UnicodeCategory.OtherNotAssigned, label);
                    category.Should().NotBe(UnicodeCategory.Surrogate, label);
                    rune.Value.Should().NotBe(0xFFFD, label);
                }

                new UTF8Encoding(false, true).GetBytes(stem).Should().NotBeEmpty(Strict);
            }
        }
    }

    [Fact]
    public void ALongNameIsCappedInUtf8BytesAndTheCapIsExactForLatin()
    {
        Stem(new string('a', 400)).Should().HaveLength(150);
        Stem("abcde fghij", 6).Should().Be("abcde", "a dash left at the cut is trimmed");
        Stem("abcdef", 6).Should().Be("abcdef");
        Stem("abcdefg", 6).Should().Be("abcdef");
    }

    [Fact]
    public void ALongBengaliNameFitsTheByteCapAndIsNeverCutThroughAVowelSignOrAConjunct()
    {
        var name = string.Join(' ', Enumerable.Repeat(Bengali + " " + Conjunct + "মা বো", 40));
        var full = Stem(name, 100_000);
        for (var cap = 6; cap <= 160; cap++)
        {
            var stem = Stem(name, cap);
            Bytes(stem).Should().BeLessThanOrEqualTo(cap, $"cap {cap}");
            new UTF8Encoding(false, true).GetBytes(stem).Should().NotBeEmpty(Strict);
            stem.Should().NotEndWith("-");
            if (stem == "report")
            {
                continue;
            }

            full.Should().StartWith(stem);
            stem.Should().NotEndWith("্").And.NotEndWith(T("{200D}"));
            if (full.Length > stem.Length)
            {
                var next = full[stem.Length];
                var category = CharUnicodeInfo.GetUnicodeCategory(next);
                category.Should().NotBe(UnicodeCategory.NonSpacingMark, $"cap {cap} cut before a combining mark");
                category.Should().NotBe(UnicodeCategory.SpacingCombiningMark, $"cap {cap} cut before a vowel sign");
                ((int)next).Should().NotBe(0x200D).And.NotBe(0x200C);
            }
        }
    }

    [Fact]
    public void ACutNeverLeavesHalfOfAConjunct()
    {
        // The conjunct is ka + virama + ssa (9 bytes). With 10 bytes of room the second one must not be cut to ka + virama.
        Stem(Conjunct + Conjunct, 10).Should().Be(Conjunct);
        Stem(Conjunct + Conjunct, 8).Should().Be("report", "not even one whole conjunct fits, so nothing is kept");
        Stem("ক" + Conjunct, 8).Should().Be("ক", "ka alone fits, the conjunct after it is dropped whole");
    }

    [Fact]
    public void ASurrogatePairIsNeverCut()
    {
        var name = string.Concat(Enumerable.Repeat("{10400}", 20));
        var lower = T("{10428}");
        Stem(name, 10).Should().Be(lower + lower, "two four-byte letters (lower-cased) fit in ten bytes");
        new UTF8Encoding(false, true).GetBytes(Stem(name, 10)).Should().HaveCount(8, Strict);
        Stem(name, 7).Should().Be(lower);
        Stem("abc{1D49C}", 6).Should().Be("abc", "the pair does not fit and is dropped whole");
    }

    [Fact]
    public void ALoneSurrogateIsTreatedAsPunctuation()
    {
        Stem("a{D800}b").Should().Be("a-b");
        Stem("{DC00}").Should().Be("report");
    }

    [Fact]
    public void ACapShorterThanTheFallbackIsRefused()
    {
        var act = () => ExportFileName.Stem("a", 5);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
