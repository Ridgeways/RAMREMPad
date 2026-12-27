using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using DraftSelection = TrialDraftSession.Selection;

public sealed partial class TypingWindow : Form
{
    private const int BackSpace = 0xff08, TabKey = 0xff09, ReturnKey = 0xff0d, EscapeKey = 0xff1b;
    private const int HomeKey = 0xff50, LeftKey = 0xff51, UpKey = 0xff52, RightKey = 0xff53;
    private const int DownKey = 0xff54, PageUpKey = 0xff55, PageDownKey = 0xff56, EndKey = 0xff57, DeleteKey = 0xffff;
    private const int DebounceMs = 35;
    private const int ConfirmationBudgetMs = 140;
    private const int WholeCompositionKeys = 32;
    internal const int DraftContextCharacters = 192;
    private const int ToneModeNumberedChoices = 6;

    private RimeLab lab;
    // The TSF host uses this same composition path without a document, tab or editor.
    private readonly Action<string> externalCommit = null;
    private bool IsSystemInput => externalCommit != null;
    private bool UsesPadCandidates => draft != null || IsSystemInput;
    private readonly bool toneMode;
    private TextBoxBase editor;
    private readonly CandidatePopup popup;
    private readonly CheckBox enableModel;
    private readonly Label status;
    private readonly Timer timer;
    private RimeLab.CandidatePage nativePage = RimeLab.CandidatePage.Empty;
    private string[] nativeCandidates => nativePage.Candidates;
    private bool writingEditor;
    private bool renderingCandidates;
    private bool compositionHidden;
    private bool candidateRenderPending;
    private bool modelSuspended;
    private long requestAt;
    private bool requestPending;
    private char? queuedConfirmation;
    private long confirmationDeadline;
    private string correction;
    private double? checkedMs;
    private string checkedMode;
    private bool optionalDraftModel;
    private string preeditText = "";
    private int preeditCaret;
    private string selectedPreeditPrefix = "";
    private enum SyllableTabState { None, Browsing, Edited, Pinned }
    private SyllableTabState syllableTab;
    internal TypingWindow(RimeLab lab)
    {
        this.lab = lab;
        // A detached page can take the active Rime session to a new window.
        // Dispose the session this window owns at close, not the one it opened with.
        Disposed += (_, _) => { ClearInputSegments(); this.lab.Dispose(); };
        useDraftTitleBar = true;
        toneMode = true;
        Text = "未命名";
        ImeMode = ImeMode.Disable;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1120, 740);
        ShowIcon = false;
        MinimumSize = new Size(620, 390);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 9.5f);
        ForeColor = TrialDocumentEditor.Ink;
        BackColor = TrialDocumentEditor.Paper;

        var layout = new DraftWindowLayout(this) { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        draftFooterRow = new RowStyle(SizeType.Absolute, 34);
        layout.RowStyles.Add(draftFooterRow);
        Controls.Add(layout);

        enableModel = new DraftModelSwitch { Checked = true };
        enableModel.AutoSize = true;
        enableModel.Anchor = AnchorStyles.Right;
        enableModel.Margin = Padding.Empty;
        InitializeDraftTitleBar(layout);

        editor = new TrialDocumentEditor();
        editor.Dock = DockStyle.Fill;
        editor.Font = new Font(Font.FontFamily, 15.5f);
        editor.Margin = new Padding(0, 5, 0, 2);
        editor.ImeMode = ImeMode.Disable;
        editor.BackColor = TrialDocumentEditor.Paper;
        editor.ForeColor = ForeColor;
        editor.AccessibleName = "笔记正文";
        var editingArea = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        InitializeDraft(editingArea);
        layout.Controls.Add(editingArea, 0, 1);
        popup = new CandidatePopup(this, editor, ToneModeNumberedChoices, true);
        popup.TurnPage = TurnCandidatePage;
        popup.VisibleBoundsChanged += () =>
        {
            if (HasDraftReviewHints()) QueueDraftChrome();
        };
        status = new Label
        {
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(88, 106, 130), AutoEllipsis = true, AccessibleName = "纠词状态", Margin = Padding.Empty
        };
        layout.Controls.Add(DraftStatusBar(), 0, 2);

        Shown += (_, _) => { editor.Focus(); RefreshComposition(); };
        // Keep the live Rime session, including the page, caret and pending selection.
        Deactivate += (_, _) => { compositionHidden = true; popup.Hide(); };
        Activated += (_, _) =>
        {
            compositionHidden = draftCompositionSuspended;
            if (!showingDraftSettings) RenderCandidates();
            if (HasDraftReviewHints()) QueueDraftChrome();
        };
        if (activeDraftTab != null) BindEditorInput(activeDraftTab);
        else BindEditorInput(editor, () => this);
        enableModel.CheckedChanged += (_, _) => ChangeAutomaticMode();
        timer = new Timer { Interval = 15 };
        timer.Tick += (_, _) => ProcessBackground();
        timer.Start();
        RenderStatus();
    }

    private static void BindEditorInput(DraftTab tab) => BindEditorInput(tab.Document, () => tab.Owner);

    private static void BindEditorInput(TextBoxBase document, Func<TypingWindow> host)
    {
        if (document is TrialDocumentEditor writing)
        {
            writing.ActivateWithoutMovingCaret = () => host().compositionHidden && document == host().editor && host().HasComposition;
            writing.GotFocus += (_, _) => { if (document == host().editor) host().ResumeDraftComposition(); };
        }
        document.MouseDown += (_, _) => host().LeaveEditorPosition();
        document.TextChanged += (_, _) =>
        {
            var window = host();
            if (document == window.editor && !window.writingEditor)
            {
                window.UpdateDraftDocument();
                window.CancelComposition();
                if (document is TrialDocumentEditor draftDocument && document.Focused)
                    window.Post(() =>
                    {
                        if (draftDocument == window.editor && draftDocument.Focused) draftDocument.RevealWritingCaret();
                    });
            }
        };
        document.KeyPress += (_, e) => { if (!char.IsControl(e.KeyChar)) e.Handled = host().TypeCharacter(e.KeyChar); };
        document.KeyDown += (sender, e) => host().EditorKeyDown(sender, e);
    }

    internal void UseOptionalDraftModel()
    {
        if (optionalDraftModel) return;
        optionalDraftModel = true;
        enableModel.Checked = LoadDraftLocalModelEnabled();
        enableModel.CheckedChanged += (_, _) =>
        {
            if (!applyingDraftLocalSwitch) SaveDraftLocalModelEnabled(enableModel.Checked);
        };
        Shown += (_, _) => SynchronizeDraftLocalService();
    }

    private void ChangeAutomaticMode()
    {
        InvalidateRanking();
        if (optionalDraftModel) SynchronizeDraftLocalService();
        RefreshComposition();
        EnqueueRefinement();
        if (ContainsFocus) editor.Focus();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (draftTabDrag != null && keyData == Keys.Escape)
        {
            EndDraftTabDrag();
            editor.Focus();
            return true;
        }
        if (draft != null && (TryDraftFocusShortcut(keyData, msg.LParam) ||
            TryDraftTabShortcut(keyData) || TryDraftNavigationShortcut(keyData) ||
            TryDraftZoomShortcut(keyData))) return true;
        if (editor.Focused && keyData is (Keys.Tab or (Keys.Shift | Keys.Tab)) && HasComposition)
        {
            int modifiers = (keyData & Keys.Shift) != 0 ? 1 : 0;
            return SendNavigation(TabKey, modifiers) || base.ProcessCmdKey(ref msg, keyData);
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void EditorKeyDown(object sender, KeyEventArgs e)
    {
        if (TryForgetDraftCandidate(e.KeyData))
        {
            e.SuppressKeyPress = true;
            return;
        }
        bool composing = HasComposition;
        if (!composing && !queuedConfirmation.HasValue && !e.Shift && !e.Alt &&
            e.KeyCode is (Keys.Back or Keys.Delete) &&
            (editor is TrialDocumentEditor doc && doc.DeleteImage(e.KeyCode == Keys.Back) || TryDraftListDeletion(e.KeyCode == Keys.Back) ||
                !e.Control && TryDraftParagraphDeletion(e.KeyCode == Keys.Back)))
        {
            CancelComposition();
            e.SuppressKeyPress = true;
            return;
        }
        if (e.Control || e.Alt)
        {
            if (e.Modifiers == Keys.Control && e.KeyCode is (Keys.Left or Keys.Right or Keys.Up or Keys.Down) &&
                draft != null &&
                (composing || queuedConfirmation.HasValue || TryDraftArrowNavigation(e.KeyCode)))
            {
                e.SuppressKeyPress = true;
                return;
            }
            if (e.Control && e.KeyCode is (Keys.V or Keys.A or Keys.X or Keys.Z or Keys.Y or Keys.Back or
                Keys.Delete or Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End or
                Keys.PageUp or Keys.PageDown))
                LeaveEditorPosition();
            else if (e.Control && (e.KeyCode == Keys.OemPeriod || (e.Shift && e.KeyCode >= Keys.D0 && e.KeyCode <= Keys.D9)))
            {
                int key = e.KeyCode == Keys.OemPeriod ? '.' : '0' + (int)e.KeyCode - (int)Keys.D0;
                if (SendNavigation(key, 4 | (e.Shift ? 1 : 0))) e.SuppressKeyPress = true;
            }
            return;
        }

        if (e.KeyData is (Keys.Down or Keys.Right) && !composing && !queuedConfirmation.HasValue &&
            TryDraftEndArrow(e.KeyData))
        {
            CancelComposition();
            e.SuppressKeyPress = true;
            return;
        }

        int nativeKey = e.KeyCode switch
        {
            Keys.Back => BackSpace, Keys.Delete => DeleteKey, Keys.Escape => EscapeKey, Keys.Enter => ReturnKey,
            Keys.Left => LeftKey, Keys.Right => RightKey, Keys.Up => UpKey, Keys.Down => DownKey,
            Keys.Home => HomeKey, Keys.End => EndKey, Keys.PageUp => PageUpKey, Keys.PageDown => PageDownKey,
            _ => 0
        };
        if (nativeKey == 0) return;
        if (composing && SendNavigation(nativeKey, e.Shift ? 1 : 0))
            e.SuppressKeyPress = true;
        else
            CancelComposition();
    }

    private bool TurnCandidatePage(bool forward)
    {
        if (compositionHidden || queuedConfirmation.HasValue || lab.Input().Length == 0) return false;
        if (DraftCompactCandidates)
        {
            draftShowAllCandidates = true;
            RenderCandidates();
            return true;
        }
        if (nativeCandidates.Length == 0 || !lab.PressKey(forward ? PageDownKey : PageUpKey)) return false;
        // Rime can consume a page key at either boundary without changing
        // pages. Keep the current prediction and pending ranking in that case.
        var page = lab.ReadCandidatePage();
        if (page.Candidates.SequenceEqual(nativeCandidates)) return false;
        if (!filteringRearShapes) draftShowAllCandidates = true;
        modelSuspended = true;
        InvalidateRanking();
        RefreshComposition(page: page);
        return true;
    }

    private bool SendNavigation(int key, int modifiers = 0)
    {
        if (key == EscapeKey) queuedConfirmation = null;
        else FlushConfirmation();
        if (NavigateInputSegments(key, modifiers)) return true;
        if (syllableTab == SyllableTabState.Pinned) syllableTab = SyllableTabState.None;
        if (UsesPadCandidates && !filteringRearShapes && (key is UpKey or DownKey or PageUpKey or PageDownKey) && lab.Input().Length > 0)
            draftShowAllCandidates = true;
        bool toFirstNative = key == DownKey && modifiers == 0 && correction != null;
        bool editing = key == BackSpace || key == DeleteKey;
        // Rime's raw Return commits only the part up to the caret, then clears
        // the whole composition. Include the suffix without a separate UI update.
        if (key == ReturnKey && modifiers == 0 && !lab.CaretAtEnd())
            lab.PressKey(EndKey);
        var input = CaptureDraftInput();
        // A forward Tab finishes an in-place correction. Untouched stops and
        // Shift+Tab keep the input scheme's normal syllable navigation.
        bool returning = key == TabKey && modifiers == 0 && syllableTab == SyllableTabState.Edited && !lab.CaretAtEnd();
        if (returning) key = EndKey;
        modelSuspended = !editing && !returning;
        InvalidateRanking();
        bool handled = toFirstNative || lab.PressKey(key, modifiers);
        if (key == TabKey)
            syllableTab = handled && !lab.CaretAtEnd() ? SyllableTabState.Browsing : SyllableTabState.None;
        else if (key is EndKey or HomeKey or EscapeKey or ReturnKey)
            syllableTab = SyllableTabState.None;
        string committed = lab.TakeCommit();
        InsertCommit(committed, ConsumedDraftCodes(input.Keys, committed), preedit: input.Preedit);
        RefreshComposition(editing ? input.Keys : null);
        if (handled && (editing || returning)) EnqueueRefinement();
        return handled;
    }

    private bool TypeCharacter(char key)
    {
        if (editor is TrialDocumentEditor document) document.RevealWritingCaret();
        if (draft != null && DraftCapsLockActive)
        {
            FinishDraftComposition();
            UpdateDraftFooter();
            return false;
        }
        if (draft != null && lab.GetOption("ascii_mode")) return false;
        FlushConfirmation();
        if (draft != null && !HasComposition && IsDraftFormattingKey(key)) return false;
        if (PrepareConfirmation(key))
        {
            queuedConfirmation = key;
            confirmationDeadline = Environment.TickCount64 + ConfirmationBudgetMs;
            requestAt = Environment.TickCount64;
            requestPending = true;
            SendIfDue();
            RenderStatus();
            return true;
        }
        return HandleCharacter(key);
    }

    private static bool IsConfirmationKey(char key) => key is ' ' or '.' or ',' or '!' or '?';

    private bool PrepareConfirmation(char key)
    {
        if (!IsConfirmationKey(key)) return false;
        if (enteringEnglish || AtSegmentBoundary) return false;
        // The user is confirming a visible glyph. Do not wait for another
        // prediction that could change the highlighted character on Space.
        if (pickingInlineGlyph && key == ' ') return false;
        // Native punctuation at an interior caret would commit just the left
        // portion and discard the tail. Pin first, then handle the full clause.
        if (pickingInlineGlyph && key != ' ')
        {
            var entries = CandidateEntries();
            int index = CandidateHighlight(entries);
            if (index >= 0) ConfirmInlineGlyph(entries[index]);
            return false;
        }
        // The full sentence just shown after a tail pick is what Space accepts.
        if (inlineShapes.Fixed is { Length: > 0 } mask && mask[^1] != '.') return false;
        return ShouldWaitForReview();
    }

    private bool ShouldWaitForReview() => draftCandidateConnected && EligibleKeys() != null && checkedMode == null;

    private void ProcessBackground()
    {
        if (!compositionHidden && queuedConfirmation.HasValue && (Environment.TickCount64 >= confirmationDeadline || !ShouldWaitForReview()))
            FlushConfirmation();
        SendIfDue();
        ApplyDraftReplies();
        if (draft?.Learning is { Ready: true } learning && Enabled && ContainsFocus && !HasComposition)
            learning.Settle(draft, Environment.TickCount64);
        if (draft != null && (!draft.SentenceQueue.Empty || !draft.AutoQueue.Empty) && Enabled)
            PumpAutoReview(Environment.TickCount64);
    }

    private bool DispatchEditorCharacter(char key) => DraftEditor.DispatchCharacter(key);

    private void FlushConfirmation()
    {
        if (!queuedConfirmation.HasValue) return;
        char key = queuedConfirmation.Value;
        queuedConfirmation = null;
        HandleCharacter(key);
    }

    private bool HandleCharacter(char key)
    {
        if (UsesPadCandidates && HandleEnglishKey(key)) return true;
        // With no match the native speller would commit the raw suffix.
        // Keep it editable. Enter is still the explicit raw-input command.
        if (filteringRearShapes && nativeCandidates.Length == 0 && IsConfirmationKey(key)) return true;
        if (pickingInlineGlyph && IsConfirmationKey(key) && key != ' ') return true;
        if (pickingInlineGlyph && (key == ' ' || key >= '1' && key < '1' + ToneModeNumberedChoices))
        {
            var entries = CandidateEntries();
            int index = key == ' ' ? CandidateHighlight(entries) : key - '1';
            if ((uint)index < (uint)entries.Count)
                Choose(entries[index], key == ' ' ? DraftSelection.None : DraftSelection.Number);
            return true;
        }
        if (correction != null && IsConfirmationKey(key))
        {
            AcceptCorrection(correction, key == ' ' ? null : key);
            return true;
        }
        const int numberedChoices = ToneModeNumberedChoices;
        if (DraftCompactCandidates && key >= '1' && key < '1' + numberedChoices)
        {
            var entries = CandidateEntries();
            if (key == '1' && entries.Count > 0) Choose(entries[0], DraftSelection.Number);
            else
            {
                draftShowAllCandidates = true;
                RenderCandidates();
            }
            return true;
        }
        if (correction != null && key >= '1' && key < '1' + numberedChoices)
        {
            int index = key - '1';
            var entries = CandidateEntries();
            if (index < entries.Count)
            {
                Choose(entries[index], DraftSelection.Number);
                return true;
            }
        }

        modelSuspended = key < 'a' || key > 'z';
        if (!modelSuspended) draftShowAllCandidates = false;
        var input = CaptureDraftInput(modelSuspended);
        // A third letter would make the suffix look like another syllable.
        if (filteringRearShapes && char.IsAsciiLetterLower(key) &&
            input.Keys.Length - RimeLab.AuxiliaryShapeStart(input.Keys, lab.CurrentInputScheme) == 3)
            return true;
        InvalidateRanking();
        bool handled = lab.Press(key);
        string committed = lab.TakeCommit();
        if (!handled && committed.Length == 0 && AtSegmentBoundary)
        {
            // Keep the prefix even when the schema passes a symbol through.
            CommitInputSegments();
            return false;
        }
        string pending = handled && committed.Length == 0 && (optionalDraftModel || UsesPadCandidates)
            ? lab.Input() : null;
        bool changed = !string.IsNullOrEmpty(pending) && pending != input.Keys;
        bool pinned = changed && UsesPadCandidates && TryAutoPinInlineGlyph(key, input.Keys, pending);
        bool adapterInputChanged = optionalDraftModel && changed;
        if (adapterInputChanged) modelSuspended = false;
        var choice = key is >= '1' and <= '9' ? DraftSelection.Number : DraftSelection.None;
        InsertCommit(committed, ConsumedDraftCodes(input.Keys, committed), choice, input.Preedit);
        RefreshComposition(input.Keys, afterPin: pinned);
        if (adapterInputChanged || handled && key >= 'a' && key <= 'z') EnqueueRefinement();
        return handled;
    }

    private void AcceptCorrection(string text, char? punctuation,
        DraftSelection choice = DraftSelection.None)
    {
        var input = CaptureDraftInput();
        int originalIndex = Array.IndexOf(nativeCandidates, text);
        string nativeFirst = UsesPadCandidates && correction == text ? nativeCandidates.FirstOrDefault() : null;
        int start = IsSystemInput ? 0 : editor.SelectionStart + MixedContext().Length;
        InvalidateRanking();
        string accepted = text;
        string prefix = selectedPreeditPrefix;
        string committed = originalIndex >= 0 && lab.SelectCandidate(originalIndex) ? lab.TakeCommit() : "";
        bool committedByRime = committed.Length != 0;
        if (!committedByRime) lab.Clear();
        // Native commits already contain the manually selected prefix. A model-only
        // response describes just the unselected part of the composition.
        text = committedByRime ? committed : prefix + accepted;
        if (punctuation.HasValue)
        {
            char mark = punctuation.Value;
            bool handled = lab.Press(mark);
            string nativeMark = lab.TakeCommit();
            // A model-only commit leaves Rime's previous key history intact, such as a preceding digit.
            if (UsesPadCandidates && nativeMark.Length == 0 && lab.Input() == mark.ToString())
            {
                lab.Clear();
                nativeMark = lab.GetOption("ascii_punct") ? mark.ToString() : mark switch
                {
                    '.' => "。", ',' => "，", '!' => "！", '?' => "？", _ => mark.ToString()
                };
            }
            text += handled || nativeMark.Length > 0 ? nativeMark : mark.ToString();
        }
        var usedKeys = ConsumedDraftCodes(input.Keys, text);
        InsertCommit(text, usedKeys, choice, input.Preedit);
        if (!committedByRime && nativeFirst != null && nativeFirst != accepted &&
            input.Preedit?.Contains('‘') != true &&
            inlineShapes.Fixed is not { Length: > 4 })
        {
            using var mapping = IsSystemInput ? new TrialDraftSession() : null;
            mapping?.RecordCommit(0, text, lab.DelimitInlineShapes(usedKeys), choice, input.Preedit, lab.CurrentInputScheme);
            string[] syllables = (mapping ?? draft).CodesFor(start + prefix.Length, accepted.Length).Select(code => code.Keys).ToArray();
            lab.LearnCommittedWords(nativeFirst, accepted, syllables);
        }
        RefreshComposition();
    }

    private bool TryAutoPinInlineGlyph(char key, string before, string after)
    {
        int slot = inlineShapes.Slot;
        if (char.IsAsciiLetterLower(key))
        {
            if (!pickingInlineGlyph || after.Length != before.Length + 1) return false;
        }
        else
        {
            // Rime stores a tone before the slash even when typed last. Inspect
            // the normalized edit so remapped tones and same-length changes work.
            if (!pickingInlineGlyph && inlineShapes.Fixed == null) return false;
            int pos = before.AsSpan().CommonPrefixLength(after.AsSpan());
            if (pos + 2 >= after.Length || !RimeLab.DefaultToneTriggers.Contains(after[pos]) ||
                after[pos + 1] != '/' || !char.IsAsciiLetterLower(after[pos + 2])) return false;
            // Adding a tone to an already pinned tail reopens that syllable.
            if (!pickingInlineGlyph) slot = lab.InlineShapes(after).Slot;
        }
        return slot >= 0 && RimeLab.UniqueInlineChoice(lab.Candidates(), slot) is { } single &&
            PinInlineGlyph(single.Index, onlyIfUnique: true);
    }

    private bool PinInlineGlyph(int index, bool onlyIfUnique = false)
    {
        if (!lab.PinInlineCandidate(index, onlyIfUnique)) return false;
        syllableTab = SyllableTabState.None;
        draftShowAllCandidates = false;
        modelSuspended = false;
        return true;
    }

    private void ConfirmInlineGlyph(CandidateEntry entry)
    {
        queuedConfirmation = null;
        // A predicted phrase can have a different prefix from the native
        // candidate for the same glyph. Pin only the requested syllable.
        int index = entry.NativeIndex >= 0 ? entry.NativeIndex :
            Array.FindIndex(nativeCandidates, text => RimeLab.InlineChoice(text, inlineShapes.Slot) == entry.Text);
        bool predicted = correction == entry.Phrase;
        if (index < 0 || !PinInlineGlyph(index)) return;
        InvalidateRanking();
        if (predicted) correction = entry.Phrase;
        RefreshComposition(afterPin: true);
        EnqueueRefinement();
    }

    private void Choose(CandidateEntry entry, DraftSelection choice)
    {
        if (entry.NativeIndex == -2)
        {
            CommitInputSegments();
            return;
        }
        if (pickingInlineGlyph)
        {
            ConfirmInlineGlyph(entry);
            if (!IsSystemInput) editor.Focus();
            return;
        }
        if (entry.NativeIndex < 0) AcceptCorrection(entry.Phrase, null, choice);
        else
        {
            var input = CaptureDraftInput();
            modelSuspended = true;
            InvalidateRanking();
            lab.SelectCandidate(entry.NativeIndex);
            string committed = lab.TakeCommit();
            InsertCommit(committed, ConsumedDraftCodes(input.Keys, committed), choice, input.Preedit);
            RefreshComposition();
        }
        if (!IsSystemInput) editor.Focus();
    }

    private void LearnPinnedWords(string text, string keys)
    {
        if (string.IsNullOrEmpty(keys) || !keys.Contains('/') || string.IsNullOrEmpty(text) ||
            inlineShapes.Fixed is not { Length: > 4 } pins || inlineShapes.ModelKeys is not { Length: > 0 } phonetic ||
            !text.StartsWith(selectedPreeditPrefix, StringComparison.Ordinal)) return;

        // The mask covers just the pending suffix, not earlier selections or the confirming punctuation.
        int end = text.Length;
        while (end > selectedPreeditPrefix.Length && (char.IsPunctuation(text[end - 1]) || char.IsWhiteSpace(text[end - 1]))) end--;
        string accepted = text[selectedPreeditPrefix.Length..end];
        if (!HanText.TryHanOffsets(accepted, pins.EnumerateRunes().Count(), out _)) return;
        using var mapping = new TrialDraftSession();
        int rear = RimeLab.AuxiliaryShapeStart(keys, lab.CurrentInputScheme);
        if (rear > 0) phonetic += keys[rear..];
        mapping.RecordCommit(0, accepted, phonetic, DraftSelection.None, null);
        string[] syllables = mapping.CodesFor(0, accepted.Length).Select(code => code.Keys).ToArray();
        lab.LearnCommittedWords(null, accepted, syllables, pins);
    }

    private void InsertCommit(string text, string keys = null, DraftSelection choice = DraftSelection.None,
        string preedit = null, bool confirmPrefix = false)
    {
        if (string.IsNullOrEmpty(text) && !(confirmPrefix && AtSegmentBoundary)) return;
        TrialDraftSession.Code[] combined = null;
        string output = MixedComposition ? CompleteMixedInput(text, keys, choice, preedit, out combined) : text;
        syllableTab = SyllableTabState.None;
        LearnPinnedWords(text, keys);
        if (IsSystemInput)
        {
            if (choice is DraftSelection.Number or DraftSelection.Pointer) lab.RespectExplicitWord(keys, text);
            if (linkedInputDocument && combined?.Any(c => c.RawLetters) == true) documentRaw = true;
            externalCommit(output);
            ObserveEnglishCommit(output);
            ClearInputSegments();
            return;
        }
        int start = editor.SelectionStart;
        int replaced = editor.SelectionLength;
        writingEditor = true;
        try { editor.SelectedText = output; }
        finally { writingEditor = false; }
        UpdateDraftDocument(start, replaced);
        if (draft != null) ObserveEnglishCommit(output);
        if (combined != null)
        {
            draft?.RestoreCodes(start, combined);
            keys ??= combined.FirstOrDefault(c => !c.LiteralEnglish)?.Keys;
            ClearInputSegments();
        }
        else draft?.RecordCommit(start, text, lab.DelimitInlineShapes(keys), choice, preedit, lab.CurrentInputScheme, inlineShapes.Fixed);
        if (draft != null && (choice is DraftSelection.Number or DraftSelection.Pointer))
            lab.RespectExplicitWord(keys, text);
        draft?.Learning?.ContinueWriting(output);
        if (draft != null && (DraftAutoOptions.Enabled && AutoReviewConfigured ||
            DraftSentenceOptions.Enabled && SentenceReviewConfigured))
            TrackAutoCommit(start, output, keys, choice);
        if (editor is TrialDocumentEditor document) document.RevealWritingCaret();
    }

    private string ContextBeforeCaret()
    {
        if (IsSystemInput) return "";
        int end = editor.SelectionStart;
        if (end == 0) return "";
        string text = draft?.Text ?? editor.Text;
        int left = 0;
        if (end > text.Length) return "";
        DraftImageText.Clip(text, ref left, ref end, true);
        if (left == end) return "";
        int start = Math.Max(0, end - DraftContextCharacters);
        start = Math.Max(left, start);
        if (char.IsLowSurrogate(text[start])) start++;
        return text.Substring(start, end - start);
    }

    private void CancelComposition()
    {
        queuedConfirmation = null;
        InvalidateRanking();
        if (MixedComposition) ClearInputSegments();
        else lab.Clear();
        RefreshComposition();
    }

    private void LeaveEditorPosition()
    {
        FlushConfirmation();
        CancelComposition();
    }

    private void InvalidateRanking()
    {
        // A cancelled HTTP request can leave the loopback worker computing its old candidate.
        // Let that request drain while the latest composition replaces the pending one.
        draftCandidateRevision++;
        requestPending = false;
        correction = null;
        checkedMs = null;
        checkedMode = null;
    }

    private string EligibleKeys()
    {
        if (!CanUseModel() || nativeCandidates.Length == 0) return null;
        // A literal word is already resolved. Only its Chinese continuation
        // can require another prediction.
        if (preeditText.Contains('‘') && englishContinuation == null) return null;
        if (inlineShapes.Fixed != null && inlineShapes.ModelKeys == null) return null;
        string keys = lab.Input();
        return keys.Length != 0 ? keys : null;
    }

    private bool CanUseModel() => DraftLocalModelActive && !modelSuspended &&
        (IsSystemInput || editor.SelectionLength == 0) &&
        !lab.GetOption("ascii_mode") && !lab.GetOption("transcription") && lab.CaretAtEnd() &&
        (!lab.AuxiliaryShapeEnabled || RimeLab.AuxiliaryShapeStart(lab.Input(), lab.CurrentInputScheme) < 0);

    private void EnqueueRefinement()
    {
        requestAt = Environment.TickCount64 + DebounceMs;
        if (EligibleKeys() is not { } pendingKeys) return;
        pendingKeys = englishContinuation?.Keys ?? pendingKeys;
        requestPending = true;
        // Sustained typing can keep resetting the debounce until space. Give
        // the local worker an intermediate prefix even without a typing pause.
        if (optionalDraftModel && DraftUsesXiaohe && pendingKeys.Length >= 12 &&
            CompleteXiaoheSyllables(inlineShapes.ModelKeys ?? pendingKeys) >= draftSubmittedSyllables + 6)
        {
            requestAt = Environment.TickCount64;
            SendDraftCandidateIfDue();
        }
    }


    private static bool IsFullCandidate(string candidate, int characters)
    {
        if (string.IsNullOrEmpty(candidate)) return false;
        int count = 0;
        foreach (var rune in candidate.EnumerateRunes()) count++;
        return count == characters;
    }

    private void SendIfDue() => SendDraftCandidateIfDue();

    private void Post(Action action)
    {
        if (!IsHandleCreated || IsDisposed || Disposing) return;
        try { BeginInvoke(action); }
        catch (InvalidOperationException) when (!IsHandleCreated || IsDisposed || Disposing) { }
    }

    private void RefreshComposition(string keysBeforeEdit = null, bool afterPin = false, RimeLab.CandidatePage? page = null)
    {
        nativePage = page ?? lab.ReadCandidatePage();
        segmentCoverage = null;
        string keys = lab.Input();
        string previousPrefix = selectedPreeditPrefix;
        string preedit = nativePage.Preedit;
        selectedPreeditPrefix = nativePage.Selected;
        preeditCaret = nativePage.Caret;
        if (syllableTab != SyllableTabState.None)
        {
            if (keys.Length == 0 || previousPrefix != selectedPreeditPrefix)
                syllableTab = SyllableTabState.None;
            else if (keysBeforeEdit != null && keysBeforeEdit != keys)
                syllableTab = SyllableTabState.Edited;
        }
        preeditText = string.IsNullOrEmpty(preedit) ? keys : preedit;
        if (string.IsNullOrEmpty(preedit)) preeditCaret = keys.Length;
        englishContinuation = EnglishTail(keys);
        if (optionalDraftModel) TrackDraftCandidateKeys(keys);
        if (UsesPadCandidates)
        {
            inlineShapes = keys.Contains('/') && lab.InlineAuxiliaryShapeEnabled ? lab.InlineShapes(keys) : new(-1);
            pickingInlineGlyph = inlineShapes.Slot >= 0;
            if (afterPin && !pickingInlineGlyph && inlineShapes.Fixed?.Contains('.') == true)
                syllableTab = SyllableTabState.Pinned;
            filteringRearShapes = !pickingInlineGlyph && nativePage.AtEnd &&
                RimeLab.AuxiliaryShapeStart(keys, lab.CurrentInputScheme) > 0 && lab.AuxiliaryShapeEnabled;
            // Only a positive selection may finish composition. Removing the
            // unselected tail, paging or refocusing must never write text.
            if (afterPin && !pickingInlineGlyph && inlineShapes.ModelKeys is { Length: > 0 } &&
                inlineShapes.Fixed is { Length: > 0 } fixedText && !fixedText.Contains('.') && nativePage.AtEnd)
            {
                int exact = Array.IndexOf(nativeCandidates, fixedText);
                if (exact >= 0)
                {
                    Choose(new(fixedText, exact), DraftSelection.None);
                    return;
                }
            }
            if (keys.Length == 0) draftShowAllCandidates = false;
            if (draftReviewMarkers.Count > 0 && popup.IsShowing != HasComposition) QueueDraftChrome();
            int syllables = preeditText.Split(DraftSyllableSeparators, StringSplitOptions.RemoveEmptyEntries).Length;
            int length = CompositionLength(syllables);
            draftLongComposition = (keys.Length != 0 || MixedComposition) && (length >= DraftLongCompositionSyllables ||
                draftLongComposition && length >= DraftLongCompositionSyllables - 2);
            if (!IsSystemInput && nativeCandidates.Length == 0 && correction == null && selectedPreeditPrefix.Length == 0 &&
                !modelSuspended && DraftUsesXiaohe && keys.Length >= 5 && char.IsAsciiLetterUpper(keys[0]))
                correction = MixedXiaoheCandidate(keys);
            // A recent F8/F9 correction should be available before any model
            // returns, even if older native counts still favour another word.
            if (!modelSuspended && correction == null && !preeditText.Contains('‘') && lab.HasReviewPreferredWords &&
                selectedPreeditPrefix.Length == 0 && nativeCandidates.Length > 0 && syllables >= 2 &&
                !lab.GetOption("ascii_mode") && !lab.GetOption("transcription") && nativePage.AtEnd)
            {
                var request = new TrialModelCandidateRequest(lab.CurrentInputScheme, keys, preeditText, "", nativeCandidates);
                correction = RespectInlineChoices(ProtectLocalWords(request, nativeCandidates[0], null));
            }
        }
        RenderCandidates();
    }

    private string CurrentCandidate()
    {
        if (correction != null) return correction;
        if (nativeCandidates.Length == 0) return null;
        return nativeCandidates[Math.Clamp(nativePage.Highlight, 0, nativeCandidates.Length - 1)];
    }

    // A picker may abbreviate the visible label. Keep the original phrase
    // and native selection range, including any already locked letters.
    private readonly record struct CandidateEntry(string Phrase, int NativeIndex, string Glyph = null, bool ShowPhrase = false)
    {
        internal string Mixed { get; init; }
        internal string Text => Mixed ?? (ShowPhrase ? Phrase : Glyph ?? Phrase);
    }

    private List<CandidateEntry> CandidateEntries()
    {
        var entries = new List<CandidateEntry>();
        if (pickingInlineGlyph)
        {
            void AddGlyph(string phrase, int nativeIndex)
            {
                string glyph = RimeLab.InlineChoice(phrase, inlineShapes.Slot);
                if (glyph != null && !entries.Any(item => item.Text == glyph)) entries.Add(new(phrase, nativeIndex, glyph));
            }
            string predictedGlyph = RimeLab.InlineChoice(correction, inlineShapes.Slot);
            if (predictedGlyph != null && nativeCandidates.Any(text => RimeLab.InlineChoice(text, inlineShapes.Slot) == predictedGlyph))
                AddGlyph(correction, Array.IndexOf(nativeCandidates, correction));
            for (int i = 0; i < nativeCandidates.Length; i++)
                AddGlyph(nativeCandidates[i], i);
            return entries;
        }
        if (correction != null) entries.Add(new(correction, Array.IndexOf(nativeCandidates, correction)));
        for (int i = 0; i < nativeCandidates.Length; i++)
            if (nativeCandidates[i] != correction) entries.Add(new(nativeCandidates[i], i));
        if (filteringRearShapes && inlineShapes.Fixed is string mask && mask.IndexOf('.') > 0)
        {
            // A partial choice consumes any locked prefix with the next word.
            // At the last syllable keep the whole first choice on screen and
            // show shape hints for the one letter which can still change.
            string prefix = mask[..mask.IndexOf('.')];
            bool lastOnly = prefix.Length == mask.Length - 1;
            int count = mask.EnumerateRunes().Count();
            for (int i = 0; i < entries.Count; i++)
            {
                string phrase = entries[i].Phrase;
                if (phrase.Length > prefix.Length && phrase.StartsWith(prefix, StringComparison.Ordinal) &&
                    (lastOnly || phrase.EnumerateRunes().Count() < count))
                    entries[i] = entries[i] with { Glyph = phrase[prefix.Length..], ShowPhrase = lastOnly && i == 0 };
            }
        }
        if (MixedComposition) ComposeEntries(entries);
        if (DraftCompactCandidates && entries.Count > 1)
        {
            int highlighted = CandidateHighlight(entries);
            if (highlighted > 0) entries[0] = entries[highlighted];
            entries.RemoveRange(1, entries.Count - 1);
        }
        return entries;
    }

    private int CandidateHighlight(List<CandidateEntry> entries)
    {
        if (correction != null || AtSegmentBoundary && entries.Count > 0) return 0;
        int index = nativePage.Highlight;
        if (pickingInlineGlyph && entries.Count > 0)
        {
            int match = entries.FindIndex(entry => entry.NativeIndex >= index);
            return match >= 0 ? match : entries.Count - 1;
        }
        return index < 0 ? -1 : entries.FindIndex(entry => entry.NativeIndex == index);
    }

    private string CandidatePreedit() => CandidatePreedit(out _);

    private string CandidatePreedit(out int caret) => MixedComposition ? MixedPreedit(out caret) : LivePreedit(out caret);

    private string LivePreedit(out int caret)
    {
        caret = Math.Clamp(preeditCaret, 0, preeditText.Length);
        bool split = caret > 0 && caret < preeditText.Length &&
            (syllableTab != SyllableTabState.None || pickingInlineGlyph);
        if (inlineShapes.Fixed == null && !split) return preeditText;
        // The left side is formatted by Rime, the right side may still be
        // raw keystrokes glued to the last syllable. Never count it as a slot.
        string left = preeditText[..caret], right = preeditText[caret..];
        if (inlineShapes.RawRight != null && right.Contains('/'))
        {
            right = inlineShapes.RawRight;
            split = caret > 0;
        }
        if (nativeCandidates.Length == 0 && inlineShapes.RawLeft != null)
            left = selectedPreeditPrefix + inlineShapes.RawLeft;
        else if (inlineShapes.Fixed != null && caret > selectedPreeditPrefix.Length)
        {
            var parts = left[selectedPreeditPrefix.Length..].Split(DraftSyllableSeparators, StringSplitOptions.RemoveEmptyEntries);
            int index = 0;
            foreach (var glyph in inlineShapes.Fixed.EnumerateRunes())
            {
                if (index >= parts.Length) break;
                if (glyph.Value != '.' && index != inlineShapes.Slot)
                {
                    int rear = RimeLab.AuxiliaryShapeStart(parts[index], lab.CurrentInputScheme);
                    parts[index] = glyph.ToString() + (rear >= 0 ? parts[index][rear..] : "");
                }
                index++;
            }
            left = selectedPreeditPrefix + string.Join(" ", parts);
        }
        if (split) left = left.TrimEnd(' ');
        caret = left.Length;
        return split && !right.StartsWith(' ') ? left + " " + right : left + right;
    }

    private void RenderCandidates()
    {
        if (IsDisposed || Disposing) return;
        if (renderingCandidates)
        {
            candidateRenderPending = true;
            return;
        }

        renderingCandidates = true;
        try { RenderCandidateControls(); }
        finally
        {
            renderingCandidates = false;
            // Destroying a label can deliver a nested activation message. Wait
            // until the current render unwinds before refreshing that new state.
            if (candidateRenderPending)
            {
                candidateRenderPending = false;
                Post(RenderCandidates);
            }
        }
    }

    private void RenderCandidateControls()
    {
        var entries = CandidateEntries();
        int highlight = CandidateHighlight(entries);
        string snapshotKeys = lab.Input();
        int snapshotRevision = segmentRevision;
        string[] shapeHints = null;
        if (UsesPadCandidates)
        {
            if (pickingInlineGlyph || filteringRearShapes)
                shapeHints = entries.Select(entry => lab.AuxiliaryShapeCode(entry.Glyph ?? entry.Phrase)).ToArray();
        }
        if (compositionHidden || !HasComposition) popup.Hide();
        else popup.Present(CandidatePreedit(out int caret), entries.Select(entry => entry.Text).ToArray(), highlight, index =>
        {
            if (index < 0 || index >= entries.Count || segmentRevision != snapshotRevision || lab.Input() != snapshotKeys) return;
            var chosen = entries[index];
            queuedConfirmation = null;
            Choose(chosen, DraftSelection.Pointer);
        }, shapeHints, caret);
        RenderStatus();
    }

    private void RenderStatus()
    {
        if (IsSystemInput) return;
        string current;
        if (queuedConfirmation.HasValue) current = "确认当前首选";
        else if (!DraftLocalModelActive) current = enableModel.Checked ? "请在模型设置中配置本地预测" : "原生候选";
        else if (optionalDraftModel && draftLocalServiceStartup != null) current = "正在启动本地模型";
        else if (optionalDraftModel && draftCandidateRequest != null && lab.Input().Length > 0) current = "正在请求本地预测";
        else if (optionalDraftModel && draftCandidateError != null) current = draftCandidateError;
        else if (optionalDraftModel && checkedMode != null)
        {
            if (correction != null)
                current = $"{(draftCandidateEvaluated == true ? "本地模型" : "本地服务")}已换首选 · {checkedMs:F0} ms";
            else current = draftCandidateEvaluated switch
            {
                true => $"本地模型已校对 · 首选未变 · {checkedMs:F0} ms",
                false => "本地模型跳过 · 使用 Rime 候选",
                _ => "本地服务已响应 · 首选未变"
            };
        }
        else current = "本地预测 已就绪";
        draftModelActivity = current is "原生候选" or "本地预测 已就绪" ? "" : current;
        UpdateDraftFooter();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        // Windows sends session-end messages even to hidden form handles.
        // SystemComposition/InputPreferences own these sessions and popups.
        // Neither constructs the editor timers, tabs, or model launcher.
        if (IsSystemInput)
        {
            base.OnFormClosed(e);
            return;
        }
        FinishDraftLayoutSave();
        DisposeDraftTabs();
        draftMenu?.Dispose();
        draftFileMenu?.Dispose();
        draftCloudUsagePopup?.Dispose();
        DisposeDraftContextMenu();
        draftNoticeTimer?.Dispose();
        draftParagraphMenu?.Dispose();
        timer.Dispose();
        popup.Dispose();
        CancelDraftCandidateRequest();
        StopDraftLocalService();
        base.OnFormClosed(e);
    }
}
