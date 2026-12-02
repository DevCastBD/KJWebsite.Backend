using System.Globalization;
using System.Text;

namespace KJWebsite.BuildingBlocks.Exports;

/// <summary>
/// Turns a human name (a report title, in any script) into the stem of a file name. Letters and digits of every script are kept, together with the combining marks that belong to
/// them, so a Bengali name keeps its vowel signs and conjuncts. Everything else (spaces, punctuation, path and Windows-forbidden characters, control and bidi characters) becomes one
/// dash, so the stem can never carry a path separator, a quote or a line break into a header, a zip entry or a mail attachment.
/// </summary>
public static class ExportFileName
{
    public const string Fallback = "report";

    // Viramas and the joiners join the letter before them to the letter after them: a cut right after one would leave half a conjunct.
    private static readonly HashSet<int> Joiners =
    [
        0x200C, 0x200D, 0x094D, 0x09CD, 0x0A4D, 0x0ACD, 0x0B4D, 0x0BCD, 0x0C4D, 0x0CCD, 0x0D4D, 0x0DCA, 0x1039, 0x17D2
    ];

    /// <summary>The stem for <paramref name="name"/>, lower case, at most <paramref name="maxUtf8Bytes"/> UTF-8 bytes (at least 6, the length of the fallback), never empty: `report` when nothing is left.</summary>
    public static string Stem(string? name, int maxUtf8Bytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxUtf8Bytes, Encoding.UTF8.GetByteCount(Fallback));
        var reduced = Reduce(name ?? string.Empty);
        var capped = Cap(reduced, maxUtf8Bytes).Trim('-');
        return capped.Length == 0 ? Fallback : capped;
    }

    private static string Reduce(string name)
    {
        // Lone surrogates and noncharacters cannot be normalised (string.Normalize throws on U+FFFE): each becomes U+FFFD, which is then treated as punctuation.
        var clean = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            clean.Append(IsNoncharacter(rune.Value) ? "�" : rune.ToString());
        }

        var text = SafeNormalize(SafeNormalize(clean.ToString()).ToLowerInvariant());
        var runes = text.EnumerateRunes().ToArray();
        var result = new StringBuilder(text.Length);
        var lastKept = false;
        for (var i = 0; i < runes.Length; i++)
        {
            var rune = runes[i];
            var keep = !IsInvisible(rune.Value) && (Rune.IsLetterOrDigit(rune)
                || (lastKept && IsCombiningMark(rune))
                || (lastKept && rune.Value is 0x200C or 0x200D && i + 1 < runes.Length && !IsInvisible(runes[i + 1].Value) && (Rune.IsLetterOrDigit(runes[i + 1]) || IsCombiningMark(runes[i + 1]))));
            if (keep)
            {
                result.Append(rune.ToString());
                lastKept = true;
            }
            else if (lastKept)
            {
                result.Append('-');
                lastKept = false;
            }
        }

        return result.ToString().Trim('-');
    }

    private static string SafeNormalize(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return text;
        }
    }

    private static bool IsNoncharacter(int value) => (value & 0xFFFE) == 0xFFFE || value is >= 0xFDD0 and <= 0xFDEF;

    /// <summary>Default-ignorable characters that draw nothing (Hangul fillers, combining grapheme joiner, zero width space, word joiner, variation selectors): a name made of them would look empty, so they are separators. The joiners U+200C and U+200D are not in this set; they are handled with their neighbours.</summary>
    private static bool IsInvisible(int value) =>
        value is 0x3164 or 0x115F or 0x1160 or 0xFFA0 or 0x034F or 0x200B or 0x2060 or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF);

    private static bool IsCombiningMark(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;

    /// <summary>Cuts at a text-element boundary (never inside a vowel sign, a conjunct or a surrogate pair) so the UTF-8 length fits. A single text element (or a joined chain of them) longer than the cap with no separator cannot be cut safely, so nothing is kept and the caller falls back to `report`.</summary>
    private static string Cap(string stem, int maxUtf8Bytes)
    {
        if (Encoding.UTF8.GetByteCount(stem) <= maxUtf8Bytes)
        {
            return stem;
        }

        var elements = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(stem);
        while (enumerator.MoveNext())
        {
            var element = (string)enumerator.Current;
            if (elements.Count > 0 && EndsWithJoiner(elements[^1]))
            {
                elements[^1] += element;
            }
            else
            {
                elements.Add(element);
            }
        }

        var kept = new StringBuilder();
        var bytes = 0;
        foreach (var element in elements)
        {
            var size = Encoding.UTF8.GetByteCount(element);
            if (bytes + size > maxUtf8Bytes)
            {
                break;
            }

            kept.Append(element);
            bytes += size;
        }

        return kept.ToString();
    }

    private static bool EndsWithJoiner(string element) => Joiners.Contains(element.EnumerateRunes().Last().Value);
}
