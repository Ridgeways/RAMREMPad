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
    private const int DraftContextCharacters = 192;
    private const int ToneModeNumberedChoices = 6;

    private readonly RimeLab lab;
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
    private string[] nativeCandidates = Array.Empty<string>();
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
    private enum SyllableTabState { None, Browsing, Edited }
    private SyllableTabState syllableTab;
    internal TypingWindow(RimeLab lab)
    {
        this.lab = lab;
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
        BindEditorInput(editor);
        enableModel.CheckedChanged += (_, _) => ChangeAutomaticMode();
        timer = new Timer { Interval = 15 };
        timer.Tick += (_, _) => ProcessBackground();
        timer.Start();
        RenderStatus();
    }

    private void BindEditorInput(TextBoxBase document)
    {
        if (document is TrialDocumentEditor writing)
        {
            writing.ActivateWithoutMovingCaret = () => compositionHidden && document == editor && HasComposition;
            writing.GotFocus += (_, _) => { if (document == editor) ResumeDraftComposition(); };
        }
        document.MouseDown += (_, _) => LeaveEditorPosition();
        document.TextChanged += (_, _) =>
        {
            if (document == editor && !writingEditor)
            {
                UpdateDraftDocument();
                CancelComposition();
                if (document is TrialDocumentEditor draftDocument && document.Focused)
                    Post(() =>
                    {
                        if (draftDocument == editor && draftDocument.Focused) draftDocument.RevealWritingCaret();
                    });
            }
        };
        document.KeyPress += (_, e) => { if (!char.IsControl(e.KeyChar)) e.Handled = TypeCharacter(e.KeyChar); };
        document.KeyDown += EditorKeyDown;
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
            (TryDraftListDeletion(e.KeyCode == Keys.Back) || !e.Control && TryDraftParagraphDeletion(e.KeyCode == Keys.Back)))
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
        string[] page = lab.Candidates();
        if (page.SequenceEqual(nativeCandidates)) return false;
        draftShowAllCandidates = true;
        modelSuspended = true;
        InvalidateRanking();
        RefreshComposition(page: page);
        return true;
    }

    private bool SendNavigation(int key, int modifiers = 0)
    {
        if (key == EscapeKey) queuedConfirmation = null;
        else FlushConfirmation();
        if (NavigateInputSegments(key)) return true;
        if (UsesPadCandidates && (key is UpKey or DownKey or PageUpKey or PageDownKey) && lab.Input().Length > 0)
            draftShowAllCandidates = true;
        bool toFirstNative = key == DownKey && modifiers == 0 && correction != null;
        bool editing = key == BackSpace || key == DeleteKey;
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
        if (UsesPadCandidates && key == englishSeparator && TrySeparateEnglish()) return true;
        if (AtSegmentBoundary && key == ' ')
        {
            CommitInputSegments();
            return true;
        }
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
        InvalidateRanking();
        bool handled = lab.Press(key);
        string committed = lab.TakeCommit();
        if (!handled && committed.Length == 0 && AtSegmentBoundary)
        {
            // Keep the prefix even when the schema passes a symbol through.
            CommitInputSegments();
            return false;
        }
        // Only an actual filter keystroke may auto-pick. Repainting, paging,
        // opening the picker and backspacing must all leave the menu editable.
        bool pinned = handled && committed.Length == 0 && pickingInlineGlyph &&
            char.IsAsciiLetterLower(key) && lab.Input().Length == input.Keys.Length + 1 &&
            RimeLab.UniqueInlineChoice(lab.Candidates(), inlineShapes.Slot) is { } single &&
            PinInlineGlyph(single.Index, onlyIfUnique: true);
        bool adapterInputChanged = optionalDraftModel && handled && committed.Length == 0 &&
            lab.Input() is { Length: > 0 } pending && pending != input.Keys;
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
        int start = IsSystemInput ? 0 : editor.SelectionStart + segmentPrefix.Length;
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
        if (!committedByRime && nativeFirst != null && nativeFirst != accepted)
        {
            using var mapping = IsSystemInput ? new TrialDraftSession() : null;
            mapping?.RecordCommit(0, text, lab.DelimitInlineShapes(usedKeys), choice, input.Preedit, lab.CurrentInputScheme);
            string[] syllables = (mapping ?? draft).CodesFor(start + prefix.Length, accepted.Length).Select(code => code.Keys).ToArray();
            lab.LearnModelWords(nativeFirst, accepted, syllables);
        }
        RefreshComposition();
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

    private void InsertCommit(string text, string keys = null, DraftSelection choice = DraftSelection.None,
        string preedit = null, bool confirmPrefix = false)
    {
        if (string.IsNullOrEmpty(text) && !(confirmPrefix && AtSegmentBoundary)) return;
        string output = segmentPrefix + text;
        syllableTab = SyllableTabState.None;
        if (IsSystemInput)
        {
            if (choice is DraftSelection.Number or DraftSelection.Pointer) lab.RespectExplicitWord(keys, text);
            ClearInputSegments();
            externalCommit(output);
            return;
        }
        int start = editor.SelectionStart;
        int replaced = editor.SelectionLength;
        writingEditor = true;
        try { editor.SelectedText = output; }
        finally { writingEditor = false; }
        UpdateDraftDocument(start, replaced);
        if (segmentPrefix.Length > 0)
        {
            RecordSegmentCodes(start);
            start += segmentPrefix.Length;
            ClearInputSegments();
        }
        draft?.RecordCommit(start, text, lab.DelimitInlineShapes(keys), choice, preedit, lab.CurrentInputScheme, inlineShapes.Fixed);
        if (draft != null && (choice is DraftSelection.Number or DraftSelection.Pointer))
            lab.RespectExplicitWord(keys, text);
        draft?.Learning?.ContinueWriting(output);
        if (draft != null && (DraftAutoOptions.Enabled && AutoReviewConfigured ||
            DraftSentenceOptions.Enabled && SentenceReviewConfigured))
            TrackAutoCommit(start, text, keys, choice);
        if (editor is TrialDocumentEditor document) document.RevealWritingCaret();
    }

    private string ContextBeforeCaret()
    {
        if (IsSystemInput) return "";
        int end = editor.SelectionStart;
        if (end == 0) return "";
        string text = editor.Text;
        int start = Math.Max(0, end - DraftContextCharacters);
        if (char.IsLowSurrogate(text[start])) start++;
        return text.Substring(start, end - start);
    }

    private void CancelComposition()
    {
        queuedConfirmation = null;
        InvalidateRanking();
        ClearInputSegments();
        lab.Clear();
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

    private void RefreshComposition(string keysBeforeEdit = null, bool afterPin = false, string[] page = null)
    {
        nativeCandidates = page ?? lab.Candidates();
        string keys = lab.Input();
        string previousPrefix = selectedPreeditPrefix;
        string preedit = lab.Preedit(out selectedPreeditPrefix, out preeditCaret);
        if (syllableTab != SyllableTabState.None)
        {
            if (keys.Length == 0 || previousPrefix != selectedPreeditPrefix)
                syllableTab = SyllableTabState.None;
            else if (keysBeforeEdit != null && keysBeforeEdit != keys)
                syllableTab = SyllableTabState.Edited;
        }
        preeditText = string.IsNullOrEmpty(preedit) ? keys : preedit;
        if (string.IsNullOrEmpty(preedit)) preeditCaret = keys.Length;
        if (optionalDraftModel) TrackDraftCandidateKeys(keys);
        if (UsesPadCandidates)
        {
            inlineShapes = keys.Contains('/') && lab.InlineAuxiliaryShapeEnabled ? lab.InlineShapes(keys) : new(-1);
            pickingInlineGlyph = inlineShapes.Slot >= 0 && RimeLab.AuxiliaryShapeStart(keys, lab.CurrentInputScheme) < 0;
            // Only a positive selection may finish composition. Removing the
            // unselected tail, paging or refocusing must never write text.
            if (afterPin && !pickingInlineGlyph && inlineShapes.ModelKeys is { Length: > 0 } &&
                inlineShapes.Fixed is { Length: > 0 } fixedText && !fixedText.Contains('.') && lab.CaretAtEnd())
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
            draftLongComposition = keys.Length != 0 && (syllables >= DraftLongCompositionSyllables ||
                draftLongComposition && syllables >= DraftLongCompositionSyllables - 2);
            if (!IsSystemInput && nativeCandidates.Length == 0 && correction == null && selectedPreeditPrefix.Length == 0 &&
                !modelSuspended && DraftUsesXiaohe && keys.Length >= 5 && char.IsAsciiLetterUpper(keys[0]))
                correction = MixedXiaoheCandidate(keys);
            // A recent F8/F9 correction should be available before any model
            // returns, even if older native counts still favour another word.
            if (!modelSuspended && correction == null && lab.HasReviewPreferredWords &&
                selectedPreeditPrefix.Length == 0 && nativeCandidates.Length > 0 && syllables >= 2 &&
                !lab.GetOption("ascii_mode") && !lab.GetOption("transcription") && lab.CaretAtEnd())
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
        return nativeCandidates[Math.Clamp(lab.HighlightedIndex(), 0, nativeCandidates.Length - 1)];
    }

    // A single-glyph label is a view of a full translation. Keep the original
    // phrase even when the local model supplied it without a native row.
    private readonly record struct CandidateEntry(string Phrase, int NativeIndex, string Glyph = null)
    {
        internal string Text => Glyph ?? Phrase;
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
        if (correction != null) return 0;
        int index = lab.HighlightedIndex();
        if (pickingInlineGlyph && entries.Count > 0)
        {
            int match = entries.FindIndex(entry => entry.NativeIndex >= index);
            return match >= 0 ? match : entries.Count - 1;
        }
        return index < 0 ? -1 : entries.FindIndex(entry => entry.NativeIndex == index);
    }

    private string CandidatePreedit() => CandidatePreedit(out _);

    private string CandidatePreedit(out int caret)
    {
        string live = LivePreedit(out caret);
        if (segmentPrefix.Length == 0) return live;
        if (live.Length == 0)
        {
            caret = segmentPrefix.Length;
            return segmentPrefix;
        }
        caret += segmentPrefix.Length + 1;
        return segmentPrefix + " " + live;
    }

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
                if (glyph.Value != '.' && index != inlineShapes.Slot) parts[index] = glyph.ToString();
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
        string snapshotPrefix = segmentPrefix;
        string[] shapeHints = null;
        if (UsesPadCandidates)
        {
            if (pickingInlineGlyph || RimeLab.AuxiliaryShapeStart(snapshotKeys, lab.CurrentInputScheme) >= 0 && lab.AuxiliaryShapeEnabled)
                shapeHints = entries.Select(entry => lab.AuxiliaryShapeCode(entry.Text)).ToArray();
        }
        if (compositionHidden || (snapshotKeys.Length == 0 && snapshotPrefix.Length == 0)) popup.Hide();
        else popup.Present(CandidatePreedit(out int caret), entries.Select(entry => entry.Text).ToArray(), highlight, index =>
        {
            if (index < 0 || index >= entries.Count || segmentPrefix != snapshotPrefix || lab.Input() != snapshotKeys) return;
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
