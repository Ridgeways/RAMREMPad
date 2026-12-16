using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private bool TryDraftArrowNavigation(Keys key)
    {
        var document = DraftEditor;
        if (!document.IsRendered) return false;
        bool horizontal = key is Keys.Left or Keys.Right;
        bool forward = key is Keys.Right or Keys.Down;
        int caret = document.SourceSelectionStart + (forward ? document.SourceSelectionLength : 0);
        if (horizontal && document.UseWordNavigation(caret)) return false;

        var paragraphs = draft.Paragraphs;
        int index = FirstParagraphEndingAtOrAfter(paragraphs, caret);
        int target = -1;
        if (index < paragraphs.Count)
        {
            var current = paragraphs[index];
            if (forward)
            {
                if (caret < current.Start) target = DraftStops(current).First();
                else if (horizontal) target = DraftStops(current).FirstOrDefault(stop => stop > caret, -1);
                if (target < 0)
                    target = index + 1 < paragraphs.Count ? DraftStops(paragraphs[index + 1]).First() : current.End;
            }
            else
            {
                foreach (int stop in DraftStops(current))
                {
                    if (stop >= caret) break;
                    target = stop;
                    if (!horizontal) break;
                }
            }
        }
        if (!forward && index > 0 && target < 0)
        {
            var previous = DraftStops(paragraphs[index - 1]);
            target = horizontal ? previous.Last() : previous.First();
        }
        if (target < 0) target = forward ? draft.Text.Length : 0;
        document.SetSourceSelection(target, 0);
        document.RevealWritingCaret();
        return true;
    }

    // Read only the paragraphs being crossed. Rendered rows created by wrapping
    // don't introduce stops, and the source offsets stay valid through markup.
    private IEnumerable<int> DraftStops(TrialDraftSession.Paragraph paragraph)
    {
        if (DraftEditor.IsCodeBlockPosition(paragraph.Start) || DraftEditor.InTable(paragraph.Start))
        {
            yield return paragraph.Start;
            yield break;
        }
        bool found = false;
        for (int offset = paragraph.Start; offset < paragraph.End;)
        {
            int end = Math.Min(DraftInlineLineEnd(offset), paragraph.End);
            string line = DraftEditor.MaskMath(draft.Text[offset..end], offset);
            var (start, limit) = DraftInlineBody(line);
            char[] visible = null;
            foreach (var run in TrialDocumentEditor.NestedInlineRuns(line, start))
            {
                visible ??= line.ToCharArray();
                Array.Fill(visible, '\0', run.Start, run.BodyStart - run.Start);
                Array.Fill(visible, '\0', run.BodyEnd, run.End - run.BodyEnd);
                if (run.Kind == "code") Array.Fill(visible, '\ufffc', run.BodyStart, run.BodyEnd - run.BodyStart);
            }
            bool pending = true;
            for (int i = start; i < limit; i++)
            {
                char c = visible == null ? line[i] : visible[i];
                if (c == '\0' || char.IsWhiteSpace(c)) continue;
                if (c != '\ufffc' && draft.IsCloudBoundary(offset + i)) { pending = true; continue; }
                if (!pending || TrialDraftSession.IsClosingMark(c)) continue;
                yield return offset + i;
                found = true;
                pending = false;
            }
            offset = end + 1;
        }
        if (!found) yield return paragraph.Start;
    }
}
