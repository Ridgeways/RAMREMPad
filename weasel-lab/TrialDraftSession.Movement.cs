using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

internal sealed partial class TrialDraftSession
{
    // Keep only positions for native undo/redo. No extra copies of document
    // contents or user input are retained in the move history.
    private readonly List<(int From, int To)> recentMoves = new();

    internal sealed class ParagraphMove
    {
        internal readonly int From, To, Start, End;
        internal readonly string Text;
        internal readonly List<Paragraph> Ordered;
        internal readonly List<(Paragraph Original, int Destination)> Parts = new();
        private readonly IReadOnlyList<DraftCodeBlock> blocks;

        internal ParagraphMove(TrialDraftSession session, int from, int to)
        {
            From = from;
            To = to;
            var paragraphs = session.Paragraphs;
            int first = Math.Min(from, to), last = Math.Max(from, to);
            Start = paragraphs[first].Start;
            End = paragraphs[last].End;
            Ordered = new List<Paragraph>(paragraphs);
            Ordered.RemoveAt(from);
            Ordered.Insert(to, paragraphs[from]);
            // Blank separators belong to the slots. Move only the paragraph
            // bodies, preserving varied gap lengths and trailing whitespace.
            var text = new StringBuilder(session.Text.Length);
            text.Append(session.Text, 0, Start);
            for (int i = first; i <= last; i++)
            {
                var original = Ordered[i];
                Parts.Add((original, text.Length));
                Ordered[i] = original with { Start = text.Length };
                text.Append(session.Text, original.Start, original.Length);
                if (i < last)
                    text.Append(session.Text, paragraphs[i].End, paragraphs[i + 1].Start - paragraphs[i].End);
            }
            text.Append(session.Text, End, session.Text.Length - End);
            Text = text.ToString();
            Parts.Sort((a, b) => a.Original.Start.CompareTo(b.Original.Start));
            blocks = DraftCodeBlock.Parse(Text);
        }

        internal bool HasSameStructure(TrialDraftSession session)
        {
            // Fences can delimit adjacent paragraphs even without a blank line.
            // A move must not merge them or swallow prose into an open block.
            using var check = new TrialDraftSession();
            check.Update(Text);
            if (check.Paragraphs.Count != Ordered.Count) return false;
            for (int i = 0; i < Ordered.Count; i++)
                if (check.Paragraphs[i].Start != Ordered[i].Start || check.Paragraphs[i].Length != Ordered[i].Length)
                    return false;
            var math = DraftMath.Parse(session.Text, session.CodeBlocks);
            return math.All(span => Map(span.Start, span.End - span.Start) >= 0) &&
                math.Count == DraftMath.Parse(Text, blocks).Count;
        }

        // Ranges crossing unrelated paragraphs cannot safely be applied after reordering.
        internal int Map(int start, int length)
        {
            if (start > End || start == End && length > 0 || start + length <= Start && start < Start) return start;
            int lo = 0, hi = Parts.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (Parts[mid].Original.Start <= start) lo = mid + 1;
                else hi = mid;
            }
            if (lo == 0) return -1;
            var (part, destination) = Parts[lo - 1];
            return start + length <= part.End ? destination + start - part.Start : -1;
        }

        internal void Apply(TrialDraftSession session)
        {
            session.Learning?.Relocate(this);
            session.AutoQueue.Relocate(this);
            session.SentenceQueue.Relocate(this);
            for (int i = session.codes.Count - 1; i >= 0; i--)
            {
                var code = session.codes[i];
                int start = Map(code.Start, code.Length);
                if (start < 0) session.codes.RemoveAt(i);
                else if (start != code.Start) session.codes[i] = code with { Start = start };
            }
            for (int i = session.Reviews.Count - 1; i >= 0; i--)
            {
                var review = session.Reviews[i];
                int start = Map(review.Start, review.Length);
                if (start >= 0) review.Start = start;
                else
                {
                    session.Reviews.RemoveAt(i);
                    review.Stale = true;
                    review.Request?.Cancel();
                    review.Request = null;
                }
            }
            session.Text = Text;
            session.Paragraphs = Ordered;
            session.CodeBlocks = blocks;
            // Consecutive moves can reuse the same two slots. Remember both
            // directions once observed so repeated undo/redo still maps the IDs.
            session.recentMoves.Remove((To, From));
            session.recentMoves.Insert(0, (To, From));
            if (session.recentMoves.Count > 32) session.recentMoves.RemoveAt(32);
        }
    }

    private bool RestoreParagraphMove(string text, int editStart, int removed)
    {
        if (recentMoves.Count == 0 || removed < 2 || !Text.AsSpan(editStart, removed).Contains('\n')) return false;
        foreach (var (from, to) in recentMoves)
        {
            if (Math.Max(from, to) >= Paragraphs.Count || Paragraphs[Math.Min(from, to)].Start > editStart ||
                Paragraphs[Math.Max(from, to)].End < editStart + removed) continue;
            var move = new ParagraphMove(this, from, to);
            if (move.Text != text || !move.HasSameStructure(this)) continue;
            move.Apply(this);
            return true;
        }
        return false;
    }
}
