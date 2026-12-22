using System;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private ReviewKeyPress draftReviewKey;

    private bool FilterDraftReviewKey(Message message)
    {
        const int KeyDown = 0x100, KeyUp = 0x101, SysKeyDown = 0x104, SysKeyUp = 0x105;
        if (message.Msg is not (KeyDown or KeyUp or SysKeyDown or SysKeyUp))
        {
            if (draftReviewKey.Pending && message.Msg is 0x201 or 0x204 or 0x207 or 0x20A or 0x20B or 0xA1 or 0xA4 or 0x1F)
                draftReviewKey.Cancel();
            return false;
        }
        if (editor == null || !editor.Focused || message.HWnd != editor.Handle || Control.MouseButtons != MouseButtons.None)
        {
            draftReviewKey.Cancel();
            return false;
        }
        bool down = message.Msg is KeyDown or SysKeyDown;
        Keys raw = (Keys)message.WParam.ToInt32();
        Keys key = down ? draftReviewKey.Press(raw, message.LParam, ModifierKeys)
                        : draftReviewKey.Release(raw, message.LParam);
        if (key == Keys.None) return false;
        if (key == draftCommitReviewShortcut)
        {
            // The menu key keeps opening the context menu outside composition.
            if (down && (!HasComposition || editor.ReadOnly || queuedConfirmation.HasValue))
            {
                draftReviewKey.Cancel();
                return false;
            }
            if (!down) CommitAndReviewDraft();
        }
        else if (key == draftCloudReviewShortcut || key == draftCloudApplyShortcut || key == draftCloudUndoShortcut)
        {
            if (!down) TryDraftShortcut(key);
        }
        else return false;
        draftShiftTap = false;
        return true;
    }

    private bool CommitAndReviewDraft()
    {
        if (draft == null || editor.ReadOnly || !HasComposition) return false;
        if (queuedConfirmation.HasValue) return true;
        int start = DraftEditor.SourceSelectionStart;
        int remaining = draft.Text.Length - DraftEditor.SourceSelectionLength;
        // Accept the visible candidate immediately. Keep the usual pinning,
        // split-input and phonetic tracking paths, including an interior caret.
        if (pickingInlineGlyph) HandleCharacter(' ');
        if (HasComposition && !pickingInlineGlyph)
        {
            if (!lab.CaretAtEnd()) SendNavigation(EndKey);
            if (HasComposition) HandleCharacter(' ');
        }
        int inserted = draft.Text.Length - remaining;
        if (inserted > 0 && DraftEditor.SourceSelectionStart == start + inserted && DraftEditor.SourceSelectionLength == 0)
            RequestDraftReview((start, inserted), fromCommit: true);
        return true;
    }
}
