using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

// Full pinyin with explicit syllable boundaries works for every input scheme
// and for reopened documents whose original keystrokes are no longer known.
internal static class DraftReviewTerms
{
    private const int MaxWords = 12;
    private const int MaxQueries = 128;
    private const int MaxReadingsPerStart = 8;

    internal static TrialTermHint[] Find(RimeLab lab, string text, IReadOnlyList<(int Offset, string Pinyin)> readings)
    {
        if (readings.Count < 2 || !lab.HasInputScheme(RimeLab.FullPinyinSchema)) return null;
        var queries = new List<(int Index, string Keys)>();
        var variants = new List<(int Index, string Keys)>();
        for (int start = 0; start + 1 < readings.Count && queries.Count < MaxQueries; start++)
        {
            int position = readings[start].Offset;
            string[] paths = [""];
            int length = 0;
            for (int i = start; i < readings.Count && i < start + 4; i++)
            {
                var (offset, pinyin) = readings[i];
                if (offset != position || !Rune.TryGetRuneAt(text, position, out Rune c) || !HanText.IsHan(c.Value)) break;
                string[] keys = pinyin.Split('/').Select(ToKeys).Where(s => s != null).Distinct().ToArray();
                if (keys.Length == 0) break;
                paths = keys.SelectMany(key => paths.Select(path => path.Length == 0 ? key : path + "'" + key))
                    .Take(MaxReadingsPerStart).ToArray();
                position += c.Utf16SequenceLength;
                length++;
            }
            if (length < 2) continue;
            // Each full lookup also yields its shorter dictionary prefixes.
            queries.Add((start, paths[0]));
            for (int i = 1; i < paths.Length && variants.Count < MaxQueries; i++)
                variants.Add((start, paths[i]));
        }
        if (queries.Count == 0) return null;
        var matches = new List<(TrialTermHint Hint, int Count)>();
        foreach (var (index, term) in lab.LookupReviewTerms(queries.Concat(variants).Take(MaxQueries)))
        {
            int count = term.EnumerateRunes().Count();
            if (count is < 2 or > 4 || index + count > readings.Count || !HanText.TryHanOffsets(term, count, out _)) continue;
            int offset = readings[index].Offset;
            int last = readings[index + count - 1].Offset;
            int end = last + Rune.GetRuneAt(text, last).Utf16SequenceLength;
            // Don't reveal the original choice to the blind pass or encourage
            // another selection of the very word the user just rejected.
            if (text.AsSpan(offset, end - offset).SequenceEqual(term)) continue;
            matches.Add((new TrialTermHint(offset, term), count));
        }
        if (matches.Count == 0) return null;
        return matches.Distinct().OrderByDescending(match => match.Count)
            .GroupBy(match => match.Hint.Offset)
            .SelectMany(group => group.Where(m => m.Count == group.First().Count).Take(3))
            .Take(MaxWords).Select(match => match.Hint).OrderBy(hint => hint.Offset).ToArray();
    }

    private static string ToKeys(string reading)
    {
        if (reading.Length == 0) return null;
        int tone = reading[^1] - '1';
        string letters = tone is >= 0 and < 4 ? reading[..^1] : reading;
        if (letters.Length == 0 || !letters.All(char.IsAsciiLetterLower)) return null;
        return tone is >= 0 and < 4 ? letters + RimeLab.DefaultToneTriggers[tone] : letters;
    }
}
