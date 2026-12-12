using System;
using System.Collections.Generic;

// Coordinates use the same UTF-16 source offsets as the editor and the Rime records.
// Only new commits enter this queue. File loads, paste, undo and model replies can
// move or invalidate ranges, but can never enqueue text.
internal sealed class DraftAutoQueue
{
    private readonly List<(int Start, int End)> pending = new();
    internal bool Empty => pending.Count == 0;
    internal long LastInput { get; private set; }
    internal long NextCheck { get; set; }

    internal void Clear()
    {
        pending.Clear();
        NextCheck = 0;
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

    // Exclude the edited interval, shifting untouched text with the document.
    internal void Edit(int start, int removed, int inserted)
    {
        int end = start + removed, delta = inserted - removed;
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
