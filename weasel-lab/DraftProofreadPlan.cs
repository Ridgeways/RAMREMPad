using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

// Source coordinates refer to the snapshot the user approved. Live review
// anchors move with edits; neither new typing nor an excluded span can become
// context for a later request.
internal sealed class DraftProofreadPlan
{
    private const int LongSelection = 16;
    private const int BatchLimit = 600;
    internal sealed record Batch(int Start, int Length, int Before, int After)
    {
        internal TrialDraftSession.Review Anchor { get; } = new()
        {
            Start = Start, Length = Length, SelectionProofread = true
        };
    }

    internal readonly List<Batch> Batches = new();
    internal int TargetLength { get; private set; }
    internal long ContextLength { get; private set; }
    internal int Position;
    internal bool NeedsConfirmation => TargetLength >= 500 || Batches.Count >= 3 || TargetLength + ContextLength > 2400;

    internal static bool IsProofread(TrialDraftSession document, int start, int length, bool expanded)
    {
        string text = document.Text;
        int end = start + length;
        bool boundary = false, han = false;
        int count = 0;
        for (int i = start; i < end; i++)
        {
            if (text[i] == '\n' || document.IsCloudBoundary(i)) boundary = true;
            if (!char.IsWhiteSpace(text[i]) && !char.IsLowSurrogate(text[i])) count++;
            if (Rune.TryGetRuneAt(text, i, out var rune) && HanText.IsHan(rune.Value)) han = true;
            if (han && (expanded || boundary || count >= LongSelection)) return true;
        }
        // Keep short raw spelling selections eligible for the existing repair path.
        if (!han) return length > 65 || (boundary && expanded);
        // A drag often stops just before the final punctuation.
        return count > 4 && end < text.Length && document.IsCloudBoundary(end) &&
            (start == 0 || text[start - 1] == '\n' || document.IsCloudBoundary(start - 1));
    }

    internal DraftProofreadPlan(TrialDraftSession session, int start, int length, int before, int after,
        IEnumerable<TrialDraftSession.Review> protectedReviews)
    {
        string text = session.Text;
        int end = start + length;
        var barriers = session.CodeBlocks.Select(block => (block.Start, block.End))
            .Concat(DraftImageText.Ranges(text))
            .Concat(DraftMath.Parse(text, session.CodeBlocks).Select(span => (span.Start, span.End)))
            .Concat(InlineBarriers(text))
            .Concat(protectedReviews.Select(item => (item.Start, item.End)));
        int left = 0;
        foreach (var span in barriers.OrderBy(span => span.Start))
        {
            if (span.End <= left) continue;
            Include(left, span.Start);
            left = span.End;
            if (left >= end) return;
        }
        Include(left, text.Length);

        void Include(int from, int to)
        {
            int cursor = Math.Max(from, start), stop = Math.Min(to, end);
            while (cursor < stop)
            {
                while (cursor < stop && char.IsWhiteSpace(text[cursor])) cursor++;
                if (cursor >= stop) break;
                int cut = cursor + Math.Min(BatchLimit, stop - cursor);
                if (cut < stop)
                {
                    if (char.IsLowSurrogate(text[cut])) cut--;
                    for (int i = cut - 1; i >= cursor + BatchLimit / 2; i--)
                        if (text[i] == '\n' || session.IsCloudBoundary(i)) { cut = i + 1; break; }
                }
                int size = cut - cursor;
                foreach (var rune in text.AsSpan(cursor, size).EnumerateRunes())
                {
                    if (!HanText.IsHan(rune.Value)) continue;
                    var batch = new Batch(cursor, size, Math.Min(before, cursor - from), Math.Min(after, to - cut));
                    Batches.Add(batch);
                    TargetLength += size;
                    ContextLength += batch.Before + batch.After;
                    break;
                }
                cursor = cut;
            }
        }
    }

    private static IEnumerable<(int Start, int End)> InlineBarriers(string text)
    {
        if (text.AsSpan().IndexOfAny('`', '[') < 0) yield break;
        for (int offset = 0; offset < text.Length;)
        {
            int end = text.IndexOf('\n', offset);
            if (end < 0) end = text.Length;
            if (text.AsSpan(offset, end - offset).IndexOfAny('`', '[') >= 0)
            {
                foreach (var run in TrialDocumentEditor.NestedInlineRuns(text[offset..end], 0))
                {
                    if (run.Kind == "code") yield return (offset + run.Start, offset + run.End);
                    if (run.Kind == "link") yield return (offset + run.BodyEnd, offset + run.End);
                }
            }
            offset = end + 1;
        }
    }
}
