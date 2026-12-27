using System;
using System.Collections.Generic;
using System.Linq;

// Coordinates use the same UTF-16 source offsets as the editor and the Rime records.
// New commits are incremental. Only an explicit batch action can enqueue existing
// text. Opening files, pasting, undoing and applying replies never start a sweep.
internal sealed class DraftAutoQueue
{
    private readonly List<(int Start, int End)> pending = new();
    private (int Start, int End, string Before, string After)? checkedSentence;
    internal bool Empty => pending.Count == 0;
    internal long LastInput { get; private set; }
    internal long NextCheck { get; set; }

    internal void Clear()
    {
        pending.Clear();
        checkedSentence = null;
        NextCheck = 0;
    }

    // One pass over the current source. Never add its text to the sentence queue.
    // Replacing the pending union avoids sending overlapping new commits twice.
    internal void QueueDocument(TrialDraftSession document, long idleSince)
    {
        pending.Clear();
        NextCheck = 0;
        LastInput = idleSince;
        int length = document.Text.Length;
        var excluded = document.CodeBlocks.Select(block => (block.Start, block.End))
            .Concat(DraftImageText.Ranges(document.Text))
            .Concat(document.Reviews.Where(item => !item.Stale && item.Length > 0)
                .Select(item => (item.Start, item.End))).OrderBy(span => span.Start);
        int cursor = 0;
        foreach (var span in excluded)
        {
            Include(cursor, Math.Min(span.Start, length));
            cursor = Math.Max(cursor, span.End);
        }
        Include(cursor, length);

        void Include(int start, int end)
        {
            if (start >= end) return;
            pending.Add((start, end));
        }
    }

    internal void Add(int start, int end, long now)
    {
        if (end <= start) return;
        int i = pending.FindIndex(span => span.End >= start);
        if (i < 0) pending.Add((start, end));
        else
        {
            while (i < pending.Count && pending[i].Start <= end)
            {
                start = Math.Min(start, pending[i].Start);
                end = Math.Max(end, pending[i].End);
                pending.RemoveAt(i);
            }
            pending.Insert(i, (start, end));
        }
        LastInput = now;
        NextCheck = now;
    }

    internal void Relocate(TrialDraftSession.ParagraphMove move)
    {
        if (checkedSentence is { } previous && previous.Start < move.End && previous.End > move.Start)
            checkedSentence = null;
        if (pending.Count == 0) return;
        var changed = pending.Where(p => p.Start < move.End && p.End > move.Start).ToArray();
        if (changed.Length == 0) return;
        Edit(move.Start, move.End - move.Start, move.End - move.Start);
        int index = 0;
        foreach (var (part, destination) in move.Parts)
        {
            while (index < changed.Length && changed[index].End <= part.Start) index++;
            for (int i = index; i < changed.Length && changed[i].Start < part.End; i++)
            {
                int begin = Math.Max(changed[i].Start, part.Start) - part.Start;
                int end = Math.Min(changed[i].End, part.End) - part.Start;
                Add(destination + begin, destination + end, LastInput);
            }
        }
    }

    // Exclude the edited interval, shifting untouched text with the document.
    internal void Edit(int start, int removed, int inserted)
    {
        int end = start + removed, delta = inserted - removed;
        if (checkedSentence is { } seen && start < seen.End)
            checkedSentence = end <= seen.Start
                ? (seen.Start + delta, seen.End + delta, seen.Before, seen.After) : null;
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            var span = pending[i];
            if (span.End <= start) break;
            if (span.Start >= end) pending[i] = (span.Start + delta, span.End + delta);
            else
            {
                pending.RemoveAt(i);
                if (span.End > end) pending.Insert(i, (start + inserted, span.End + delta));
                if (span.Start < start) pending.Insert(i, (span.Start, start));
            }
        }
        NextCheck = 0;
    }

    // A successful no-change sentence reply can obviate a later idle batch.
    // Keep the tail eligible for a second look when more context arrives.
    internal void RememberSentence(int start, int length, string before, string after) =>
        checkedSentence = (start, start + length, before, after);

    internal bool DeferRepeatedBatch(int start, int length, int fullLength, string before, string after)
    {
        if (checkedSentence is not { } seen || start != seen.Start || start + length != seen.End ||
            !seen.Before.EndsWith(before, StringComparison.Ordinal) || !seen.After.StartsWith(after, StringComparison.Ordinal))
            return false;
        if (Empty)
        {
            Add(start, start + fullLength, LastInput);
            NextCheck = long.MaxValue;
        }
        return true;
    }

    // Reuse F8's boundaries and delimiter handling, clipped to consecutive new
    // commits. An old document, a paste or a manually reviewed range is never a target.
    internal bool TakeSentence(TrialDraftSession draft, long now, out (int Start, int Length) target)
    {
        target = default;
        string source = draft.Text;
        NextCheck = long.MaxValue; // New input or an edit wakes an unfinished sentence.
        for (int i = 0; i < pending.Count; i++)
        {
            var (start, end) = pending[i];
            int cut = start;
            while (cut < end && !draft.IsCloudBoundary(cut) && source[cut] != '\n') cut++;
            if (cut == end) continue;

            // At the end of "3." or "1," the right-hand digit isn't known yet.
            // Other punctuation (including Chinese commas) triggers on this tick.
            if (cut == source.Length - 1 && cut > start && now < LastInput + 350 &&
                (source[cut] == '.' && char.IsAsciiLetterOrDigit(source[cut - 1]) ||
                 source[cut] == ',' && char.IsAsciiDigit(source[cut - 1])))
            {
                NextCheck = Math.Min(NextCheck, LastInput + 350);
                continue;
            }
            bool plainBreak = !draft.IsCloudBoundary(cut);
            if (plainBreak) cut++;
            else
            {
                while (cut < end && draft.IsCloudBoundary(cut)) cut++;
                target = draft.ClosedCloudClause(start, cut, end);
                while (cut < end && TrialDraftSession.IsClosingMark(source[cut])) cut++;
            }
            if (cut == end) pending.RemoveAt(i);
            else pending[i] = (cut, end);
            if (!plainBreak && target.Length > 0)
            {
                NextCheck = 0;
                return true;
            }
            i--;
        }
        return false;
    }

    internal bool Take(string source, int min, int max, int seconds, long now, out (int Start, int Length) target)
    {
        target = default;
        long idleAt = LastInput + seconds * 1000L;
        while (pending.Count > 0)
        {
            var (start, end) = pending[0];
            int limit = Math.Min(end, start + max);
            if (limit < end && char.IsLowSurrogate(source[limit])) limit--;
            int cut = limit;
            if (now < idleAt && pending.Count == 1 && end - start < max)
            {
                // Let at least one further commit supply right-hand context.
                cut = start;
                for (int i = start + min - 1; i < limit - 1; i++)
                    if (IsBoundary(source[i])) { cut = i + 1; break; }
                if (cut == start)
                {
                    NextCheck = idleAt;
                    return false;
                }
            }
            else if (limit < end)
            {
                for (int i = limit - 1; i >= start + min - 1; i--)
                    if (IsBoundary(source[i])) { cut = i + 1; break; }
            }
            if (cut == end) pending.RemoveAt(0);
            else pending[0] = (cut, end);
            while (start < cut && char.IsWhiteSpace(source[start])) start++;
            if (cut > start)
            {
                target = (start, cut - start);
                return true;
            }
        }
        return false;
    }

    private static bool IsBoundary(char ch) => ch is '。' or '！' or '？' or '；' or '，' or '!' or '?' or ';' or '\n';
}
