using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows.Forms;

public sealed partial class TrialDocumentEditor
{
    private static (Match Heading, Match Task, Match Bullet, int Quote, Match Ordered, int Prefix)
        LineMarkup(string document, int offset, string line)
    {
        var heading = GetHeadingPrefix(line);
        var task = TaskPrefix.Match(line);
        var bullet = Bullet.Match(line);
        int quote = QuotePrefixAt(document, offset, line);
        if (heading.Success || task.Success || bullet.Success || quote > 0)
            return (heading, task, bullet, quote, null, heading.Success ? heading.Length :
                task.Success ? task.Length : bullet.Success ? bullet.Length : quote);
        var ordered = OrderedItemAt(document, offset);
        return (heading, task, bullet, quote, ordered.Item, ordered.Item == null ? 0 : ordered.BodyStart - offset);
    }

    // Parse only the line the caret enters. The normal formatter and this
    // pass share both the block prefix and nested inline delimiter rules.
    private int inlineLineStart = -1, inlineLineEnd;
    private int inlinePrefix;
    private bool inlineHardBreak;
    private readonly List<InlineRun> inlineLineRuns = new();
    private (int Start, int Length)[] exposedInline = Array.Empty<(int, int)>();

    private (int Start, int Length)[] EditableDelimiters(int caret, int length)
    {
        if (!IsRendered || ReadOnly || !Focused || length != 0 || replacingDocument ||
            caret < 0 || caret > lastDocument.Length) return Array.Empty<(int, int)>();

        if (inlineLineStart < 0 || caret < inlineLineStart || caret > inlineLineEnd)
        {
            inlineLineStart = LineStart(lastDocument, caret);
            inlineLineEnd = LineEnd(lastDocument, inlineLineStart);
            inlineLineRuns.Clear();
            if (lastDocument.AsSpan(inlineLineStart, inlineLineEnd - inlineLineStart).IndexOfAny("*_~=<`") >= 0 &&
                !IsCodeBlockPosition(inlineLineStart) && !InTable(inlineLineStart) && !imageLines.ContainsKey(inlineLineStart))
            {
                string line = MaskMath(lastDocument[inlineLineStart..inlineLineEnd], inlineLineStart);
                if (!IsRule(line))
                {
                    inlinePrefix = LineMarkup(lastDocument, inlineLineStart, line).Prefix;
                    inlineHardBreak = inlineLineEnd < lastDocument.Length && HasMarkdownLineBreakMarker(line, line.Length);
                    inlineLineRuns.AddRange(NestedInlineRuns(line, inlinePrefix));
                }
            }
        }
        int column = caret - inlineLineStart;
        List<(int, int)> ranges = null;
        foreach (var run in inlineLineRuns)
        {
            if (run.Kind == "link" || column < run.Start || column > run.End) continue;
            ranges ??= new();
            ranges.Add((inlineLineStart + run.Start, run.BodyStart - run.Start));
            ranges.Add((inlineLineStart + run.BodyEnd, run.End - run.BodyEnd));
        }
        return ranges?.ToArray() ?? Array.Empty<(int, int)>();
    }

    private void UpdateInlineEditing()
    {
        if (formatting || adjustingCaret || replacingDocument || !IsHandleCreated ||
            Disposing || IsDisposed || TextLength != lastDocument.Length) return;
        int start = SelectionStart, length = SelectionLength;
        var next = EditableDelimiters(start, length);
        if (exposedInline.AsSpan().SequenceEqual(next)) return;
        WithFormattingPaused(start, length, () =>
        {
            foreach (var (at, count) in exposedInline) HideMarkdown(at, count);
            exposedInline = next;
            RevealInlineDelimiters();
        });
    }

    private void RevealInlineDelimiters()
    {
        if (exposedInline.Length == 0) return;
        // RichEdit widens selections to a contiguous hidden run. Open the line
        // first so revealing a star cannot reveal a task, quote or link beside it.
        Select(inlineLineStart, inlineLineEnd - inlineLineStart);
        SetFormat(FormatSelection, Hidden, 0);
        foreach (var (start, length) in exposedInline)
        {
            Select(start, length);
            SetFormat(FormatSelection, AutomaticColor, 0, foreground: SecondaryInk);
        }
        if (inlinePrefix > 0) HideMarkdown(inlineLineStart, inlinePrefix);
        foreach (var run in inlineLineRuns)
        {
            if (Array.IndexOf(exposedInline, (inlineLineStart + run.Start, run.BodyStart - run.Start)) >= 0) continue;
            HideMarkdown(inlineLineStart + run.Start, run.BodyStart - run.Start);
            HideMarkdown(inlineLineStart + run.BodyEnd, run.End - run.BodyEnd);
        }
        if (inlineHardBreak) HideMarkdown(inlineLineEnd - 1, 1);
    }
}
