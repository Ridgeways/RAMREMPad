using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private ContextMenuStrip draftBodyMenu;

    private void InitializeDraftContextMenu()
    {
        draftBodyMenu = CreateDraftPopupMenu();
        draftBodyMenu.AccessibleName = "正文菜单";
        int contextPosition = 0;
        bool contextUsesSelection = false;
        TrialDraftSession.Review contextReview = null;
        var cut = AddCommand("剪切", "Ctrl+X", _ => ClipboardAction(DraftEditor.Cut));
        var copy = AddCommand("复制", "Ctrl+C", _ => ClipboardAction(() =>
        {
            if (TryCopyRenderedDraftSelection()) return;
            DraftEditor.Copy();
            SetDraftStatus("已复制选区");
        }));
        var paste = AddCommand("粘贴", "Ctrl+V", position => ClipboardAction(() =>
        {
            if (contextReview != null && !contextUsesSelection) DraftEditor.SetSourceSelection(position, 0);
            if (!TryPasteDraftImages()) DraftEditor.Paste(DataFormats.GetFormat(DataFormats.UnicodeText));
        }));
        draftBodyMenu.Items.Add(new ToolStripSeparator());
        var before = AddCommand("在上方插入段落", null, position => InsertDraftParagraph(position, before: true));
        var after = AddCommand("在下方插入段落", null, position => InsertDraftParagraph(position, before: false));
        var table = AddCommand("插入表格", null, position => QueueDraftTablePicker(position, draftBodyMenu.Location));
        var reviewSeparator = new ToolStripSeparator();
        draftBodyMenu.Items.Add(reviewSeparator);
        var retry = AddCommand("重选此句", null, _ => RetryDraftReview(contextReview));
        TrialDraftSession.Review undoable = null;
        var undoReview = AddCommand("撤回改词", null, _ => UndoDraftReview(undoable));
        draftBodyMenu.Closed += (_, e) =>
        {
            if (e.CloseReason != ToolStripDropDownCloseReason.Keyboard) return;
            DraftEditor.Focus();
            QueueDraftInlineBar();
        };
        DraftEditor.RequestContextMenu = screenPoint =>
        {
            if (draftBodyMenu.IsDisposed) return false;
            LeaveEditorPosition();
            int selectionStart = DraftEditor.SourceSelectionStart;
            int selectionLength = DraftEditor.SourceSelectionLength;
            Point where;
            if (screenPoint is Point mouse)
            {
                where = DraftEditor.PointToClient(mouse);
                if (!DraftEditor.ClientRectangle.Contains(where)) return false;
                contextPosition = DraftEditor.GetCharIndexFromPosition(where);
            }
            else
            {
                contextPosition = selectionStart;
                where = DraftEditor.GetPositionFromSourceIndex(selectionStart);
                where.Y += Math.Max(1, (int)Math.Ceiling(DraftEditor.Font.GetHeight(DeviceDpi) * DraftEditor.ZoomFactor));
                where.X = Math.Clamp(where.X, 0, Math.Max(0, DraftEditor.ClientSize.Width - 1));
                where.Y = Math.Clamp(where.Y, 0, Math.Max(0, DraftEditor.ClientSize.Height - 1));
            }

            contextReview = DraftReviewToRetryAt(contextPosition);
            contextUsesSelection = selectionLength != 0 &&
                (screenPoint == null || contextPosition >= selectionStart && contextPosition < selectionStart + selectionLength);
            if (screenPoint != null && !contextUsesSelection && contextReview == null)
                DraftEditor.SetSourceSelection(contextPosition, 0);
            cut.Enabled = copy.Enabled = contextUsesSelection;
            undoable = draft.Reviews.LastOrDefault(item => !item.Stale && item.BeforeEdit != null &&
                contextPosition >= item.Start && contextPosition < item.End);
            undoReview.Available = undoable != null;
            undoReview.ShortcutKeyDisplayString = ShortcutLabel(draftCloudUndoShortcut);
            undoReview.Tag = undoable?.LocalReview == true ? DraftLocalMenuItemTag : DraftCloudMenuItemTag;
            retry.Available = contextReview != null;
            reviewSeparator.Available = retry.Available || undoReview.Available;
            retry.Tag = DraftUsesLocalReviewEndpoint ? DraftLocalMenuItemTag : DraftCloudMenuItemTag;
            try { paste.Enabled = Clipboard.ContainsText(TextDataFormat.UnicodeText) ||
                draftImages != null && HasPasteImage(draftPasteData()); }
            catch (Exception ex) when (DraftImageLibrary.IsImageError(ex)) { paste.Enabled = false; }
            before.Enabled = after.Enabled = draft.AtCaret(contextPosition) != null;
            table.Enabled = !DraftEditor.ReadOnly;
            draftInlineBar.Hide();
            draftBodyMenu.Show(DraftEditor, where);
            return true;
        };

        ToolStripMenuItem AddCommand(string label, string shortcut, Action<int> action)
        {
            var item = new ToolStripMenuItem(label) { ShortcutKeyDisplayString = shortcut ?? "" };
            item.Click += (_, _) =>
            {
                action(contextPosition);
                DraftEditor.Focus();
                QueueDraftInlineBar();
            };
            draftBodyMenu.Items.Add(item);
            return item;
        }

        void ClipboardAction(Action action)
        {
            try { action(); }
            catch (ExternalException) { SetDraftStatus("剪贴板正忙，请再试一次"); }
        }
    }

    private void InsertDraftParagraph(int position, bool before)
    {
        if (draft.AtCaret(position) is not { } paragraph) return;
        // The paragraph span excludes line endings already present in the file.
        if (!before && paragraph == draft.Paragraphs[^1])
        {
            AppendDraftParagraph();
            DraftEditor.Focus();
            return;
        }
        int offset = before ? paragraph.Start : paragraph.End;
        ReplaceDraftFormatting(offset, 0, "\n\n", before ? offset : offset + 2, 0);
    }

    private void DisposeDraftContextMenu()
    {
        if (draftBodyMenu == null) return;
        DraftEditor.RequestContextMenu = null;
        draftBodyMenu.Dispose();
    }
}
