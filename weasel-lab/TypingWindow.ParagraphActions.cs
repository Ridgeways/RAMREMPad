using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private const string DefaultQuickParagraphStyle = "- [ ] ";
    private static readonly (string Label, string Marker)[] QuickParagraphStyles =
    {
        ("待办", DefaultQuickParagraphStyle), ("引用", "> "), ("项目列表", "- "), ("有序列表", "1. "),
        ("标题 H1", "# "), ("标题 H2", "## "), ("标题 H3", "### "), ("标题 H4", "#### "),
        ("标题 H5", "##### "), ("标题 H6", "###### "), ("代码块", DraftCodeMarker), ("展开段落菜单", "")
    };
    private bool skipSingleTaskMarker = true;
    private string quickParagraphStyle = DefaultQuickParagraphStyle;

    private (TabPage Page, DraftModelSwitch SkipTask, DraftSettingsChoice Style)
        CreateDraftParagraphSettings(Func<int, int> px)
    {
        var page = new TabPage("段落") { BackColor = TrialDocumentEditor.Paper };
        var panel = new Panel { AutoScroll = true };
        page.Controls.Add(new DraftScrollFrame(panel) { Dock = DockStyle.Fill });
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top, ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(px(14), px(12), px(14), px(8))
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.Controls.Add(layout);
        var skip = new DraftModelSwitch
        {
            Text = "复制段落时去掉待办标记", Checked = skipSingleTaskMarker, AutoSize = true,
            Cursor = Cursors.Hand, Anchor = AnchorStyles.Left, Margin = Padding.Empty,
            MinimumSize = new Size(px(214), px(27))
        };
        skip.AccessibleName = skip.Text;
        layout.Controls.Add(skip);
        layout.Controls.Add(new Label
        {
            Text = "仅限整段是一条待办。源码保留标记。", AutoSize = true, ForeColor = TrialDocumentEditor.SecondaryInk,
            MaximumSize = new Size(px(290), 0), Margin = new Padding(0, px(6), 0, 0)
        });
        const string actionLabel = "右键单击段落复制图标";
        layout.Controls.Add(new Label { Text = actionLabel, AutoSize = true, Margin = new Padding(0, px(22), 0, px(7)) });
        var style = new DraftSettingsChoice(this, cloud: false)
        {
            AccessibleName = actionLabel, Dock = DockStyle.Top, Height = px(32), Margin = Padding.Empty
        };
        style.SetOptions(QuickParagraphStyles.Select(item => item.Label).ToArray(),
            Array.FindIndex(QuickParagraphStyles, item => item.Marker == quickParagraphStyle));
        layout.Controls.Add(style);
        return (page, skip, style);
    }

    private void MoveDraftParagraph(long id, int to)
    {
        int from = draft.Paragraphs.FindIndex(p => p.Id == id);
        if (from < 0 || from == to || (uint)to >= (uint)draft.Paragraphs.Count || DraftEditor.ReadOnly) return;
        var plan = new TrialDraftSession.ParagraphMove(draft, from, to);
        if (plan.Text == draft.Text) return;
        if (!plan.HasSameStructure(draft))
        {
            SetDraftStatus("移动会改变段落或公式结构，已保留原位置");
            return;
        }
        int length = DraftEditor.SourceSelectionLength;
        int caret = plan.Map(DraftEditor.SourceSelectionStart, length);
        if (caret < 0)
        {
            // A selection extending past the moved paragraph is no longer contiguous.
            caret = plan.Ordered[to].Start;
            length = 0;
        }
        Point viewport = DraftEditor.GetViewport();
        updatingDraftFormat = writingEditor = true;
        try
        {
            DraftEditor.ReplaceSourceRange(plan.Start, plan.End - plan.Start, plan.Text[plan.Start..plan.End]);
            if (DraftEditor.DocumentText == plan.Text) plan.Apply(draft);
            else UpdateDraftDocument();
            PruneDraftReplies();
            DraftEditor.SetSourceSelection(caret, length);
            DraftEditor.Focus();
            DraftEditor.RestoreViewport(viewport);
        }
        finally
        {
            updatingDraftFormat = writingEditor = false;
            draftInlineBar.Hide();
            QueueDraftChrome();
            QueueDraftInlineBar();
        }
    }

    private bool TryDraftQuickParagraphStyle(long id)
    {
        if (!CanSweepDraftStyle(id)) return false;
        ApplyDraftBlock(id, quickParagraphStyle, singleTask: quickParagraphStyle == DefaultQuickParagraphStyle,
            keepViewport: true);
        return true;
    }

    private bool CanSweepDraftStyle(long id)
    {
        if (quickParagraphStyle.Length == 0 || !DraftEditor.IsRendered || DraftEditor.ReadOnly) return false;
        var paragraph = draft.Paragraphs.Find(p => p.Id == id);
        return paragraph != null && (!DraftEditor.IsLiteralPosition(paragraph.Start) ||
            quickParagraphStyle == DraftCodeMarker && DraftParagraphStyle(paragraph) == DraftCodeMarker);
    }

    private void ApplyDraftStyleSweep(int anchor, int last, bool tasks)
    {
        var document = DraftEditor;
        if (!document.IsRendered || document.ReadOnly) return;
        int first = Math.Min(anchor, last), limit = Math.Max(anchor, last);
        if (first < 0 || limit > draft.Text.Length) return;
        var edits = new List<TrialDraftSession.StyleEdit>();
        if (tasks)
        {
            // A checkbox addresses one item. Another task can be just one
            // newline away in the same logical paragraph.
            int previous = -1;
            for (int line = first; line <= limit;)
            {
                int end = draft.Text.IndexOf('\n', line);
                var item = document.TaskStartingAt(line, end < 0 ? draft.Text.Length : end);
                if (item != null)
                {
                    var above = line > 0 ? document.TaskItemAt(line - 1) : null;
                    // A removed item must not become a continuation of a
                    // checked neighbour. Don't add gaps within the cleared run.
                    string gap = above != null && above.Index != previous ? "\n" : "";
                    edits.Add(new(line, draft.Text.Substring(line, item.Length), gap));
                    previous = line;
                }
                if (end < 0) break;
                line = end + 1;
            }
        }
        else
        {
            var origin = draft.AtCaret(anchor);
            if (origin == null || !CanSweepDraftStyle(origin.Id)) return;
            if (anchor == last) { TryDraftQuickParagraphStyle(origin.Id); return; }
            bool remove = DraftParagraphStyle(origin) == quickParagraphStyle;
            for (int i = FirstParagraphEndingAtOrAfter(draft.Paragraphs, first); i < draft.Paragraphs.Count; i++)
            {
                var span = draft.Paragraphs[i];
                if (span.Start > limit) break;
                var current = DraftParagraphStyle(span);
                if ((current == quickParagraphStyle) != remove) continue;
                if (document.IsLiteralPosition(span.Start) && current != DraftCodeMarker) continue;
                if (current == DraftCodeMarker && quickParagraphStyle != DraftCodeMarker) continue;
                PlanDraftBlock(span, current, remove ? "" : quickParagraphStyle,
                    quickParagraphStyle == DefaultQuickParagraphStyle, edits);
            }
        }
        if (edits.Count == 0) return;

        int start = document.SourceSelectionStart, endSelection = start + document.SourceSelectionLength;
        int Map(int position) => TrialDraftSession.StyleEdit.Map(edits, position);
        updatingDraftFormat = writingEditor = true;
        try
        {
            document.EditKeepingViewport(() =>
            {
                document.ReplaceStyleMarkers(edits);
                draft.ApplyStyleEdits(document.DocumentText, edits);
                PruneDraftReplies();
                int selection = Map(start);
                document.SetSourceSelection(selection, Math.Max(0, Map(endSelection) - selection));
            }, Map);
        }
        finally
        {
            updatingDraftFormat = writingEditor = false;
            draftInlineBar.Hide();
            QueueDraftChrome();
            QueueDraftInlineBar();
        }
    }

    private string DraftParagraphForCopy(TrialDraftSession.Paragraph paragraph)
    {
        int start = paragraph.Start;
        if (skipSingleTaskMarker && DraftEditor.IsRendered && !DraftEditor.IsLiteralPosition(start))
        {
            int end = draft.Text.IndexOf('\n', start, paragraph.Length);
            int prefix = TrialDocumentEditor.TaskPrefixLength(draft.Text[start..(end < 0 ? paragraph.End : end)]);
            // A wrapped task can have continuation lines. Never strip the first
            // item of a list or a mixed block while keeping the later markers.
            if (prefix > 0 && !HasFollowingListItem(paragraph)) start += prefix;
        }
        return DraftEditor.SourceForCopy(start, paragraph.End - start);
    }

    private bool HasFollowingListItem(TrialDraftSession.Paragraph paragraph)
    {
        for (int line = paragraph.Start; line < paragraph.End;)
        {
            int next = draft.Text.IndexOf('\n', line, paragraph.End - line);
            if (line > paragraph.Start)
            {
                string body = draft.Text[line..(next < 0 ? paragraph.End : next)];
                if (DraftLineStyle(body, 0).Marker is "- [ ] " or "- " or "1. ") return true;
            }
            if (next < 0) break;
            line = next + 1;
        }
        return false;
    }
}
