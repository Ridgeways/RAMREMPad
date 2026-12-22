using System;
using System.Collections.Generic;

internal sealed partial class TrialDraftSession
{
    // A swipe edits only Markdown delimiters. Never retain a copy of the
    // intervening paragraphs just to follow native Undo/Redo.
    internal readonly record struct StyleEdit(int Start, string Before, string After)
    {
        internal int Delta => After.Length - Before.Length;

        internal static int Map(List<StyleEdit> edits, int position)
        {
            int delta = 0;
            foreach (var edit in edits)
            {
                if (position < edit.Start) break;
                if (position <= edit.Start + edit.Before.Length)
                {
                    if (edit.After.Length > 1 && edit.After[0] == '\n') return edit.Start + delta;
                    return edit.Start + delta + edit.After.Length;
                }
                delta += edit.Delta;
            }
            return position + delta;
        }
    }

    private readonly List<List<StyleEdit>> recentStyles = new();

    // Native undo sends a single TextChanged covering the entire sweep.
    // Recognise it only when every marker and every untouched span match.
    private bool MatchesStyleEdits(string text, List<StyleEdit> edits)
    {
        int before = 0, after = 0;
        foreach (var edit in edits)
        {
            int skip = edit.Start - before;
            if (skip < 0 || edit.Start > Text.Length - edit.Before.Length ||
                skip > text.Length - after - edit.After.Length ||
                !Text.AsSpan(edit.Start, edit.Before.Length).SequenceEqual(edit.Before) ||
                !text.AsSpan(after + skip, edit.After.Length).SequenceEqual(edit.After) ||
                !Text.AsSpan(before, skip).SequenceEqual(text.AsSpan(after, skip))) return false;
            before = edit.Start + edit.Before.Length;
            after += skip + edit.After.Length;
        }
        return Text.AsSpan(before).SequenceEqual(text.AsSpan(after));
    }

    private bool RestoreStyleEdits(string text, int start, int removed, int inserted)
    {
        if (recentStyles.Count == 0 || !Text.AsSpan(start, removed).Contains('\n') &&
            !text.AsSpan(start, inserted).Contains('\n')) return false;
        for (int i = 0; i < recentStyles.Count; ++i)
        {
            var edits = recentStyles[i];
            if (edits[0].Start > start || !MatchesStyleEdits(text, edits)) continue;
            recentStyles.RemoveAt(i);
            ApplyStyleEdits(text, edits);
            return true;
        }
        return false;
    }

    internal void ApplyStyleEdits(string text, List<StyleEdit> edits)
    {
        if (edits.Count == 1 || !MatchesStyleEdits(text, edits))
        {
            Update(text, edits[0].Start, edits[0].Before.Length);
            return;
        }

        // Preserve the IDs of intermediate paragraphs and the input records
        // on their bodies. Only ranges touching a real edit need invalidation.
        var inverse = new List<StyleEdit>(edits.Count);
        var positions = new Dictionary<long, int>();
        int delta = 0, next = 0;
        foreach (var paragraph in Paragraphs)
        {
            if (paragraph.Start > edits[^1].Start) break;
            if (paragraph.End < edits[0].Start) continue;
            while (next < edits.Count && edits[next].Start < paragraph.Start)
                delta += edits[next++].Delta;
            positions[paragraph.Id] = paragraph.Start + delta;
        }

        delta = 0;
        foreach (var edit in edits)
        {
            inverse.Add(new(edit.Start + delta, edit.After, edit.Before));
            delta += edit.Delta;
        }
        for (int i = edits.Count - 1; i >= 0; i--)
        {
            var edit = edits[i];
            AdjustDraftRanges(text, edit.Start, edit.Before.Length, edit.After.Length, null, markersOnly: true);
        }
        Text = text;
        UpdateParagraphs(edits[0].Start, edits[^1].Start + edits[^1].Before.Length, delta, positions);
        recentStyles.Insert(0, inverse);
        if (recentStyles.Count > 32) recentStyles.RemoveAt(32);
    }
}
