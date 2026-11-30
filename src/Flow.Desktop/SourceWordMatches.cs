using System.Globalization;
using System.Text;

namespace Flow.Desktop;

internal static class SourceWordMatches
{
    public static bool IsWord(string value) => value.Length != 0 && value.EnumerateRunes().All(IsWordPart);

    public static IEnumerable<int> InLine(string line, string word)
    {
        if (word.Length == 0) yield break;
        int index = 0;
        while ((index = line.IndexOf(word, index, StringComparison.Ordinal)) >= 0)
        {
            var end = index + word.Length;
            Rune.DecodeLastFromUtf16(line.AsSpan(0, index), out var before, out _);
            Rune.DecodeFromUtf16(line.AsSpan(end), out var after, out _);
            if (!IsWordPart(before) && !IsWordPart(after))
                yield return index;
            index = end;
        }
    }

    private static bool IsWordPart(Rune value) => Rune.IsLetterOrDigit(value) || Rune.GetUnicodeCategory(value)
        is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.LetterNumber;
}
