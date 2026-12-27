using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DraftSelection = TrialDraftSession.Selection;

public sealed partial class TypingWindow
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendDraftSmokeMessage(IntPtr window, int message, IntPtr key, IntPtr state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState([Out] byte[] keys);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState(byte[] keys);

    private sealed record DraftReply(TrialDraftSession.Review Review, string Original, string Replacement,
        IReadOnlyDictionary<int, string> Readings = null, bool RequiresConfirmation = false, bool WaitForCommit = false);

    private TrialDraftSession draft;
    private TrialParagraphChrome draftChrome;
    private ContextMenuStrip draftMenu;
    private long draftProposalSequence;
    private Func<TrialCloudRequest, CancellationToken, Task<string>> draftDecoder;
    private Action<string> draftClipboard = Clipboard.SetText;
    private List<DraftReply> draftReplies => activeDraftTab.Replies;
    private readonly Dictionary<(string Scheme, string Keys), HashSet<string>> draftSyllables = new();
    private const int DraftLongCompositionSyllables = 7;
    private static readonly char[] DraftSyllableSeparators = { ' ', '\'', '·' };
    private bool draftLongComposition;
    private bool draftShowAllCandidates;
    private RimeLab.InlineState inlineShapes = new(-1);
    private bool pickingInlineGlyph;
    private bool filteringRearShapes;
    private bool DraftCompactCandidates => UsesPadCandidates && draftLongComposition && !draftShowAllCandidates &&
        !pickingInlineGlyph && !filteringRearShapes;
    private bool draftChromePending;
    private List<TrialDraftSession.Paragraph> draftChromeParagraphs;
    private TrialParagraphVisual[] draftChromeMetadata = Array.Empty<TrialParagraphVisual>();
    private (int Start, int End, bool LocalReview)[] draftChromeReviewRanges = Array.Empty<(int, int, bool)>();
    private (int From, int To)? preparedScrollRange;
    private bool draftShiftTap;
    private bool draftShiftDown;
    private string numberedSource;
    private readonly List<int> sourceLineOffsets = new();
    private string draftCloudSetting;
    private TrialDocumentEditor DraftEditor => (TrialDocumentEditor)editor;

    private void InitializeDraft(Panel editingArea)
    {
        draft = new TrialDraftSession();
        Disposed += (_, _) => draftReviewFont?.Dispose();
        InitializeDraftZoom();
        draftChrome = new TrialParagraphChrome { Dock = DockStyle.Fill };
        InitializeDraftHeader();
        InitializeDraftNavigation();
        activeDraftTab = new DraftTab(this, DraftEditor, draft, 1);
        BindDraftEditor(activeDraftTab);
        InitializeDraftContextMenu();
        draftChrome.HostDocument(DraftEditor);
        editingArea.Controls.Add(draftChrome);
        InitializeDraftTabs();
        draftChrome.CopyParagraph += CopyDraftParagraph;
        draftChrome.CopySelectedParagraphs += CopyDraftSelection;
        draftChrome.ShowParagraphMenu += ShowDraftParagraphMenu;
        draftChrome.TryQuickParagraphStyle = TryDraftQuickParagraphStyle;
        draftChrome.CanSweepStyle = CanSweepDraftStyle;
        draftChrome.ApplyStyleSweep += ApplyDraftStyleSweep;
        draftChrome.MoveParagraph += MoveDraftParagraph;
        draftChrome.CaptureParagraphSelection = id => draft.CaptureParagraphSelection(id);
        draftChrome.UncheckOrClearParagraphs += id =>
        {
            draftShiftTap = false;
            draft.UncheckOrClearParagraphs(id);
            QueueDraftChrome();
        };
        draftChrome.SelectParagraphs += (id, extend) =>
        {
            draftShiftTap = false;
            draft.SelectParagraphs(id, extend, extend ? draft.AtCaret(DraftEditor.SourceSelectionStart)?.Id : null);
            QueueDraftChrome();
        };
        draftChrome.SweepParagraphs += (from, to, select) =>
        {
            draftShiftTap = false;
            draft.SweepParagraphs(from, to, select);
            QueueDraftChrome();
        };
        draftChrome.NavigateParagraph += NavigateDraftParagraph;
        InitializeDraftFormatTools();
        Shown += (_, _) => QueueDraftChrome();
        Activated += (_, _) => QueueDraftChrome();
        Deactivate += (_, _) =>
        {
            draftReviewKey.Cancel();
            draftChrome.CancelParagraphDrag();
            draftChrome.ClearRightHover();
        };
        VisibleChanged += (_, _) =>
        {
            if (Visible) QueueDraftChrome();
            else draftChrome.ClearRightHover();
        };
        LoadDraftCloudSettings();
    }

    private void ResetDraftInputModifiers()
    {
        draftReviewKey.Cancel();
        draftShiftTap = draftShiftDown = false;
    }

    private static void BindDraftEditor(DraftTab tab)
    {
        var document = tab.Document;
        document.BorderStyle = BorderStyle.None;
        document.SetDraftUiZoom(tab.Owner.DraftUiScale);
        document.TrialShortcut = keys => tab.Owner.TryDraftShortcut(keys);
        document.PasteImages = () => tab.Active && tab.Owner.TryPasteDraftImages();
        document.IsSinglePressShortcut = keys => keys == tab.Owner.draftCloudReviewShortcut || keys == tab.Owner.draftCloudApplyShortcut ||
            (keys == tab.Owner.draftCommitReviewShortcut || IsDraftForgetCandidateShortcut(keys)) && tab.Owner.HasComposition;
        document.KeyDown += (sender, e) => tab.Owner.DraftInputKeyDown(sender, e);
        document.KeyUp += (sender, e) => tab.Owner.DraftInputKeyUp(sender, e);
        document.LostFocus += (_, _) => tab.Owner.ResetDraftInputModifiers();
        document.MouseDown += (_, _) => tab.Owner.draftShiftTap = false;
        document.AppendParagraphRequested += () => tab.Owner.AppendDraftParagraph();
        document.OpenMarkdownLink = link => tab.Owner.OpenDraftLink(link);
        document.SelectionChanged += (_, _) =>
        {
            if (tab.Active && !tab.Owner.writingEditor) tab.ExpandedSelection = false;
            if (tab.Active) tab.Owner.openTabs?.Queue();
            tab.Owner.QueueDraftChrome();
        };
        document.VScroll += (_, _) =>
        {
            if (tab.Active) tab.Owner.openTabs?.Queue();
            tab.Owner.QueueDraftChrome();
        };
        document.PaintListMarkers += (source, dc, area) => tab.Owner.PaintDraftListMarkers(source, dc, area);
        document.WritingMotionChanged += () =>
        {
            if (document != tab.Owner.editor) return;
            if (document.WritingWheelActive) tab.Owner.HideDraftListControls();
            if (tab.Owner.draftReviewMarkers.Count > 0 || document.HasListMarkers ||
                !document.WritingWheelActive && tab.Owner.HasDraftReviewHints()) tab.Owner.QueueDraftChrome();
        };
        document.WritingViewportScrolled += () =>
        {
            if (document != tab.Owner.DraftEditor || !document.Visible || document.ClientSize.IsEmpty) return;
            tab.Owner.openTabs?.Queue();
            tab.Owner.QueueDraftChrome();
            tab.Owner.UpdateDraftScrollToEnd();
            // Resolve the targets before RichEdit presents this scroll position.
            // Keep the remaining overlays in the coalesced callback below.
            tab.Owner.preparedScrollRange = tab.Owner.UpdateDraftRails(bodyScrolled: true);
        };
        document.DpiChangedAfterParent += (_, _) => tab.Owner.QueueDraftChrome();
        document.SizeChanged += (_, _) => tab.Owner.QueueDraftChrome();
        document.NativeTextClientWidthChanged += () => tab.Owner.QueueDraftChrome();
    }

    private void AppendDraftParagraph()
    {
        var document = DraftEditor;
        int breaks = document.BreaksToAppendParagraph();
        document.SetSourceSelection(document.TextLength, 0);
        if (breaks != 0) InsertCommit(new string('\n', breaks));
        document.RevealWritingCaret();
    }

    private bool TryDraftEndArrow(Keys key)
    {
        var document = DraftEditor;
        if (document.SelectionLength != 0) return false;
        int caret = document.SelectionStart, length = document.TextLength;
        if (key == Keys.Right) return caret == length;

        // Trailing Markdown separators can occupy native lines of their own.
        // Stop at the last text row before reusing them for a new paragraph.
        int end = draft.Paragraphs.Count == 0 ? length : draft.Paragraphs[^1].End;
        if (end < length && (document.IsCodeBodyPosition(end) || document.InMath(end))) end = length;
        if (caret < end) return document.MoveCaretToEndFromLastLine(end);
        if (caret != end && caret != length) return false;
        if (document.RepeatingDown) return true;

        // Consume boundary keys before RichEdit beeps. Down shares the blank
        // area's paragraph action, including reuse of a trailing line break.
        if (!document.ReadOnly && draft.Text.Length != 0)
        {
            if (document.IsCodeBodyPosition(document.TextLength) || document.InMath(document.TextLength))
            {
                if (draft.Text[^1] != '\n') InsertCommit("\n");
            }
            else AppendDraftParagraph();
        }
        return true;
    }

    private bool TryDraftShortcut(Keys keys)
    {
        if (draft == null) return false;
        if (!IsDraftShiftKey(keys & Keys.KeyCode)) draftShiftTap = false;
        if (TryForgetDraftCandidate(keys)) return true;
        if (TryDraftTabShortcut(keys) || TryDraftZoomShortcut(keys)) return true;
        if (keys is ((Keys.Control | Keys.V) or (Keys.Shift | Keys.Insert)) && TryPasteDraftImages()) return true;
        switch (keys)
        {
            case Keys.Escape when !HasComposition && StopDraftProofread(activeDraftTab): return true;
            case Keys.Escape when !HasComposition && HideProposalHints(): return true;
            case Keys.Escape when !HasComposition && DraftEditor.EndBlockEdit(): return true;
            case Keys.Tab or (Keys.Shift | Keys.Tab):
                HandleDraftIndent(keys != Keys.Tab);
                return true;
            case Keys.Control | Keys.A: SelectDraftParagraphOrDocument(); return true;
            case Keys.Control | Keys.O: OpenDraftFile(); return true;
            case Keys.Control | Keys.S: SaveDraftFile(); return true;
            case Keys.Control | Keys.Shift | Keys.S: SaveDraftFileAs(); return true;
            case Keys.Control | Keys.Oemcomma: ShowDraftSettings(); return true;
        }
        if (keys == (Keys.Control | Keys.E))
        {
            FlushConfirmation();
            if (HasComposition) SendNavigation(EndKey);
            else ToggleDraftView();
            return true;
        }
        if (keys == Keys.Enter || keys == (Keys.Shift | Keys.Enter))
        {
            FlushConfirmation();
            if (HasComposition)
            {
                if (keys == Keys.Enter)
                {
                    SendNavigation(ReturnKey);
                    return true;
                }
                HandleCharacter(' ');
                if (HasComposition) return true;
            }
            if (DraftEditor.IsCodeBodyPosition(DraftEditor.SourceSelectionStart) ||
                DraftEditor.InMath(DraftEditor.SourceSelectionStart))
            {
                InsertCommit("\n");
                return true;
            }
            bool soft = keys == (Keys.Shift | Keys.Enter);
            if (TryDraftQuoteBreak(soft) || TryDraftTaskBreak(soft) || TryDraftOrderedBreak(soft)) return true;
            if (soft) InsertCommit("\n");
            else InsertDraftParagraphBreak();
            return true;
        }
        if (keys == draftCommitReviewShortcut && keys != Keys.None && !StandaloneReviewKey(keys) && CommitAndReviewDraft()) return true;
        if (keys == draftCloudReviewShortcut)
        {
            // Leave the active Rime session and any pending confirmation key alone.
            RequestDraftReview();
            return true;
        }
        if (keys == draftCloudApplyShortcut)
        {
            if (NextDraftProposal() is { } item) ApplyConfirmedDraftProposal(item);
            else if (HasComposition && draft.Reviews.Exists(CanApplyDraftProposal)) SetDraftStatus("上屏后可应用建议");
            else SetDraftStatus("没有可应用的建议");
            return true;
        }
        if (keys == draftCloudUndoShortcut)
        {
            UndoDraftReview(ReviewAtCaret(true));
            return true;
        }
        if (keys == (Keys.Control | Keys.Shift | Keys.C))
        {
            if (queuedConfirmation.HasValue) return true;
            TrialDraftSession.Paragraph paragraph = draft.AtCaret(DraftEditor.SourceSelectionStart);
            if (paragraph == null) return false;
            CopyDraftParagraph(paragraph.Id);
            return true;
        }
        if (keys is ((Keys.Control | Keys.C) or (Keys.Control | Keys.Insert)) && TryCopyRenderedDraftSelection())
            return true;
        return false;
    }

    private static bool IsDraftForgetCandidateShortcut(Keys keys) =>
        keys is (Keys.Control | Keys.Delete) or (Keys.Control | Keys.Shift | Keys.Delete);

    private bool TryForgetDraftCandidate(Keys keys)
    {
        if (!UsesPadCandidates || !IsDraftForgetCandidateShortcut(keys) || !HasComposition) return false;
        if (AtSegmentBoundary) return true;
        queuedConfirmation = null;
        var entries = CandidateEntries();
        int highlighted = CandidateHighlight(entries);
        if (highlighted < 0 || highlighted >= entries.Count ||
            !lab.TryDeleteUserCandidate(entries[highlighted].NativeIndex, entries[highlighted].Text))
        {
            if (!IsSystemInput) SetDraftStatus("当前候选没有可删除的用户词记录");
            return true;
        }

        modelSuspended = true;
        InvalidateRanking();
        RefreshComposition();
        if (!IsSystemInput) SetDraftStatus("已清除当前候选的用户记录");
        return true;
    }

    private void SelectDraftParagraphOrDocument()
    {
        LeaveEditorPosition();
        int start = DraftEditor.SourceSelectionStart;
        int length = DraftEditor.SourceSelectionLength;
        if (length == DraftEditor.TextLength)
        {
            activeDraftTab.ExpandedSelection = true;
            return;
        }

        var paragraph = draft.AtCaret(start) ??
            draft.Paragraphs.FirstOrDefault(item => item.Start > start) ?? draft.Paragraphs.LastOrDefault();
        if (paragraph == null || (start == paragraph.Start && length == paragraph.Length))
            DraftEditor.SetSourceSelection(0, DraftEditor.TextLength);
        else
            DraftEditor.SetSourceSelection(paragraph.Start, paragraph.Length);
        // Even a two-character paragraph selected with Ctrl+A is a review scope.
        activeDraftTab.ExpandedSelection = true;
    }

    private static bool IsDraftShiftKey(Keys key) => key is Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey;
    private static bool DraftCapsLockActive => Control.IsKeyLocked(Keys.CapsLock);

    private void DraftInputKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsDraftShiftKey(e.KeyCode))
        {
            draftShiftTap = false;
            if (e.KeyCode == Keys.CapsLock) RefreshDraftCapsLock();
            return;
        }
        if (draftShiftDown) return;
        draftShiftDown = true;
        draftShiftTap = !e.Control && !e.Alt;
    }

    private void DraftInputKeyUp(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.CapsLock) RefreshDraftCapsLock();
        if (!IsDraftShiftKey(e.KeyCode)) return;
        draftShiftDown = false;
        if (!draftShiftTap) return;
        draftShiftTap = false;
        if (e.Control || e.Alt || Control.MouseButtons != MouseButtons.None) return;
        ToggleDraftInputMode();
    }

    private void ToggleDraftInputMode()
    {
        if (DraftCapsLockActive)
        {
            SetDraftStatus("解除大写锁定后可切换中英文");
            return;
        }
        bool ascii = lab.GetOption("ascii_mode");
        FinishDraftComposition();
        lab.SetOption("ascii_mode", !ascii);
        RefreshComposition();
    }

    private void RefreshDraftCapsLock()
    {
        if (DraftCapsLockActive) FinishDraftComposition();
        UpdateDraftFooter();
    }

    private void FinishDraftComposition()
    {
        FlushConfirmation();
        if (HasComposition) SendNavigation(ReturnKey);
    }

    private void ToggleDraftView()
    {
        int anchor = DraftEditor.SourceSelectionStart;
        int before = DraftEditor.GetPositionFromSourceIndex(anchor).Y;
        if (before < 0 || before >= DraftEditor.ClientSize.Height)
        {
            anchor = DraftEditor.GetCharIndexFromPosition(Point.Empty);
            before = DraftEditor.GetPositionFromSourceIndex(anchor).Y;
        }
        DraftEditor.ToggleRendering();
        BackColor = DraftEditor.BackColor;
        draftChrome.SetSourceLines(!DraftEditor.IsRendered, Array.Empty<(int Line, int EditorY)>());
        Point viewport = DraftEditor.GetViewport();
        int after = DraftEditor.GetPositionFromSourceIndex(anchor).Y;
        DraftEditor.RestoreViewport(new Point(viewport.X, Math.Max(0, viewport.Y + after - before)));
        SetDraftStatus();
        QueueDraftChrome();
        openTabs?.Save();
    }

    private void InsertDraftParagraphBreak()
    {
        var document = DraftEditor;
        if (document.IsCaretInEmptyParagraph()) return;
        int caret = document.SourceSelectionStart;
        // The existing newline supplies half of the separator. Insert at the
        // original caret so undo returns to the correct side of the break.
        bool splitLine = document.SourceSelectionLength == 0 && !document.IsLiteralPosition(caret);
        bool beforeBreak = splitLine && document.IsIntraParagraphBreak(caret);
        if (splitLine && document.IsRendered && !beforeBreak && caret < draft.Text.Length &&
            draft.Text[caret] == '\n' && draft.Text.AsSpan(caret).IsWhiteSpace())
        {
            // The final empty paragraph is already there. Only move the caret.
            AppendDraftParagraph();
            return;
        }
        if (beforeBreak || (splitLine && document.IsIntraParagraphBreak(caret - 1)))
        {
            InsertCommit("\n");
            if (beforeBreak)
            {
                document.SetSourceSelection(caret + 2, 0);
                document.RevealWritingCaret();
            }
            return;
        }
        InsertCommit("\n\n");
    }

    private bool TryDraftQuoteBreak(bool soft)
    {
        var document = DraftEditor;
        string source = draft.Text;
        int caret = document.SourceSelectionStart;
        int start = caret == 0 ? 0 : source.LastIndexOf('\n', caret - 1) + 1;
        int prefix = TrialDocumentEditor.QuotePrefixAt(source, start);
        if (prefix == 0 || document.IsLiteralPosition(start) || document.IsLiteralPosition(caret)) return false;
        int end = source.IndexOf('\n', caret);
        if (end < 0) end = source.Length;
        int body = start + prefix;
        if (caret + document.SourceSelectionLength > end) return false;
        if (caret < body)
        {
            if (!document.IsRendered || document.SourceSelectionLength != 0) return false;
            document.SetSourceSelection(body, 0);
        }

        if (!soft && source.AsSpan(body, end - body).IsWhiteSpace())
        {
            // Enter on the last, empty quote line starts an ordinary paragraph.
            string gap = start > 0 && (start < 2 || source[start - 2] != '\n') ? "\n" : "";
            ReplaceDraftFormatting(start, end - start, gap, start + gap.Length, 0);
            return true;
        }

        string marker = source.Substring(start, prefix);
        InsertCommit("\n" + marker + (marker.EndsWith('>') ? " " : ""));
        return true;
    }

    private bool TryDraftParagraphDeletion(bool backward)
    {
        int start = DraftEditor.SourceSelectionStart;
        int length;
        if (backward)
        {
            // Unwrap this line before RichEdit can skip over its hidden
            // prefix and delete the preceding newline.
            if (DraftEditor.QuoteBackspace() is { } quote)
            {
                ReplaceDraftFormatting(quote.Start, quote.Length, quote.Text, quote.Caret, 0);
                return true;
            }
            length = DraftEditor.ParagraphBreakLengthBeforeCaret();
            if (length == 0) return false;
            start -= length;
        }
        else
        {
            // Delete on a cleared paragraph removes its following break as a
            // unit. A selection, a soft break or a literal line stays native.
            if (start + 1 >= draft.Text.Length || draft.Text[start] != '\n' || draft.Text[start + 1] != '\n' ||
                (start > 0 && draft.Text[start - 1] != '\n') || !DraftEditor.IsCaretInEmptyParagraph()) return false;
            length = 2;
        }
        ReplaceDraftFormatting(start, length, "", start, 0);
        return true;
    }

    private bool IsDraftFormattingKey(char key)
    {
        // Shift + minus is the input scheme's dash in prose, but a literal underscore in syntax.
        if (key == '_') return !DraftEditor.IsRendered || DraftEditor.IsCodeMathOrLink(DraftEditor.SourceSelectionStart);
        if (key is '#' or '*' or '~' or '`' or '>') return true;
        if (key != '-' && key != '+') return false;
        int index = DraftEditor.SourceSelectionStart;
        while (index > 0 && draft.Text[index - 1] is ' ' or '\t') index--;
        return index == 0 || draft.Text[index - 1] == '\n';
    }

    private string ConsumedDraftCodes(string before, string committed)
    {
        if (string.IsNullOrEmpty(before) || string.IsNullOrEmpty(committed)) return null;
        string remaining = lab.Input();
        return before.EndsWith(remaining, StringComparison.Ordinal) ? before[..(before.Length - remaining.Length)] : null;
    }

    private (string Keys, string Preedit) CaptureDraftInput(bool includePreedit = true)
    {
        if (!UsesPadCandidates) return default;
        string keys = lab.Input();
        return (keys, includePreedit && keys.Length > 0 ? lab.Preedit() : null);
    }

    private void UpdateDraftDocument(int start = -1, int replaced = -1, IReadOnlyDictionary<long, int> paragraphPositions = null)
    {
        if (draft == null) return;
        string text = DraftEditor.DocumentText;
        if (start < 0 && (draft.Reviews.Count > 0 || draft.Learning?.HasMarkers == true))
        {
            if (DraftEditor.NativeEditRange is { } range) (start, replaced) = range;
            else if (text.Length != draft.Text.Length)
            {
                // RichEdit leaves the caret just after inserted text. Update
                // checks both sides of this estimate before trusting it.
                int delta = text.Length - draft.Text.Length;
                start = DraftEditor.SourceSelectionStart - Math.Max(0, delta);
                replaced = Math.Max(0, -delta);
            }
        }
        draft.Update(text, start, replaced, paragraphPositions: paragraphPositions);
        PruneDraftReplies();
        QueueDraftChrome();
    }

    private void PruneDraftReplies()
    {
        draftReplies.RemoveAll(reply => reply.Review.Stale);
        if (draftStatus?.Selected == true) UpdateDraftCloudFooter();
    }

    private static int FirstParagraphEndingAtOrAfter(List<TrialDraftSession.Paragraph> paragraphs, int offset)
    {
        int first = 0, last = paragraphs.Count;
        while (first < last)
        {
            int middle = first + (last - first) / 2;
            if (paragraphs[middle].End < offset) first = middle + 1;
            else last = middle;
        }
        return first;
    }

    private static DraftReviewHighlight AppliedHighlight(TrialDraftSession.Review item)
    {
        if (!item.Automatic) return item.LocalReview ? DraftReviewHighlight.Local : DraftReviewHighlight.Cloud;
        if (item.UsesPredictionModel) return DraftReviewHighlight.Local;
        return item.SentenceMode ? DraftReviewHighlight.AutoSentence : DraftReviewHighlight.AutoBatch;
    }

    private IEnumerable<(int Start, int Length, DraftReviewHighlight Kind)> AppliedReviewRanges()
    {
        foreach (var item in draft.Reviews)
        {
            var kind = AppliedHighlight(item);
            foreach (var span in item.Highlights)
                yield return (item.Start + span.Start, span.Length, kind);
        }
    }

    private void QueueDraftChrome()
    {
        // Any new selection, edit or layout can invalidate a prepared viewport.
        preparedScrollRange = null;
        if (draftChromePending || !IsHandleCreated || IsDisposed || Disposing) return;
        draftChromePending = true;
        Post(() =>
        {
            draftChromePending = false;
            if (!Visible || WindowState == FormWindowState.Minimized || !DraftEditor.Visible) return;
            if (DraftEditor.ClientSize.Width == 0 || DraftEditor.ClientSize.Height == 0) return;
            // Moving a review can reformat the native document. Measure the
            // scrollbar, paragraph tools and overlays against that same layout.
            if (DraftEditor.SetReviewHighlights(AppliedReviewRanges(), PendingReviewRanges()))
                preparedScrollRange = null;
            if (preparedScrollRange == null) UpdateDraftScrollToEnd();
            draftChrome.UpdateDocumentScrollbar();
            var (from, to) = preparedScrollRange ?? UpdateDraftRails(bodyScrolled: false);
            preparedScrollRange = null;
            if (!DraftEditor.WritingWheelActive) UpdateDraftTaskBoxes(from, to);
            UpdateDraftReviewMarkers(from, to);
            RefreshDraftNavigation();
        });
    }

    private (int From, int To) UpdateDraftRails(bool bodyScrolled)
    {
        TrialParagraphVisual[] metadata = GetDraftChromeMetadata();
        List<TrialDraftSession.Paragraph> paragraphs = draft.Paragraphs;
        int from = DraftEditor.GetCharIndexFromPosition(Point.Empty);
        int to = DraftEditor.GetCharIndexFromPosition(new Point(DraftEditor.ClientSize.Width, DraftEditor.ClientSize.Height));
        int first = FirstParagraphEndingAtOrAfter(paragraphs, from);
        Point? viewport = DraftEditor.WritingWheelActive ? DraftEditor.GetViewport() : null;
        var positions = new List<int?>();
        bool clippedStart = false;
        for (int index = first; index < paragraphs.Count && paragraphs[index].Start <= to; index++)
        {
            int offset = paragraphs[index].Start;
            int top = DraftEditor.WritingLabelPosition(offset, viewport).Y;
            if (index == first) clippedStart = top < 0;
            positions.Add(top < DraftEditor.ClientSize.Height
                ? DraftEditor.Top + DraftEditor.WritingParagraphCenter(offset, top) : null);
        }
        if (clippedStart)
        {
            // A paragraph can span many screens. Only measure its last line
            // once that end is in view, using the same scroll snapshot.
            int last = paragraphs[first].End - 1;
            int? lastCenter = last <= to ? DraftEditor.Top + DraftEditor.WritingParagraphTailCenter(last, viewport) : null;
            draftChrome.PinParagraphTools(positions, lastCenter);
        }
        int caret = DraftEditor.SourceSelectionStart;
        int active = FirstParagraphEndingAtOrAfter(paragraphs, caret);
        if (active == paragraphs.Count || paragraphs[active].Start > caret) active = -1;
        draftChrome.UpdateViewport(metadata, first, positions, active, draft.Selected, bodyScrolled);
        UpdateDraftSourceLines(from, to, viewport);
        return (from, to);
    }

    private TrialParagraphVisual[] GetDraftChromeMetadata()
    {
        List<TrialDraftSession.Paragraph> paragraphs = draft.Paragraphs;
        bool textChanged = !ReferenceEquals(draftChromeParagraphs, paragraphs);
        var ready = draft.Reviews.Where(item => item.Highlights.Count > 0 || CanApplyDraftProposal(item))
            .Select(item => (item.Start, item.End, item.LocalReview)).ToArray();
        if (!textChanged && draftChromeReviewRanges.AsSpan().SequenceEqual(ready)) return draftChromeMetadata;

        var ordered = ready.OrderBy(range => range.Start).ToArray();
        var visuals = new TrialParagraphVisual[paragraphs.Count];
        int review = 0, localEnd = -1, cloudEnd = -1;
        for (int index = 0; index < paragraphs.Count; index++)
        {
            TrialDraftSession.Paragraph paragraph = paragraphs[index];
            // Track the furthest overlapping end per source, including mixed paragraphs.
            while (review < ordered.Length && ordered[review].Start < paragraph.End)
            {
                var range = ordered[review++];
                if (range.LocalReview) localEnd = Math.Max(localEnd, range.End);
                else cloudEnd = Math.Max(cloudEnd, range.End);
            }
            var sources = TrialReviewSources.None;
            if (localEnd > paragraph.Start) sources |= TrialReviewSources.Local;
            if (cloudEnd > paragraph.Start) sources |= TrialReviewSources.Cloud;
            if (textChanged)
            {
                string preview = TrialParagraphChrome.BuildPreview(
                    draft.Text.AsSpan(paragraph.Start, Math.Min(paragraph.Length, 216)), limit: 100);
                visuals[index] = new TrialParagraphVisual(paragraph.Id, preview, null, sources)
                    { SourceRange = (paragraph.Start, paragraph.End) };
            }
            else
            {
                TrialParagraphVisual previous = draftChromeMetadata[index];
                visuals[index] = previous.ReviewSources == sources ? previous : previous with { ReviewSources = sources };
            }
        }
        draftChromeParagraphs = paragraphs;
        draftChromeMetadata = visuals;
        draftChromeReviewRanges = ready;
        return visuals;
    }

    private void UpdateDraftSourceLines(int from, int to, Point? viewport)
    {
        if (DraftEditor.IsRendered) return;
        if (!ReferenceEquals(numberedSource, draft.Text))
        {
            numberedSource = draft.Text;
            sourceLineOffsets.Clear();
            sourceLineOffsets.Add(0);
            for (int i = 0; i < numberedSource.Length; i++)
                if (numberedSource[i] == '\n') sourceLineOffsets.Add(i + 1);
        }
        var labels = new List<(int Line, int EditorY)>();
        // Include the line containing the top pixel. Its label may be partially visible.
        int row = sourceLineOffsets.BinarySearch(from);
        int firstLine = row >= 0 ? row + 1 : ~row;
        int firstLabel = firstLine <= 1 ? 1 : (firstLine + 9) / 10 * 10;
        for (int line = firstLabel; line <= sourceLineOffsets.Count; line = line == 1 ? 10 : line + 10)
        {
            int offset = sourceLineOffsets[line - 1];
            if (offset > to) break;
            int y = DraftEditor.WritingLabelPosition(offset, viewport).Y;
            if (y < DraftEditor.ClientSize.Height) labels.Add((line, DraftEditor.Top + y));
        }
        draftChrome.SetSourceLines(true, labels);
    }

    private void CopyDraftParagraph(long id)
    {
        TrialDraftSession.Paragraph paragraph = draft.Paragraphs.Find(item => item.Id == id);
        if (paragraph == null) return;
        int code = DraftEditor.IsRendered ? DraftCodeBlock.Find(draft.CodeBlocks, paragraph.Start) : -1;
        if (code >= 0)
        {
            var block = draft.CodeBlocks[code];
            int end = block.BodyEnd;
            if (block.IsClosed && end > block.BodyStart && draft.Text[end - 1] == '\n') end--;
            if (CopyDraftText(draft.Text[block.BodyStart..end], "已复制代码")) draftChrome.NotifyCopied(id);
        }
        else if (DraftParagraphForCopy(paragraph) is not { Length: > 0 } body) SetDraftStatus("待办没有可复制的正文");
        else if (CopyDraftText(body, "已复制段落"))
            draftChrome.NotifyCopied(id);
    }

    private void CopyDraftSelection()
    {
        string[] text = draft.Paragraphs.Where(item => draft.Selected.Contains(item.Id))
            .Select(DraftParagraphForCopy).Where(body => body.Length > 0).ToArray();
        if (text.Length == 0 && draft.Selected.Count > 0) SetDraftStatus("所选段落没有可复制的正文");
        else if (text.Length > 0 && CopyDraftText(string.Join("\n\n", text), $"已复制 {text.Length} 段"))
            draftChrome.NotifyCopied(null);
    }

    private bool TryCopyRenderedDraftSelection()
    {
        int length = DraftEditor.SourceSelectionLength;
        if (!DraftEditor.IsRendered || length == 0) return false;
        string text = DraftEditor.SourceForCopy(DraftEditor.SourceSelectionStart, length);
        if (text.Length == length) return false;
        CopyDraftText(text, "已复制选区");
        return true;
    }

    private bool CopyDraftText(string text, string success, bool cloud = false)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            draftClipboard(text.Replace("\n", "\r\n"));
            if (cloud) SetDraftReviewNotice(success, activeDraftTab);
            else SetDraftStatus(success);
            return true;
        }
        catch (ExternalException)
        {
            if (cloud) SetDraftCloudStatus("剪贴板正忙，请再试一次", "复制失败", activeDraftTab);
            else SetDraftStatus("剪贴板正忙，请再试一次");
            return false;
        }
    }

    private void NavigateDraftParagraph(long id)
    {
        TrialDraftSession.Paragraph paragraph = draft.Paragraphs.Find(item => item.Id == id);
        if (paragraph == null) return;
        // Looking back should not replace the point where the user is typing.
        int start = DraftEditor.SourceSelectionStart;
        int length = DraftEditor.SourceSelectionLength;
        DraftEditor.SetSourceSelection(paragraph.Start, 0);
        DraftEditor.ScrollToCaret();
        DraftEditor.RevealWritingCaret();
        Point viewport = DraftEditor.GetViewport();
        DraftEditor.SetSourceSelection(start, length);
        DraftEditor.RestoreViewport(viewport);
        QueueDraftChrome();
    }

    private async void RequestDraftReview((int Start, int Length)? target = null, bool fromCommit = false)
    {
        var decode = draftDecoder;
        if (decode == null)
        {
            SetDraftCloudStatus(draftCloudSetting ?? $"请先开启底部的{DraftReviewSwitchLabel}", "未就绪", activeDraftTab);
            return;
        }
        bool composing = HasComposition;
        // An explicit editor selection always wins over the last closed clause.
        // If a composition replaces it before the reply arrives, the stale check
        // will prevent an automatic edit to the new text.
        bool focusedSelection = target == null && DraftEditor.SourceSelectionLength > 0;
        var (start, length) = target ?? draft.CloudTargetAt(DraftEditor.SourceSelectionStart,
            DraftEditor.SourceSelectionLength, completedOnly: composing && !focusedSelection, xiaohe: DraftUsesXiaohe);
        if (composing && !focusedSelection && (length == 0 || start + length > DraftEditor.SourceSelectionStart))
        {
            SetDraftReviewNotice("光标前还没有已经写完的分句", activeDraftTab);
            return;
        }
        DraftTab requestingTab = activeDraftTab;
        bool includesImage = DraftImageText.Intersects(draft.Text, start, start + length);
        if (focusedSelection && (includesImage || DraftProofreadPlan.IsProofread(draft, start, length, requestingTab.ExpandedSelection)))
        {
            await ProofreadDraftSelectionAsync(requestingTab, start, length);
            return;
        }
        if (includesImage)
        {
            SetDraftReviewNotice("图片不参与改句", requestingTab);
            return;
        }
        string requestText = draft.Text.Substring(start, length);
        // The delimiter helps choose the sentence and inform the model. Keep it
        // outside the tracked replacement so the writer can change it meanwhile.
        int bodyLength = TrialDraftSession.CloudReviewBodyLength(requestText);
        // Repeating the shortcut over the same selection should not restart
        // the request. An explicit retry or a caret-only review remains available.
        if (focusedSelection && draft.Reviews.Find(item => item.Start == start && item.Length == bodyLength &&
            item.RequestedSelectionLength > 0 && !item.Automatic && !item.Stale && ReviewIsWaiting(item)) is { } waiting)
        {
            waiting.RequestedSelectionLength = length;
            draftInlineBar.Hide();
            QueueDraftChrome();
            return;
        }
        string body = requestText[..bodyLength];
        var codes = draft.CodesFor(start, bodyLength);
        var readings = DraftReviewReadings(codes, start, body);
        var repair = FindDraftSpellingRepair(start, body, codes, readings);
        if (readings.Count == 0 && repair == null)
        {
            SetDraftReviewNotice("这句没有能转换成拼音的汉字", requestingTab);
            return;
        }

        PrioritizeManualReview(start, bodyLength);
        requestingTab.CloudNotices.RemoveAll(item => item.NoChange);
        var current = draft.Reviews.LastOrDefault(item => !item.Automatic && !item.SelectionProofread &&
            item.Start == start && item.Length == bodyLength);
        foreach (var overlapping in draft.Reviews.Where(item => item.Start < start + bodyLength && item.End > start))
        {
            if (overlapping.SelectionProofread) overlapping.Stale = true;
            overlapping.Request?.Cancel();
            overlapping.Request = null;
            draftReplies.RemoveAll(reply => reply.Review == overlapping);
        }
        if (current == null)
        {
            current = new TrialDraftSession.Review { Start = start, Length = bodyLength };
            draft.Reviews.Add(current);
        }
        current.Stale = false;
        current.RequestedWhileComposing = composing || fromCommit;
        current.RequestedSelectionLength = focusedSelection ? length : 0;
        if (focusedSelection) draftInlineBar.Hide();
        current.LocalReview = DraftUsesLocalReviewEndpoint;
        current.Proposal = null;
        current.ProposalSource = null;
        using var ticket = new CancellationTokenSource();
        current.Request = ticket;
        int[] offsets = readings.Select(item => item.Offset).ToArray();
        string before = TrialDraftSession.Around(draft.Text, start, length, draftCloudPreferences.ContextBefore, true);
        var request = new TrialCloudRequest(requestText, readings.Select(item => item.Pinyin).ToArray(), before,
            TrialDraftSession.Around(draft.Text, start, length, draftCloudPreferences.ContextAfter, false))
        {
            Kind = focusedSelection ? TrialReviewKind.ManualSelection : TrialReviewKind.ManualClause,
            EnglishSpans = draft.EnglishSpans(start, bodyLength),
            BeforeStart = start - before.Length,
            CodeOffsets = offsets,
            Repair = repair,
            ReadTermHints = repair == null ? () => DraftReviewTerms.Find(requestingTab.Owner.lab, body, readings) : null,
            SelectionHints = DraftSelectionHints(codes, start, offsets),
            CanReconsider = () => !Volatile.Read(ref current.Stale)
        };
        SetDraftStatus();
        QueueDraftChrome();
        try
        {
            if (repair != null && !composing && !requestPending && draftCandidateRequest == null &&
                DraftLocalModelActive && !draftLocalServiceFailed && draftLocalServiceStartup == null)
            {
                var local = draftCandidateDecoder;
                var enriched = await repair.WithLocalSuffixAsync(lab, local, ticket.Token);
                if (!OwnsRequest()) return;
                if (current.Stale) { current.Request = null; return; }
                if (DraftLocalModelActive && local == draftCandidateDecoder) request = request with { Repair = enriched };
            }
            string result = await decode(request, ticket.Token);
            if (!OwnsRequest()) return;
            current.Request = null;
            if (!request.PreservesEnglish(result)) result = null;
            if (repair != null && (current.Stale || result != null && !repair.Matches(requestingTab.Owner.lab, requestText, result)))
                result = null;
            string replacement = result == null ? null : result[..TrialDraftSession.CloudReviewBodyLength(result)];
            if (string.IsNullOrEmpty(replacement) || replacement == body)
            {
                if (current.BeforeEdit == null) requestingTab.Session.Reviews.Remove(current);
                requestingTab.Owner.ShowDraftReviewMiss(requestingTab, focusedSelection, repair != null);
            }
            else
            {
                requestingTab.Replies.Add(new DraftReply(current, body, replacement,
                    readings.ToDictionary(item => item.Offset, item => item.Pinyin), RequiresConfirmation: repair != null));
                if (requestingTab.Active)
                {
                    requestingTab.Owner.SetDraftStatus();
                    requestingTab.Owner.ApplyDraftReplies();
                }
            }
        }
        catch (OperationCanceledException) when (ticket.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!OwnsRequest()) return;
            current.Request = null;
            requestingTab.Owner.SetDraftCloudStatus(error is ArgumentException or InvalidOperationException ? error.Message :
                $"改句请求失败，可按 {ShortcutLabel(draftCloudReviewShortcut)} 重试",
                "重选失败", requestingTab);
        }
        finally
        {
            if (requestingTab.Active)
            {
                requestingTab.Owner.QueueDraftChrome();
                if (focusedSelection) requestingTab.Owner.QueueDraftInlineBar();
            }
        }

        bool OwnsRequest() => requestingTab.Open && !ticket.IsCancellationRequested &&
            !current.Stale && current.Request == ticket && requestingTab.Session.Reviews.Contains(current);

    }

    private List<(int Offset, string Pinyin)> DraftReviewReadings(TrialDraftSession.Code[] source, int start, string body)
    {
        var codes = source.ToDictionary(code => code.Start - start);
        var readings = new List<(int Offset, string Pinyin)>();
        var missing = new List<(int Index, Rune Character)>();
        int offset = 0;
        foreach (Rune rune in body.EnumerateRunes())
        {
            if (HanText.IsHan(rune.Value))
            {
                codes.TryGetValue(offset, out var code);
                string pinyin = code == null ? null : lab.CloudPinyin(code.Keys, code.Scheme, code.Pinyin);
                if (pinyin == null) missing.Add((readings.Count, rune));
                readings.Add((offset, pinyin));
            }
            offset += rune.Utf16SequenceLength;
        }

        if (missing.Count == 0) return readings;
        string[] inferred = lab.ReversePinyin(missing.Select(item => item.Character).ToArray());
        for (int i = 0; i < missing.Count; i++)
        {
            if (inferred[i] == null) continue;
            int index = missing[i].Index;
            readings[index] = (readings[index].Offset, inferred[i]);
        }
        readings.RemoveAll(item => item.Pinyin == null);
        return readings;
    }

    private static TrialCloudSelectionHint[] DraftSelectionHints(TrialDraftSession.Code[] codes, int start, int[] offsets)
    {
        var choices = codes.Where(code => code.Locked && Array.BinarySearch(offsets, code.Start - start) >= 0).ToArray();
        if (choices.Length == 0) return Array.Empty<TrialCloudSelectionHint>();

        var hints = new List<TrialCloudSelectionHint>();
        foreach (var (flag, kind) in new[]
        {
            (DraftSelection.Number, "number"), (DraftSelection.Pointer, "pointer"), (DraftSelection.Shape, "shape")
        })
        {
            int firstHint = hints.Count;
            foreach (var code in choices)
            {
                if ((code.Choice & flag) == 0) continue;
                int offset = code.Start - start;
                if (hints.Count > firstHint && hints[^1].Offset + hints[^1].Length == offset)
                    hints[^1] = hints[^1] with { Length = hints[^1].Length + code.Length };
                else hints.Add(new TrialCloudSelectionHint(offset, code.Length, kind));
            }
        }
        return hints.ToArray();
    }

    // An explicit confirmation may edit an earlier clause regardless of when
    // composition began. Never replace the active composition or its selection.
    private bool CanEditBeforeComposition(TrialDraftSession.Review item) =>
        item is { Automatic: false, Stale: false } &&
        !queuedConfirmation.HasValue && item.End <= DraftEditor.SourceSelectionStart;

    private void ApplyDraftReplies()
    {
        // A reply already requested by this document may arrive after a move.
        // Disabling a model cancels and removes its requests in CancelDraftReviewRequests.
        if (activeDraftTab == null || draftReplies.Count == 0 || queuedConfirmation.HasValue) return;
        while (draftReplies.Count > 0)
        {
            bool composing = HasComposition;
            int index = !composing ? 0 : draftReplies.FindIndex(r => !r.WaitForCommit && CanEditBeforeComposition(r.Review));
            if (index < 0) return;
            DraftReply reply = draftReplies[index];
            draftReplies.RemoveAt(index);
            TrialDraftSession.Review item = reply.Review;
            if (item.Automatic || item.SelectionProofread)
            {
                ApplyDraftProofreadReply(reply);
                continue;
            }
            if (item.Stale || !draft.Reviews.Contains(item) || item.Start < 0 || item.Length != reply.Original.Length ||
                item.Start > draft.Text.Length - item.Length ||
                !draft.Text.AsSpan(item.Start, item.Length).SequenceEqual(reply.Original)) continue;

            string applied = reply.Original;
            if (!reply.RequiresConfirmation && TryDraftReplacement(reply, out var nextCodes, out var highlights, out var verified))
            {
                // Proposals can be shown immediately. A direct edit requested
                // before this composition still waits for it to finish.
                if (composing && !item.RequestedWhileComposing)
                {
                    draftReplies.Insert(index, reply with { WaitForCommit = true });
                    continue;
                }
                item.BeforeEdit = reply.Original;
                item.UndoRebased = false;
                item.BeforeEditCodes = draft.CodesFor(item.Start, item.Length)
                    .Select(code => code with { Start = code.Start - item.Start }).ToArray();
                ApplyDraftText(item, verified, nextCodes);
                LearnDraftReplacement(item, reply.Original, verified, item.BeforeEditCodes,
                    complete: verified == reply.Replacement, defer: true);
                item.Highlights = highlights;
                applied = verified;
            }
            if (applied != reply.Replacement)
            {
                item.PartlyApplied = applied != reply.Original;
                item.Proposal = reply.Replacement;
                item.ProposalSource = applied;
                item.ProposalSequence = ++draftProposalSequence;
                if (reply.RequiresConfirmation) RetireRepeatedSpellingChange(item);
                QueueDraftChrome();
            }
            UpdateDraftCloudFooter();
        }
    }

    private bool TryDraftReplacement(DraftReply reply,
        out List<TrialDraftSession.Code> nextCodes, out List<(int Start, int Length)> marks) =>
        TryDraftReplacement(reply, out nextCodes, out marks, out _);

    private bool TryDraftReplacement(DraftReply reply, out List<TrialDraftSession.Code> nextCodes,
        out List<(int Start, int Length)> marks, out string verified)
    {
        verified = reply.Original;
        nextCodes = new();
        marks = new();
        var item = reply.Review;
        var evidence = draft.CodesFor(item.Start, item.Length).ToDictionary(code => code.Start - item.Start);
        Rune[] before = reply.Original.EnumerateRunes().ToArray();
        Rune[] after = reply.Replacement.EnumerateRunes().ToArray();
        if (before.Length != after.Length) return false;

        // Only split aligned Han substitutions. Structural changes and repairs
        // stay proposals, and unattended jobs never accept an unverified word.
        var reverseChecks = new List<(int Index, string Reading)>();
        int oldOffset = 0;
        for (int i = 0; i < before.Length; i++)
        {
            evidence.TryGetValue(oldOffset, out var code);
            if (before[i] != after[i])
            {
                if (!HanText.IsHan(before[i].Value) || !HanText.IsHan(after[i].Value)) return false;
                if (reply.Readings == null || !reply.Readings.TryGetValue(oldOffset, out string reading) ||
                    string.IsNullOrEmpty(reading))
                    after[i] = before[i];
                else if (code == null || !MatchesDraftNativeReading(code, after[i]))
                {
                    if (reading[^1] is >= '1' and <= '4') after[i] = before[i];
                    else reverseChecks.Add((i, reading));
                }
            }
            oldOffset += before[i].Utf16SequenceLength;
        }
        var replacementReadings = lab.ReversePinyin(reverseChecks.Select(check => after[check.Index]).ToArray());
        for (int i = 0; i < reverseChecks.Count; i++)
        {
            int index = reverseChecks[i].Index;
            string reading = replacementReadings[i];
            if (reading == null || !reading.Split('/').Intersect(reverseChecks[i].Reading.Split('/'), StringComparer.Ordinal).Any())
                after[index] = before[index];
        }
        var result = new StringBuilder(reply.Replacement.Length);
        oldOffset = 0;
        for (int i = 0; i < before.Length; i++)
        {
            if (evidence.TryGetValue(oldOffset, out var code))
                nextCodes.Add(code with { Start = result.Length, Length = after[i].Utf16SequenceLength });
            if (before[i] != after[i]) marks.Add((result.Length, after[i].Utf16SequenceLength));
            result.Append(after[i].ToString());
            oldOffset += before[i].Utf16SequenceLength;
        }
        verified = result.ToString();
        return marks.Count != 0 && (!item.Automatic || verified == reply.Replacement);
    }

    private bool MatchesDraftNativeReading(TrialDraftSession.Code code, Rune candidate)
    {
        int shape = RimeLab.AuxiliaryShapeStart(code.Keys, code.Scheme);
        string keys = shape < 0 ? code.Keys : code.Keys[..shape];
        if (RimeLab.UsesInlineAuxiliary(keys, code.Scheme)) keys = keys[..keys.IndexOf('/')];
        var cacheKey = (code.Scheme, keys);
        if (!draftSyllables.TryGetValue(cacheKey, out var candidates))
        {
            candidates = lab.PreviewCandidates(keys, 160, code.Scheme).ToHashSet(StringComparer.Ordinal);
            draftSyllables[cacheKey] = candidates;
        }
        return candidates.Contains(candidate.ToString());
    }

    private void ApplyDraftText(TrialDraftSession.Review item, string replacement, IEnumerable<TrialDraftSession.Code> newCodes) =>
        ApplyDraftText(item, item.Start, item.Length, replacement, newCodes);

    private void ApplyDraftText(TrialDraftSession.Review item, int start, int length, string replacement,
        IEnumerable<TrialDraftSession.Code> newCodes)
    {
        int selectionStart = DraftEditor.SourceSelectionStart;
        int selectionEnd = selectionStart + DraftEditor.SourceSelectionLength;
        Point viewport = DraftEditor.GetViewport();
        bool keepCaretVisible = popup.IsShowing && DraftEditor.TryGetCompositionCaret(out _);
        writingEditor = true;
        try
        {
            DraftEditor.ReplaceSourceRange(start, length, replacement);
            draft.Update(DraftEditor.DocumentText, start, length, item);
            PruneDraftReplies();
            draft.RestoreCodes(start, newCodes);
            int caret = Move(selectionStart);
            DraftEditor.SetSourceSelection(caret, Move(selectionEnd) - caret);
            DraftEditor.RestoreViewport(viewport);
            // A longer accepted suggestion can wrap the current input onto
            // the next screen. Don't pull a manually scrolled-away caret back.
            if (keepCaretVisible && !DraftEditor.TryGetCompositionCaret(out _)) DraftEditor.RevealWritingCaret();
        }
        finally { writingEditor = false; }
        QueueDraftChrome();

        int Move(int offset) => offset < start ? offset : offset >= start + length
            ? offset + replacement.Length - length : start + Math.Min(offset - start, replacement.Length);
    }

    private TrialDraftSession.Review ReviewAtCaret(bool undo) =>
        draft.Reviews.LastOrDefault(item => DraftEditor.SourceSelectionStart >= item.Start &&
            DraftEditor.SourceSelectionStart <= item.End && (undo ? item.BeforeEdit != null : item.Proposal != null)) ??
        draft.Reviews.LastOrDefault(item => undo ? item.BeforeEdit != null : item.Proposal != null);

    private void UndoDraftReview(TrialDraftSession.Review item)
    {
        if (item?.BeforeEdit == null || item.Stale || HasComposition && !CanEditBeforeComposition(item)) return;
        var restored = item.BeforeEditCodes;
        if (item.UndoRebased)
        {
            // Hand-typed text may have acquired fresh keys after the edit event.
            var live = draft.CodesFor(item.Start, item.Length).Select(c => c with { Start = c.Start - item.Start }).ToArray();
            var kept = TrialDraftSession.AppliedProposalDiff(
                draft.Text.Substring(item.Start, item.Length), item.BeforeEdit, live).Codes;
            restored = kept.Concat(restored).DistinctBy(c => c.Start).OrderBy(c => c.Start).ToArray();
        }
        ApplyDraftText(item, item.BeforeEdit, restored);
        if (!item.Automatic) lab.ForgetReviewPreference(item);
        item.BeforeEdit = null;
        item.BeforeEditCodes = null;
        item.Proposal = item.ProposalSource = null;
        item.PartlyApplied = false;
        item.UndoRebased = false;
        item.Highlights.Clear();
        UpdateDraftCloudFooter();
        SetDraftReviewNotice("已撤回改词", activeDraftTab);
    }

    private bool CanApplyDraftProposal(TrialDraftSession.Review item) =>
        item is { Stale: false, Proposal: not null, ProposalSource: not null } &&
        item.Start >= 0 && item.Length >= 0 && item.Start <= draft.Text.Length - item.Length &&
        draft.Text.AsSpan(item.Start, item.Length).SequenceEqual(item.ProposalSource);

    private IOrderedEnumerable<TrialDraftSession.Review> OrderedDraftProposals() =>
        draft.Reviews.Where(CanApplyDraftProposal).OrderBy(item => item.ProposalSequence);

    private TrialDraftSession.Review NextDraftProposal()
    {
        int position = DraftEditor.SourceSelectionStart;
        bool composing = HasComposition;
        TrialDraftSession.Review first = null;
        foreach (var item in OrderedDraftProposals())
        {
            if (!CanApplyDraftProposal(item) || composing && !CanEditBeforeComposition(item)) continue;
            first ??= item;
            if (position >= item.Start && position < item.End) return item;
        }
        return first;
    }

    private static string DraftProposalPreview(string text, int limit)
    {
        var label = new StringInfo(text.Replace('\r', ' ').Replace('\n', ' '));
        return label.LengthInTextElements <= limit ? label.String : label.SubstringByTextElements(0, limit) + "…";
    }

    private void DismissDraftChange(TrialDraftSession.Review item, TrialDraftSession.ProposalChange edit)
    {
        if (!draft.Reviews.Contains(item) || !CanApplyDraftProposal(item) ||
            !item.ResolveChange(edit, false, out _)) return;
        if (item.Proposal == null && item.BeforeEdit == null) draft.Reviews.Remove(item);
        UpdateDraftCloudFooter();
        QueueDraftChrome();
        DraftEditor.Focus();
    }

    private void ApplyConfirmedDraftProposal(TrialDraftSession.Review item, TrialDraftSession.ProposalChange? only = null)
    {
        if (!draft.Reviews.Contains(item) || !CanApplyDraftProposal(item)) return;
        bool blocked = HasComposition && !CanEditBeforeComposition(item);
        if (blocked)
        {
            SetDraftStatus("上屏后可应用建议");
            DraftEditor.Focus();
            return;
        }
        string original = item.ProposalSource;
        string replacement = item.Proposal;
        if (only is { } edit)
        {
            if (!item.ResolveChange(edit, true, out replacement)) return;
        }
        else item.Proposal = item.ProposalSource = null;
        var codes = draft.CodesFor(item.Start, item.Length).Select(code => code with { Start = code.Start - item.Start }).ToArray();
        var (remaining, highlights) = TrialDraftSession.AppliedProposalDiff(original, replacement, codes);
        // All accepted parts of one reply share its original undo point and highlights.
        if (item.PartlyApplied)
            highlights = TrialDraftSession.AppliedProposalDiff(item.BeforeEdit, replacement, Array.Empty<TrialDraftSession.Code>()).Highlights;
        else
        {
            item.BeforeEdit = original;
            item.UndoRebased = false;
            item.BeforeEditCodes = codes;
        }
        // The document already tracks and shifts everything outside the clicked gap.
        if (only is { } part)
            ApplyDraftText(item, item.Start + part.Offset, part.Length, part.Replacement, Array.Empty<TrialDraftSession.Code>());
        else
            ApplyDraftText(item, replacement, remaining);
        LearnDraftReplacement(item, original, replacement, codes, complete: item.Proposal == null, defer: false);
        item.PartlyApplied = item.Proposal != null;
        item.Highlights = highlights;
        UpdateDraftCloudFooter();
        DraftEditor.Focus();
    }

    private void ShowDraftReviewMenu()
    {
        if (draftMenu?.Visible == true)
        {
            draftMenu.Close();
            return;
        }
        draftMenu?.Dispose();
        draftMenu = CreateDraftPopupMenu();
        draftMenu.AccessibleName = "改句与校对";
        foreach (var item in OrderedDraftProposals())
        {
            foreach (var edit in item.ProposalChanges)
            {
                string from = DraftProposalPreview(item.ProposalSource.Substring(edit.Offset, edit.Length), 12);
                string to = DraftProposalPreview(edit.Replacement, 12);
                string preview = item.ProposalChanges.Count == 1 ? DraftProposalPreview(item.Proposal, 24) :
                    edit.Length == 0 ? "＋" + to : to.Length == 0 ? "删除 " + from : from + " → " + to;
                var apply = draftMenu.Items.Add("应用 · " + preview, null, (_, _) => ApplyConfirmedDraftProposal(item, edit));
                apply.Tag = item.LocalReview ? DraftLocalMenuItemTag : DraftCloudMenuItemTag;
            }
        }
        var notices = draftCloudNotices.Concat(activeDraftTab.CloudNotices).OrderByDescending(item => item.Sequence).ToArray();
        if (notices.Length > 0)
        {
            if (draftMenu.Items.Count > 0) draftMenu.Items.Add(new ToolStripSeparator());
            var detail = new StringInfo(notices[0].Detail.Replace('\r', ' ').Replace('\n', ' '));
            string preview = detail.LengthInTextElements <= 30 ? detail.String : detail.SubstringByTextElements(0, 30) + "…";
            var history = draftMenu.Items.Add("消息记录 · " + preview, null, (_, _) => ShowDraftCloudNotices(notices));
            history.AccessibleDescription = notices[0].Detail;
        }
        var tab = activeDraftTab;
        long shown = draftCloudNoticeSequence;
        var opened = draftMenu;
        opened.Closed += (_, e) =>
        {
            readDraftCloudNotice = Math.Max(readDraftCloudNotice, shown);
            tab.ReadCloudNotice = Math.Max(tab.ReadCloudNotice, shown);
            UpdateDraftCloudFooter();
            if (e.CloseReason == ToolStripDropDownCloseReason.Keyboard) DraftEditor.Focus();
            Post(() =>
            {
                if (draftMenu == opened) draftMenu = null;
                opened.Dispose();
            });
        };
        SizeDraftContextMenu(draftMenu);
        draftMenu.Show(draftStatus, new Point(draftStatus.Width, 0), ToolStripDropDownDirection.AboveLeft);
    }

    private void ShowDraftCloudNotices(DraftCloudNotice[] notices)
    {
        int Px(int value) => DraftPopupPixels(value);
        var palette = DraftPalette.Current;
        bool contrast = SystemInformation.HighContrast;
        Rectangle available = Screen.FromControl(this).WorkingArea;
        using var dialog = CreateDraftToolDialog("改句与校对",
            new Size(Math.Min(Px(420), available.Width - Px(22)), Math.Min(Px(252), available.Height - Px(38))),
            contrast ? SystemColors.WindowText : palette.Ink, contrast ? SystemColors.Window : palette.Paper,
            minimum: new Size(Px(280), Px(185)));
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(Px(12)) };
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var text = new RichTextBox
        {
            AccessibleName = "改句消息记录", ReadOnly = true, DetectUrls = false, HideSelection = false,
            BorderStyle = BorderStyle.None, ScrollBars = RichTextBoxScrollBars.Vertical,
            BackColor = contrast ? SystemColors.Window : palette.PopupPaper, ForeColor = dialog.ForeColor,
            Text = string.Join("\n\n", notices.Select(notice => notice.Detail))
        };
        BindDraftEditMenu(text);
        var viewport = new DraftScrollFrame(text)
        {
            Dock = DockStyle.Fill, BackColor = text.BackColor, Padding = new Padding(Px(8))
        };
        var close = new DraftSettingsButton { Text = "关闭", DialogResult = DialogResult.Cancel,
            VisualStyle = DraftSettingsButtonStyle.Outline, Anchor = AnchorStyles.Right, Size = new Size(Px(68), Px(31)) };
        content.Controls.Add(viewport, 0, 0);
        content.Controls.Add(close, 0, 1);
        dialog.Controls.Add(content);
        dialog.CancelButton = close;
        dialog.ShowDialog(this);
        DraftEditor.Focus();
    }

    private TrialDraftSession.Review DraftReviewToRetryAt(int position)
    {
        if (draftDecoder == null || HasComposition) return null;
        return draft.Reviews.LastOrDefault(item => !item.Stale && !item.SelectionProofread && position >= item.Start && position < item.End &&
            (item.BeforeEdit != null || item.Proposal != null || item.Request != null));
    }

    private void RetryDraftReview(TrialDraftSession.Review item)
    {
        if (item == null || item.Stale || !draft.Reviews.Contains(item) || HasComposition) return;
        RequestDraftReview((item.Start, item.Length));
    }

    private static void Require(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }

    // Called only in a fresh --smoke profile. The next engine instance uses these invented codes.
    internal static void VerifyPrivateShapeTable(RimeLab lab, Action<string> report)
    {
        void VerifyPage()
        {
            var page = lab.ReadCandidatePage();
            string preedit = lab.Preedit(out string selected, out int caret);
            Require(page.Preedit == preedit && page.Selected == selected && page.Caret == caret &&
                page.Candidates.SequenceEqual(lab.Candidates()) && page.Highlight == lab.HighlightedIndex() &&
                page.AtEnd == lab.CaretAtEnd(), "候选快照和引擎的拼音、光标或候选页不一致");
        }

        Require(!lab.HasShapeTable && lab.ShapeTableCount == 0, "全新用户配置意外加载了形码表");
        foreach (var (scheme, name) in RimeLab.InputSchemes)
        {
            Require(lab.SelectInputScheme(scheme), "无形码表时无法切换输入方案 · " + name);
            lab.SetDraftInputOptions(true, true, true, RimeLab.DefaultToneTriggers,
                RimeLab.AuxiliaryShapeTrigger(scheme).ToString(), RimeLab.DefaultInlineAuxiliaryTrigger);
            Require(!lab.AuxiliaryShapeEnabled && !lab.InlineAuxiliaryShapeEnabled, "无表时启用了形码 · " + name);
            Require(lab.Press('w') && lab.Press('o') && lab.Candidates().Length > 0, "无表时无法输入拼音 · " + name);
            VerifyPage();
            if (scheme == RimeLab.XiaoheSchema)
            {
                string first = lab.Candidates()[lab.HighlightedIndex()];
                Require(lab.Press(';') && lab.TakeCommit() == first + "；" && lab.Input().Length == 0,
                    "无表时分号未作为标点上屏");
                Require(lab.Press('w') && lab.Press('o') && lab.Press('/') && lab.Candidates().Contains("/"),
                    "无表时斜杠未提供标点候选");
            }
            lab.Clear();
            lab.TakeCommit();
            VerifyPage();
        }
        report("个人形码表为空时所有拼音方案可用，分号与斜杠不触发形码");
        report("各拼音方案合并读取候选、已选文字和光标，与独立读取结果一致");

        string file = Path.GetTempFileName();
        try
        {
            // ma/q is unique after one letter. wh9/q and ve/q still need a choice.
            File.WriteAllText(file, "# 自定义测试编码\n\n码=qa\n网=qb\n这=qc\n着=qd\n者=qe\n遮=qf\n明=qg\n往=qh\n中=xy\n种=xz\n种=ya\n请=rc\n", Encoding.UTF8);
            byte[] fixture = RimeLab.ParseShapeTable(file, out int count);
            Require(count == 11, "形码表未正确识别注释、空行或有效单字");
            lab.SaveShapeTable(fixture);
            Require(lab.ShapeTableCount == count && lab.ShapeTableRestartRequired, "导入形码表后未记录待生效状态");
            foreach (string invalid in new[] { "# 无有效记录", "网=zz\n码=1a", "两个=aa" })
            {
                File.WriteAllText(file, invalid);
                try { RimeLab.ParseShapeTable(file, out _); }
                catch (InvalidOperationException) { continue; }
                throw new InvalidOperationException("错误形码表通过了导入检查");
            }
            Require(lab.ShapeTableCount == count, "无效导入覆盖了原形码表");
            File.WriteAllText(file, "网=zz\n");
            lab.SaveShapeTable(RimeLab.ParseShapeTable(file, out _));
            Require(lab.ShapeTableCount == 1, "更换形码表时残留旧条目");
            lab.SaveShapeTable(Array.Empty<byte>());
            Require(lab.ShapeTableCount == 0 && !lab.ShapeTableRestartRequired, "移除形码表后未恢复空表状态");
            lab.SaveShapeTable(fixture);
        }
        finally { File.Delete(file); }
        report("私人形码表支持导入、更换和移除，错误数据被拒绝");
    }

    public async void RunDraftSmoke(Action<string> report, Action<bool> done)
    {
        bool previousAutoSave = DraftAutoSaveEnabled;
        DraftAutoSaveEnabled = false;
        var originalKeyboard = new byte[256];
        bool keyboardCaptured = GetKeyboardState(originalKeyboard);
        string clipboard = null;
        draftClipboard = text => clipboard = text;
        var requests = new List<(TrialCloudRequest Request, CancellationToken Cancel, TaskCompletionSource<string> Result)>();
        draftDecoder = (request, cancellation) =>
        {
            var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            requests.Add((request, cancellation, result));
            return result.Task;
        };
        try
        {
            Require(lab.HasShapeTable && !lab.ShapeTableRestartRequired && lab.AuxiliaryShapeCode("码") == "qa",
                "重启后未加载用户导入的形码表");
            Require(keyboardCaptured, "无法读取验收窗口的键盘状态");
            byte[] testKeyboard = (byte[])originalKeyboard.Clone();
            // The smoke test supplies its own input events. Start with no keys or mouse buttons held.
            for (int key = 0; key < testKeyboard.Length; key++) testKeyboard[key] &= 0x01;
            testKeyboard[(int)Keys.CapsLock] &= 0xfe;
            Require(SetKeyboardState(testKeyboard), "无法初始化验收窗口的键盘状态");
            VerifyDraftMaximizedFrame(Require);
            await VerifyDraftActivationAsync(Require, condition => WaitUntil(condition));
            report("正常切窗保持窗口大小，最小化后恢复焦点与候选，忽略重复还原且不拦截手动还原，切走后不会误弹");
            VerifyDraftWindowPlacement(Require);
            VerifyDraftFocusNavigation(Require);
            VerifyDraftUpdates(Require);
            await VerifyRegisteredInputUpgrade(Require);
            report("模拟已启用用户同步更新输入组件，取消授权、停用和其他副本不安装");
            report("F6 和标题栏切换焦点保留组字，标签焦点唯一，底栏导航返回正文");
            report("更新渠道、版本检测、下载校验、便携版替换、文件占用回滚和个人数据保留通过");
            report("首次打开按屏幕放大，重开恢复窗口大小及最大化状态，尺寸随 DPI 转换");
            report("标题栏与最大化窗口外框均在屏幕工作区内 · 系统任务栏空间保留");
            enableModel.Checked = false;
            VerifyDraftCloudSettings(Require);
            report("云端启停保留配置与受保护的密钥，停用会取消请求和丢弃未上屏结果");
            DraftEditor.DocumentText = "# 标题\n\n第一行\n第二行 **重点**\n\n第三段";
            var second = draft.Paragraphs[1];
            var third = draft.Paragraphs[2];
            draft.Selected.Add(third.Id);
            DraftEditor.SetSourceSelection(second.Start + 1, 2);
            string original = draft.Text;
            Require(DraftEditor.IsRendered && TryDraftShortcut(Keys.Control | Keys.E) && !DraftEditor.IsRendered &&
                DraftEditor.DocumentText == original && DraftEditor.SourceSelectionStart == second.Start + 1 &&
                DraftEditor.SourceSelectionLength == 2, "切换源码时正文或选区发生变化");
            UpdateDraftRails(bodyScrolled: false);
            draftChrome.VerifyTopHover(1, Require);
            DraftEditor.ReplaceSourceRange(0, 0, "前置段\n\n");
            Require(TryDraftShortcut(Keys.Control | Keys.E) && DraftEditor.IsRendered &&
                draft.Paragraphs[2].Id == second.Id && draft.Paragraphs[3].Id == third.Id && draft.Selected.Contains(third.Id),
                "插入新段或切换渲染时丢失原段落标记");
            DraftEditor.SetSourceSelection(draft.Paragraphs[2].Start, 0);
            DraftEditor.ReplaceSourceRange(draft.Paragraphs[2].Start, 0, "写");
            Require(draft.AtCaret(DraftEditor.SourceSelectionStart)?.Id == second.Id &&
                draft.Text.Contains("写第一行\n第二行 **重点**"), "渲染视图的编辑或软换行段落对应错误");
            report("源码与渲染使用同一正文 · 写入、选区和段落标记通过");
            UpdateDraftRails(bodyScrolled: false);
            draftChrome.VerifyTopHover(2, Require);
            report("多选段落在正文保留浅色底，悬停加深、移开还原，源码和渲染均保留选区与视口");
            TrialDraftSession.VerifyParagraphSelection(Require);
            report("顶部多选左键只追加，Shift 追加范围，右键点已选取消单段、点未选清空，编辑段落独立");

            CopyDraftSelection();
            Require(clipboard == "第三段", "顶部复制没有使用选中的段落");
            int copyCaret = DraftEditor.SourceSelectionStart;
            const string currentParagraph = "写第一行\r\n第二行 **重点**";
            Require(TryDraftShortcut(Keys.Control | Keys.Shift | Keys.C) && clipboard == currentParagraph &&
                DraftEditor.SourceSelectionStart == copyCaret && draft.Selected.SetEquals(new[] { third.Id }),
                "顶部标记和光标所在段不同时 Ctrl+Shift+C 没有复制当前段，或改变了光标和标记");
            draft.SelectParagraphs(draft.Paragraphs[0].Id, extend: false, activeId: second.Id);
            const string selectedParagraphs = "前置段\r\n\r\n第三段";
            Require(!TryDraftShortcut(Keys.Control | Keys.C) && clipboard == currentParagraph,
                "没有正文选区时 Ctrl+C 意外复制了顶部标记的段落");
            CopyDraftSelection();
            Require(clipboard == selectedParagraphs &&
                DraftEditor.SourceSelectionStart == copyCaret && draft.Selected.Count == 2,
                "顶部复制没有按正文顺序复制不连续的已选段落，或影响了光标和段落选择");
            Require(TryDraftShortcut(Keys.Control | Keys.Shift | Keys.C) && clipboard == currentParagraph &&
                DraftEditor.SourceSelectionStart == copyCaret && draft.Selected.Count == 2,
                "多选段落时 Ctrl+Shift+C 没有复制当前段，或改变了光标和标记");
            Require(!TryDraftShortcut(Keys.Shift | Keys.Space), "Shift+空格仍被用于复制");
            clipboard = null;
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "复制键冲突检查的双拼输入失败");
            Require(TryDraftShortcut(Keys.Control | Keys.Shift | Keys.C) && clipboard == currentParagraph &&
                lab.Input() == "wo" && DraftEditor.SourceSelectionStart == copyCaret && draft.Selected.Count == 2,
                "候选期间复制当前段失败，或改变了组字、光标和段落选择");
            string beforeTab = draft.Text;
            Require(PressDraftShortcut(Keys.Control | Keys.R) && PressDraftShortcut(Keys.Control | Keys.I) &&
                PressDraftShortcut(Keys.Control | Keys.Shift | Keys.I) && lab.Input() == "wo" &&
                draft.Text == beforeTab && DraftEditor.SourceSelectionStart == copyCaret,
                "原生排版键或制表符影响了正在输入的拼音");
            Require(PressDraftShortcut(Keys.Shift | Keys.Tab) && PressDraftShortcut(Keys.Tab) &&
                lab.Input() == "wo" && draft.Text == beforeTab && DraftEditor.SourceSelectionStart == copyCaret,
                "候选期间 Tab 或 Shift+Tab 改写了正文或丢失了组字");
            SendNavigation(EscapeKey);
            draft.Selected.Clear();
            report("顶部按钮复制已选段落 · Ctrl+Shift+C 复制光标所在段并保留当前组字");

            VerifyDraftLineBreaks(true);
            VerifyDraftLineBreaks(false);
            TryDraftShortcut(Keys.Control | Keys.E);
            report("源码和渲染均可段内换行，Shift+Enter 不补反斜杠，引用光标、续行和退出通过");
            VerifyDraftTrailingBreaks();
            report("文末插段复用已有换行，连续空行按一个段距渲染，源码保留原换行");
            VerifyDraftCopyLineBreaks();
            report("渲染复制选区和段落保留换行与实际反斜杠，源码复制保留 Markdown 换行标记");
            bool wasEnabled = Enabled;
            // The packaged smoke window is transparent and disabled. Enable it for focus and mouse checks.
            try
            {
                Enabled = true;
                await VerifyChoiceToggle();
                report("设置下拉框连续点击可以展开、收起和再次展开，保留原选项");
                VerifyDraftIndentation(Require, key => PressDraftShortcut(key));
                report("正文 Tab 缩进、Shift+Tab 反缩进，选区多行操作支持一步撤销");
                VerifyClickBelowDocument(true);
                VerifyClickBelowDocument(false);
            }
            finally { Enabled = wasEnabled; }
            TryDraftShortcut(Keys.Control | Keys.E);
            report("末行附近单击定位段尾，远处单击另起一段，连点复用空段，拖选不加段");
            report("渲染和源码双击空段或选中隐藏段落标记时不画粗光标，取消选择后恢复输入光标");
            VerifyDraftOrderedList(Require);
            report("有序列表回车续号，Shift+Enter 保持同一列表项的缩进，空项回车退出");
            VerifyDraftTaskBreaks(Require);
            report("待办回车续写、空项退出、段内续写和二次换行、缩进及撤销通过");
            DraftEditor.DocumentText = "第一段\n\n第二段";
            DraftEditor.SetSourceSelection(0, 0);
            DraftEditor.Select(4, 0);
            Require(DraftEditor.SourceSelectionStart == 5, "渲染视图的光标停在段落分隔空行");
            TryDraftShortcut(Keys.Control | Keys.E);
            DraftEditor.SetSourceSelection(4, 0);
            Require(DraftEditor.SourceSelectionStart == 4, "源码视图无法正常编辑分隔空行");
            TryDraftShortcut(Keys.Control | Keys.E);
            Require(DraftEditor.SourceSelectionStart == 5, "返回渲染视图仍停在分隔空行");
            report("渲染光标跳过分隔空行，源码空行保留可编辑");
            VerifyRenderedParagraphSelection();
            report("渲染选区跳过两端分隔空行并保留段内换行，源码选区保留原始字符");
            VerifyPunctuationSelection();
            report("渲染和源码双向选取标点均不扩选相邻字符，复制范围一致");
            VerifyDraftSelectAll();
            report("Ctrl+A 逐级选择当前段和全文 · 长按只执行一级");
            VerifyDraftNativeShortcuts();
            report("两种视图均拦截临时对齐、行距、上下标和 Ctrl+I 制表符，Ctrl+E 保持视图切换");
            VerifyDraftDownAtDocumentEnd();
            report("末行按 ↓ 到文末，再按进入新逻辑段 · 段内换行拆段、自动折行及候选导航通过");
            VerifyDraftArrowNavigation();
            report("渲染正文按标点分句跳转，Ctrl 上下按逻辑段移动，源码及代码保留按词移动");
            VerifyDraftParagraphClicks(Require);
            report("段号双击跳转保留勾选和正文选区，右键单击及长按划过分开处理，双击右键不误清空");
            VerifyDraftNavigation(Require);
            draftChrome.VerifyRightOverview(Require);
            TrialDocumentEditor.VerifyWheelTravel(Require);
            report("单格、分组连滚与反向中断通过，右侧定位双向跟随首个可见段落");
            report("预览导航保持浏览位置，只有正文实际滚动或光标换段时跟随");
            report("右侧导航覆盖整篇 · 滚轮逐段预览 · 点击联动顶部段号 · 拆分文末改句并保留密集标记");
            report("目录默认收起 · 真实标题定位 · 正文查找与正反循环 · 宽窗口延伸至右侧");
            VerifyDraftZoom(Require);
            report("Ctrl+滚轮同步缩放正文、工具栏、标签页与底栏 · 连续滚轮合并重绘 · 80%–160% · 重开恢复缩放和目录比例");
            VerifyEditableBlankParagraph();
            report("渲染空段连续回车不增加空行，段首退格一次合并，可撤销，源码保留换行编辑");
            await VerifyMiddleParagraphDeletion();
            report("中段删除、撤销和改句高亮重排后，复制与菜单命中对应首行");
            VerifyDraftDashInput();
            report("Shift + - 在中文正文输入破折号，源码、代码和公式保留下划线");
            VerifyDraftEnglishInput();
            report("单按 Shift 切换中英文，组合键保持输入模式，英文保留大小写和半角标点");
            VerifyDraftCapsLockInput();
            report("Caps Lock 直接输入字母、数字和半角标点，解除后恢复原输入模式");
            if (toneMode)
            {
                VerifyDraftToneInput();
                report("7/8/9/0 显示为拼音调号，保留原键序、1–6 选词和形码 · 整句上屏不留声调数字");
                VerifyDraftInlineAuxiliary();
                report("Tab 双向轮询，改拼音或补声调、形码后一次回到末尾，形码提示和上屏键序对齐");
                VerifyInlineGlyphSelection();
                report("间接辅单字筛选、退格重选与拼音光标，先补声调或先补形码均可唯一锁字，全部锁定自动上屏");
                VerifyRearShapeChoices();
                report("后辅筛同页保留整词和单字形码，长句、翻页、撤销、点击和逐字选择通过");
                VerifyCombinedShapes();
                report("间接辅和后辅筛双向混用，保留整句、分词和单字，跳过锁字、同字异位、同字多码和退格重选通过");
                VerifyShapeEmojiFiltering();
                report("间接辅和后辅筛排除表情，保留正常拼音的表情候选，锁字和整句确认一致");
                VerifyPinnedWordLearning();
                VerifyHomophoneContext();
                report("长句锁字只学习对应整词，取消和私密输入不加频，按上下文区分已有同音词");
                VerifyCandidateWheel();
                report("候选翻页支持横排、竖排和精细滚轮，边界不影响正文，长句首次滚动展开");
                await VerifyEnglishSegments(Require);
                report("中英完整候选、英文分隔、空格分词与双空格确认、跨英文段连续补码、两次确认学习与删除、两种改句的英文保护和全拼隔音通过");
                bool priorEnabled = Enabled;
                try
                {
                    Enabled = true;
                    await VerifyExternalSyllableTab();
                    // The editor and the external owner share a test thread
                    // only on this temporary desktop. Restore its test window.
                    RestoreTestEditor(Handle);
                    editor.Focus();
                    Require(GetActiveWindow() == Handle && !compositionHidden, "外置输入验收后编辑器未重新激活");
                }
                finally { Enabled = priorEnabled; }
                report("外置输入 英文分隔、候选翻页、Tab 轮询，后辅筛整词和单字、间接辅自动与手动锁字、退格重选和整句确认通过");
            }
            VerifyDraftLongComposition();
            report("12 和 18 音节的连续双拼保留拼音和完整候选，空格及数字选词上屏一致");
            await VerifyLongDraftWritingViewport();
            report("渲染和源码中新空段下方自动留四成，手动可留七成，调整后续写不回弹");
            report("长文滚动条、滚轮和候选框通过文末验收 · 最大化后剩余不足一屏仍可到文末 · 两种视图均可点击留白续写");
            report("渲染与源码长文保持选区，滚轮可反向与中断，连续缩放后文末位置和正文不变");
            await VerifyLongDraftCoordinates();
            report("超过 65535 字符的长文可双向定位，滚动坐标查询不再复制全文");
            await VerifyPinnedParagraphTools();
            report("渲染和源码长段首行滚出后仍可复制，段尾跟随离开，上滚恢复首行位置");

            DraftEditor.DocumentText = "段内第一行\n段内第二行\n\n下一段普通正文";
            var rendered = MeasureDraftSpacing();
            TryDraftShortcut(Keys.Control | Keys.E);
            var source = MeasureDraftSpacing();
            Require(source.Line > 0 && source.Paragraph >= source.Line * 1.8 &&
                rendered.Line > 0 && rendered.Paragraph > rendered.Line && rendered.Paragraph < rendered.Line * 1.7,
                $"纯中文正文的两种排版未拉开：渲染 {rendered}，源码 {source}");
            TryDraftShortcut(Keys.Control | Keys.E);
            report($"纯中文正文实际行距/段距：渲染 {rendered.Line}/{rendered.Paragraph} px，源码 {source.Line}/{source.Paragraph} px");

            DraftEditor.DocumentText = string.Join("\n\n", Enumerable.Repeat("前一行\n同段下一行", 40));
            int anchor = draft.Paragraphs[23].Start;
            DraftEditor.SetSourceSelection(anchor, 0);
            editor.ScrollToCaret();
            int anchorY = DraftEditor.GetPositionFromSourceIndex(anchor).Y;
            TryDraftShortcut(Keys.Control | Keys.E);
            int sourceAnchorY = DraftEditor.GetPositionFromSourceIndex(anchor).Y;
            Require(DraftEditor.SourceSelectionStart == anchor && sourceAnchorY >= 0 &&
                sourceAnchorY < DraftEditor.ClientSize.Height && Math.Abs(sourceAnchorY - anchorY) <= 4,
                $"长文切换源码时离开了当前写作位置 · {anchorY} → {sourceAnchorY}");
            TryDraftShortcut(Keys.Control | Keys.E);
            report("长文切换视图保留当前写作位置");

            DraftEditor.DocumentText = "# 小文档\n短文第一行。\n最后一行正文。";
            TryDraftShortcut(Keys.Control | Keys.E);
            DraftEditor.SetSourceSelection(DraftEditor.TextLength, 0);
            DraftEditor.ScrollToCaret();
            TryDraftShortcut(Keys.Control | Keys.E);
            Require(DraftEditor.IsRendered && DraftEditor.SourceSelectionStart == DraftEditor.TextLength &&
                DraftEditor.GetViewport().Y == 0 && DraftEditor.GetPositionFromSourceIndex(0).Y >= 0,
                "短文切到渲染后，首行被移出无法滚动的视图");
            report("短文切换渲染时保持首行可见");

            DraftEditor.DocumentText = "重点句\n\n第二段";
            draftInlineSelection = (0, "重点");
            ToggleDraftInline("**", "**");
            Require(draft.Text == "**重点**句\n\n第二段", "选区加粗未写入 Markdown 标记");
            draftInlineSelection = (2, "重点");
            ToggleDraftInline("*", "*");
            Require(draft.Text == "***重点***句\n\n第二段", "已有粗体时未叠加斜体");
            draftInlineSelection = (3, "重点");
            ToggleDraftInline("==", "==");
            Require(draft.Text == "***==重点==***句\n\n第二段" &&
                DraftEditor.GetPositionFromSourceIndex(0).X == DraftEditor.GetPositionFromSourceIndex(5).X,
                "嵌套格式的标记在渲染视图仍然可见");
            draftInlineSelection = (0, "***==重点==***");
            ClearDraftInline();
            Require(draft.Text == "重点句\n\n第二段", "清除源码选区格式失败");
            DraftEditor.DocumentText = "[**重点**](https://example.invalid)句\n\n第二段";
            draftInlineSelection = (3, "重点");
            ClearDraftInline();
            Require(draft.Text == "重点句\n\n第二段", "清除行内链接格式失败");
            VerifyDraftLinks(Require);
            report("渲染链接单击打开，拖选、空白、源码与代码不触发");
            string preview = TrialParagraphChrome.BuildPreview(("开头\n\t下一行 " + new string('长', 90)).AsSpan());
            Require(preview.StartsWith("开头 下一行 ", StringComparison.Ordinal) && preview.Length <= 39 &&
                preview.EndsWith("…", StringComparison.Ordinal), "段落预览未压缩换行或超过内容上限");
            ShowDraftParagraphMenu(draft.Paragraphs[0].Id, DraftEditor.PointToScreen(new Point(16, 16)));
            Require(draftParagraphMenu is { Visible: true }, "段落工具面板没有打开");
            var paragraphControls = ((ToolStripControlHost)draftParagraphMenu.Items[0]).Control.Controls;
            paragraphControls.OfType<Button>().Single(item => item.Text == "H2").PerformClick();
            Require(draft.Text == "## 重点句\n\n第二段" && draft.Paragraphs.Count == 2, "段落菜单的标题样式未写入源码");
            DeleteDraftParagraph(draft.Paragraphs[0].Id);
            Require(draft.Text == "第二段" && draft.Paragraphs.Count == 1, "删除段落时影响了相邻内容");
            report("段落工具面板可点选样式，预览文本有上限，选区支持叠加和清除格式");
            VerifyDraftInlineTransforms(Require);
            VerifyInlineEditing(Require);
            report("标记编辑按光标位置展开与收起，退格和 Delete 逐个删除，可撤销且保留正文和相邻格式");
            await VerifyDraftInsertPaint(Require);
            report("含行内代码的短文插入长段落，越过原文自动滚动、撤销、重做和再次追加通过");
            await VerifyDraftRepeatDelete(Require);
            report("多行段落连续退格及 Delete 跨换行，逐次检查完整绘制、标题像素、光标、视口与撤销");
            await VerifyDraftFooterScroll(Require, condition => WaitUntil(condition));
            report("长文连续滚动、点击到文末和返回时，逐帧核对字数和改句开关的实际绘制位置与箭头显隐");
            VerifyDraftParagraphStyles(Require);
            VerifyParagraphActions(Require, () => clipboard);
            VerifyParagraphMovement(Require, () => clipboard);
            report("拖动段落支持首尾移动、取消、撤销和重做，保留多选、拼音和改句建议；单击下箭头与右键复制图标可用");
            await VerifyDraftStyleSweep(Require, condition => WaitUntil(condition));
            report("右键方框恢复正文，长按划过方框或复制图标可预览、取消和一次撤销，保留拼音与改句建议");
            report("段落复制与多选栏仅过滤整段单条待办，源码保留标记，快捷格式可切回正文");
            VerifyDraftQuotes(Require);
            VerifyDraftMessageDialogs(Require);
            DraftMath.Verify(Require);
            DraftTable.Verify(Require);
            VerifyDraftMathRendering(Require);
            VerifyDraftTableInsert(Require);
            VerifyDraftBlockRendering(Require);
            report("表格网格插入和编辑、公式原样显示、分隔线与保存确认框通过");
            VerifyDraftExtensionRoundTrip(Require);
            report("段落样式重复选择还原正文，引用缩进与竖线随正文滚动，表格和公式源码保存后保持完整");
            VerifyDraftCodeBlockRendering(Require);
            VerifyDraftInlineCodeAppearance(Require);
            report("短中文行内代码使用圆角底色，独立代码块随缩放和滚动重排，源码往返保留格式");
            report("选区跨格式可一次清除，整段格式保留列表、标题和待办标记");
            VerifyDraftEmojiAppearance();
            report("红中、星号表情和组合符号识别，连续表情切换选区时保留完整彩色字形");
            if (draftImages != null)
            {
                await VerifyDraftImages(Require, key => PressDraftShortcut(key), () => clipboard);
                report("图片粘贴、路径复制、撤销、跨笔记引用、延迟清理和模型上下文过滤通过");
            }

            const string taskNotes = "- [ ] 待复测\n+ [X] 已记录\n- [ ]\n\n普通段落";
            const string markedNotes = "- [x] 待复测\n+ [X] 已记录\n- [ ]\n\n普通段落";
            DraftEditor.DocumentText = taskNotes;
            DraftEditor.ClearUndo();
            await WaitUntil(() => draftTaskBoxes.Count(box => box.Visible) == 3);
            Require(!draftTaskBoxes[0].Checked && draftTaskBoxes[1].Checked && !draftTaskBoxes[2].Checked &&
                DraftEditor.GetPositionFromSourceIndex(0).X == DraftEditor.GetPositionFromSourceIndex(6).X,
                "渲染未隐藏 Markdown 标记或没有对应的待办方框");
            Require(draftTaskBoxes.Zip(draftTaskBoxes.Skip(1)).All(pair => pair.First.Top < pair.Second.Top),
                "相邻待办方框未与各自行对齐");
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            ToggleDraftTask(draftTaskBoxes[0]);
            Require(draft.Text == markedNotes && DraftEditor.SourceSelectionStart == markedNotes.Length,
                $"勾选未只修改待办状态或移动了光标 · 范围 {draftTaskBoxes[0].StateIndex} · 光标 {DraftEditor.SourceSelectionStart} · {draft.Text.Replace('\n', '|')}");
            CopyDraftParagraph(draft.Paragraphs[0].Id);
            Require(clipboard == "- [x] 待复测\r\n+ [X] 已记录\r\n- [ ]", "复制待办未保留 Markdown 状态");
            Require(TryDraftShortcut(Keys.Control | Keys.E) && draft.Text == markedNotes, "切换源码未保留勾选后的内容");
            await WaitUntil(() => draftTaskBoxes.All(box => !box.Visible));
            DraftEditor.Undo();
            Require(draft.Text == taskNotes, "撤销未恢复待办状态");
            TryDraftShortcut(Keys.Control | Keys.E);
            report("待办方框支持未完成、已完成和空项目，切换源码、复制和撤销保留 Markdown");
            await VerifyDraftTaskScrolling(Require, condition => WaitUntil(condition));
            report("待办和序号切换标签可见可点，拖动时随正文和左侧动效同步，返回后保留状态");

            SeedHomophoneFixture();
            Keys reviewShortcut = Keys.Control | Keys.Shift | Keys.R;
            ApplyDraftCloudShortcuts(reviewShortcut, Keys.F9);
            Require(string.IsNullOrEmpty(draftTabPathTip.GetToolTip(draftCloudSwitch)),
                "改键后底栏又显示了冗余的快捷键悬停提示");
            Require(!TryDraftShortcut(DefaultCloudReviewShortcut) && requests.Count == 0,
                "改键后默认快捷键仍然触发云端改句");
            Require(PressDraftShortcut(reviewShortcut), "编辑器未接收自定义改句快捷键");
            Require(requests.Count == 1 && requests[0].Request.Pinyin.SequenceEqual(new[] { "jia", "yi", "bing" }) &&
                requests[0].Request.CodeOffsets.SequenceEqual(new[] { 0, 1, 2 }), "自定义改句快捷键没有捕获真实上屏键序");
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "下一句无法继续输入");
            int caret = DraftEditor.SourceSelectionStart;
            requests[0].Result.SetResult("假乙丙。");
            await WaitUntil(() => draftReplies.Count == 1);
            Require(lab.Input() == "wo" && draft.Text == "甲乙丙。" && DraftEditor.SourceSelectionStart == caret,
                $"云端返回改动了正在输入的候选或光标 · 键序「{lab.Input()}」· 正文「{draft.Text}」· 光标 {DraftEditor.SourceSelectionStart}/{caret}");
            DispatchEditorCharacter('.');
            InsertCommit("继续输入。");
            await WaitUntil(() => draft.Text.StartsWith("假乙丙。", StringComparison.Ordinal));
            string tail = draft.Text[4..];
            Require(tail.Contains("继续输入。") && DraftEditor.SourceSelectionStart == draft.Text.Length,
                "自动改词覆盖后文或挪动了光标");
            report("真实小鹤上屏键序已进入请求 · 延迟返回期间继续组下一句 · 原地改词且保留光标");
            report("云端请求使用本地展开的全拼 · " + string.Join(" ", requests[0].Request.Pinyin));

            Require(!TryDraftShortcut(DefaultCloudUndoShortcut) && PressDraftShortcut(Keys.F9) &&
                draft.Text == "甲乙丙。" + tail, "自定义撤回快捷键未恢复原句并保留后文");
            ApplyDraftCloudShortcuts(DefaultCloudReviewShortcut, DefaultCloudUndoShortcut);
            Require(string.IsNullOrEmpty(draftTabPathTip.GetToolTip(draftCloudSwitch)), "恢复默认后底栏不应弹出提示");
            report("改句和撤回支持独立改键，底栏不会弹出操作说明，组合键可正常触发");
            DraftEditor.SetSourceSelection(2, 0);
            TryDraftShortcut(Keys.F8);
            TryDraftShortcut(Keys.F8);
            Require(requests.Count == 3 && requests[1].Request.After.Contains("继续输入。") &&
                requests[1].Cancel.IsCancellationRequested, "重试未采集后文或旧请求仍然有效");
            requests[1].Result.SetResult("假乙丙。");
            await Task.Delay(30);
            Require(draft.Text.StartsWith("甲乙丙。", StringComparison.Ordinal), "旧请求覆盖了新一轮重选");
            requests[2].Result.SetResult("假乙丙。");
            await WaitUntil(() => draft.Text.StartsWith("假乙丙。", StringComparison.Ordinal));
            report("单独撤回、带新后文重选、旧请求晚到丢弃通过");

            SeedHomophoneFixture();
            TryDraftShortcut(Keys.F8);
            var discarded = draft.Reviews.Single(item => item.Request != null);
            DraftEditor.ReplaceSourceRange(0, 1, "丁");
            requests[3].Result.SetResult("假乙丙。");
            await Task.Delay(30);
            Require(requests[3].Cancel.IsCancellationRequested && discarded.Stale && discarded.Request == null &&
                !draft.Reviews.Contains(discarded) && discarded.Proposal == null &&
                !draftReplies.Any(reply => reply.Review == discarded) && NextDraftProposal() == null,
                "手改后请求仍在运行或迟到回复重新生成了建议");
            Require(draft.Text == "丁乙丙。", "云端结果覆盖了用户手改");
            SeedHomophoneFixture();
            TryDraftShortcut(Keys.F8);
            requests[4].Result.SetResult("戊乙丙。");
            await WaitUntil(() => draft.Reviews.Any(item => item.Proposal == "戊乙丙"));
            Require(draft.Text == "甲乙丙。", "原码不支持的改字被自动应用");
            report("手改优先 · 不符合原码的返回只保留为建议");
            TrialDraftSession.VerifyAppliedProposalDiff(Require);

            SeedHomophoneFixture();
            const string surroundingBefore = "前甲乙和";
            const string surroundingAfter = "后丙丁戊。";
            DraftEditor.ReplaceSourceRange(0, 0, surroundingBefore);
            DraftEditor.ReplaceSourceRange(draft.Text.Length, 0, surroundingAfter);
            DraftEditor.SetSourceSelection(surroundingBefore.Length, "甲乙丙".Length);
            draftCloudPreferences = draftCloudPreferences with { ContextBefore = 2, ContextAfter = 3 };
            TryDraftShortcut(Keys.F8);
            Require(requests[5].Request.Kind == TrialReviewKind.ManualSelection &&
                requests[5].Request.Before == "乙和" && requests[5].Request.After == "。后丙", "短选区 F8 未遵循前后文长度预算");
            TryDraftShortcut(Keys.F8);
            QueueDraftInlineBar();
            await WaitUntil(() => draftReviewMarkers.Any(marker => marker.Visible && marker.Item?.Request != null));
            var waitingMarker = draftReviewMarkers.Single(marker => marker.Visible && marker.Item?.Request != null);
            Require(requests.Count == 6 && !requests[5].Cancel.IsCancellationRequested && !draftInlineBar.Visible &&
                waitingMarker.Text == DraftReviewMarker.WaitingText && !waitingMarker.Enabled && waitingMarker.Change == null &&
                waitingMarker.Width > DraftPopupPixels(40) && waitingMarker.Item.Start == surroundingBefore.Length &&
                DraftEditor.IsPendingReviewAt(waitingMarker.Item.Start) && !DraftEditor.IsPendingReviewAt(waitingMarker.Item.End),
                "选区改句气泡不可见、格式栏未收起或重复提交了同一选区");
            report("选区改句收起格式栏并显示进度气泡，重复快捷键不重发");
            requests[5].Result.SetResult("假丁戊乙丙");
            await WaitUntil(() => draft.Reviews.Any(item => item.Proposal == "假丁戊乙丙"));
            Require(draft.Text == surroundingBefore + "甲乙丙。" + surroundingAfter, "长度变化的建议被擅自应用");
            var proposal = draft.Reviews.Single(item => item.Proposal == "假丁戊乙丙");
            await WaitUntil(() => draftReviewMarkers.Any(marker => marker.Visible && marker.Item == proposal && marker.Text == "假丁戊"));
            var applyMarker = draftReviewMarkers.Single(marker => marker.Visible && marker.Item == proposal);
            Require(DraftEditor.IsPendingReviewAt(proposal.Start) && !DraftEditor.IsPendingReviewAt(proposal.Start + 1) &&
                applyMarker == waitingMarker && applyMarker.AccessibleName.Contains("假丁戊"),
                "没有在具体改动处显示替换内容，或标注了未变化的文字");
            bool wasWindowEnabled = Enabled;
            Enabled = true;
            try { applyMarker.PerformClick(); }
            finally { Enabled = wasWindowEnabled; }
            Require(draft.Text == surroundingBefore + "假丁戊乙丙。" + surroundingAfter, "确认后未完整应用不同长度的建议");
            await WaitUntil(() => !draftReviewMarkers.Any(marker => marker.Visible && marker.Item == proposal));
            Require(!DraftEditor.IsPendingReviewAt(proposal.Start) && proposal.Highlights.SequenceEqual(new[] { (0, 3) }),
                "应用后未标出实际变动，或已应用的入口没有收起");
            UndoDraftReview(proposal);
            Require(draft.Text == surroundingBefore + "甲乙丙。" + surroundingAfter && proposal.Highlights.Count == 0,
                "不同长度的云端改句无法撤回，或差异高亮未清除");
            report("F8 遵循前后文长度 · 句旁提示改句中，建议返回后一键应用，差异高亮并可撤回");

            SeedHomophoneFixture('，', ',');
            DraftEditor.ReplaceSourceRange(0, 0, "示例前文，");
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            InsertCommit("这句还没写完");
            TryDraftShortcut(Keys.F8);
            Require(requests.Count == 7 && requests[6].Request.Text == "甲乙丙，" &&
                requests[6].Request.CodeOffsets.SequenceEqual(new[] { 0, 1, 2 }), "F8 未选中光标左侧最近一个已断句的分句");
            requests[6].Result.SetResult("假乙丙，");
            await WaitUntil(() => draft.Text == "示例前文，假乙丙，这句还没写完");
            VerifyCloudTargets();
            await VerifyUnpunctuatedReview();
            report("F8 只在当前逻辑段找分句，连续无标点段落可独立改句和撤回，明确选区优先");
            await VerifyReviewWhileComposing();
            report("组字中 F8 只改前句，保留候选和续写位置 · 建议气泡避开候选框，F9 应用和撤回不打断输入");
            await VerifyReviewBeforeComposing();
            await VerifyCommitAndReview();
            report("上屏并改句以本次输入为目标并沿用上下文设置，支持左右 Alt、左右 Ctrl、菜单键、改绑和关闭，切窗组合键不误触，回复期间可续写");
            report("无选区 F8 在原句旁显示进度 · 先打字或先收到建议均保留气泡，确认时保留候选");
            SeedHomophoneFixture('，', ',');
            TryDraftShortcut(Keys.F8);
            var delayed = requests[^1];
            Require(delayed.Request.Text == "甲乙丙，", "云端请求丢失用来断句的标点");
            DraftEditor.ReplaceSourceRange(draft.Text.Length - 1, 1, "");
            InsertCommit("🤔");
            delayed.Result.SetResult("假乙丙，");
            await WaitUntil(() => draft.Text == "假乙丙🤔");
            Require(DraftEditor.SourceSelectionStart == draft.Text.Length,
                "标点修改后的云端改词挪动了表情后的光标");
            TryDraftShortcut(Keys.Shift | Keys.F8);
            Require(draft.Text == "甲乙丙🤔", "撤回改词时还原了已删逗号或丢失表情");

            SeedHomophoneFixture('，', ',');
            TryDraftShortcut(Keys.F8);
            requests[^1].Result.SetResult("假戊己乙丙。");
            await WaitUntil(() => draft.Reviews.Any(item => item.Proposal == "假戊己乙丙"));
            var editedBoundaryProposal = draft.Reviews.Single(item => item.Proposal == "假戊己乙丙");
            DraftEditor.ReplaceSourceRange(draft.Text.Length - 1, 1, "");
            InsertCommit("🤔");
            Require(CanApplyDraftProposal(editedBoundaryProposal), "修改句尾标点后无法确认正文建议");
            ShowDraftReviewMenu();
            Require(draftMenu.Items.OfType<ToolStripMenuItem>().All(item =>
                Math.Abs(item.Bounds.Left - (draftMenu.ClientSize.Width - item.Bounds.Right)) <= 1),
                "云端详情菜单项的左右边距不对称");
            var applySuggestion = draftMenu.Items.OfType<ToolStripMenuItem>().SingleOrDefault(item =>
                item.Text.StartsWith("应用 · 假戊己乙丙", StringComparison.Ordinal));
            Require(applySuggestion != null, "可应用的云端建议没有在详情中显示直接入口");
            applySuggestion.PerformClick();
            draftMenu.Close();
            Require(draft.Text == "假戊己乙丙🤔" && editedBoundaryProposal.Highlights.SequenceEqual(new[] { (0, 3) }),
                "直接应用正文建议时恢复了旧标点、覆盖了表情或丢失了差异");
            UndoDraftReview(editedBoundaryProposal);
            Require(draft.Text == "甲乙丙🤔", "撤回不同长度的建议时丢失表情");
            report("云端结果跟踪正文，等待中删除逗号、加入表情后仍可修改、应用和撤回");
            VerifyDraftProposalShortcut();
            report("F9 优先应用光标所在句的建议，其余按出现顺序确认，略过失效建议，长按只应用一条，改键即时生效");
            await VerifyDraftReviewMarkerViewport();
            report("建议逐处显示，随正文滚动，收起保留待确认内容");
            await VerifyDraftReviewActions(condition => WaitUntil(condition));
            report("同音部分先改，手改只清除相交气泡，重复字退格和删除分别定位，F9 与撤回保留手改，删句清理回复");

            SeedHomophoneFixture('，', ',');
            DraftEditor.ReplaceSourceRange(0, 0, "示例前文，");
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            TryDraftShortcut(Keys.F8);
            requests[^1].Result.SetResult("假乙丙，");
            await WaitUntil(() => draft.Text == "示例前文，假乙丙，");
            InsertCommit("这是后来补写的。");
            int writingCaret = DraftEditor.SourceSelectionStart;
            Point reviewPoint = DraftEditor.GetPositionFromSourceIndex("示例前文，".Length);
            reviewPoint.Offset(1, 2);
            Require(DraftEditor.RequestContextMenu(DraftEditor.PointToScreen(reviewPoint)),
                "正文右键没有打开重选菜单");
            var retry = draftBodyMenu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "重选此句");
            Require(retry.Available && DraftEditor.SourceSelectionStart == writingCaret, "右键没有定位已改句或挪动了写作光标");
            int requestCount = requests.Count;
            retry.PerformClick();
            draftBodyMenu.Close();
            Require(requests.Count == requestCount + 1 && requests[^1].Request.Text == "假乙丙" &&
                requests[^1].Request.After.StartsWith("，这", StringComparison.Ordinal) && DraftEditor.SourceSelectionStart == writingCaret,
                "重选此句没有使用指定句和更新的后文");
            requests[^1].Result.SetResult("假乙丙");
            report("右键重选已改句使用精确范围和新后文，继续写作的位置保留");
            await VerifyManualSecondPass();
            report("手动改句首轮正文一致时排除原答案，校验同音替换、分轮用量和撤回");
            await VerifyDraftSpellingRepair(condition => WaitUntil(condition));
            report("小鹤双拼漏键、多键、错键和换位 · 混输空候选补齐、纯字母 F8、中文交界、逆向试读、英文代码保护、F9 确认及撤回");
            await VerifyDraftTabs();
            report("标签页独立保留未保存内容、光标和撤销历史，云端回复回到原文档");
            if (createDraftWindow != null)
            {
                await VerifyDraftWindows();
                report("Ctrl+N 独立窗口和输入会话 · 跨窗口复用文件、拦截覆盖、草稿与标签各自独立");
                await VerifyDetachedDraftTabs();
                await VerifyTabInputAndReturn(Require);
                report("两页选字、混输、跨窗口拖出与拖回、原位确认、独立撤销和最后一页关窗通过");
                report("拖出标签页保留源码视图、选区、草稿、撤销、保存与异步改句，后台页、单页和取消拖动通过");
                VerifyClosedWindowFiles();
                report("标签拖动排序同步界面和键盘顺序，移动后台标签保留当前文档和光标");
                report("重开窗口恢复文件顺序、活动页与光标，排除已关标签和失效文件，读取磁盘新内容");
                report("窗口关闭前已记住标签顺序、选区和视图，关闭其他窗口不覆盖仍打开的标签");
            }
            VerifyAutomaticDraftSave();
            report("原文件和恢复草稿共用自动保存计时 · 停笔、最短间隔、连续输入、切页和外部冲突通过");
            await VerifyDraftFileDrop(Require);
            report("正文和工具栏接受 Markdown 与纯文本文件拖放 · 批量打开并复用已开标签页");
            if (toneMode)
            {
                await VerifyAutomaticReview();
                report("自动校对分批、手选保护、手动优先、过期结果、撤回、独立模型和失败不转发通过");
                await VerifyAutoSentenceReview(Require, condition => WaitUntil(condition));
                report("逐句改句与全文校对可双开，验证暂停、去重、代码隔离、手动优先和撤回保护");
                await VerifySelectionProofread(Require, condition => WaitUntil(condition));
                report("选区校对 · 整句、逐级全选、排除已改范围、确认与停止、过期回复和撤回保护");
                await VerifyDraftManualChoiceReview();
                report("手选、数字选词和形码只作为云端线索 · 同音改法直接应用");
                await VerifyReopenedDraftReview();
                report("打开 Markdown 后用无声调全拼发起 F8 · 同音自动替换 · 保留光标及撤回");
                VerifyDraftLearnedWord();
                report("原生词库手选学习后，识别单词及其在长句中的位置");
                VerifyDraftForgetCandidate();
                report("Ctrl+Delete 删除高亮自造词，Ctrl+Shift+Delete 恢复内置单字排序，两者都保留拼音和正文");
                VerifyDraftSentenceLearning();
                report("5 至 7 字和 13 字临时组句完整上屏，不写入整句用户记录或提前补全");
                VerifyDraftModelWordLearning();
                report("上屏模型独有候选后只学习匹配的纠正词，半句输入不出现整句补全");
                await VerifyReviewLearning(Require, condition => WaitUntil(condition));
                report("F8 临时优先、延迟入库、逐词手改、标记删除、退格、多句同词、再次选用、撤回、F9 及本机预测保护通过");
            }
            if (draftPreferencesPath != null && lab.HasInputScheme(RimeLab.FullPinyinSchema))
            {
                VerifyDraftApplicationSettings(Require);
                report($"主题、候选布局、输入方案保存和重读通过 · {RimeLab.InputSchemes.Count} 种方案的词组与云端原键序对齐");
                report("分段选词后退格先删新增键再撤回选字，未识别尾串仍可双向 Tab · 间接辅按剩余音节提示单字形码 · 全拼和搜狗双拼辅筛保留拼音与声调");
                await VerifyDraftLocalBackend(Require, condition => WaitUntil(condition));
                report("已选文字只作上下文 · 全拼和双拼只纠正剩余音节，整词回传不挤占单字候选");
                await VerifyDraftLocalLauncher(Require, condition => WaitUntil(condition));
                report("自动校对可复用本地候选、独立启动和释放服务，保留同音检查、手选保护和撤回");
                report("本地服务启动兼容旧设置，测试等待就绪并清理临时进程，开关只管理应用启动的服务");
                report("本地预测状态区分换首选、校对后保留、跳过、服务响应和请求失败，停用后恢复 Rime");
            }
            done(true);
        }
        catch (Exception error)
        {
            report(error.ToString());
            done(false);
        }
        finally
        {
            DraftAutoSaveEnabled = previousAutoSave;
            if (keyboardCaptured) SetKeyboardState(originalKeyboard);
        }

        void SeedHomophoneFixture(char expectedMark = '。', char inputMark = '.', DraftSelection choice = DraftSelection.None)
        {
            DraftEditor.DocumentText = "";
            foreach (char key in "jxyibk") Require(DispatchEditorCharacter(key), "小鹤输入失败");
            string native = string.Join(",", nativeCandidates);
            AcceptCorrection("甲乙丙", inputMark, choice: choice);
            Require(draft.Text == "甲乙丙" + expectedMark, $"测试文本未通过输入法上屏 · {draft.Text} · 原生 {native} · 待上屏 {lab.Input()} · {lab.Preedit()}");
        }

        async Task VerifyManualSecondPass()
        {
            var savedDecoder = draftDecoder;
            int count = draftCloudResponseCount, calls = 0;
            using var client = new System.Net.Http.HttpClient(new DraftCloudTestTransport((message, payload) =>
                ++calls == 1 ? """{"choices":[{"message":{"content":"{\"replacement\":\"甲乙丙。\"}"}}]}""" :
                    """{"choices":[{"message":{"content":"{\"replacement\":\"假乙丙。\"}"}}]}""", delayed: true));
            var decoder = new TrialCloudDecoder(new Uri("https://example.invalid/chat/completions"), "fixture", "", client);
            try
            {
                SeedHomophoneFixture();
                draftDecoder = async (request, cancel) =>
                    (await DecodeAndRecordDraftCloudAsync(decoder, "fixture", request, cancel)).Replacement;
                Require(TryDraftShortcut(Keys.F8), "F8 未启动首轮改句");
                await WaitUntil(() => draft.Text == "假乙丙。" && draftCloudResponseCount >= count + 2);
                Require(calls == 2 && draftCloudResponseCount == count + 2 && draftLastCloudModel == "二次重选 · fixture",
                    "单次改句二轮重选未正确统计响应");
                Require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == "甲乙丙。", "重选结果未能一步撤回");
                var sentence = new TrialCloudRequest("甲乙丙。", new[] { "jia", "yi", "bing" }, "", "")
                    { Kind = TrialReviewKind.AutoSentence };
                var local = new TrialCloudDecoder(new Uri("http://127.0.0.1/chat/completions"), "local", "", client);
                await DecodeAndRecordDraftCloudAsync(local, "local", sentence, CancellationToken.None);
                await DecodeAndRecordDraftCloudAsync(decoder, "fixture", sentence, CancellationToken.None);
                await WaitUntil(() => draftLastCloudModel == "自动改句 · fixture");
                Require(draftCloudResponseCount == count + 3, "本机改句计入了云端用量");
            }
            finally { draftDecoder = savedDecoder; }
        }

        async Task VerifyDraftTabs()
        {
            string path = Path.Combine(Path.GetTempPath(), $"RAMREMPad-标签验收-{Guid.NewGuid():N}.md");
            const string note = "# 第二标签\n\n文件正文";
            File.WriteAllText(path, note);
            try
            {
                SeedHomophoneFixture();
                DraftTab first = activeDraftTab;
                TryDraftShortcut(Keys.F8);
                var pending = requests[^1];
                OpenDraftPath(path);
                DraftTab second = activeDraftTab;
                Require(first != second && draftTabs.Count == 2 && draft.Text == note, "文档没有在同一窗口的新标签页打开");
                Require(Text == second.Name, "标题栏没有只显示当前文档名");
                Require(second.SelectButton.Bounds.Contains(second.CloseButton.Bounds) &&
                    second.CloseButton.Right == second.View.Width - second.SelectButton.Padding.Right &&
                    second.CloseButton.Top == second.SelectButton.Padding.Top &&
                    second.CloseButton.Bottom == second.View.Height - second.SelectButton.Padding.Bottom &&
                    second.View.GetChildAtPoint(new Point(second.CloseButton.Left + 2, second.CloseButton.Top + 2)) == second.CloseButton &&
                    string.IsNullOrEmpty(draftTabPathTip.GetToolTip(second.CloseButton)) &&
                    string.IsNullOrEmpty(draftTabPathTip.GetToolTip(second.SelectButton)) &&
                    second.CloseButton.AccessibleName == "关闭 " + second.Name, "标签关闭区域、悬停或辅助名称异常");
                Require(second.SelectButton.AccessibleDescription == path &&
                    draftTabPathDelay.Interval == 600 && draftTabPathTip.AutoPopDelay == 4000 &&
                    string.IsNullOrEmpty(draftTabPathTip.GetToolTip(second.CloseButton)), "标签路径提示的内容、时长或位置异常");
                var click = (Screen: new Point(-100, 20), Time: int.MaxValue);
                var moved = new Point(click.Screen.X + SystemInformation.DoubleClickSize.Width + 1, click.Screen.Y);
                Require(IsDraftTabDoubleClick(click, click.Screen, int.MinValue) &&
                    !IsDraftTabDoubleClick(click, moved, int.MinValue) &&
                    !IsDraftTabDoubleClick(click, click.Screen, int.MinValue + SystemInformation.DoubleClickTime),
                    "切换标签后的双击保护未遵循系统时间或位置范围");
                Require(first.View.Top == 0 && first.View.Bottom == draftTabsFlow.ClientSize.Height &&
                    first.View.Right == second.View.Left && first.SelectButton.Bounds == first.View.ClientRectangle &&
                    first.View.GetChildAtPoint(new Point(first.View.Width / 2, first.View.Height - 1)) == first.SelectButton,
                    "标签上下边缘或相邻标签之间存在无法选中的空隙");
                DraftEditor.SetSourceSelection(note.Length, 0);
                DraftEditor.ReplaceSourceRange(note.Length, 0, "未保存");
                Require(Text == second.Name + " *", "标题栏未显示当前文档的未保存标记");
                DraftEditor.SetSourceSelection(note.Length, 0);
                CheckpointDrafts();
                string recoveryFile = second.RecoveryFile;
                if (draftRecoveryDirectory != null)
                    Require(File.Exists(recoveryFile) && File.Exists(first.RecoveryFile) && File.ReadAllText(path) == note,
                        "草稿恢复没有覆盖所有未保存标签页，或写入了原文件");
                pending.Result.SetResult("假乙丙。");
                await WaitUntil(() => first.Replies.Count == 1);
                Require(draft.Text == note + "未保存" && first.Session.Text == "甲乙丙。", "云端异步结果串入当前标签页");

                OpenDraftPath(path);
                Require(activeDraftTab == second && draftTabs.Count == 2 && draft.Text == note + "未保存", "重复打开覆盖了草稿");
                TryDraftShortcut(Keys.Control | Keys.Shift | Keys.Tab);
                await WaitUntil(() => draft.Text == "假乙丙。");
                Require(activeDraftTab == first && DraftEditor.SourceSelectionStart == "假乙丙。".Length, "返回原标签页没有保留光标");
                TryDraftShortcut(Keys.Control | Keys.Tab);
                Require(activeDraftTab == second && draft.Text == note + "未保存" &&
                    DraftEditor.SourceSelectionStart == note.Length && DraftEditor.CanUndo, "切回标签页丢失草稿、光标或撤销历史");
                DraftEditor.Undo();
                Require(draft.Text == note && !second.Changed, "标签页的撤销没有恢复其自己的原文");
                DraftEditor.ReplaceSourceRange(note.Length, 0, "已存");
                Require(SaveDraftFile() && File.ReadAllText(path) == note + "已存" && !second.Changed,
                    "保存没有写入当前标签页的文件或清除未保存标记");
                if (draftRecoveryDirectory != null)
                    Require(!File.Exists(recoveryFile) && File.Exists(first.RecoveryFile),
                        "保存后未清理本页的草稿恢复记录，或误删了其他标签页的记录");
                TryDraftShortcut(Keys.Control | Keys.W);
                Require(activeDraftTab == first && draftTabs.Count == 1 && draft.Text == "假乙丙。", "关闭标签页影响了其他文档");
                TryDraftShortcut(Keys.Control | Keys.T);
                Require(draftTabs.Count == 2 && activeDraftTab.EmptyUntitled && draft.Text.Length == 0, "新建标签页覆盖了当前文档");
                Require(Text == activeDraftTab.Name, "新建文档后标题栏未显示未命名文档的名称");
                CloseDraftTab(activeDraftTab);
            }
            finally { File.Delete(path); }
        }

        async Task VerifyDraftWindows()
        {
            string path = Path.Combine(Path.GetDirectoryName(draftRecoveryDirectory), $"跨窗验收-{Guid.NewGuid():N}.txt");
            File.WriteAllText(path, "文件原文");
            var first = activeDraftTab;
            CheckpointDrafts();
            Require(File.Exists(first.RecoveryFile), "新建窗口前首窗草稿未保存");
            TypingWindow second = null;
            try
            {
                Require(TryDraftShortcut(Keys.Control | Keys.N) && draftWindows.Count == 2, "Ctrl+N 未新建窗口");
                second = OtherDraftWindows.Single();
                await WaitUntil(() => second.draftWindowInput != null);
                Require(second.draftTabs.Count == 1 && second.activeDraftTab.EmptyUntitled &&
                    activeDraftTab == first && File.Exists(first.RecoveryFile), "第二窗错误恢复了首窗的草稿");
                second.OpenDraftPath(path);
                var other = second.activeDraftTab;
                second.DraftEditor.ReplaceSourceRange(0, 0, "新");
                second.CheckpointDrafts();
                Require(!second.DraftPathInUse(path, other) && DraftPathInUse(path, first) &&
                    other.RecoveryFile != first.RecoveryFile && File.Exists(other.RecoveryFile), "跨窗文件占用或草稿归属错误");
                second.TryDraftShortcut(Keys.Control | Keys.T);
                Require(second.draftTabs.Count == 2 && second.activeDraftTab.EmptyUntitled && draftTabs.Count == 1,
                    "Ctrl+T 在错误的窗口新建了标签页");
                OpenDraftPath(path);
                Require(second.activeDraftTab == other && activeDraftTab == first && draftTabs.Count == 1 &&
                    second.draft.Text == "新文件原文" && second.SaveDraftFile() && File.ReadAllText(path) == "新文件原文" &&
                    File.Exists(first.RecoveryFile), "跨窗重复打开产生了副本或保存清除了另一窗口的草稿");
                foreach (char key in "ni9") lab.Press(key);
                foreach (char key in "hc9") second.lab.Press(key);
                Require(lab.Input() == "ni9" && second.lab.Input() == "hc9", "多个窗口的拼音串入同一会话");
                second.Close();
                Require(draftWindows.Count == 1 && lab.Input() == "ni9" && lab.Press(' ') && lab.TakeCommit() == "你",
                    "关闭其他窗口后无法继续输入");
            }
            finally
            {
                if (second != null && !second.IsDisposed) second.Close();
                lab.Clear();
                File.Delete(path);
            }
        }

        async Task VerifyDetachedDraftTabs()
        {
            static IntPtr PointAt(int x, int y) => (IntPtr)((y << 16) | (x & 0xffff));

            static DraftTabDrag StartDrag(DraftTab tab, int x, int y)
            {
                var button = tab.SelectButton;
                SendDraftSmokeMessage(button.Handle, 0x0201, (IntPtr)1, PointAt(button.Width / 2, button.Height / 2));
                SendDraftSmokeMessage(button.Handle, 0x0200, (IntPtr)1, PointAt(x, y));
                var drag = tab.Owner.draftTabDrag;
                Require(drag != null && drag.Capture && drag.Target < 0, "向标签栏外拖动未保持捕获");
                return drag;
            }

            static void Drop(DraftTabDrag drag)
            {
                Point p = drag.PointToClient(drag.DropLocation);
                SendDraftSmokeMessage(drag.Handle, 0x0202, IntPtr.Zero, PointAt(p.X, p.Y));
            }

            string path = Path.Combine(Path.GetDirectoryName(draftRecoveryDirectory), $"标签移出-{Guid.NewGuid():N}.md");
            const string note = "# 标题\n\n段落";
            File.WriteAllText(path, note);
            try
            {
                var source = createDraftWindow(this, null);
                source.Enabled = true;
                source.DraftAutoSaveEnabled = false;
                source.draftDecoder = draftDecoder;
                var pendingTab = source.activeDraftTab;
                foreach (char key in "jxyibk") Require(source.DispatchEditorCharacter(key), "移出验收输入失败");
                source.AcceptCorrection("甲乙丙", '.');
                source.RequestDraftReview();
                var pending = requests[^1];

                source.OpenDraftPath(path);
                var file = source.activeDraftTab;
                var document = file.Document;
                if (document.IsRendered) source.ToggleDraftView();
                document.ReplaceSourceRange(2, 0, "新");
                document.SetSourceSelection(2, 1);
                source.CheckpointDrafts();
                string recovery = file.RecoveryFile;
                IntPtr handle = document.Handle;
                int grab = file.SelectButton.Width / 2, below = source.draftTabsStrip.Height * 3;
                StartDrag(file, grab, below);
                Message escape = default;
                Require(source.ProcessCmdKey(ref escape, Keys.Escape) && source.draftTabDrag == null &&
                    file.Owner == source && draftWindows.Count == 2, "Esc 取消拖出时仍新建了窗口");
                var returning = StartDrag(file, grab, below);
                SendDraftSmokeMessage(returning.Handle, 0x0200, (IntPtr)1,
                    PointAt(file.View.Left + grab, file.SelectButton.Height / 2));
                Require(returning.Target == 1 && returning.Capture, "拖回标签栏后没有恢复排序");
                Drop(returning);
                Require(file.Owner == source && draftWindows.Count == 2, "拖回标签栏松手仍移出了文档");
                StartDrag(file, grab, below).Capture = false;
                Require(source.draftTabDrag == null && file.Owner == source, "失去鼠标捕获时未取消拖出");
                foreach (char key in "vewhlo;qc2") Require(source.DispatchEditorCharacter(key), "移出前选字失败");
                var preedit = source.CandidatePreedit();
                var page = source.CandidateEntries();
                Drop(StartDrag(file, grab, below));
                var target = file.Owner;
                target.DraftAutoSaveEnabled = false;
                target.Enabled = true;
                Require(target != source && target.draftTabs.Count == 1 && target.activeDraftTab == file &&
                    source.draftTabs.Count == 1 && source.activeDraftTab == pendingTab && file.View.FindForm() == target &&
                    document.FindForm() == target && document.Handle == handle && !document.IsRendered && document.CanUndo &&
                    document.SourceSelectionStart == 2 && document.SourceSelectionLength == 1 &&
                    file.RecoveryFile == recovery && File.Exists(recovery) && File.ReadAllText(path) == note,
                    "移出活动页后窗口归属、源码视图、选区、撤销或恢复草稿丢失");
                Require(!source.HasComposition && target.selectedPreeditPrefix == "这" &&
                    target.CandidatePreedit() == preedit && page.SequenceEqual(target.CandidateEntries()),
                    "移出活动页时待选拼音、选字或候选顺序改变");

                source.NewDraftFile();
                var current = source.activeDraftTab;
                current.Document.DocumentText = "另一段文字";
                current.Document.SetSourceSelection(1, 2);
                foreach (char key in "ni") Require(source.DispatchEditorCharacter(key), "移出后台页前输入失败");
                Drop(StartDrag(pendingTab, source.draftTabsStrip.Width + 100, pendingTab.SelectButton.Height / 2));
                Require(source.activeDraftTab == current && current.Document.SourceSelectionLength == 2 &&
                    pendingTab.Owner != source && pendingTab.Owner.activeDraftTab == pendingTab,
                    "移出后台页干扰原窗口文档或选区");
                Require(source.lab.Input() == "ni" && !pendingTab.Owner.HasComposition,
                    "移出后台页带走了当前页的待选拼音");
                source.CancelComposition();
                source.Close();
                pending.Result.SetResult("假乙丙。");
                await WaitUntil(() => pendingTab.Session.Text == "假乙丙。");
                Require(target.SendNavigation(BackSpace) && string.IsNullOrEmpty(target.selectedPreeditPrefix) &&
                    target.HasComposition, "关闭原窗口后无法回退选字");
                target.CancelComposition();
                document.Undo();
                Require(target.draft.Text == note && !file.Changed && document.CanRedo, "关闭原窗口后撤销失效");
                document.Redo();
                Require(target.draft.Text == note.Insert(2, "新") && file.Changed && target.SaveDraftFile() &&
                    File.ReadAllText(path) == target.draft.Text && !File.Exists(recovery),
                    "移出后重做、保存或清理草稿失败");
                target.WindowState = FormWindowState.Maximized;
                if (!document.IsRendered) target.ToggleDraftView();
                document.DocumentText = string.Join("\n\n", Enumerable.Range(1, 80)
                    .Select(i => i + " " + string.Concat(Enumerable.Repeat("长段落自动换行。", 24))));
                await Task.Yield();
                document.RestoreViewport(new Point(0, document.WritingScrollMaximum / 2));
                int top = document.GetCharIndexFromPosition(Point.Empty);
                int before = document.GetPositionFromSourceIndex(top).Y;
                Drop(StartDrag(file, grab, below));
                await Task.Yield();
                Require(top > 0 && Math.Abs(document.GetPositionFromSourceIndex(top).Y - before) <= document.WritingLineHeight,
                    "从最大化窗口拖出后没有保留阅读位置");
                Require(draftWindows.Count == 3 && target.activeDraftTab == file && target.draftTabs.Count == 1,
                    "拖动唯一标签时多出空窗口");
            }
            finally
            {
                foreach (var window in OtherDraftWindows.ToArray()) window.Close();
                File.Delete(path);
            }
        }

        void VerifyClosedWindowFiles()
        {
            string folder = Path.GetDirectoryName(draftRecoveryDirectory);
            string[] paths = Enumerable.Range(0, 4).Select(i => Path.Combine(folder, $"重开-{i}-{Guid.NewGuid():N}.md")).ToArray();
            TypingWindow window = null;
            try
            {
                NewDraftWindow();
                window = OtherDraftWindows.Single();
                foreach (string path in paths)
                {
                    File.WriteAllText(path, "原文内容");
                    window.OpenDraftPath(path);
                }
                window.CloseDraftTab(window.draftTabs[1]);
                window.ActivateDraftTab(window.draftTabs[0]);
                window.DraftEditor.SetSourceSelection(2, 0);
                var moved = window.draftTabs[1];
                var button = moved.SelectButton;
                bool enabled = window.Enabled;
                try
                {
                    window.Enabled = true;
                    IntPtr PointAt(int x) => (IntPtr)((button.Height / 2 << 16) | (x & 0xffff));
                    SendDraftSmokeMessage(button.Handle, 0x0201, (IntPtr)1, PointAt(button.Width / 2));
                    SendDraftSmokeMessage(button.Handle, 0x0200, (IntPtr)1, PointAt(1 - moved.View.Left));
                    Require(window.draftTabDrag != null, "拖动标签未开始");
                    Require(window.draftTabDrag.Cursor == button.Cursor, "拖动时应沿用标签的光标");
                    SendDraftSmokeMessage(window.draftTabDrag.Handle, 0x0202, IntPtr.Zero, PointAt(1));
                    Require(window.draftTabDrag == null && window.draftTabs[0] == moved &&
                        window.draftTabsFlow.Controls[0] == moved.View && moved.View.TabIndex == 0 &&
                        window.activeDraftTab == window.draftTabs[1] && window.DraftEditor.SourceSelectionStart == 2,
                        "拖动后台标签后界面顺序或正文位置异常");
                }
                finally { window.Enabled = enabled; }
                window.DraftEditor.SetSourceSelection(2, 1);
                window.ToggleDraftView();
                var live = openTabs.Read()?.Windows.SingleOrDefault(group => group.Files.Any(file => file.Path == paths[0]));
                Require(live != null && live.Files.Select(file => file.Path).SequenceEqual(new[] { paths[2], paths[0], paths[3] }) &&
                    live.ActiveIndex == 1 && live.Files[1] is { Caret: 2, Selection: 1, SourceView: true },
                    "正常关窗前没有按当前顺序记录打开的标签、选区和视图");
                window.Close();
                Require(File.Exists(closedWindowPath), "关闭窗口后未记住已打开文件");
                Require(openTabs.Read()?.Windows.All(group => group.Files.All(file => !paths.Contains(file.Path))) == true,
                    "关闭的窗口残留在运行中的标签记录里");
                File.WriteAllText(paths[2], "外部修改");
                File.Delete(paths[3]);
                NewDraftWindow();
                window = OtherDraftWindows.Single();
                Require(window.activeDraftTab.EmptyUntitled, "新建窗口误开了上次的文件");
                window.ReopenClosedWindowFiles();
                Require(window.draftTabs.Select(tab => tab.Path).SequenceEqual(new[] { paths[2], paths[0] }) &&
                    window.activeDraftTab == window.draftTabs[1] && window.DraftEditor.SourceSelectionStart == 2 &&
                    window.draftTabs[0].Document.DocumentText == "外部修改", "窗口恢复时丢失文件顺序、位置或磁盘改动");
                window.Close();
                NewDraftWindow();
                window = OtherDraftWindows.Single();
                bool failed = false;
                int restored = 0;
                window.RestoreOpenWindows(new OpenWindows(new[] { live }, 0), new(), ref restored, ref failed);
                Require(!failed && window.draftTabs.Select(tab => tab.Path).SequenceEqual(new[] { paths[2], paths[0] }) &&
                    window.activeDraftTab == window.draftTabs[1] && !window.DraftEditor.IsRendered &&
                    window.DraftEditor.SourceSelectionStart == 2 && window.DraftEditor.SourceSelectionLength == 1 &&
                    window.draftTabs[0].Document.DocumentText == "外部修改", "异常退出后没有恢复运行中的标签和位置");
                window.CloseDraftTab(window.draftTabs[0]);
                window.CloseDraftTab(window.draftTabs[0]);
                Require(window.IsDisposed && !draftWindows.Contains(window), "关闭最后一页后窗口仍存在");
                Require(!File.Exists(closedWindowPath), "关闭所有文件后仍有残留的恢复记录");
            }
            finally
            {
                if (window != null && !window.IsDisposed) window.Close();
                foreach (string path in paths) File.Delete(path);
            }
        }

        void VerifyAutomaticDraftSave()
        {
            DraftSaveSchedule schedule = default;
            schedule.Edited(100);
            schedule.Edited(1500);
            Require(schedule.Remaining(3499, false) == 1 && schedule.Remaining(3500, false) == 0,
                "停笔时间没有从最后一次编辑算起");
            schedule.ClearPending();
            schedule.Written(3500);
            schedule.Edited(3700);
            Require(schedule.Remaining(5700, false) == 2800 && schedule.Remaining(8500, false) == 0,
                "连续短暂停笔绕过了两次定时写入的最短间隔");
            schedule.ClearPending();
            schedule.Written(8500);
            for (long t = 8800; t < 23800; t += 500) schedule.Edited(t);
            Require(schedule.Remaining(23799, false) == 1 && schedule.Remaining(23800, true) == 0,
                "连续输入或滚动让保存超过了最长等待时间");
            schedule.Retry(23800);
            Require(schedule.Edited(24000) && schedule.Remaining(24000, false) == 2000,
                "上次写入失败后，新修改仍需等待整个重试周期");

            string path = Path.Combine(Path.GetTempPath(), $"RAMREMPad-自动保存验收-{Guid.NewGuid():N}.md");
            const string original = "原文件";
            File.WriteAllText(path, original);
            DraftTab previous = activeDraftTab;
            try
            {
                OpenDraftPath(path);
                DraftTab tab = activeDraftTab;
                DraftEditor.DocumentText = "有路径的未保存改动";
                Require(draftSaveSchedule.Pending && draftSaveTimer.Enabled, "修改后没有安排保存");
                ActivateDraftTab(previous);
                Require(tab.Changed && File.ReadAllText(path) == original && File.Exists(tab.RecoveryFile) &&
                    !draftSaveSchedule.Pending && !draftSaveTimer.Enabled, "关闭自动保存后切页没有仅更新恢复稿");
                string recoveryFile = tab.RecoveryFile;
                Require(openTabs.Read()?.Windows.SelectMany(window => window.Files)
                    .Single(file => file.Path == path).RecoveryId == Path.GetFileName(recoveryFile),
                    "有路径的未保存文件没有关联到同一个标签的恢复稿");

                ActivateDraftTab(tab);
                DraftAutoSaveEnabled = true;
                SaveDraftsOnLeave();
                Require(!tab.Changed && File.ReadAllText(path) == "有路径的未保存改动" && !File.Exists(recoveryFile),
                    "自动保存没有更新原文件、已保存状态或恢复记录");
                Require(ConfirmCloseDraftDocument(), "写回成功后仍要求保存");

                var time = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                File.SetLastWriteTimeUtc(path, time);
                DateTime cleanTime = File.GetLastWriteTimeUtc(path);
                FlushScheduledDrafts();
                Require(File.GetLastWriteTimeUtc(path) == cleanTime && previous.Path == null && previous.Changed,
                    "自动保存重复写入了已保存文件，或将未命名稿标为已保存");

                DraftEditor.DocumentText = "仍在编辑的草稿";
                File.WriteAllText(path, "其他程序改动");
                SaveDraftsOnLeave();
                Require(tab.Changed && tab.AutoSaveIssue != null && File.ReadAllText(path) == "其他程序改动" &&
                    (draftRecoveryDirectory == null || File.Exists(tab.RecoveryFile)),
                    "自动保存覆盖外部改动，或没有保留待处理的草稿");
            }
            finally
            {
                DraftAutoSaveEnabled = false;
                if (DraftTabForPath(path) is { } tab)
                {
                    ActivateDraftTab(tab);
                    DraftEditor.DocumentText = tab.SavedText;
                    CloseDraftTab(tab);
                }
                ActivateDraftTab(previous);
                File.Delete(path);
            }
        }

        async Task VerifyAutomaticReview()
        {
            VerifyAutoReviewProtocol();
            var saved = draftCloudPreferences;
            var decoder = draftDecoder;
            try
            {
                Require(!DraftAutoOptions.Enabled, "自动校对应默认关闭");
                draftCloudPreferences = saved with { AutoReview = new AutoReviewOptions(true, 4, 12, 3, 2, 3) };
                int count = requests.Count;
                void FlushIdle() => PumpAutoReview(draft.AutoQueue.LastInput + 3100);
                DraftEditor.DocumentText = "不要校对旧稿。";
                DraftEditor.SetSourceSelection(draft.Text.Length, 0);
                FlushIdle();
                Require(requests.Count == count, "打开旧稿触发了自动校对");
                InsertCommit("甲乙丙。", "jxyibk", preedit: "jia yi bing");
                PumpAutoReview(draft.AutoQueue.LastInput + 1000);
                Require(requests.Count == count, "还没有后文就提前发出了短批次");
                InsertCommit("第四行。", "disihh", preedit: "di si hang");
                PumpAutoReview(draft.AutoQueue.LastInput);
                Require(requests.Count == count + 1 && requests[^1].Request is
                    { Automatic: true, Text: "甲乙丙。", Before: "稿。", After: "第四行" } batch &&
                    batch.Pinyin.SequenceEqual(new[] { "jia", "yi", "bing" }), "分批原文、拼音或前后文有误");
                foreach (char key in "wo") DispatchEditorCharacter(key);
                requests[^1].Result.SetResult("假乙丙。");
                await WaitUntil(() => draftReplies.Count > 0);
                Require(lab.Input() == "wo" && draft.Text.Contains("甲乙丙"), "后台改动打断了正在输入的候选");
                CancelComposition();
                ApplyDraftReplies();
                Require(draft.Text == "不要校对旧稿。假乙丙。第四行。" && DraftEditor.SourceSelectionStart == draft.Text.Length,
                    "自动校对没有正确保留光标和后文");
                TryDraftShortcut(DefaultCloudUndoShortcut);
                Require(draft.Text == "不要校对旧稿。甲乙丙。第四行。", "自动改词不能独立撤回");
                FlushIdle();
                Require(requests.Count == count + 2 && requests[^1].Request.Text == "第四行。", "尾句未送出或已撤回的词又被送出");
                requests[^1].Result.SetResult("完全错。");
                await WaitUntil(() => !draft.Reviews.Any(r => r.Request != null) && draftReplies.Count == 0);
                Require(draft.Text.EndsWith("第四行。"), "非同音替换自动写入了正文");

                SeedHomophoneFixture(choice: DraftSelection.Pointer);
                FlushIdle();
                Require(requests.Count == count + 2, "全手选的正文仍发起了自动改句");
                SeedHomophoneFixture();
                FlushIdle();
                var old = requests[^1];
                Require(requests.Count == count + 3 && old.Request.Automatic, "停顿后未发出短句");
                TryDraftShortcut(Keys.F8);
                Require(requests.Count == count + 4 && old.Cancel.IsCancellationRequested && !requests[^1].Request.Automatic,
                    "手动重选没有抢占自动请求");
                old.Result.SetResult("假乙丙。");
                requests[^1].Result.SetResult(null);
                await Task.Delay(30);
                FlushIdle();
                Require(draft.Text == "甲乙丙。" && requests.Count == count + 4, "被抢占的批次重复改句");
                SeedHomophoneFixture();
                FlushIdle();
                var stale = requests[^1];
                DraftEditor.SetSourceSelection(0, 1);
                InsertCommit("新");
                stale.Result.SetResult("假乙丙。");
                await Task.Delay(30);
                Require(stale.Cancel.IsCancellationRequested && draft.Text == "新乙丙。", "自动回包覆盖了手动编辑");

                SeedHomophoneFixture();
                FlushIdle();
                var stopped = requests[^1];
                ApplyDraftCloudSettings(null);
                stopped.Result.SetResult("假乙丙。");
                await Task.Delay(30);
                Require(stopped.Cancel.IsCancellationRequested && draft.AutoQueue.Empty && draft.Text == "甲乙丙。",
                    "停用后仍写入自动校对结果");
                draftDecoder = decoder;
                var alt = new AutoModelOptions(false, "review-fast", null, "https://auto.invalid/v1/chat/completions");
                draftCloudPreferences = draftCloudPreferences with { AutoReview = DraftAutoOptions with { Model = alt } };
                int manualCount = requests.Count;
                int automaticCount = 0;
                independentAutoDecoder = (request, token) =>
                {
                    automaticCount++;
                    return Task.FromException<string>(new InvalidOperationException("独立模型模拟失败"));
                };
                SeedHomophoneFixture();
                FlushIdle();
                Require(automaticCount == 1 && requests.Count == manualCount && draft.AutoQueue.Empty &&
                    draft.Text == "甲乙丙。", "自动校对失败后转发给了手动模型");
                TryDraftShortcut(Keys.F8);
                Require(requests.Count == manualCount + 1 && !requests[^1].Request.Automatic && automaticCount == 1,
                    "手动请求发给了自动模型");
                requests[^1].Result.SetResult("假乙丙。");
                await WaitUntil(() => draft.Text == "假乙丙。");
            }
            finally
            {
                draftCloudPreferences = saved;
                draftDecoder = decoder;
                independentAutoDecoder = null;
                draft.AutoQueue.Clear();
                DraftEditor.DocumentText = "";
                UpdateDraftReviewSwitchDescription();
                SizeDraftFooterContent();
                UpdateDraftCloudFooter();
            }
        }

        async Task VerifyDraftManualChoiceReview()
        {
            SeedHomophoneFixture(choice: DraftSelection.Pointer);
            Require(draft.CodesFor(0, draft.Text.Length).All(code => code.Locked), "手选回归没有保留本地选择记录");
            int count = requests.Count;
            TryDraftShortcut(Keys.F8);
            Require(requests.Count == count + 1 && TrialCloudTarget.Mask(requests[^1].Request, out _) == "□□□。" &&
                requests[^1].Request.SelectionHints.SequenceEqual(new[] { new TrialCloudSelectionHint(0, 3, "pointer") }),
                "手选上屏的整句无法重选，或错字还留在云端模板里");
            requests[^1].Result.SetResult("假乙丙。");
            await WaitUntil(() => draft.Text == "假乙丙。");
            Require(draft.Reviews.Any(item => !item.Stale && item.BeforeEdit == "甲乙丙" && item.Proposal == null),
                "手选字的同音改法仍需确认");

            DraftEditor.DocumentText = "";
            foreach (char key in "xkma9;qa1") Require(DispatchEditorCharacter(key), "数字选词或形码未被处理");
            Require(draft.Text == "形码", "数字选词未正常上屏 · " + draft.Text);
            InsertCommit("。");
            TryDraftShortcut(Keys.F8);
            var request = requests[^1].Request;
            Require(requests.Count == count + 2 && request.Pinyin.SequenceEqual(new[] { "xing", "ma3" }) &&
                request.SelectionHints.SequenceEqual(new[]
                {
                    new TrialCloudSelectionHint(0, 2, "number"), new TrialCloudSelectionHint(0, 2, "shape")
                }), "实际小鹤数字选词或形码没有对应到整个候选词");
            requests[^1].Result.SetResult("形玛。");
            await WaitUntil(() => draft.Text == "形玛。");
            Require(draft.Reviews.Any(item => !item.Stale && item.BeforeEdit == "形码" && item.Proposal == null),
                "数字选词和形码仍阻止同音纠错直接应用");
        }

        async Task VerifyReopenedDraftReview()
        {
            const string before = "表格示例；\n\n";
            const string target = "表中公示示例记录在 A 列末尾🙂，";
            const string replacement = "表中公式示例记录在 A 列末尾🙂，";
            const string after = "\n\n示例下一行";
            string note = before + target + after;
            string path = Path.Combine(Path.GetTempPath(), $"RAMREMPad-旧稿验收-{Guid.NewGuid():N}.md");
            File.WriteAllText(path, note);
            var previousPreferences = draftCloudPreferences;
            try
            {
                draftCloudPreferences = draftCloudPreferences with { ContextBefore = 600, ContextAfter = 600 };
                DraftTab previous = activeDraftTab;
                OpenDraftPath(path);
                Require(activeDraftTab != previous && draft.Text == note && draft.CodesFor(0, note.Length).Length == 0,
                    "旧稿验收未打开没有输入记录的 Markdown");
                DraftEditor.SetSourceSelection(note.Length, 0);
                int count = requests.Count;
                TryDraftShortcut(Keys.F8);
                Require(requests.Count == count + 1 && requests[^1].Request.Text == "示例下一行" &&
                    requests[^1].Request.Before == before + target + "\n\n" && requests[^1].Request.After == "",
                    "打开旧稿后 F8 将上一段的标点当作本段的断句位置");
                requests[^1].Result.SetResult("示例下一行");
                await WaitUntil(() => draft.Reviews.Count == 0);

                DraftEditor.SetSourceSelection(before.Length + target.Length, 0);
                TryDraftShortcut(Keys.F8);
                Require(requests.Count == count + 2, "移回上一段后 F8 没有发出请求");
                var pending = requests[^1];
                var request = pending.Request;
                Require(request.Text == target && request.Before == before && request.After == after &&
                    request.SelectionHints.Length == 0 &&
                    request.Pinyin[2].Split('/').Contains("gong") && request.Pinyin[3].Split('/').Contains("shi") &&
                    request.Pinyin.All(pinyin => !pinyin.Any(char.IsDigit)) &&
                    TrialCloudTarget.Mask(request, out _) == "□□□□□□□□□ A □□□🙂，",
                    "旧稿 F8 未发送无声调全拼、正确上下文或遮盖模板");

                DraftEditor.SetSourceSelection(note.Length, 0);
                pending.Result.SetResult(replacement);
                await WaitUntil(() => draft.Text == before + replacement + after);
                var applied = draft.Reviews.Single(item => item.BeforeEdit == target[..^1]);
                Require(applied.Proposal == null && DraftEditor.SourceSelectionStart == note.Length && File.ReadAllText(path) == note,
                    "旧稿同音改法未直接应用、挪动了光标或提前写了磁盘文件");
                UndoDraftReview(applied);
                Require(draft.Text == note, "无法撤回旧稿的自动改词");
                CloseDraftTab(activeDraftTab);
            }
            finally
            {
                draftCloudPreferences = previousPreferences;
                File.Delete(path);
            }
        }

        async Task VerifyCommitAndReview()
        {
            bool enabled = Enabled;
            var original = draftCommitReviewShortcut;
            try
            {
                Enabled = true;
                Require(editor.Focus(), "无法聚焦组字验收窗口");
                draftCommitReviewShortcut = Keys.LMenu;
                DraftEditor.DocumentText = "甲乙丙丁";
                DraftEditor.SetSourceSelection(2, 1);
                int count = requests.Count;
                Require(!Filter(0x104) && !Filter(0x105), "无组字时截获了左 Alt");
                foreach (char key in "jxyibk") Require(DispatchEditorCharacter(key), "组字未开始");
                Require(!Filter(0x104, extended: true) && !Filter(0x105, extended: true), "右 Alt 触发了上屏");
                Require(Filter(0x104) && !Filter(0x104, Keys.Tab) && !Filter(0x105), "Alt+Tab 未取消上屏");
                Require(Filter(0x104) && !Filter(0x104, Keys.F4) && !Filter(0x105), "Alt+F4 被拦截");
                Require(Filter(0x104) && !Filter(0x201, Keys.None) && !Filter(0x105), "鼠标按下未取消上屏");
                Require(Filter(0x104), "编辑器未收到左 Alt");
                Require(Filter(0x104, repeat: true), "长按 Alt 触发了重复提交");
                draftFileButton.Focus();
                Require(editor.Focus() && !Filter(0x105) && requests.Count == count && lab.Input() == "jxyibk" &&
                    draft.Text == "甲乙丙丁", "切焦点或组合键误提交了预编辑");
                correction = "甲乙丙";
                Require(Filter(0x104) && Filter(0x104, repeat: true) && requests.Count == count && Filter(0x105) &&
                    lab.Input() == "" && draft.Text == "甲乙甲乙丙丁" && requests.Count == count + 1 &&
                    requests[^1].Request.Text == "甲乙丙" && requests[^1].Request.Before == "甲乙" &&
                    requests[^1].Request.After == "丁" && requests[^1].Request.Pinyin.SequenceEqual(new[] { "jia", "yi", "bing" }) &&
                    !Filter(0x105), "左 Alt 未按一次提交当前候选，或改句范围、读音不符");
                foreach (char key in "womf") Require(DispatchEditorCharacter(key), "无法继续组字");
                var choices = CandidateEntries();
                requests[^1].Result.SetResult("假乙丙");
                await WaitUntil(() => draft.Text == "甲乙假乙丙丁");
                Require(lab.Input() == "womf" && CandidateEntries().SequenceEqual(choices) &&
                    DraftEditor.SourceSelectionStart == 5, "回复影响了下一句的光标或待选内容");
                draftCommitReviewShortcut = Keys.None;
                Require(!Filter(0x104) && !Filter(0x105) && requests.Count == count + 1, "关闭后仍触发上屏");
                draftCommitReviewShortcut = Keys.F11;
                Require(!Filter(0x104) && !Filter(0x105) && PressDraftShortcut(Keys.F11) &&
                    lab.Input() == "" && requests.Count == count + 2 && requests[^1].Request.Text.Length == 2 &&
                    requests[^1].Request.Text == draft.Text.Substring(5, 2), "改绑后未按本次上屏范围改句");
                requests[^1].Result.SetResult(requests[^1].Request.Text);
                await WaitUntil(() => !draft.Reviews.Any(item => item.Request != null));

                using var binding = new DraftShortcutButton(DefaultCommitReviewShortcut, _ => { }, optional: true);
                Require(binding.Text == "左 Alt", "默认快捷键没有仅显示键名");
                foreach (var (physical, raw, extended, label) in new[]
                {
                    (Keys.RMenu, Keys.Menu, true, "右 Alt"),
                    (Keys.Apps, Keys.Apps, true, "菜单键"),
                    (Keys.LControlKey, Keys.ControlKey, false, "左 Ctrl"),
                    (Keys.RControlKey, Keys.ControlKey, true, "右 Ctrl")
                })
                {
                    int down = raw == Keys.Menu ? 0x104 : 0x100, up = down + 1;
                    binding.PerformClick();
                    IntPtr bits = (IntPtr)(1 | (extended ? 1 << 24 : 0));
                    var press = Message.Create(binding.Handle, down, (IntPtr)raw, bits);
                    Require(binding.PreProcessMessage(ref press), "设置未接收 " + label);
                    SendDraftSmokeMessage(binding.Handle, up, (IntPtr)raw, bits);
                    Require(binding.Shortcut == physical && binding.Text == label &&
                        CommitReviewShortcutError(physical, Keys.F8, Keys.F9, Keys.F10) == null &&
                        CommitReviewShortcutError(physical, physical, Keys.F9, Keys.F10) != null, label + " 录入或校验失败");

                    draftCommitReviewShortcut = physical;
                    Require(!Filter(down, raw, extended) && !Filter(up, raw, extended), "未组字时拦截 " + label);
                    foreach (char c in "womf") Require(DispatchEditorCharacter(c), "无法开始组字");
                    int previousCount = requests.Count;
                    Require(Filter(down, raw, extended) && Filter(down, raw, extended, repeat: true) &&
                        requests.Count == previousCount && Filter(up, raw, extended) && !Filter(up, raw, extended) &&
                        lab.Input() == "" && requests.Count == previousCount + 1, label + " 没有只上屏改句一次");
                    requests[^1].Result.SetResult(requests[^1].Request.Text);
                    await WaitUntil(() => !draft.Reviews.Any(item => item.Request != null));
                }
            }
            finally
            {
                CancelComposition();
                draftCommitReviewShortcut = original;
                Enabled = enabled;
            }

            bool Filter(int code, Keys key = Keys.Menu, bool extended = false, bool repeat = false)
            {
                var msg = Message.Create(editor.Handle, code, (IntPtr)key,
                    (IntPtr)(1 | (extended ? 1 << 24 : 0) | (repeat ? 1 << 30 : 0)));
                return draftWindowInput.PreFilterMessage(ref msg);
            }
        }

        async Task VerifyReviewBeforeComposing()
        {
            foreach (bool replyFirst in new[] { false, true })
            {
                SeedHomophoneFixture();
                if (!replyFirst) InsertCommit("下句");
                string suggestion = replyFirst ? "甲丁乙戊丙己。" : "甲丁乙丙。";
                int count = requests.Count;
                Require(DraftEditor.SourceSelectionLength == 0 && PressDraftShortcut(Keys.F8) &&
                    requests.Count == count + 1 && requests[^1].Request.Text == "甲乙丙。", "无选区改句未定位到前句");
                var item = draft.Reviews.Single(r => r.Request != null && !r.Automatic);
                bool VisibleHint(string text) => !draftChromePending && draftReviewMarkers.Any(marker =>
                    marker.Visible && marker.Item == item && marker.Text == text &&
                    (!popup.IsShowing || !marker.RectangleToScreen(marker.ClientRectangle)
                        .IntersectsWith(RectangleToScreen(popup.VisibleBounds))));
                bool SuggestionsVisible() => VisibleHint("＋丁") &&
                    (!replyFirst || VisibleHint("＋戊") && VisibleHint("＋己"));
                await WaitUntil(() => VisibleHint(DraftReviewMarker.WaitingText));
                var pending = draftReviewMarkers.Single(m => m.Visible && m.Item == item);
                Point anchor = DraftEditor.GetPositionFromSourceIndex(item.Start + 1);
                Rectangle bounds = DraftEditor.RectangleToClient(pending.RectangleToScreen(pending.ClientRectangle));
                Require(pending.Width > DraftPopupPixels(40) && bounds.Left <= anchor.X && bounds.Right >= anchor.X &&
                    DraftEditor.SourceSelectionStart == draft.Text.Length, "无选区等待提示被挤到页边或挪动了光标");
                if (replyFirst)
                {
                    requests[^1].Result.SetResult(suggestion);
                    await WaitUntil(SuggestionsVisible);
                }
                foreach (char key in "wo") Require(DispatchEditorCharacter(key), "改句后无法开始组字");
                await WaitUntil(() => popup.IsShowing && (replyFirst ? SuggestionsVisible() : VisibleHint(DraftReviewMarker.WaitingText)));
                if (!replyFirst) requests[^1].Result.SetResult(suggestion);
                await WaitUntil(SuggestionsVisible);
                foreach (char key in "mf") Require(DispatchEditorCharacter(key), "有建议时无法继续组字");
                await WaitUntil(() => popup.IsShowing && SuggestionsVisible());
                var choices = CandidateEntries();
                Require(PressDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == suggestion + (replyFirst ? "" : "下句") &&
                    lab.Input() == "womf" && choices.SequenceEqual(CandidateEntries()) &&
                    DraftEditor.SourceSelectionStart == draft.Text.Length, "组字时确认前句干扰了当前候选或光标");
                CancelComposition();
            }
        }

        async Task VerifyReviewWhileComposing()
        {
            if (compositionHidden) OnActivated(EventArgs.Empty);
            SeedHomophoneFixture();
            InsertCommit("下句");
            int count = requests.Count;
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "未开始组字");
            Require(PressDraftShortcut(Keys.F8) && PressDraftShortcut(Keys.F8, repeated: true) &&
                requests.Count == count + 1 && requests[^1].Request.Text == "甲乙丙。" &&
                requests[^1].Request.After == "下句" && requests[^1].Request.Pinyin.SequenceEqual(new[] { "jia", "yi", "bing" }) &&
                lab.Input() == "wo", "组字时 F8 发送了待选内容、重复请求或选错前句");
            foreach (char key in "mf") Require(DispatchEditorCharacter(key), "等待改句时无法继续组字");
            var choices = CandidateEntries();
            int highlight = CandidateHighlight(choices);
            requests[^1].Result.SetResult("假乙丙。");
            await WaitUntil(() => draft.Text == "假乙丙。下句");
            Require(popup.IsShowing && lab.Input() == "womf" && choices.SequenceEqual(CandidateEntries()) &&
                CandidateHighlight(choices) == highlight && DraftEditor.SourceSelectionStart == draft.Text.Length,
                "前句自动改字打断了继续组字或改变了候选");
            Require(PressDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == "甲乙丙。下句" &&
                lab.Input() == "womf", "组字中撤回前句失败");
            CancelComposition();

            SeedHomophoneFixture();
            InsertCommit("\n\n");
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "新段未开始组字");
            Require(PressDraftShortcut(Keys.F8) && requests.Count == count + 2 && requests[^1].Request.Text == "甲乙丙。",
                "空段组字时未找到上一段");
            string selected = CurrentCandidate();
            requests[^1].Result.SetResult("甲丁乙丙。");
            await WaitUntil(() => draftReviewMarkers.Any(m => m.Visible && m.Text == "＋丁"));
            var bubble = draftReviewMarkers.First(m => m.Visible && m.Text == "＋丁");
            Require(popup.IsShowing && !bubble.RectangleToScreen(bubble.ClientRectangle).IntersectsWith(
                RectangleToScreen(popup.VisibleBounds)), "组字时建议气泡遮住了候选");
            Require(PressDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == "甲丁乙丙。\n\n" &&
                DraftEditor.SourceSelectionStart == draft.Text.Length && lab.Input() == "wo" &&
                selected != null && CurrentCandidate() == selected, "组字时应用增字建议移动了输入位置或改变了候选");
            Require(DispatchEditorCharacter(' ') && draft.Text == "甲丁乙丙。\n\n" + selected &&
                lab.Input().Length == 0, "应用前句建议后候选未在原处上屏");

            DraftEditor.DocumentText = "前段。\n\n尚未结束。";
            DraftEditor.SetSourceSelection("前段。\n\n尚未".Length, 0);
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "第一句中间未开始组字");
            Require(PressDraftShortcut(Keys.F8) && requests.Count == count + 2 &&
                lab.Input() == "wo" && draft.Text == "前段。\n\n尚未结束。", "组字时误改了上一段或光标右侧的内容");
            CancelComposition();

            // Reopening text also exercises the isolated reverse lookup
            // session. Preserve a partially selected word and its pinned tail.
            DraftEditor.DocumentText = "示例文字。";
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            foreach (char key in "gsxkma") Require(DispatchEditorCharacter(key), "无法输入分段候选");
            for (int page = 0; page < 12 && !nativeCandidates.Contains("公"); page++)
                if (!SendNavigation(PageDownKey)) break;
            int index = Array.IndexOf(nativeCandidates, "公");
            Require(index >= 0, "分段候选缺少首字");
            Choose(new("公", index), DraftSelection.Number);
            Require(DispatchEditorCharacter('/') && DispatchEditorCharacter('q'), "未进入间接辅筛选");
            const Keys custom = Keys.Control | Keys.Shift | Keys.R;
            ApplyDraftCloudShortcuts(custom, DefaultCloudUndoShortcut);
            Require(PressDraftShortcut(custom) && requests.Count == count + 3 &&
                requests[^1].Request.Text == "示例文字。" && requests[^1].Request.After == "",
                "自定义改句快捷键未隔离已选首字和待选键序");
            ApplyDraftCloudShortcuts(DefaultCloudReviewShortcut, DefaultCloudUndoShortcut);
            requests[^1].Result.SetResult("示例。");
            await WaitUntil(() => NextDraftProposal()?.Proposal == "示例");
            Require(PressDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == "示例。" &&
                DraftEditor.SourceSelectionStart == draft.Text.Length && selectedPreeditPrefix == "公" &&
                lab.Input() == "gsxkma/q", "删字建议打断了分段选词");
            var pending = CandidateEntries();
            int suffix = pending.FindIndex(entry => entry.Text == "形码");
            Require(suffix >= 0 && inlineShapes.Fixed == ".码" && popup.DisplayedPreedit == ("公 xing 码", 8),
                "改句后分段选词丢失锁定的末字或输入位置");
            Choose(pending[suffix], DraftSelection.Number);
            Require(draft.Text == "示例。公形码" && lab.Input().Length == 0, "改句后分段候选上屏位置不正确");
        }

        async Task VerifyUnpunctuatedReview()
        {
            const string prefix = "甲乙丙。\n\n示例甲\n\n示例乙\n\n";
            SeedHomophoneFixture();
            DraftEditor.ReplaceSourceRange(draft.Text.Length - 1, 1, "");
            DraftEditor.ReplaceSourceRange(0, 0, prefix);
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            int count = requests.Count;
            Require(PressDraftShortcut(Keys.F8) && requests.Count == count + 1, "连续无标点段落未触发手动改句");
            var request = requests[^1].Request;
            Require(request.Text == "甲乙丙" && request.BeforeStart + request.Before.Length == prefix.Length &&
                request.After == "" && request.CodeOffsets.SequenceEqual(new[] { 0, 1, 2 }),
                "本段没有句末标点时 F8 误选了更早的段落");
            requests[^1].Result.SetResult("假乙丙");
            await WaitUntil(() => draft.Text == prefix + "假乙丙");
            Require(PressDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == prefix + "甲乙丙",
                "撤回无标点段落的改句影响了前文");
        }

        void VerifyCloudTargets()
        {
            using var sample = new TrialDraftSession();
            sample.Update("首段示例，**这句是重改目标**，这里还在写");
            Check(sample.Text.Length, 0, "**这句是重改目标**，");
            Check(sample.Text.IndexOf("这里", StringComparison.Ordinal), "这里还在写".Length, "这里还在写");
            sample.Update("上一段完成。\n\n  本段先写条件3.14\n同段换行还没断句");
            Check(sample.Text.Length, 0, "本段先写条件3.14\n同段换行还没断句");
            Check(sample.Paragraphs[1].Start, 0, "本段先写条件3.14\n同段换行还没断句");
            Check(sample.Text.Length, 0, "", composing: true);
            sample.Update("甲。\n\n乙\n\n丙\n \t\n丁戊，己庚。");
            Check(sample.Paragraphs[3].Start + 1, 0, "丁戊，");
            Check(sample.Paragraphs[3].Start + 4, 0, "丁戊，");
            Check(sample.Paragraphs[1].Start, 4, "乙\n\n丙");
            Check(sample.Paragraphs[2].End, 0, "丙");
            sample.Update("甲。\n\n乙，丙\n\n");
            Check(sample.Text.Length, 0, "");
            Check(sample.Text.Length, 0, "丙", composing: true);
            sample.Update("前段。\n\n“上一句。”\n\n");
            Check(sample.Text.Length, 0, "“上一句。”", composing: true);
            sample.Update("  本段先写条件3.14\n同段换行还没断句");
            Check(sample.Text.Length, 0, "本段先写条件3.14\n同段换行还没断句");
            sample.Update("前句， “保留引号？！” 正在补写");
            Check(sample.Text.Length, 0, "“保留引号？！”");
            sample.Update("前句。\n\n下一段");
            Check("前句。\n".Length, 0, "");

            const string preceding = "示例上一行；\n与，";
            const string target = "示例中间一行，";
            const string following = "\n示例下一行";
            sample.Update(preceding + target + following);
            var (start, length) = sample.CloudTargetAt(sample.Text.Length, 0);
            Require(sample.Text.Substring(start, length) == target &&
                TrialDraftSession.Around(sample.Text, start, length, 600, before: true) == preceding &&
                TrialDraftSession.Around(sample.Text, start, length, 600, before: false) == following,
                "跨段内换行的 F8 没有保留完整上下文，或选错了最近已断开的目标分句");
            string beforeBreak = target[..^1];
            sample.Update(preceding + beforeBreak + "\\" + following);
            Check(sample.Text.Length, 0, beforeBreak);
            Check(preceding.Length + beforeBreak.Length + 2, 0, beforeBreak);
            Require(TrialDraftSession.Around(sample.Text, preceding.Length, beforeBreak.Length, 600, before: false) == "\\" + following,
                "F8 将 Markdown 显式换行混进了替换范围");
            sample.Update(preceding + target + "\n" + following);
            Check(sample.Text.Length, 0, following.TrimStart());
            sample.Update(preceding + target + "\n\n正在写下一句。\n还有未写完的内容");
            Check(sample.Text.Length, 0, "正在写下一句。");

            void Check(int caret, int selectionLength, string expected, bool composing = false)
            {
                var (start, length) = sample.CloudTargetAt(caret, selectionLength, completedOnly: composing);
                Require(sample.Text.Substring(start, length) == expected, "F8 分句范围或段落边界不正确 · " + sample.Text);
            }
        }

        void VerifyCandidateWheel()
        {
            bool vertical = popup.VerticalLayout;
            bool Wheel(int delta, bool outside = false)
            {
                Rectangle bounds = popup.VisibleBounds;
                var at = PointToScreen(new Point(outside ? bounds.Left - 1 : bounds.Left + bounds.Width / 2,
                    bounds.Top + bounds.Height / 2));
                var message = Message.Create(editor.Handle, 0x020A, (IntPtr)(delta << 16),
                    (IntPtr)((at.Y << 16) | (at.X & 0xffff)));
                return draftWindowInput.PreFilterMessage(ref message);
            }

            try
            {
                DraftEditor.DocumentText = "甲乙";
                DraftEditor.SetSourceSelection(1, 0);
                foreach (bool layout in new[] { false, true })
                {
                    popup.VerticalLayout = layout;
                    foreach (char c in "ui") Require(DispatchEditorCharacter(c), "候选翻页前无法组字");
                    var spelling = popup.DisplayedPreedit;
                    var view = DraftEditor.GetViewport();
                    string[] first = nativeCandidates;
                    int revisionBefore = draftCandidateRevision;
                    Require(popup.IsShowing && !Wheel(-120, outside: true) && Wheel(120) &&
                        revisionBefore == draftCandidateRevision && Wheel(-60) && first.SequenceEqual(nativeCandidates),
                        "候选框截获了外部滚动，或首页反向滚动、半格滚动改变了预测");
                    Require(Wheel(-60) && !first.SequenceEqual(nativeCandidates) && lab.Input() == "ui" &&
                        popup.DisplayedPreedit == spelling && draft.Text == "甲乙" && DraftEditor.SourceSelectionStart == 1 &&
                        DraftEditor.GetViewport() == view, "滚轮未翻到下一页，或改变了拼音、光标或正文");
                    Require(Wheel(120) && first.SequenceEqual(nativeCandidates), "向上滚没有返回候选首页");
                    var bounds = popup.VisibleBounds;
                    Require(SendNavigation(DownKey) && popup.DisplayedHighlight == 1 && CurrentCandidate() == first[1] &&
                        SendNavigation(UpKey) && popup.DisplayedHighlight == 0 && CurrentCandidate() == first[0] &&
                        popup.VisibleBounds == bounds && popup.DisplayedPreedit == spelling,
                        "切换候选高亮后首选、拼音或候选框位置不一致");
                    CancelComposition();
                    foreach (char c in "vegeyiersjsiwulq;") Require(DispatchEditorCharacter(c), "后辅筛滚轮验收丢键");
                    var choices = CandidateEntries();
                    Require(choices.Count > 1 && Wheel(-120) && !choices.SequenceEqual(CandidateEntries()) &&
                        Wheel(120) && choices.SequenceEqual(CandidateEntries()) && SendNavigation(BackSpace) &&
                        DraftCompactCandidates && draft.Text == "甲乙", "后辅筛滚轮未正常翻页、返回或恢复长句首选");
                    CancelComposition();
                }
                foreach (char c in "yiersjsiwulqqibajqui") DispatchEditorCharacter(c);
                string current = CurrentCandidate();
                Require(DraftCompactCandidates && Wheel(-120) && !DraftCompactCandidates && CandidateEntries().Count > 1 &&
                    current == CurrentCandidate() && draft.Text == "甲乙", "长句首次滚动跳过了折叠的第一页");
            }
            finally
            {
                CancelComposition();
                popup.VerticalLayout = vertical;
            }
        }

        void VerifyDraftLongComposition()
        {
            const string prefix = "前文已经写好，";
            var samples = new[]
            {
                (Keys: "yiersjsiwulqqibajqui", LastSyllable: "shi", Confirm: ' '),
                (Keys: "yiersjsiwulqqibajquiyiersjsiwulqqibajqww", LastSyllable: "wei", Confirm: '1')
            };
            foreach (var (keys, lastSyllable, confirm) in samples)
            {
                DraftEditor.DocumentText = prefix;
                DraftEditor.SetSourceSelection(prefix.Length, 0);
                foreach (char key in keys) Require(DispatchEditorCharacter(key), "长句键序未进入输入法");
                string candidate = CurrentCandidate();
                Require(lab.Input() == keys && draft.Text == prefix && popup.IsShowing && IsFullCandidate(candidate, keys.Length / 2) &&
                    preeditText.EndsWith(lastSyllable, StringComparison.Ordinal) && CandidateEntries().Count == 1,
                    $"连续组词未保留完整首选或末尾拼音 · {lab.Input()} · {candidate} · {preeditText}");
                if (confirm == ' ')
                    Require(DispatchEditorCharacter('3') && CandidateEntries().Count > 1 && draft.Text == prefix && lab.Input() == keys,
                        "长句的隐藏候选未展开，或被意外上屏");
                var choices = CandidateEntries().Select(entry => entry.Text).ToArray();
                int highlighted = lab.HighlightedIndex();
                string preedit = preeditText;
                OnDeactivate(EventArgs.Empty);
                RenderCandidates(); // A delayed ranking result may arrive while another window is active.
                Require(!popup.IsShowing && lab.Input() == keys && draft.Text == prefix &&
                    DraftEditor.ActivateWithoutMovingCaret(), "窗口失焦时丢失组字或重新弹出了候选");
                OnActivated(EventArgs.Empty);
                Require(popup.IsShowing && !DraftEditor.ActivateWithoutMovingCaret() && preeditText == preedit &&
                    lab.HighlightedIndex() == highlighted && CandidateEntries().Select(entry => entry.Text).SequenceEqual(choices) &&
                    DraftEditor.SelectionStart == prefix.Length, "窗口重新激活后未恢复长句与候选位置");
                Require(DispatchEditorCharacter(confirm) && draft.Text == prefix + candidate &&
                    lab.Input().Length == 0 && !popup.IsShowing, $"长句上屏与待选内容不一致 · {confirm} · {draft.Text}");
            }
        }

        async Task VerifyLongDraftCoordinates()
        {
            string paragraph = new string('测', 86) + "🌱\n\n";
            string text = string.Concat(Enumerable.Repeat(paragraph, 740)) + "文末定位";
            DraftEditor.DocumentText = text;
            DraftEditor.SetSourceSelection(text.Length, 0);
            draftChrome.UpdateDocumentScrollbar();
            await WaitUntil(() => !draftChromePending);
            DraftEditor.RestoreViewport(new Point(0, int.MaxValue));
            int index = text.Length - 3;
            Point point = DraftEditor.GetPositionFromSourceIndex(index);
            Require(DraftEditor.ClientRectangle.Contains(point), "超过 64K 的文末位置不在视口内");
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 8; i++)
            {
                point = DraftEditor.GetPositionFromSourceIndex(index);
                int hit = DraftEditor.GetCharIndexFromPosition(new Point(point.X + 1, point.Y + 2));
                Require(hit == index, "长文滚动时字符和像素坐标不一致");
            }
            Require(GC.GetAllocatedBytesForCurrentThread() - before < text.Length * sizeof(char),
                "查询可见位置时分配了整篇文档大小的临时对象");
        }

        async Task VerifyPinnedParagraphTools()
        {
            bool rendered = DraftEditor.IsRendered;
            try
            {
                foreach (bool view in new[] { true, false })
                {
                    if (DraftEditor.IsRendered != view) ToggleDraftView();
                    string body = view ? new string('长', 3200) : string.Join("\n", Enumerable.Repeat("段内换行", 90));
                    DraftEditor.DocumentText = "开头\n\n" + body + "\n\n下段\n\n" + body;
                    var paragraph = draft.Paragraphs[1];
                    var next = draft.Paragraphs[2];
                    DraftEditor.SetSourceSelection(paragraph.Start, 0);
                    draftChrome.UpdateDocumentScrollbar();
                    await WaitUntil(() => !draftChromePending);
                    int Y(int at) => DraftEditor.GetPositionFromSourceIndex(at).Y;
                    int start = DraftEditor.GetViewport().Y + Y(paragraph.Start);
                    int end = DraftEditor.GetViewport().Y + Y(paragraph.End - 1);
                    int following = DraftEditor.GetViewport().Y + Y(next.Start);
                    int middle = (start + end) / 2;
                    foreach (int y in new[] { middle, following, middle, start })
                    {
                        DraftEditor.ScrollWritingViewport(y);
                        int index = y == following ? 2 : 1;
                        var target = draft.Paragraphs[index];
                        int center = y == middle ? draftChrome.PinnedParagraphCenter :
                            DraftEditor.Top + DraftEditor.WritingParagraphCenter(target.Start, Y(target.Start));
                        Require(draftChrome.ParagraphToolsAt(index, target.Id, center),
                            $"长段滚动后按钮未跟随可见内容 · 渲染 {view} · 位置 {y}");
                    }
                    DraftEditor.FinishWritingDrag();
                }
            }
            finally
            {
                DraftEditor.StopWritingMotion();
                if (DraftEditor.IsRendered != rendered) ToggleDraftView();
            }
        }

        async Task VerifyLongDraftWritingViewport()
        {
            string note = string.Concat(Enumerable.Repeat("已经写好的段落用于长文滚动定位。\n\n", 100)) +
                new string('测', 137) + "写到这里，";
            const string keys = "yiersjsiwulqqibajquiyiersjsiwulqqibajqww";
            bool rendered = DraftEditor.IsRendered;
            try
            {
                foreach (bool view in new[] { true, false })
                {
                    if (DraftEditor.IsRendered != view) ToggleDraftView();
                    DraftEditor.DocumentText = note;
                    DraftEditor.SetSourceSelection(note.Length, 0);
                    // Adding the scrollbar changes the wrapping width. Take the
                    // end position only after the queued viewport layout has run.
                    draftChrome.UpdateDocumentScrollbar();
                    await WaitUntil(() => !draftChromePending);
                    DraftEditor.ScrollToCaret();
                    int height = DraftEditor.ClientSize.Height;
                    foreach (char key in keys) Require(DispatchEditorCharacter(key), "文末连续双拼没有进入输入法");
                    Require(lab.Input() == keys && draft.Text == note && DraftEditor.SourceSelectionStart == note.Length,
                        "文末留白或组词改动了正文与光标位置");
                    Require(DraftEditor.ClientSize.Height == height, "长拼音输入改变了正文区高度");
                    Require(DraftEditor.TryGetCompositionCaret(out Rectangle caret), "无法取得长文末尾的可见光标");
                    int remaining = DraftEditor.ClientSize.Height - caret.Bottom;
                    Require(remaining >= caret.Height * 2, $"文末光标仍贴着窗口底部 · {remaining} px");
                    Point location = PointToClient(DraftEditor.PointToScreen(caret.Location));
                    Rectangle EditorArea() => Rectangle.Intersect(ClientRectangle,
                        new Rectangle(PointToClient(DraftEditor.PointToScreen(Point.Empty)), DraftEditor.ClientSize));
                    Rectangle menu = popup.VisibleBounds;
                    Require(popup.IsShowing && EditorArea().Contains(menu) && !menu.IsEmpty &&
                        Math.Min(Math.Abs(menu.Bottom - location.Y), Math.Abs(menu.Top - location.Y - caret.Height)) <= DraftPopupPixels(22),
                        $"候选框没有锚定文末光标 · {menu} · 光标 {location}");
                    if (view)
                    {
                        Point end = DraftEditor.GetViewport();
                        DraftEditor.RestoreViewport(Point.Empty);
                        popup.RefreshScale();
                        await WaitUntil(() => !popup.IsShowing);
                        Require(lab.Input() == keys && DraftEditor.SourceSelectionStart == note.Length,
                            "手动滚动破坏了文末尚未上屏的输入");
                        DraftEditor.RestoreViewport(end);
                        popup.RefreshScale();
                        bool AtCaret() => popup.IsShowing && !popup.VisibleBounds.IsEmpty && EditorArea().Contains(popup.VisibleBounds);
                        await WaitUntil(AtCaret, () => $"文末候选复位 · 目标 {end} · 视口 {DraftEditor.GetViewport()}" +
                            $" · 正文 {EditorArea()} · 候选 {popup.VisibleBounds} · 输入长度 {lab.Input().Length}");
                        Require(lab.Input() == keys && DraftEditor.SourceSelectionStart == note.Length,
                            "返回文末时改变了组词或光标");
                    }
                    Require(DispatchEditorCharacter(' ') && draft.Text.StartsWith(note, StringComparison.Ordinal) &&
                        draft.Text.Length > note.Length && lab.Input().Length == 0, "留白干扰了候选上屏");

                    DraftEditor.DocumentText = note;
                    DraftEditor.SetSourceSelection(note.Length, 0);
                    DraftEditor.RestoreViewport(Point.Empty);
                    draftChrome.UpdateDocumentScrollbar();
                    DraftScrollBar scroll = draftChrome.EditorHost.Controls.OfType<DraftScrollBar>().Single();
                    int lastScroll = scroll.Maximum - scroll.LargeChange + 1;
                    Require(scroll.Visible && lastScroll == DraftEditor.WritingScrollMaximum && lastScroll > 0,
                        "长文滚动条没有覆盖末尾留白");
                    Require(scroll.PointToScreen(new Point(scroll.ClientSize.Width, 0)).X ==
                        PointToScreen(new Point(ClientSize.Width, 0)).X, "正文滚动条未覆盖窗口右侧留白");
                    bool enabled = Enabled;
                    try
                    {
                        Enabled = true;
                        int trackY = Math.Min(scroll.ClientSize.Height - 1, scroll.ThumbBounds.Bottom + 2);
                        SendScrollbarMouse(scroll, 0x0201, 1, trackY);
                        SendScrollbarMouse(scroll, 0x0202, 0, trackY);
                        Require(DraftEditor.GetViewport().Y == Math.Min(scroll.LargeChange, lastScroll),
                            "点击滚动条空轨未翻页");
                        scroll.Value = 0;

                        int dragY = scroll.ThumbBounds.Top + scroll.ThumbBounds.Height / 2;
                        SendScrollbarMouse(scroll, 0x0201, 1, dragY);
                        Require(scroll.Capture, "窄滑块两侧的抓取区未开始拖动");
                        int endY = scroll.ClientSize.Height + 1;
                        SendScrollbarMouse(scroll, 0x0200, 1, endY);
                        SendScrollbarMouse(scroll, 0x0202, 0, endY);
                        Require(!scroll.Capture, "滚动条拖动结束后仍在捕获鼠标");
                    }
                    finally { Enabled = enabled; }
                    Require(DraftEditor.GetViewport().Y == lastScroll, "滚动条拖到底后尚未滚到文末留白");
                    Require(DraftEditor.TryGetCompositionCaret(out caret) &&
                        DraftEditor.TryGetDocumentLineBottom(note.Length, out int bottom) &&
                        Math.Abs(DraftEditor.ClientSize.Height * 3 / 10 - bottom) <= 1,
                        "拖到文末后末行下方没有保留七成窗口");

                    if (SystemInformation.MouseWheelScrollLines != 0)
                    {
                        int wheelDelta = SystemInformation.MouseWheelScrollDelta << 16;
                        SendDraftSmokeMessage(DraftEditor.Handle, 0x020A, (IntPtr)wheelDelta, IntPtr.Zero);
                        await WaitUntil(() => !DraftEditor.WritingWheelActive);
                        Require(DraftEditor.GetViewport().Y < lastScroll && draft.Text == note, "在文末留白向上滚动未能返回正文");
                        SendDraftSmokeMessage(DraftEditor.Handle, 0x020A, (IntPtr)(-wheelDelta), IntPtr.Zero);
                        await WaitUntil(() => !DraftEditor.WritingWheelActive);
                        Require(DraftEditor.GetViewport().Y == lastScroll, "滚轮没有滚回文末留白");
                    }

                    try
                    {
                        Enabled = true;
                        int x = DraftEditor.NativeTextClientWidth / 2;
                        Click(x, caret.Top + 2);
                        Require(draft.Text == note, "点击最后一行右侧误添加新段");
                        DraftEditor.SetSourceSelection(note.Length - 2, 0);
                        // At maximum scroll the last line ends exactly one tail above the viewport bottom.
                        int tail = DraftEditor.WritingTailHeight;
                        int split = DraftEditor.ClientSize.Height - tail + DraftEditor.WritingContinueHeight;
                        Click(x / 8, split - 2);
                        Require(draft.Text == note && DraftEditor.SourceSelectionStart == note.Length &&
                            DraftEditor.SourceSelectionLength == 0, "长文折行下方靠左单击没有定位到段尾");
                        int below = split + 2;
                        Click(x, below);
                        Require(draft.Text == note + "\n\n" && DraftEditor.SourceSelectionStart == draft.Text.Length,
                            "长文滚到底后点击留白没有创建新段");
                        Click(x, below);
                        Require(draft.Text == note + "\n\n", "重复点击留白又加了空行");
                    }
                    finally { Enabled = enabled; }
                    await VerifyResizeAtWritingEnd();
                    await VerifySelectedMotion();
                    await VerifyTailClearance();
                }
            }
            finally
            {
                CancelComposition();
                if (DraftEditor.IsRendered != rendered) ToggleDraftView();
            }

            async Task VerifyTailClearance()
            {
                var document = DraftEditor;
                document.DocumentText = note + "\n\n正文";
                document.SetSourceSelection(document.TextLength, 0);
                await WaitUntil(() => !draftChromePending);
                int height = document.ClientSize.Height;
                int Gap()
                {
                    Require(document.TryGetDocumentLineBottom(document.TextLength, out int bottom), "无法测量末行下沿");
                    return height - bottom;
                }

                document.RestoreViewport(Point.Empty);
                document.RevealWritingCaret();
                Require(Gap() == height * 2 / 5, "文末自动留白没有对齐末行下沿");
                Require(TryDraftShortcut(Keys.Enter) && draft.Text.EndsWith("\n\n", StringComparison.Ordinal),
                    "文末回车没有创建空段");
                await WaitUntil(() => !draftChromePending);
                Require(Gap() == height * 2 / 5, "新空段的编辑行占用了下方留白");

                foreach (int percent in new[] { 70, 55, 25 })
                {
                    InsertCommit("正文");
                    int gap = height * percent / 100;
                    document.ScrollWritingViewport(document.WritingScrollMaximum - document.WritingTailHeight + gap);
                    document.FinishWritingDrag();
                    int y = document.GetViewport().Y;
                    Require(Gap() == gap, $"未到达手动留白位置 · {percent}%");
                    InsertCommit("续写");
                    await WaitUntil(() => !draftChromePending);
                    Require(document.GetViewport().Y == y, $"手动滚动后继续输入发生回弹 · {percent}%");
                    Require(TryDraftShortcut(Keys.Enter), "手动滚动后不能另起一段");
                    await WaitUntil(() => !draftChromePending);
                    int minimum = Math.Min(gap, height * 2 / 5);
                    Require(Gap() >= minimum && (document.GetViewport().Y == y || Gap() == minimum),
                        $"新段没有优先使用手动留出的空间 · {percent}%");
                }
            }

            async Task VerifySelectedMotion()
            {
                int zoom = draftZoomPercent;
                string text = draft.Text;
                DraftEditor.SetSourceSelection(1, text.Length - 2);
                int start = DraftEditor.SourceSelectionStart, length = DraftEditor.SourceSelectionLength;
                DraftEditor.RestoreViewport(new Point(0, int.MaxValue));
                int end = DraftEditor.GetViewport().Y;
                if (SystemInformation.MouseWheelScrollLines != 0)
                {
                    int wheel = SystemInformation.MouseWheelScrollDelta << 16;
                    SendDraftSmokeMessage(DraftEditor.Handle, 0x020A, (IntPtr)wheel, IntPtr.Zero);
                    Require(!draftInlineBar.Visible, "滚动时格式浮栏没有收起");
                    SendDraftSmokeMessage(DraftEditor.Handle, 0x020A, (IntPtr)(-wheel), IntPtr.Zero);
                    await WaitUntil(() => !DraftEditor.WritingWheelActive);
                    Require(DraftEditor.GetViewport().Y == end, "反向滚轮仍沿原方向滚动");
                    SendDraftSmokeMessage(DraftEditor.Handle, 0x020A, (IntPtr)wheel, IntPtr.Zero);
                    DraftEditor.RestoreViewport(new Point(0, end));
                    Require(!DraftEditor.WritingWheelActive, "显式定位未中断滚动");
                    if (SystemInformation.MouseWheelScrollLines > 0)
                    {
                        long pixels = (long)SystemInformation.MouseWheelScrollLines * DraftEditor.WritingLineHeight;
                        for (int i = 0; i < 4; i++)
                            SendDraftSmokeMessage(DraftEditor.Handle, 0x020A, (IntPtr)wheel, IntPtr.Zero);
                        await WaitUntil(() => !DraftEditor.WritingWheelActive);
                        Require(DraftEditor.GetViewport().Y == Math.Max(0, end - 4 * pixels), "快速连滚丢失了滚轮位移");
                        DraftEditor.RestoreViewport(new Point(0, end));
                        for (int i = 0; i < 8; i++)
                            SendDraftSmokeMessage(DraftEditor.Handle, 0x020A, (IntPtr)(wheel / 8), IntPtr.Zero);
                        await WaitUntil(() => !DraftEditor.WritingWheelActive);
                        Require(DraftEditor.GetViewport().Y == Math.Max(0, end - pixels), "高精度滚轮累计位移异常");
                        DraftEditor.RestoreViewport(new Point(0, end));
                    }
                }
                int direction = zoom == DraftZoomMaximum ? -1 : 1;
                QueueDraftZoomSteps(direction);
                await WaitUntil(() => draftPendingZoom == null);
                Require(DraftEditor.GetViewport().Y == DraftEditor.WritingScrollMaximum,
                    "正文缩放后丢失文末位置");
                QueueDraftZoomSteps(-direction);
                await WaitUntil(() => draftPendingZoom == null);
                Require(DraftEditor.GetViewport().Y == end && draftZoomPercent == zoom &&
                    DraftEditor.SourceSelectionStart == start && DraftEditor.SourceSelectionLength == length &&
                    draft.Text == text, "滚动与缩放往返改变了选区、文末位置或正文");
                DraftEditor.SetSourceSelection(text.Length, 0);
            }

            void Click(int x, int y)
            {
                Require(SetKeyboardState(new byte[256]), "无法初始化鼠标验收的键盘状态");
                IntPtr at = (IntPtr)((y << 16) | x);
                SendDraftSmokeMessage(DraftEditor.Handle, 0x0201, (IntPtr)1, at);
                SendDraftSmokeMessage(DraftEditor.Handle, 0x0202, IntPtr.Zero, at);
            }

            static void SendScrollbarMouse(DraftScrollBar scrollbar, int message, int buttons, int y)
            {
                // Exercise the last client pixel, beyond the painted thumb.
                int x = scrollbar.ClientSize.Width - 1;
                SendDraftSmokeMessage(scrollbar.Handle, message, (IntPtr)buttons, (IntPtr)((y << 16) | x));
            }

            async Task VerifyResizeAtWritingEnd()
            {
                FormWindowState previousState = WindowState;
                Rectangle normalBounds = previousState == FormWindowState.Normal ? Bounds : RestoreBounds;
                string text = draft.Text;
                const string added = "继续写。";
                try
                {
                    WindowState = FormWindowState.Normal;
                    Size workArea = Screen.FromControl(this).WorkingArea.Size;
                    Size = new Size(Math.Max(MinimumSize.Width, workArea.Width / 2),
                        Math.Max(MinimumSize.Height, workArea.Height / 2));
                    DraftEditor.RestoreViewport(new Point(0, int.MaxValue));
                    int smallHeight = DraftEditor.ClientSize.Height;

                    WindowState = FormWindowState.Maximized;
                    int enlarged = DraftEditor.GetViewport().Y;
                    Require(DraftEditor.ClientSize.Height > smallHeight && enlarged == DraftEditor.WritingScrollMaximum &&
                        DraftEditor.SourceSelectionStart == text.Length && DraftEditor.SourceSelectionLength == 0,
                        "从普通窗口最大化后没有立即保留文末滚动位置和光标");
                    InsertCommit(added);
                    Require(draft.Text == text + added && DraftEditor.SourceSelectionStart == draft.Text.Length &&
                        Math.Abs(DraftEditor.GetViewport().Y - enlarged) <= DraftEditor.WritingLineHeight,
                        "最大化后继续输入导致文末视图跳动");

                    int maximum = DraftEditor.WritingScrollMaximum;
                    int tail = DraftEditor.WritingTailHeight;
                    DraftEditor.ScrollWritingViewport(maximum - tail);
                    await WaitUntil(() => !draftChromePending);
                    Require(!draftScrollToEnd.Visible && draftFooterBar.ColumnStyles[6].Width == 0,
                        "仅剩文末留白时，到文末按钮仍占用底栏");

                    DraftEditor.ScrollWritingViewport(maximum - tail - DraftEditor.WritingLineHeight);
                    await WaitUntil(() => !draftChromePending);
                    Require(draftScrollToEnd.Visible && draftScrollToEnd.Width > 0,
                        "最大化后末行仍在屏外，剩余不足一屏时到文末按钮消失");
                    var scroll = draftChrome.EditorHost.Controls.OfType<DraftScrollBar>().Single();
                    float trackX = scroll.PointToScreen(new Point(scroll.ClientSize.Width, 0)).X - scroll.TrackCenterFromRight;
                    float jumpX = draftScrollToEnd.PointToScreen(Point.Empty).X + draftScrollToEnd.Width / 2f;
                    Require(Math.Abs(trackX - jumpX) <= 1, "正文滚动条没有对齐到文末按钮");
                    bool enabled = Enabled;
                    try
                    {
                        Enabled = true;
                        draftScrollToEnd.PerformClick();
                    }
                    finally { Enabled = enabled; }
                    Require(DraftEditor.GetViewport().Y == maximum && !draftScrollToEnd.Visible &&
                        DraftEditor.SourceSelectionStart == draft.Text.Length && draft.Text == text + added,
                        "点击到文末没有抵达滚动终点，或改动了光标和正文");

                    WindowState = FormWindowState.Normal;
                    Require(DraftEditor.GetViewport().Y == DraftEditor.WritingScrollMaximum,
                        "从最大化还原后丢失文末滚动位置");
                }
                finally
                {
                    WindowState = FormWindowState.Normal;
                    Bounds = normalBounds;
                    WindowState = previousState;
                }
            }
        }

        void VerifyDraftLearnedWord()
        {
            const string keys = "ddxrkl";
            CancelComposition();
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (char key in keys) Require(lab.Press(key), "造词验收输入失败");
                if (pass == 0) Require(lab.LearnedPhraseSpans().Length == 0, "普通原生首选误当成已学习用户词");
                Require(lab.SelectCandidate(Array.IndexOf(lab.Candidates(), "待选")) &&
                    lab.SelectCandidate(Array.IndexOf(lab.Candidates(), "框")) && lab.TakeCommit() == "待选框",
                    "待选框没有通过 Rime 手选造词");
            }

            foreach (string prefix in new[] { "", "vege" })
            {
                string input = prefix + keys;
                foreach (char key in input) Require(lab.Press(key), "学习后的双拼输入失败");
                RefreshComposition();
                VerifyLearnedLocalCandidate(input, prefix.Length / 2, Require);
                Require(lab.Input() == input && lab.LearnedPhraseSpans() is { Length: 1 } learned &&
                    learned[0] == (prefix.Length / 2, "待选框".Length), "已学习用户词的编码位置不正确");
                CancelComposition();
            }
        }

        void VerifyDraftForgetCandidate()
        {
            const string keys = "ddxrkl";
            const string note = "删除词库记录时保留正文。";
            DraftEditor.DocumentText = note;
            DraftEditor.SetSourceSelection(note.Length, 0);
            foreach (char key in keys) Require(DispatchEditorCharacter(key), "删词验收未能输入已学习词");
            Require(CurrentCandidate() == "待选框" && lab.LearnedPhraseSpans().Length == 1,
                "未找到待删除的高亮用户词");
            bool HasLearnedHint() => DraftReviewTerms.Find(lab, "代选框", [(0, "dai"), (1, "xuan"), (2, "kuang")])
                ?.Contains(new TrialTermHint(0, "待选框")) == true;
            bool liveTerms = lab.HasInputScheme(RimeLab.FullPinyinSchema);
            Require(!liveTerms || HasLearnedHint() && lab.Input() == keys, "已学词未实时进入改句或干扰了组字");
            Require(PressDraftShortcut(Keys.Control | Keys.Delete) && lab.Input() == keys && draft.Text == note &&
                lab.LearnedPhraseSpans().Length == 0 && draftNotice == "已清除当前候选的用户记录",
                "Ctrl+Delete 未删除高亮用户词，或清空了拼音和正文");
            Require(!liveTerms || !HasLearnedHint() && lab.Input() == keys, "删除的用户词仍在后续改句请求中");

            CancelComposition();
            const string builtinKeys = "nq";
            const string builtin = "扭";
            EnterBuiltin();
            int originalRank = Array.IndexOf(nativeCandidates, builtin);
            Require(originalRank > 0, "删词验收的内置单字缺少默认顺序");
            for (int i = 0; i < 20; i++)
            {
                Require(lab.SelectCandidate(Array.IndexOf(nativeCandidates, builtin)) && lab.TakeCommit() == builtin,
                    "未能为内置单字积累个人词频");
                EnterBuiltin();
            }
            Require(CurrentCandidate() == builtin, "内置单字的个人词频未改变候选顺序");
            Require(PressDraftShortcut(Keys.Control | Keys.Shift | Keys.Delete) && lab.Input() == builtinKeys &&
                draft.Text == note && Array.IndexOf(nativeCandidates, builtin) == originalRank &&
                draftNotice == "已清除当前候选的用户记录",
                "Ctrl+Shift+Delete 未恢复内置单字的默认顺序，或清空了拼音和正文");
            for (int i = 0; i < originalRank; i++) SendNavigation(DownKey);
            Require(CurrentCandidate() == builtin && PressDraftShortcut(Keys.Control | Keys.Shift | Keys.Delete) &&
                lab.Input() == builtinKeys && draft.Text == note && draftNotice == "当前候选没有可删除的用户词记录",
                "清除没有个人词频的内置单字时改动了拼音或正文");
            CancelComposition();

            void EnterBuiltin()
            {
                foreach (char key in builtinKeys) Require(lab.Press(key), "删词验收未能输入内置单字");
                RefreshComposition();
            }
        }

        int CommittedWordCount(string keys, string word)
        {
            CancelComposition();
            foreach (char key in keys) Require(lab.Press(key), "无法复查整词计数");
            int count = lab.UserCommitCount(Array.IndexOf(lab.Candidates(), word));
            CancelComposition();
            return count;
        }

        void VerifyPinnedWordLearning()
        {
            const string input = "qkscmnerwwma/q";
            int initial = CommittedWordCount("erwwma", "二维码");
            int neighbor = CommittedWordCount("scmn", "扫描");
            int glyph = CommittedWordCount("ma", "码");
            void Enter(string keys)
            {
                DraftEditor.DocumentText = "";
                foreach (char key in keys) Require(DispatchEditorCharacter(key), "长句锁字未接受按键");
            }
            Enter(input);
            Require(inlineShapes.Fixed == ".....码" && draft.Text == "", "句尾未留在待确认状态");
            CancelComposition();
            string[] syllables = ["qk", "sc", "mn", "er", "ww", "ma"];
            lab.LearnCommittedWords(null, "请扫描二维码", syllables, ".....马");
            lab.LearnCommittedWords(null, "请扫描二维码", [.. syllables[..^1], "ma;qa"], ".....码");
            lab.LearnCommittedWords(null, "请扫描二维码", [.. syllables[..^1], "ma;ra"], ".....码");
            lab.SetOption("private_mode", true);
            try { lab.LearnCommittedWords(null, "请扫描二维码", syllables, ".....码"); }
            finally { lab.SetOption("private_mode", false); }
            Require(CommittedWordCount("erwwma", "二维码") == initial, "取消、不匹配或私密输入不应增加词频");

            Enter(input);
            Require(DispatchEditorCharacter(' ') && draft.Text == "请扫描二维码" &&
                CommittedWordCount("erwwma", "二维码") == initial + 1, "长句中的末字未按完整词学习一次");
            Enter("qkscmnerwwma");
            Require(lab.LearnedWordMask("请扫描二维码") == "000111", "首轮锁字的词界错误");
            CancelComposition();
            Enter("qkscmnerwwma9/qle");
            Require(DispatchEditorCharacter(',') && draft.Text == "请扫描二维码了，" &&
                CommittedWordCount("erwwma", "二维码") == initial + 2, "带声调的句中锁字或标点上屏未学习整词");
            lab.LearnCommittedWords(null, "请扫描二维码", syllables, "...二.码");
            Require(CommittedWordCount("erwwma", "二维码") == initial + 3 &&
                CommittedWordCount("scmn", "扫描") == neighbor && CommittedWordCount("ma", "码") == glyph &&
                CommittedWordCount("qkscmnerwwma", "请扫描二维码") == 0, "重复学词或误学了相邻词、单字、整句");
            Enter(input + ";rc");
            Require(DispatchEditorCharacter(' ') && draft.Text == "请扫描二维码" &&
                CommittedWordCount("erwwma", "二维码") == initial + 4 &&
                CommittedWordCount("scmn", "扫描") == neighbor, "后辅筛干扰了锁字所在词的学习");
            Enter("qkmk/qtmfabnugmk/q");
            Require(DispatchEditorCharacter(' ') && draft.Text == "请明天发表声明" &&
                CommittedWordCount("mktm", "明天") > 0 && CommittedWordCount("mktmfa", "明天发") == 0,
                "跨过原生词界学习了重叠的词");
            DraftEditor.DocumentText = "";
        }

        void VerifyHomophoneContext()
        {
            CancelComposition();
            for (int i = 0; i < 2; i++)
            {
                foreach (char key in "ugmk") Require(lab.Press(key), "整词学习验收无法组词");
                Require(lab.SelectCandidate(Array.IndexOf(lab.Candidates(), "声明")) && lab.TakeCommit() == "声明",
                    "整词学习验收无法选词");
            }
            foreach (char key in "jbtmdeugmk") Require(lab.Press(key), "已学同音词未能组句");
            const string original = "今天的声明";
            var request = new TrialModelCandidateRequest(lab.CurrentInputScheme, lab.Input(), lab.Preedit(), "", lab.Candidates());
            Require(lab.Candidates()[0] == original && lab.LearnedWordMask(original) == "00011" &&
                ProtectLocalWords(request, original, "今天的生命", evaluated: true) == "今天的生命" &&
                ProtectLocalWords(request, original, "今天的生洺", evaluated: true) == original &&
                ProtectLocalWords(request, original, "今天的生命") == original, "已学整词保护没有区分同音词与临时拼字");
            CancelComposition();
        }

        void VerifyDraftSentenceLearning()
        {
            CancelComposition();
            foreach (string keys in new[] { "yiersjsiwu", "iulevellgewd", "iulevellgebcko", "yiersjsiwulqqibajquiyiersj" })
            {
                foreach (char key in keys) Require(lab.Press(key), "长句学习验收输入失败");
                string phrase = lab.Candidates().FirstOrDefault();
                Require(phrase?.Length == keys.Length / 2 && !lab.PreviewCandidates(keys[..8], 160).Contains(phrase),
                    "长句学习验收样例不干净");
                bool space = keys.Length == 12;
                Require(lab.Press(space ? ' ' : ',') && lab.TakeCommit() == phrase + (space ? "" : "，"),
                    "限制长句入库影响了原生上屏");
                Require(!lab.PreviewCandidates(keys[..8], 160).Contains(phrase), "短前缀出现了临时组句的补全");
                foreach (char key in keys) Require(lab.Press(key), "长句学习复查输入失败");
                // Check the native user record independently of the completion filter.
                Require(!lab.TryDeleteUserCandidate(Array.IndexOf(lab.Candidates(), phrase), phrase),
                    "临时组出的长句仍然存进用户词库");
                CancelComposition();
            }
        }

        void VerifyDraftModelWordLearning()
        {
            const string keys = "bngetsjiuili";
            CancelComposition();
            DraftEditor.DocumentText = "";
            foreach (char key in keys) Require(DispatchEditorCharacter(key), "模型词频验收未能组词");
            string native = nativeCandidates.FirstOrDefault();
            Require(native?.Length == 6, "测试键序没有产生完整首选");
            string correctedWord = native.Substring(2, 2) == "统计" ? "同级" : "统计";
            string accepted = native[..2] + correctedWord + native[4..];
            Require(!nativeCandidates.Contains(accepted),
                "模型词频验收未获得原生错词和模型独有候选");
            correction = accepted;
            RenderCandidates();
            Require(DispatchEditorCharacter(' ') && draft.Text == accepted && lab.Input().Length == 0,
                "模型独有候选未正常上屏");
            Require(!lab.PreviewCandidates(keys[..8], 160).Contains(accepted),
                "模型纠词把整句加入了用户词库");
            foreach (char key in "tsji") Require(lab.Press(key), "模型词频验收未能输入纠正词");
            Require(lab.TryDeleteUserCandidate(Array.IndexOf(lab.Candidates(), correctedWord), correctedWord),
                "上屏后的纠正词没有个人词频");
            CancelComposition();
        }

        void VerifyDraftEmojiAppearance()
        {
            foreach (string symbol in new[] { "🀄", "🃏", "🉑", "✊", "⭐", "❓", "😄", "❤️", "1️⃣", "👩‍💻" })
                Require(EmojiText.HasEmoji(symbol), $"未识别候选表情 {symbol}");
            Require(!EmojiText.HasEmoji("中 1 # * → ☆") && !EmojiText.HasEmoji("⭐\ufe0e"),
                "普通符号或明确指定的文本样式被当成表情");

            const string note = "😄   😄🀄😄";
            DraftEditor.DocumentText = note;
            DraftEditor.RestoreViewport(Point.Empty);
            int reference = 0;
            foreach (int end in new[] { 0, 7, 9, note.Length, 5 })
            {
                DraftEditor.SetSourceSelection(0, end);
                using var image = DraftEditor.CaptureWritingFrame();
                foreach (int index in new[] { 0, 5, 9 })
                {
                    Point p = DraftEditor.GetPositionFromSourceIndex(index);
                    int right = DraftEditor.GetPositionFromSourceIndex(index + 2).X;
                    int count = 0;
                    for (int y = Math.Max(0, p.Y); y < Math.Min(image.Height, p.Y + 2 * DraftEditor.WritingLineHeight); y++)
                        for (int x = Math.Max(0, p.X); x < Math.Min(image.Width, right); x++)
                        {
                            Color c = image.GetPixel(x, y);
                            if (c.R > 200 && c.G > 100 && c.B < 150) count++;
                        }
                    if (end == 0 && index == 0) reference = count;
                    Require(reference > 0 && count >= reference * 0.8,
                        $"相邻表情或选区覆盖了彩色笑脸，位置 {index}，选区终点 {end}，着色像素 {count}/{reference}");
                }
                Require(DraftEditor.DocumentText == note && DraftEditor.SourceSelectionLength == end,
                    "绘制表情时改变了文字或选区");
            }
        }

        void VerifyDraftInlineCodeAppearance(Action<bool, string> require)
        {
            const string sample = "`得啊`\n\n`得啊`\n\n==打完==\n\n```\n得啊\n```";
            DraftEditor.DocumentText = sample;
            DraftEditor.RestoreViewport(Point.Empty);
            Point first = DraftEditor.GetPositionFromSourceIndex(1);
            Point second = DraftEditor.GetPositionFromSourceIndex(sample.IndexOf('得', 2));
            Point mark = DraftEditor.GetPositionFromSourceIndex(sample.IndexOf('打'));
            using var image = DraftEditor.CaptureWritingFrame();
            int codeColor = DraftPalette.Current.CodePaper.ToArgb();
            Rectangle firstBadge = BoundsOf(codeColor, first.Y, second.Y);
            Rectangle secondBadge = BoundsOf(codeColor, second.Y, mark.Y);
            require(firstBadge.Width > 15 && firstBadge.Left < first.X && firstBadge ==
                new Rectangle(secondBadge.X, firstBadge.Y, secondBadge.Width, secondBadge.Height) &&
                image.GetPixel(firstBadge.Left, firstBadge.Top).ToArgb() != codeColor &&
                BoundsOf(DraftPalette.Current.Highlight.ToArgb(), mark.Y, image.Height).Width > 10,
                $"短中文行内代码未形成一致的圆角边距或遮住了高亮 · {firstBadge}/{secondBadge}");
            DraftEditor.SetSourceSelection(1, 2);
            using var inlineFont = DraftEditor.SelectionFont;
            Color inlineInk = DraftEditor.SelectionColor;
            int blockStart = sample.LastIndexOf('得');
            DraftEditor.SetSourceSelection(blockStart, 2);
            using var blockFont = DraftEditor.SelectionFont;
            int inlineWidth = DraftEditor.GetPositionFromSourceIndex(3).X - first.X;
            int blockWidth = DraftEditor.GetPositionFromSourceIndex(blockStart + 2).X - DraftEditor.GetPositionFromSourceIndex(blockStart).X;
            require(inlineFont != null && blockFont != null && inlineFont.Name == blockFont.Name && inlineFont.Size == blockFont.Size &&
                inlineInk == DraftEditor.SelectionColor && Math.Abs(inlineWidth - blockWidth) <= 1,
                "行内代码与代码块使用了不同的字体、字号、字宽或默认字色");

            Rectangle BoundsOf(int color, int from, int to)
            {
                int left = image.Width, top = image.Height, right = 0, bottom = 0;
                for (int y = Math.Max(0, from); y < Math.Min(image.Height, to); y++)
                for (int x = Math.Max(0, first.X - 32); x < Math.Min(image.Width, first.X + 220); x++)
                {
                    if (image.GetPixel(x, y).ToArgb() != color) continue;
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x + 1);
                    bottom = Math.Max(bottom, y + 1);
                }
                return right > left ? Rectangle.FromLTRB(left, top, right, bottom) : Rectangle.Empty;
            }
        }

        void VerifyDraftCodeBlockRendering(Action<bool, string> require)
        {
            const string sample = "上方 `inline` 和 ==高亮==\n\n```python\nif True:\n    value = 42\n\n    value += 1 \\\n1. code\n# comment\n```\n\n下方正文";
            DraftEditor.DocumentText = sample;
            DraftEditor.RestoreViewport(Point.Empty);
            int first = sample.IndexOf("if True:", StringComparison.Ordinal);
            int blank = sample.IndexOf("\n\n    value", first, StringComparison.Ordinal) + 1;
            int next = blank + 1;
            int tail = sample.IndexOf("下方", StringComparison.Ordinal);
            int bodyEnd = sample.LastIndexOf("```", StringComparison.Ordinal);
            var viewport = DraftEditor.ZoomFactor;
            for (int step = 0; step < 2; step++)
            {
                DraftEditor.SetDraftUiZoom(step == 0 ? viewport : viewport * 0.8f);
                using var image = DraftEditor.CaptureWritingFrame();
                Point firstPoint = DraftEditor.GetPositionFromSourceIndex(first);
                Point blankPoint = DraftEditor.GetPositionFromSourceIndex(blank);
                Point nextPoint = DraftEditor.GetPositionFromSourceIndex(next);
                int x = image.Width / 2;
                int firstY = firstPoint.Y + (blankPoint.Y - firstPoint.Y) / 4;
                int blankY = blankPoint.Y + (nextPoint.Y - blankPoint.Y) / 2;
                Color firstPixel = image.GetPixel(x, firstY);
                Color blankPixel = image.GetPixel(x, blankY);
                require(nextPoint.Y - blankPoint.Y > 10 && firstPixel.ToArgb() == DraftPalette.Current.CodeBlockPaper.ToArgb() &&
                    blankPixel.ToArgb() == firstPixel.ToArgb() && image.GetPixel(x, 1).ToArgb() != firstPixel.ToArgb(),
                    $"代码块整行背景或空行行高不正确 · {firstPoint.Y}/{blankPoint.Y}/{nextPoint.Y} · {firstPixel}/{blankPixel}，期望 {DraftPalette.Current.CodeBlockPaper}");
            }
            DraftEditor.SetDraftUiZoom(viewport);
            DraftEditor.SetSourceSelection(first, 2);
            using var codeFont = DraftEditor.SelectionFont;
            require(codeFont?.Name == "Consolas" && DraftEditor.SelectionColor.ToArgb() != DraftPalette.Current.Ink.ToArgb(),
                "Python 代码没有使用等宽字形或关键字着色");
            require(DraftEditor.VisibleOrderedLabels(first, tail).Count() == 0 &&
                DraftEditor.SourceForCopy(first, bodyEnd - first) == sample[first..bodyEnd], "代码被当作列表或丢掉了真实反斜杠");
            CopyDraftParagraph(draft.AtCaret(first).Id);
            require(clipboard == sample[first..(bodyEnd - 1)].Replace("\n", "\r\n"), "复制代码没有保留原文或夹带了围栏");

            DraftEditor.SetSourceSelection(blank, 0);
            require(DraftEditor.SourceSelectionStart == blank && TryDraftShortcut(Keys.Enter) && draft.Text == sample.Insert(blank, "\n"),
                "代码块空行无法落光标，或回车插入了段落分隔符");
            DraftEditor.Undo();
            require(draft.Text == sample, "代码内换行无法一次撤销");
            TryDraftShortcut(Keys.Control | Keys.E);
            require(!DraftEditor.IsRendered && draft.Text == sample, "源码切换改变了围栏内容");
            TryDraftShortcut(Keys.Control | Keys.E);
            DraftEditor.ReplaceSourceRange(bodyEnd, 3, "");
            require(DraftEditor.IsCodeBodyPosition(draft.Text.IndexOf("下方", StringComparison.Ordinal)), "删除结束围栏后，后续文本没有进入代码块");
            DraftEditor.Undo();
            require(draft.Text == sample && !DraftEditor.IsCodeBodyPosition(tail), "撤销围栏编辑没有恢复文末正文");

            string longCode = "序言\n\n~~~text\n" + string.Concat(Enumerable.Repeat("    code and whitespace\n", 80)) + "~~~\n\n结尾";
            DraftEditor.DocumentText = longCode;
            DraftEditor.RestoreViewport(new Point(0, DraftEditor.ClientSize.Height * 2));
            require(DraftEditor.GetViewport().Y > 0, "长代码块未滚动到中间位置");
            using var scrolled = DraftEditor.CaptureWritingFrame();
            require(scrolled.GetPixel(scrolled.Width / 2, scrolled.Height / 2).ToArgb() == DraftPalette.Current.CodeBlockPaper.ToArgb(),
                "围栏在视口外时，长代码块中间行的背景消失");
        }

        void VerifyDraftTrailingBreaks()
        {
            const string text = "前段\n\n末段";
            foreach (int count in new[] { 0, 1, 2, 3, 4 })
            {
                string initial = text + new string('\n', count);
                DraftEditor.DocumentText = initial;
                DraftEditor.SetSourceSelection(text.Length, 0);
                InsertDraftParagraph(text.Length, before: false);
                string expected = count < 2 ? text + "\n\n" : initial;
                Require(draft.Text == expected && DraftEditor.SourceSelectionStart == expected.Length,
                    "在末段下方插段时重复追加了换行");
                DraftEditor.SetSourceSelection(text.Length, 0);
                Require(TryDraftShortcut(Keys.Enter) && draft.Text == expected &&
                    DraftEditor.SourceSelectionStart == expected.Length, "回车未复用已有的文末空段");
                int Y(int index) => DraftEditor.GetPositionFromSourceIndex(index).Y;
                int normal = Y(4) - Y(0);
                Require(normal > 0 && Math.Abs(Y(expected.Length) - Y(4) - normal) <= 2, "文末连续换行的段距不一致");
                InsertCommit("续写");
                Require(draft.Text == expected + "续写" && draft.Paragraphs.Count == 3 &&
                    Math.Abs(Y(expected.Length) - Y(4) - normal) <= 2, "续写改变了原始空行或段距");
                if (count != 3) continue;
                ToggleDraftView();
                Require(draft.Text == expected + "续写" && Y(expected.Length) - Y(4) > Y(4) - Y(0),
                    "源码视图未保留连续空行");
                ToggleDraftView();
            }
        }

        void VerifyDraftLineBreaks(bool rendered)
        {
            if (DraftEditor.IsRendered != rendered) TryDraftShortcut(Keys.Control | Keys.E);
            DraftEditor.DocumentText = "第一行";
            DraftEditor.SetSourceSelection(DraftEditor.DocumentText.Length, 0);
            Require(TryDraftShortcut(Keys.Shift | Keys.Enter), "段内回车未被编辑器处理");
            InsertCommit("第二行");
            Require(draft.Text == "第一行\n第二行" && draft.Paragraphs.Count == 1, "Shift+Enter 把同段内容拆开了");
            const string lines = "甲\n乙\n丙";
            foreach (int pos in new[] { 1, 2, 3, 4 })
            {
                DraftEditor.DocumentText = lines;
                DraftEditor.SetSourceSelection(pos, 0);
                int split = lines[pos] == '\n' ? pos + 1 : pos;
                Require(TryDraftShortcut(Keys.Enter) && draft.Text == lines.Insert(split, "\n") &&
                    draft.Paragraphs.Count == 2 && draft.Paragraphs[1].Start == split + 1 &&
                    DraftEditor.SourceSelectionStart == split + 1, "段内换行处拆段多留了空行或光标错位");
                DraftEditor.Undo();
                Require(draft.Text == lines && draft.Paragraphs.Count == 1 &&
                    DraftEditor.SourceSelectionStart == pos && DraftEditor.SourceSelectionLength == 0,
                    "撤销拆段没有还原段内换行和原光标位置");
            }
            DraftEditor.DocumentText = "甲\\\n乙";
            DraftEditor.SetSourceSelection(3, 0);
            Require(TryDraftShortcut(Keys.Enter) && draft.Text == "甲\\\n\n乙", "拆段改写了 Markdown 显式换行标记");
            DraftEditor.DocumentText = "第一行\n第二行";
            DraftEditor.SetSourceSelection(0, 3);
            Require(TryDraftShortcut(Keys.Control | Keys.E) && DraftEditor.DocumentText == draft.Text &&
                DraftEditor.SourceSelectionStart == 0 && DraftEditor.SourceSelectionLength == 3,
                "切换视图改变了回车留下的源码或选区");
            TryDraftShortcut(Keys.Control | Keys.E);
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "回车检查未进入组词状态");
            Require(TryDraftShortcut(Keys.Enter) && lab.Input().Length == 0 && draft.Text == "第一行\n第二行wo",
                "组词时 Enter 未原样上屏键序，或插入了换行 · " + draft.Text);
            Require(TryDraftShortcut(Keys.Enter) && draft.Text == "第一行\n第二行wo\n\n",
                "空闲 Enter 未在源码中留下空行 · " + draft.Text);
            InsertCommit("新段");
            Require(draft.Paragraphs.Count == 2 && draft.AtCaret(DraftEditor.SourceSelectionStart)?.Id == draft.Paragraphs[1].Id,
                "新段文字未进入自己的段落或高亮未跟随");

            DraftEditor.DocumentText = "段内";
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "段内回车检查未进入组词状态");
            Require(TryDraftShortcut(Keys.Shift | Keys.Enter) && lab.Input().Length == 0 && draft.Text == "段内我\n",
                "组词时 Shift+Enter 未确认首选并段内换行 · " + draft.Text);

            DraftEditor.DocumentText = "首行";
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            TryDraftShortcut(Keys.Shift | Keys.Enter);
            TryDraftShortcut(Keys.Shift | Keys.Enter);
            InsertCommit("后文");
            Require(draft.Text == "首行\n\n后文" && draft.Paragraphs.Count == 2,
                "连续 Shift+Enter 应只写入两个换行，正文和重开文件后的分段必须一致");

            foreach (string tail in new[] { "\n后文", "\n\n后文", "  \n\n后文", "\t\n", "" })
            {
                DraftEditor.DocumentText = "甲" + tail;
                DraftEditor.SetSourceSelection(1, 0);
                TryDraftShortcut(Keys.Shift | Keys.Enter);
                Require(draft.Text == "甲\n" + tail && DraftEditor.SourceSelectionStart == 2,
                    "段内换行多写了字符或跳过了新行");
                InsertCommit("乙");
                Require(draft.Text == "甲\n乙" + tail, "换行后输入改变了相邻内容");
            }

            foreach (var key in new[] { Keys.Enter, Keys.Shift | Keys.Enter })
            {
                DraftEditor.DocumentText = "甲\n\n乙";
                DraftEditor.SetSourceSelection(1, 0);
                TryDraftShortcut(key);
                string before = key == Keys.Enter ? "甲\n\n" : "甲\n";
                SendDraftSmokeMessage(editor.Handle, 0x0102, (IntPtr)'>', IntPtr.Zero);
                Require(DraftEditor.SourceSelectionStart == before.Length + 1, "引用光标退到了标记前");
                Require(DraftEditor.GetPositionFromSourceIndex(before.Length + 1).X >
                    DraftEditor.GetPositionFromSourceIndex(before.Length).X, "单独输入大于号时提前隐藏了标记");
                ToggleDraftView();
                ToggleDraftView();
                Require(DraftEditor.SourceSelectionStart == before.Length + 1, "切换视图后引用光标偏移");
                InsertCommit("丙");
                Require(draft.Text == before + ">丙\n\n乙", "首字写到了引用符前");
                TryDraftShortcut(key);
                InsertCommit("丁");
                Require(draft.Text == before + ">丙\n> 丁\n\n乙", "引用没有自动续行");
                TryDraftShortcut(Keys.Enter);
                TryDraftShortcut(Keys.Enter);
                InsertCommit("戊");
                Require(draft.Text == before + ">丙\n> 丁\n\n戊\n\n乙", "空引用退出时改变了相邻段落");
            }
            if (rendered)
            {
                foreach (string before in new[] { "", "甲\n", "甲\n\n" })
                {
                    DraftEditor.DocumentText = before + "\n\n乙";
                    DraftEditor.SetSourceSelection(before.Length, 0);
                    SendDraftSmokeMessage(editor.Handle, 0x0102, (IntPtr)'>', IntPtr.Zero);
                    SendDraftSmokeMessage(editor.Handle, 0x0102, (IntPtr)' ', IntPtr.Zero);
                    Require(DraftEditor.SourceSelectionStart == before.Length + 2 &&
                        DraftEditor.GetPositionFromSourceIndex(before.Length).X ==
                        DraftEditor.GetPositionFromSourceIndex(before.Length + 2).X, "输入空格后引用标记没有收起");
                    SendDraftSmokeMessage(editor.Handle, 0x0100, (IntPtr)Keys.Back, (IntPtr)0x000E0001);
                    Require(draft.Text == before + "\n\n乙" && DraftEditor.SourceSelectionStart == before.Length,
                        "空引用退格改变了换行或移入上一段");
                }
                foreach (var (line, at, expected) in new[]
                {
                    (">乙", 1, "乙"), ("> 乙", 2, "乙"), ("  >   乙", 4, "    乙"),
                    ("> **乙**", 4, "**乙**"), ("> [乙](url)", 0, "[乙](url)")
                })
                {
                    DraftEditor.DocumentText = "甲\n" + line;
                    DraftEditor.SetSourceSelection(2 + at, 0);
                    DraftEditor.ClearUndo();
                    SendDraftSmokeMessage(editor.Handle, 0x0100, (IntPtr)Keys.Back, (IntPtr)0x000E0001);
                    Require(draft.Text == "甲\n" + expected && DraftEditor.SourceSelectionStart >= 2,
                        "取消引用时丢失了相邻格式、原有缩进或前一处换行");
                    DraftEditor.Undo();
                    Require(draft.Text == "甲\n" + line, "撤销取消引用未完整还原源码");
                }
                DraftEditor.DocumentText = "> 甲\n>\n乙";
                bool MarkerVisible() => DraftEditor.GetPositionFromSourceIndex(4).X <
                    DraftEditor.GetPositionFromSourceIndex(5).X;
                Require(MarkerVisible(), "引用外的独立大于号不可见");
                DraftEditor.SetSourceSelection(6, 0);
                InsertCommit("> ");
                Require(!MarkerVisible(), "补齐相邻引用后分隔行没有重新渲染");
                SendDraftSmokeMessage(editor.Handle, 0x0100, (IntPtr)Keys.Back, (IntPtr)0x000E0001);
                Require(draft.Text == "> 甲\n>\n乙" && MarkerVisible(), "取消相邻引用后分隔行没有恢复可编辑状态");
                report("行首大于号等待空格或正文，引用退格保留前段、缩进、行内格式并可撤销");
            }
            foreach (string tail in new[] { "  \n\n乙", " 词", "\t末", "**词**", " **词**" })
            {
                DraftEditor.DocumentText = "甲\n" + tail;
                DraftEditor.SetSourceSelection(2, 0);
                SendDraftSmokeMessage(editor.Handle, 0x0102, (IntPtr)'>', IntPtr.Zero);
                Require(DraftEditor.SourceSelectionStart == 3, "右侧已有空白或标记时光标退到了引用符前");
                SendDraftSmokeMessage(editor.Handle, 0x0102, (IntPtr)' ', IntPtr.Zero);
                ToggleDraftView();
                ToggleDraftView();
                foreach (char key in "wo ") DispatchEditorCharacter(key);
                Require(draft.Text == "甲\n> 我" + tail, "引用内上屏破坏了标记或相邻内容");
            }
            DraftEditor.DocumentText = "甲\n>\\\n\n乙";
            DraftEditor.SetSourceSelection(3, 0);
            InsertCommit("丙");
            Require(draft.Text == "甲\n>丙\\\n\n乙", "已有换行标记抢占了引用的输入位置");
            DraftEditor.DocumentText = "甲 > 乙";
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            TryDraftShortcut(Keys.Enter);
            Require(draft.Text == "甲 > 乙\n\n", "行内大于号被续成了引用");
        }

        void VerifyDraftCopyLineBreaks()
        {
            const string first = "首行\n\\\n段内\\\n路径 C:\\\\\n段尾\\";
            const string second = "末段 \\";
            const string renderedFirst = "首行\r\n\r\n段内\r\n路径 C:\\\\\r\n段尾";
            string notes = first + "\n\n" + second;
            DraftEditor.DocumentText = notes;
            CopyDraftParagraph(draft.Paragraphs[0].Id);
            Require(clipboard == renderedFirst, "复制段落带出了换行标记或删除了实际反斜杠");
            draft.Selected.Clear();
            draft.Selected.Add(draft.Paragraphs[1].Id);
            DraftEditor.SetSourceSelection(0, notes.Length);
            Require(TryDraftShortcut(Keys.Control | Keys.C) && clipboard == renderedFirst + "\r\n\r\n" + second &&
                DraftEditor.DocumentText == notes, "Ctrl+C 未优先复制正文选区，或改变了软换行、实际反斜杠和原文");

            draft.Selected.Add(draft.Paragraphs[0].Id);
            CopyDraftSelection();
            Require(clipboard == renderedFirst + "\r\n\r\n" + second, "批量复制段落带出了换行标记");
            draft.Selected.Clear();

            TryDraftShortcut(Keys.Control | Keys.E);
            CopyDraftParagraph(draft.Paragraphs[0].Id);
            Require(clipboard == first.Replace("\n", "\r\n"), "源码复制删除了 Markdown 换行标记");
            TryDraftShortcut(Keys.Control | Keys.E);
        }

        void VerifyClickBelowDocument(bool rendered)
        {
            if (DraftEditor.IsRendered != rendered) TryDraftShortcut(Keys.Control | Keys.E);
            const string note = "# 最后一行";
            DraftEditor.DocumentText = note;
            DraftEditor.RestoreViewport(Point.Empty);
            int x = DraftEditor.ClientSize.Width / 2;
            int y = DraftEditor.GetPositionFromSourceIndex(note.Length).Y;
            Point beside = new Point(x, y + 2);
            Point below = new Point(x, DraftEditor.ClientSize.Height - 12);
            Require(below.Y > beside.Y, "文末留白验收的窗口太小");
            Click(beside, beside);
            Require(draft.Text == note, "点击最后一行旁边插入了新段");
            const string unfinished = "还在输入的这段话";
            DraftEditor.DocumentText = unfinished;
            DraftEditor.SetSourceSelection(2, 0);
            int lineHeight = DraftEditor.WritingLineHeight;
            Point near = new Point(x / 8, DraftEditor.GetPositionFromSourceIndex(unfinished.Length).Y +
                lineHeight + DraftEditor.WritingContinueHeight / 2);
            Click(near, near);
            Require(draft.Text == unfinished && DraftEditor.SourceSelectionStart == unfinished.Length &&
                DraftEditor.SourceSelectionLength == 0, "末行下方的留白没有定位到段尾");
            InsertCommit("续写");
            Require(draft.Text == unfinished + "续写", "单击末行附近后输入未接在原段末尾");
            DraftEditor.DocumentText = note;
            Click(below, beside);
            Require(draft.Text == note, "拖选时插入了新段");

            DraftEditor.DocumentText = "";
            Click(below, below);
            Require(draft.Text == "", "空文档点击留白时新增了空行");
            DraftEditor.DocumentText = note;
            Click(below, below);
            Require(draft.Text == note + "\n\n" && DraftEditor.SourceSelectionStart == draft.Text.Length,
                $"点击文末留白未在下一段落下光标 · 正文长度 {draft.Text.Length} · 光标 {DraftEditor.SourceSelectionStart} · 修饰键 {ModifierKeys}");
            Click(below, below);
            Require(draft.Text == note + "\n\n", "连点留白重复添加了段落");
            InsertCommit("续写");
            Require(draft.Text == note + "\n\n续写" && draft.Paragraphs.Count == 2,
                "在文末留白点击后输入未进入新段");

            DraftEditor.DocumentText = note + "\n";
            Click(below, below);
            Require(draft.Text == note + "\n\n", "文末已有换行时未复用该换行");

            foreach (var sample in new[] { "正文\n\n", "", "正文" })
            {
                DraftEditor.DocumentText = sample;
                DraftEditor.Focus();
                int end = sample.Length;
                DraftEditor.SetSourceSelection(end, 0);
                DraftEditor.Refresh();
                int width = DraftEditor.PaintedCaret.Width;
                Require(width > 0, "段尾没有可见的输入光标");
                var at = DraftEditor.GetPositionFromSourceIndex(end);
                at.Offset(12, DraftEditor.WritingLineHeight / 2);
                Click(at, at);
                Send(0x0203, 1, at);
                Send(0x0202, 0, at);
                DraftEditor.Refresh();
                // The final paragraph mark is selectable even though it is
                // not part of the document string or SelectedText.
                Require(SendDraftSmokeMessage(DraftEditor.Handle, 0x0442, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero &&
                    DraftEditor.SourceSelectionStart == end && DraftEditor.SourceSelectionLength == 0 &&
                    DraftEditor.PaintedCaret.IsEmpty, "双击段尾时把段落结束符的选区画成了粗光标");
                DraftEditor.SetSourceSelection(end, 0);
                DraftEditor.Refresh();
                Require(DraftEditor.PaintedCaret.Width == width && draft.Text == sample,
                    "取消段尾选区后没有恢复正常宽度的光标，或修改了原文");
            }

            if (rendered)
            {
                const string code = "```text\n    最后一行代码\n```";
                DraftEditor.DocumentText = code;
                Point nearCode = new Point(x, DraftEditor.GetPositionFromSourceIndex(code.Length).Y + DraftEditor.WritingLineHeight);
                Click(nearCode, nearCode);
                Require(draft.Text == code && DraftEditor.SourceSelectionStart == code.LastIndexOf('\n'),
                    "近处续写会破坏隐藏的结束围栏");
                Click(below, below);
                Require(draft.Text == code + "\n\n", "点击文末代码块下方未能在围栏外追加新段");
            }

            void Click(Point down, Point up)
            {
                Require(SetKeyboardState(new byte[256]), "无法初始化鼠标验收的键盘状态");
                Send(0x0201, 1, down);
                if (down != up) Send(0x0200, 1, up);
                Send(0x0202, 0, up);
            }

            void Send(int message, int buttons, Point at) =>
                SendDraftSmokeMessage(DraftEditor.Handle, message, (IntPtr)buttons, (IntPtr)((at.Y << 16) | at.X));
        }

        void VerifyRenderedParagraphSelection()
        {
            const string note = "前段\n \t\n中间第一行\n中间第二行\n\n后段";
            int firstGap = note.IndexOf('\n');
            int middleStart = note.IndexOf("中间", StringComparison.Ordinal);
            int middleEnd = note.IndexOf("\n\n后段", StringComparison.Ordinal);
            int lastStart = note.IndexOf("后段", StringComparison.Ordinal);
            DraftEditor.DocumentText = note;
            DraftEditor.Select(firstGap, lastStart - firstGap);
            Require(DraftEditor.SourceSelectionStart == middleStart &&
                DraftEditor.SourceSelectionLength == middleEnd - middleStart,
                "渲染选区仍保留相邻段落的分隔空行");
            DraftEditor.Select(firstGap, 1);
            Require(DraftEditor.SourceSelectionStart == middleStart && DraftEditor.SourceSelectionLength == 0,
                "渲染模式仍可仅选中段落分隔符");
            const int SetNativeSelection = 0x00B1;
            SendDraftSmokeMessage(DraftEditor.Handle, SetNativeSelection, (IntPtr)middleStart, (IntPtr)firstGap);
            Require(DraftEditor.SourceSelectionStart == firstGap && DraftEditor.SourceSelectionLength == 0,
                "反向选择分隔空行没有回到上一段末尾");
            DraftEditor.Select(0, note.Length);
            Require(DraftEditor.SourceSelectionLength == note.Length, "跨段全选丢失内部段落边界");

            TryDraftShortcut(Keys.Control | Keys.E);
            DraftEditor.Select(firstGap, lastStart - firstGap);
            Require(DraftEditor.SourceSelectionStart == firstGap &&
                DraftEditor.SourceSelectionLength == lastStart - firstGap,
                "源码模式丢失选区两端的原始空行");
            TryDraftShortcut(Keys.Control | Keys.E);
            Require(DraftEditor.SourceSelectionStart == middleStart &&
                DraftEditor.SourceSelectionLength == middleEnd - middleStart,
                "切回渲染时仍选中段落分隔空行");
        }

        void VerifyPunctuationSelection()
        {
            const string sample = "甲乙，丙丁。abc,def!";
            DraftEditor.DocumentText = sample;
            foreach (bool rendered in new[] { false, true })
            {
                if (DraftEditor.IsRendered != rendered) ToggleDraftView();
                DraftEditor.RestoreViewport(Point.Empty);
                for (int i = 0; i < sample.Length; i++)
                {
                    if (!char.IsPunctuation(sample[i])) continue;
                    Extend(i, i + 1);
                    Extend(i + 1, i);
                }
            }

            void Extend(int anchor, int end)
            {
                // Extend through RichEdit's own mouse hit testing, not EM_SETSEL.
                DraftEditor.SetSourceSelection(anchor, 0);
                Point point = DraftEditor.GetPositionFromSourceIndex(end);
                IntPtr at = (IntPtr)(((point.Y + DraftEditor.WritingLineHeight / 2) << 16) | point.X);
                const int shift = 4, left = 1;
                SendDraftSmokeMessage(DraftEditor.Handle, 0x0201, (IntPtr)(shift | left), at);
                SendDraftSmokeMessage(DraftEditor.Handle, 0x0202, (IntPtr)shift, at);
                int start = DraftEditor.SourceSelectionStart, length = DraftEditor.SourceSelectionLength;
                int expected = Math.Min(anchor, end);
                Require(start == expected && length == 1 && DraftEditor.SourceForCopy(start, length) == sample[expected].ToString(),
                    $"标点选区不准确 · {anchor} → {end} 得到 {start}+{length}");
            }
        }

        void VerifyDraftProposalShortcut()
        {
            DraftEditor.DocumentText = "旧首。坏稿。旧尾。";
            long staleSequence = ++draftProposalSequence;
            long firstSequence = ++draftProposalSequence;
            long secondSequence = ++draftProposalSequence;
            draft.Reviews.Add(new() { Start = 6, Length = 2, ProposalSource = "旧尾", Proposal = "新尾", ProposalSequence = secondSequence });
            draft.Reviews.Add(new() { Start = 3, Length = 2, ProposalSource = "原稿", Proposal = "好稿", ProposalSequence = staleSequence });
            draft.Reviews.Add(new() { Start = 0, Length = 2, ProposalSource = "旧首", Proposal = "新首", ProposalSequence = firstSequence });
            DraftEditor.SetSourceSelection(7, 0);
            Require(NextDraftProposal()?.Start == 6, "光标所在句未优先得到确认");
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            Require(PressDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == "新首。坏稿。旧尾。",
                "F9 未跳过失效建议，或未优先应用最早出现的有效建议");
            Require(PressDraftShortcut(DefaultCloudApplyShortcut, repeated: true) && draft.Text == "新首。坏稿。旧尾。",
                "长按应用快捷键意外确认了第二条建议");
            const Keys custom = Keys.Control | Keys.Shift | Keys.J;
            ApplyDraftCloudShortcuts(DefaultCloudReviewShortcut, DefaultCloudUndoShortcut, custom);
            Require(!TryDraftShortcut(DefaultCloudApplyShortcut) && PressDraftShortcut(custom) && draft.Text == "新首。坏稿。新尾。",
                "改键后未应用下一条建议，或旧键位仍在触发");
            ApplyDraftCloudShortcuts(DefaultCloudReviewShortcut, DefaultCloudUndoShortcut, DefaultCloudApplyShortcut);
        }

        async Task VerifyDraftReviewMarkerViewport()
        {
            string prefix = string.Concat(Enumerable.Repeat("用于滚动位置验证的段落。\n\n", 80));
            const string sentence = "最后一条建议。";
            DraftEditor.DocumentText = prefix + sentence;
            DraftEditor.SetSourceSelection(0, 0);
            DraftEditor.ScrollToCaret();
            var item = new TrialDraftSession.Review
            {
                Start = prefix.Length, Length = sentence.Length - 1, ProposalSource = sentence[..^1],
                Proposal = "最后一个建议", ProposalSequence = ++draftProposalSequence
            };
            draft.Reviews.Add(item);
            QueueDraftChrome();
            await WaitUntil(() => !draftReviewMarkers.Any(marker => marker.Visible && marker.Item == item));

            DraftEditor.SetSourceSelection(DraftEditor.TextLength, 0);
            DraftEditor.ScrollWritingViewport(DraftEditor.WritingScrollMaximum);
            QueueDraftChrome();
            await WaitUntil(() => draftReviewMarkers.Any(marker => marker.Visible && marker.Item == item));
            var marker = draftReviewMarkers.Single(control => control.Visible && control.Item == item);
            Point anchor = DraftEditor.GetPositionFromSourceIndex(item.Start + 3);
            Require(marker.Text == "个" && marker.Left - DraftEditor.Left <= anchor.X + DraftEditor.WritingLineHeight &&
                marker.Right - DraftEditor.Left >= anchor.X, "建议气泡没有跟随对应的字");
            item.Proposal = "最前一份建议";
            QueueDraftChrome();
            await WaitUntil(() => draftReviewMarkers.Count(control => control.Visible && control.Item == item) == 2);
            var bubbles = draftReviewMarkers.Where(control => control.Visible && control.Item == item).ToArray();
            Require(bubbles[0].Text == "前" && bubbles[1].Text == "份" && !bubbles[0].Bounds.IntersectsWith(bubbles[1].Bounds),
                "同一句的多处修改没有分别显示");
            Require(TryDraftShortcut(Keys.Escape) && NextDraftProposal() == item, "收起预览不应丢弃建议");
            Require(PressDraftShortcut(DefaultCloudApplyShortcut) && draft.Text.EndsWith("最前一份建议。", StringComparison.Ordinal),
                "应用快捷键没有同时确认句内两处改动");

            DraftEditor.SetSourceSelection(0, 0);
            DraftEditor.ScrollToCaret();
            QueueDraftChrome();
            await WaitUntil(() => !draftReviewMarkers.Any(control => control.Visible && control.Item == item));
            draft.Reviews.Remove(item);
        }

        bool PressDraftShortcut(Keys shortcut, bool repeated = false)
        {
            var keyboard = new byte[256];
            Require(GetKeyboardState(keyboard), "无法读取快捷键验收的键盘状态");
            // Synthesize just the requested chord, independent of keys held on the desktop.
            var held = new byte[256];
            held[(int)Keys.ControlKey] = (shortcut & Keys.Control) != 0 ? (byte)0x80 : (byte)0;
            held[(int)Keys.ShiftKey] = (shortcut & Keys.Shift) != 0 ? (byte)0x80 : (byte)0;
            held[(int)Keys.Menu] = (shortcut & Keys.Alt) != 0 ? (byte)0x80 : (byte)0;
            try
            {
                Require(SetKeyboardState(held), "无法模拟编辑器快捷键");
                int parameters = 1 | (repeated ? 1 << 30 : 0);
                var message = Message.Create(DraftEditor.Handle, 0x0100, (IntPtr)(shortcut & Keys.KeyCode), (IntPtr)parameters);
                return DraftEditor.PreProcessMessage(ref message);
            }
            finally { SetKeyboardState(keyboard); }
        }

        void VerifyDraftNativeShortcuts()
        {
            const string sample = "甲乙\n\n丙丁";
            var document = DraftEditor;
            document.DocumentText = sample;
            Keys[] commands = { Keys.L, Keys.R, Keys.J, Keys.D1, Keys.D2, Keys.D5,
                Keys.Oemplus, Keys.Shift | Keys.Oemplus, Keys.I, Keys.Shift | Keys.I };
            foreach (bool rendered in new[] { true, false })
            {
                document.ClearUndo();
                foreach (int length in new[] { 0, 4 })
                {
                    document.SetSourceSelection(1, length);
                    foreach (Keys key in commands)
                    {
                        Keys chord = Keys.Control | key;
                        Require(PressDraftShortcut(chord) && PressDraftShortcut(chord, repeated: true) &&
                            document.SourceSelectionStart == 1 && document.SourceSelectionLength == length &&
                            document.DocumentText == sample && !document.CanUndo && document.IsRendered == rendered,
                            $"原生格式快捷键未拦截或改变了正文、选区或撤销记录 · {ShortcutLabel(chord)}");
                    }
                }
                Require(PressDraftShortcut(Keys.Control | Keys.E) && document.IsRendered != rendered &&
                    document.DocumentText == sample, "拦截原生对齐时影响了 Ctrl+E");
            }
        }

        void VerifyDraftSelectAll()
        {
            const string note = "\n\n前段\n\n**中段** 🙂\n段内第二行\n\n后段\n\n";
            DraftEditor.DocumentText = note;
            var middle = draft.Paragraphs[1];
            var keys = new byte[256];
            Require(GetKeyboardState(keys), "无法读取全选测试的键盘状态");
            byte[] held = (byte[])keys.Clone();
            held[(int)Keys.ControlKey] |= 0x80;
            try
            {
                Require(SetKeyboardState(held), "无法模拟 Ctrl+A");
                foreach (bool rendered in new[] { true, false })
                {
                    if (DraftEditor.IsRendered != rendered) ToggleDraftView();
                    DraftEditor.SetSourceSelection(middle.Start + 2, 2);
                    Require(PressSelectAll() && DraftEditor.SourceSelectionStart == middle.Start &&
                        DraftEditor.SourceSelectionLength == middle.Length, "Ctrl+A 未从部分选区扩展到当前段");
                    Require(PressSelectAll(repeated: true) && DraftEditor.SourceSelectionLength == middle.Length,
                        "长按 Ctrl+A 时直接选中了全文");
                    Require(PressSelectAll() && DraftEditor.SourceSelectionStart == 0 &&
                        DraftEditor.SourceSelectionLength == note.Length, "第二次 Ctrl+A 未完整选中文档");
                    Require(PressSelectAll() && DraftEditor.SourceSelectionLength == note.Length, "全文选中后再次按键缩回了段选区");
                    DraftEditor.SetSourceSelection(middle.Start, middle.Length);
                    Require(PressSelectAll() && DraftEditor.SourceSelectionLength == note.Length, "手动选中整段后无法升级到全文");
                }
                DraftEditor.SetSourceSelection(middle.Start - 1, 0);
                Require(PressSelectAll() && DraftEditor.SourceSelectionStart == middle.Start &&
                    DraftEditor.SourceSelectionLength == middle.Length, "段间空行没有先选中下一段");
            }
            finally
            {
                SetKeyboardState(keys);
                if (!DraftEditor.IsRendered) ToggleDraftView();
            }

            bool PressSelectAll(bool repeated = false)
            {
                const int keyDown = 0x0100;
                int parameters = 1 | (repeated ? 1 << 30 : 0);
                var message = Message.Create(DraftEditor.Handle, keyDown, (IntPtr)Keys.A, (IntPtr)parameters);
                return DraftEditor.PreProcessMessage(ref message);
            }
        }

        void VerifyDraftDownAtDocumentEnd()
        {
            const string note = "第一行文字\n第二行文字\n最后一行还没有结束。";
            foreach (bool rendered in new[] { true, false })
            {
                if (DraftEditor.IsRendered != rendered) ToggleDraftView();
                DraftEditor.DocumentText = note;
                DraftEditor.SetSourceSelection(2, 0);
                PressDown();
                Require(DraftEditor.GetLineFromCharIndex(DraftEditor.SourceSelectionStart) == 1, "↓ 提前跳过了中间行");
                PressDown();
                Require(DraftEditor.GetLineFromCharIndex(DraftEditor.SourceSelectionStart) == 2 &&
                    DraftEditor.SourceSelectionStart < note.Length, "↓ 没有先按列移动到最后一行");
                PressDown();
                Require(DraftEditor.SourceSelectionStart == note.Length, "在末行按 ↓ 没有到全文末尾");
                SendDraftSmokeMessage(DraftEditor.Handle, 0x0100, (IntPtr)Keys.Right, (IntPtr)0x014D0001);
                Require(draft.Text == note && DraftEditor.SourceSelectionStart == note.Length, "文末右键改变了内容");
                PressDown();
                PressDown();
                Require(draft.Text == note + "\n\n" && DraftEditor.SourceSelectionStart == note.Length + 2,
                    "文末下键未进入新逻辑段，或长按产生了额外空行");
                DraftEditor.Undo();
                Require(draft.Text == note, "文末下键新段无法一次撤销");
                foreach (string tail in new[] { "", "\n", "\n\n", "\n\n\n" })
                {
                    DraftEditor.DocumentText = note + tail;
                    DraftEditor.SetSourceSelection(note.Length - 2, 0);
                    PressDown();
                    Require(DraftEditor.SourceSelectionStart == note.Length && draft.Text == note + tail,
                        "末行行中按 ↓ 越过了正文行尾");
                    SendDraftSmokeMessage(DraftEditor.Handle, 0x0100, (IntPtr)Keys.Down, (IntPtr)0x41500001);
                    Require(DraftEditor.SourceSelectionStart == note.Length && draft.Text == note + tail,
                        "按住 ↓ 越过了行尾或插入了新段");
                    PressDown();
                    Require(draft.Text == note + tail.PadRight(2, '\n') && DraftEditor.SourceSelectionStart == draft.Text.Length,
                        "行尾再按 ↓ 未正确复用已有段距");
                }
                DraftEditor.DocumentText = note + "\n";
                DraftEditor.SetSourceSelection(draft.Text.Length, 0);
                PressDown();
                PressDown();
                InsertCommit("新段");
                Require(draft.Text == note + "\n\n新段" && draft.Paragraphs.Count == 2 &&
                    draft.Paragraphs[1].Start == note.Length + 2, "文末已有单换行时下键没有正确补齐分段");
                foreach (string sample in new[] { "", "~~~\ncode" })
                {
                    DraftEditor.DocumentText = sample;
                    DraftEditor.SetSourceSelection(sample.Length, 0);
                    PressDown();
                    PressDown();
                    Require(draft.Text == (sample.Length == 0 ? "" : sample + "\n"),
                        "文末下键在空文档或代码块内意外分段");
                }

                string wrapped = new string('字', 220) + "末尾🙂";
                DraftEditor.DocumentText = wrapped;
                int lastLine = DraftEditor.GetLineFromCharIndex(wrapped.Length);
                Require(lastLine > 1, "折行验收文本没有跨越多行");
                int precedingLine = DraftEditor.GetFirstCharIndexFromLine(lastLine - 1);
                DraftEditor.SetSourceSelection(precedingLine, 0);
                PressDown();
                Require(DraftEditor.GetLineFromCharIndex(DraftEditor.SourceSelectionStart) == lastLine &&
                    DraftEditor.SourceSelectionStart < wrapped.Length, "↓ 跳过了最后一条自动折行");
                PressDown();
                Require(DraftEditor.SourceSelectionStart == wrapped.Length, "在最后一条自动折行按 ↓ 没有到文末");
            }
            ToggleDraftView();
            DraftEditor.DocumentText = note;
            int caret = note.LastIndexOf('\n') + 2;
            DraftEditor.SetSourceSelection(caret, 0);
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "候选导航验收未进入组词状态");
            PressDown();
            Require(DraftEditor.SourceSelectionStart == caret && lab.Input() == "wo", "末行的 ↓ 抢占了输入法候选导航");
            CancelComposition();

            void PressDown() => SendDraftSmokeMessage(DraftEditor.Handle, 0x0100, (IntPtr)Keys.Down, (IntPtr)0x01500001);
        }

        void VerifyDraftArrowNavigation()
        {
            const string sample = "甲乙，数值1,234.50？！” 丙丁。\n段内换行\n\n下一段。";
            DraftEditor.DocumentText = sample;
            DraftEditor.SetSourceSelection(1, 0);
            Move(Keys.Right, sample.IndexOf('数'));
            Move(Keys.Right, sample.IndexOf('丙'));
            Move(Keys.Left, sample.IndexOf('数'));
            Move(Keys.Down, sample.IndexOf('下'));
            Move(Keys.Left, sample.IndexOf('段'));
            Move(Keys.Up, 0);
            Move(Keys.Down, sample.IndexOf('下'));
            Move(Keys.Down, sample.Length);
            Move(Keys.Up, sample.IndexOf('下'));
            Move(Keys.Up, 0);
            Require(draft.Text == sample, "分句和逻辑段导航改写了原文");
            foreach (char c in "wo") Require(DispatchEditorCharacter(c), "方向键验收未进入组词状态");
            Move(Keys.Right, 0);
            Move(Keys.Down, 0);
            Require(lab.Input() == "wo", "Ctrl 方向键丢失未上屏的输入");
            CancelComposition();
            ToggleDraftView();
            Require(!TryDraftArrowNavigation(Keys.Right) && !TryDraftArrowNavigation(Keys.Down), "源码导航被接管");
            ToggleDraftView();
            DraftEditor.DocumentText = "~~~\nabc def\n~~~";
            DraftEditor.SetSourceSelection(5, 0);
            Require(!TryDraftArrowNavigation(Keys.Right), "代码内按词移动被接管");

            void Move(Keys key, int expected)
            {
                var e = new KeyEventArgs(Keys.Control | key);
                EditorKeyDown(DraftEditor, e);
                Require(e.SuppressKeyPress && DraftEditor.SourceSelectionStart == expected &&
                    DraftEditor.SourceSelectionLength == 0, $"Ctrl+{key} 未停在预期的分句或段落位置");
            }
        }

        void VerifyEditableBlankParagraph()
        {
            const string note = "前段\n\n后段";
            const string withBlank = "前段\n\n\n\n后段";
            DraftEditor.DocumentText = note;
            DraftEditor.SetSourceSelection(2, 0);
            Require(TryDraftShortcut(Keys.Enter) && draft.Text == withBlank && DraftEditor.SourceSelectionStart == 4,
                "在两段之间按回车没有把光标放进新段");
            for (int i = 0; i < 3; i++) TryDraftShortcut(Keys.Enter);
            Require(draft.Text == withBlank && DraftEditor.SourceSelectionStart == 4,
                "继续在两段之间的空段按回车增加了空行或移动了光标");
            int editingHeight = DraftEditor.GetPositionFromSourceIndex(5).Y - DraftEditor.GetPositionFromSourceIndex(4).Y;
            PressBackspace();
            Require(draft.Text == note && DraftEditor.SourceSelectionStart == 2,
                $"删除中间插入的空段时改变了后面段落的分隔 · 正文长度 {draft.Text.Length} · 光标 {DraftEditor.SourceSelectionStart} · 修饰键 {ModifierKeys}");
            DraftEditor.Undo();
            Require(draft.Text == withBlank, "撤销退格没有恢复中间插入的空段");
            DraftEditor.Select(6, 0);
            int dividerHeight = DraftEditor.GetPositionFromSourceIndex(5).Y - DraftEditor.GetPositionFromSourceIndex(4).Y;
            Require(editingHeight > dividerHeight, "新段落的编辑行仍使用分隔空行的行高");

            DraftEditor.DocumentText = note;
            InsertDraftParagraph(0, before: false);
            Require(draft.Text == withBlank && DraftEditor.SourceSelectionStart == 4 &&
                DraftEditor.GetPositionFromSourceIndex(5).Y - DraftEditor.GetPositionFromSourceIndex(4).Y == editingHeight,
                "直接插段后，光标位置或编辑行高不正确");
            InsertCommit("新段");
            Require(draft.Text == "前段\n\n新段\n\n后段", "在新空白段输入时写到了其他段");

            DraftEditor.DocumentText = "前段";
            DraftEditor.SetSourceSelection(2, 0);
            TryDraftShortcut(Keys.Enter);
            for (int i = 0; i < 3; i++) TryDraftShortcut(Keys.Enter);
            Require(draft.Text == "前段\n\n" && DraftEditor.SourceSelectionStart == 4,
                "文末的空段没有保留一个可写位置");
            PressBackspace();
            Require(draft.Text == "前段" && DraftEditor.SourceSelectionStart == 2,
                "文末空段退格没有一次回到上一段末尾");
            DraftEditor.Undo();
            Require(draft.Text == "前段\n\n", "撤销空段退格没有恢复整处分段");

            DraftEditor.DocumentText = "前段\n \t\n\n后段";
            DraftEditor.SetSourceSelection(draft.Text.IndexOf('后'), 0);
            PressBackspace();
            Require(draft.Text == "前段后段" && DraftEditor.SourceSelectionStart == 2,
                "现有段首退格留下了空行或移动了合并位置");

            DraftEditor.DocumentText = "段内\n换行";
            DraftEditor.SetSourceSelection(3, 0);
            Require(DraftEditor.ParagraphBreakLengthBeforeCaret() == 0, "段内普通换行被当成段落分隔");

            TryDraftShortcut(Keys.Control | Keys.E);
            DraftEditor.DocumentText = "前段";
            DraftEditor.SetSourceSelection(2, 0);
            TryDraftShortcut(Keys.Enter);
            TryDraftShortcut(Keys.Enter);
            Require(draft.Text == "前段\n\n\n\n" && DraftEditor.ParagraphBreakLengthBeforeCaret() == 0,
                "源码里的原始空行编辑被渲染行为拦截");
            TryDraftShortcut(Keys.Control | Keys.E);

            void PressBackspace()
            {
                Require(SetKeyboardState(new byte[256]), "无法初始化退格验收的键盘状态");
                SendDraftSmokeMessage(DraftEditor.Handle, 0x0100, (IntPtr)Keys.Back, IntPtr.Zero);
            }
        }

        async Task VerifyMiddleParagraphDeletion()
        {
            const string initial = "## 标题\n\n前段\n\n中\n\n后段\n续行\n\n末段";
            const string cleared = "## 标题\n\n前段\n\n\n\n后段\n续行\n\n末段";
            const string removed = "## 标题\n\n前段\n\n后段\n续行\n\n末段";
            Require(SetKeyboardState(new byte[256]), "无法初始化段落删除的键盘状态");
            foreach (var (key, highlight) in new[] { (Keys.Back, false), (Keys.Delete, false),
                (Keys.Back, true), (Keys.None, true) })
            {
                DraftEditor.DocumentText = initial;
                var middle = draft.Paragraphs[2];
                var ids = draft.Paragraphs.Where(p => p.Id != middle.Id).Select(p => p.Id).ToArray();
                DraftEditor.SetSourceSelection(middle.Start, middle.Length);
                var review = new TrialDraftSession.Review { Start = draft.Paragraphs[^1].Start, Length = 2 };
                if (highlight)
                {
                    review.Highlights.Add((0, 1));
                    draft.Reviews.Add(review);
                    QueueDraftChrome();
                }
                await WaitUntil(() => !draftChromePending);
                int gap = Y(middle.Start) - Y(draft.Paragraphs[1].Start);
                if (key == Keys.None) DeleteDraftParagraph(middle.Id);
                else
                {
                    Press(Keys.Delete);
                    Require(draft.Text == cleared, "清空中段时误删相邻分隔");
                    await WaitUntil(() => !draftChromePending);
                    Press(key);
                }
                await WaitUntil(() => !draftChromePending);
                Require(draft.Text == removed && draft.Paragraphs.Select(p => p.Id).SequenceEqual(ids),
                    "移除中段后相邻正文或段落编号改变");
                Require(Y(draft.Paragraphs[2].Start) - Y(draft.Paragraphs[1].Start) == gap,
                    "移除中段后正文误用了分隔空行高度");
                Require(!highlight || review.Start == draft.Paragraphs[^1].Start, "中段删除后高亮位置错误");
                for (int i = 0; i < 3; i++)
                {
                    var paragraph = draft.Paragraphs[i];
                    int top = Y(paragraph.Start), bottom = Y(removed.IndexOf('\n', paragraph.Start) + 1);
                    int center = DraftEditor.Top + top + (bottom - top + 1) / 2;
                    Require(draftChrome.ParagraphToolsAt(i, paragraph.Id, center),
                        $"删除中段后第 {i + 1} 段的复制或菜单位置错误 · {key} · 高亮 {highlight}");
                }
                DraftEditor.Undo();
                Require(draft.Text == (key == Keys.None ? initial : cleared), "无法撤销中间段落删除");
                draft.Reviews.Remove(review);
            }

            int Y(int index) => DraftEditor.GetPositionFromSourceIndex(index).Y;
            void Press(Keys key) => SendDraftSmokeMessage(DraftEditor.Handle, 0x0100, (IntPtr)key, IntPtr.Zero);
        }

        void VerifyDraftDashInput()
        {
            const int CharMessage = 0x0102;
            void TypeUnderscore() => SendDraftSmokeMessage(editor.Handle, CharMessage, (IntPtr)'_', IntPtr.Zero);

            DraftEditor.DocumentText = "甲乙";
            DraftEditor.SetSourceSelection(1, 0);
            TypeUnderscore();
            Require(draft.Text == "甲──乙" && DraftEditor.SourceSelectionStart == 3 && lab.Input().Length == 0,
                "中文破折号未按小鹤方案写入正文 · " + draft.Text);
            DraftEditor.Undo();
            Require(draft.Text == "甲乙", "一次撤销未完整移除破折号");

            DraftEditor.DocumentText = "";
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "破折号前未进入组词");
            string first = CandidateEntries()[0].Text;
            TypeUnderscore();
            Require(draft.Text == first + "──" && lab.Input().Length == 0, "破折号未与在编候选一起上屏");

            foreach (string sample in new[] { "`ab`", "```\nab\n```", "$ab$", "[ab](url)" })
            {
                DraftEditor.DocumentText = sample;
                int at = sample.IndexOf("ab", StringComparison.Ordinal) + 1;
                DraftEditor.SetSourceSelection(at, 0);
                TypeUnderscore();
                Require(draft.Text == sample.Insert(at, "_"), "代码、公式或链接中的下划线未原样写入 · " + draft.Text);
            }
            // The rendered view hides the destination and moves the caret past the link.
            ToggleDraftView();
            DraftEditor.DocumentText = "[链接](ab)";
            DraftEditor.SetSourceSelection(6, 0);
            TypeUnderscore();
            Require(draft.Text == "[链接](a_b)", "源码下划线被替换");
            ToggleDraftView();
        }

        void VerifyDraftEnglishInput()
        {
            const int KeyDownMessage = 0x0100, KeyUpMessage = 0x0101, CharMessage = 0x0102;
            const int ShiftDownState = 0x002A0001, ShiftUpState = unchecked((int)0xC02A0001);
            const string english = "Hello, WORLD! 4_2";
            DraftEditor.DocumentText = "";
            SendDraftSmokeMessage(editor.Handle, KeyDownMessage, (IntPtr)Keys.ShiftKey, (IntPtr)ShiftDownState);
            TryDraftShortcut(Keys.Control | Keys.Shift | Keys.C);
            SendDraftSmokeMessage(editor.Handle, KeyUpMessage, (IntPtr)Keys.ShiftKey, (IntPtr)ShiftUpState);
            Require(!lab.GetOption("ascii_mode"), "Shift 组合键意外切换到英文");
            foreach (char key in "wo") Require(DispatchEditorCharacter(key), "英文切换前没有待上屏内容");
            TapShift();
            Require(lab.GetOption("ascii_mode") && lab.Input().Length == 0 && draft.Text == "wo",
                $"单按 Shift 没有原样提交在编字母并进入英文模式 · 英文 {lab.GetOption("ascii_mode")} · 键序「{lab.Input()}」· 正文「{draft.Text}」");
            foreach (char key in english) SendDraftSmokeMessage(editor.Handle, CharMessage, (IntPtr)key, IntPtr.Zero);
            Require(draft.Text == "wo" + english && lab.Input().Length == 0,
                "英文没有通过原生编辑框正常写入 · " + draft.Text);
            TapShift();
            Require(!lab.GetOption("ascii_mode") && DispatchEditorCharacter('w') && lab.Input() == "w",
                "再次单按 Shift 没有返回中文输入");
            SendNavigation(EscapeKey);

            void TapShift()
            {
                SendDraftSmokeMessage(editor.Handle, KeyDownMessage, (IntPtr)Keys.ShiftKey, (IntPtr)ShiftDownState);
                SendDraftSmokeMessage(editor.Handle, KeyUpMessage, (IntPtr)Keys.ShiftKey, (IntPtr)ShiftUpState);
            }
        }

        void VerifyDraftCapsLockInput()
        {
            const int KeyDownMessage = 0x0100, KeyUpMessage = 0x0101, CharMessage = 0x0102;
            const int CapsDownState = 0x003A0001, CapsUpState = unchecked((int)0xC03A0001);
            const string literal = "ABCd, 4_2!";
            var previousKeys = new byte[256];
            Require(GetKeyboardState(previousKeys), "无法读取验收窗口的键盘状态");
            var keys = (byte[])previousKeys.Clone();
            try
            {
                DraftEditor.DocumentText = "";
                SetCapsLock(true);
                Require(draftLanguageButton.Text == "大写", "状态栏没有显示大写锁定");
                foreach (char key in literal[..3]) SendDraftSmokeMessage(editor.Handle, CharMessage, (IntPtr)key, IntPtr.Zero);
                Require(draft.Text == "ABC" && lab.Input().Length == 0,
                    $"大写字母未直接写入正文 · 正文 {draft.Text} · 待上屏 {lab.Input()}");
                foreach (char key in literal[3..]) SendDraftSmokeMessage(editor.Handle, CharMessage, (IntPtr)key, IntPtr.Zero);
                Require(draft.Text == literal && lab.Input().Length == 0, "大写锁定时的空格、数字或标点未原样写入");

                SetCapsLock(false);
                Require(draftLanguageButton.Text == "中文" && !lab.GetOption("ascii_mode") &&
                    DispatchEditorCharacter('w') && DispatchEditorCharacter('o') && lab.Input() == "wo",
                    "关闭大写锁定后未恢复中文候选");
                SetCapsLock(true);
                Require(draft.Text == literal + "wo" && lab.Input().Length == 0,
                    "在组字期间开启大写锁定没有原样上屏原键序");
                SetCapsLock(false);
                ToggleDraftInputMode();
                SetCapsLock(true);
                SetCapsLock(false);
                Require(lab.GetOption("ascii_mode"), "大写锁定改变了原先的英文输入模式");
                ToggleDraftInputMode();

                Require(TryDraftShortcut(Keys.Control | Keys.E) && !DraftEditor.IsRendered, "无法切换到源码视图验收大写锁定");
                DraftEditor.DocumentText = "";
                SetCapsLock(true);
                SendDraftSmokeMessage(editor.Handle, CharMessage, (IntPtr)'A', IntPtr.Zero);
                Require(draft.Text == "A" && lab.Input().Length == 0, "源码视图未直接写入大写字母");
                SetCapsLock(false);
                Require(TryDraftShortcut(Keys.Control | Keys.E) && DraftEditor.IsRendered, "大写锁定验收后未恢复渲染视图");
            }
            finally { SetKeyboardState(previousKeys); }

            void SetCapsLock(bool enabled)
            {
                // This changes the test window's thread-local key state, not the system lock or keyboard LED.
                int key = (int)Keys.CapsLock;
                keys[key] = (byte)((keys[key] & ~1) | (enabled ? 1 : 0));
                Require(SetKeyboardState(keys) && Control.IsKeyLocked(Keys.CapsLock) == enabled, "无法模拟大写锁定状态");
                SendDraftSmokeMessage(editor.Handle, KeyDownMessage, (IntPtr)Keys.CapsLock, (IntPtr)CapsDownState);
                SendDraftSmokeMessage(editor.Handle, KeyUpMessage, (IntPtr)Keys.CapsLock, (IntPtr)CapsUpState);
            }
        }

        void VerifyDraftToneInput()
        {
            foreach (var (input, expected) in new[]
            {
                ("公yi0", "公 yì"), ("gong7 yi0", "gōng yì"), ("ma7 ma8 ma9 ma0", "mā má mǎ mà"),
                ("nv9 lve0 xue8 liu8 gui0", "nǚ lüè xué liú guì"), ("ji9/pv ma9;qa", "jǐ/pv mǎ;qa"),
                ("xi7'an7", "xī'ān"), ("ming tian", "ming tian"), ("win10 7890 abc9", "win10 7890 abc9")
            })
                Require(CandidatePopup.FormatPreedit(input) == expected, "预编辑声调显示错误 · " + input);
            DraftEditor.DocumentText = "";
            foreach (char key in "vu8yi") Require(DispatchEditorCharacter(key), "逐一的声调键未被处理");
            Require(lab.Input() == "vu8yi" && CurrentCandidate() == "逐一", "数字 8 未固定逐一的读音");
            Require(CandidatePopup.FormatPreedit(preeditText) == "zhú yi" && preeditText == lab.Preedit(),
                "候选栏带调拼音与原键序未分离 · " + preeditText);
            DispatchEditorCharacter(',');
            foreach (char key in "xkma9;qa") Require(DispatchEditorCharacter(key), "形码的声调或分号形码未被处理");
            Require(lab.Input() == "xkma9;qa" && CurrentCandidate() == "形码", "声调与分号形码未能同时生效");
            DispatchEditorCharacter('.');
            Require(draft.Text == "逐一，形码。" && !DispatchEditorCharacter('7') && lab.Input().Length == 0,
                "声调结果未随标点上屏，或空闲数字被拦截 · " + draft.Text);
            DraftEditor.DocumentText = "";
            const string withTone = "woybxlbijnufkedeuijbjk0xlgrdedsxi";
            foreach (char key in withTone) Require(DispatchEditorCharacter(key), "带声调的连续双拼未接收全部按键");
            Require(lab.Input() == withTone && CurrentCandidate()?.EndsWith("相关的东西", StringComparison.Ordinal) == true,
                "ing 声调键截断了后续双拼 · " + lab.Preedit() + " · " + CurrentCandidate());
            Require(DispatchEditorCharacter('.') && draft.Text.EndsWith("相关的东西。", StringComparison.Ordinal) &&
                !draft.Text.Contains('0') && lab.Input().Length == 0, "提交整句时遗漏后半句或遗留声调数字 · " + draft.Text);
        }

        void VerifyDraftInlineAuxiliary()
        {
            foreach (string spelling in new[] { "yiwh9/qb", "yiwh/qb9", "yiwh/q9b" })
            {
                DraftEditor.DocumentText = "";
                foreach (char key in spelling) Require(DispatchEditorCharacter(key), "间接辅未接收按键 · " + spelling);
                Require(lab.Input() == "yiwh9/qb" && inlineShapes.Fixed == ".网" && !pickingInlineGlyph &&
                    CurrentCandidate()?.EndsWith("网") == true && draft.Text.Length == 0,
                    "声调和形码的先后顺序影响了自动锁字 · " + spelling + " · " + lab.Input() + " · " + CurrentCandidate());
                string shown = CurrentCandidate();
                Require(DispatchEditorCharacter(' ') && draft.Text == shown && lab.Input().Length == 0,
                    "间接辅空格上屏后仍有残留 · " + spelling + " · " + draft.Text);
            }

            DraftEditor.DocumentText = "";
            foreach (char key in "wh9lowfti") Require(DispatchEditorCharacter(key), "间接辅前不能输入拼音");
            Require(PressDraftShortcut(Keys.Tab) && popup.DisplayedPreedit == ("wǎng lowfti", 4) &&
                DispatchEditorCharacter('/') && DispatchEditorCharacter('q') && DispatchEditorCharacter('b') &&
                popup.DisplayedPreedit == ("网 luo wen ti", 12), "Tab 或锁字后输入光标没有跟随实际拼音位置");
            string sentence = CurrentCandidate();
            Require(draft.Text.Length == 0 && sentence?.StartsWith("网", StringComparison.Ordinal) == true &&
                sentence.EnumerateRunes().Count() == 4, "间接辅导致整句候选截断 · " + sentence);
            Require(PressDraftShortcut(Keys.Tab) && CurrentCandidate()?.EnumerateRunes().Count() == 2 &&
                popup.ShapeHintAt(0) == null && PressDraftShortcut(Keys.Shift | Keys.Tab) &&
                CurrentCandidate() == "网" && popup.ShapeHintAt(0) == "qb", "补形后无法前后切换音节或形码提示错位");
            Require(PressDraftShortcut(Keys.Tab) && PressDraftShortcut(Keys.Tab) && PressDraftShortcut(Keys.Tab) &&
                lab.CaretAtEnd() && lab.Input() == "wh9/qblowfti" && CurrentCandidate() == sentence &&
                popup.IsShowing && draft.Text.Length == 0, "补形后 Tab 未回到整句或提前上屏");
            Require(DispatchEditorCharacter('.') && draft.Text == sentence + "。" && lab.Input().Length == 0,
                "间接辅后的整句未随标点完整上屏 · " + draft.Text);

            DraftEditor.DocumentText = "";
            foreach (char key in "whlowfti") Require(DispatchEditorCharacter(key), "无法输入间接辅测试音节");
            Require(PressDraftShortcut(Keys.Tab) && DispatchEditorCharacter('/') && DispatchEditorCharacter('q') &&
                PressDraftShortcut(Keys.Tab) && CurrentCandidate()?.EnumerateRunes().Count() == 4 &&
                lab.Input() == "wh/qlowfti" && lab.CaretAtEnd() && draft.Text.Length == 0,
                "在中间补一码后 Tab 未回到整句或吞掉了后续音节");
            Require(DispatchEditorCharacter(' ') && draft.CodesFor(0, draft.Text.Length).Select(code => code.Keys)
                .SequenceEqual(new[] { "wh/q", "lo", "wf", "ti" }), "单码间接辅上屏后键序未按字分开");
            CheckReturn("whlowfti", "9", "wh9lowfti");
            CheckReturn("whlowfti", "/q9", "wh9/qlowfti");
            CheckReturn("wolowfti", "\bh", "whlowfti");
            CheckReturn("whlowfti", "0", "whlo0wfti", tabs: 2);
            TrialDraftSession.VerifyInlineAuxiliaryMetadata(lab, Require);

            void CheckReturn(string initial, string edit, string expected, int tabs = 1)
            {
                DraftEditor.DocumentText = "";
                foreach (char key in initial) Require(DispatchEditorCharacter(key), "音节定位测试输入失败");
                for (int i = 0; i < tabs; i++)
                    Require(PressDraftShortcut(Keys.Tab) && !lab.CaretAtEnd(), "Tab 未进入中间音节");
                foreach (char key in edit)
                    Require(key == '\b' ? SendNavigation(BackSpace) : DispatchEditorCharacter(key), "修改音节失败");
                Require(lab.Input() == expected && !lab.CaretAtEnd() && PressDraftShortcut(Keys.Tab) &&
                    lab.CaretAtEnd() && lab.Input() == expected && popup.IsShowing && draft.Text.Length == 0,
                    "改码后单次 Tab 未回到拼音串末尾 · " + expected + " · " + lab.Input());
                Require(DispatchEditorCharacter('d') && DispatchEditorCharacter('e') && lab.Input() == expected + "de" &&
                    PressDraftShortcut(Keys.Tab) && !lab.CaretAtEnd(), "回到末尾后无法续写或重新轮询");
                CancelComposition();
            }
        }

        void VerifyInlineGlyphSelection()
        {
            const string head = "yiersjsiwulqqibajq";
            const string tail = "whlowfti";
            const string keys = head + "ve" + tail;
            void Type(string input)
            {
                foreach (char c in input) Require(DispatchEditorCharacter(c), "句中间接辅丢键");
            }
            void Move(int count)
            {
                for (int i = 0; i < count; i++) Require(PressDraftShortcut(Keys.Tab), "句中间接辅定位失败");
            }
            DraftEditor.DocumentText = "";
            // The adjacent syllable and the last syllable must be different.
            // A two-syllable example cannot detect a misplaced shape trigger.
            foreach (string choice in new[] { "/qc", "/q " })
            {
                Type("yivewhve");
                Move(2);
                Type(choice);
                var visible = popup.DisplayedPreedit;
                Require(lab.CaretAtEnd() && visible.Caret == visible.Text.Length &&
                    inlineShapes.Fixed is { Length: 4 } mask && mask[1] != '.' &&
                    CurrentCandidate()?.Length == 4 && draft.Text == "", "句中锁字没有回到末尾显示整句");
                Type("/");
                Require(inlineShapes.Slot == 3 && lab.Input().EndsWith("whve/", StringComparison.Ordinal) &&
                    CandidateEntries().Any(item => item.Text == "者"), "间接辅没有跟随光标作用于末字");
                CancelComposition();

                Type("veyivelihc");
                Move(1);
                Type(choice);
                Move(1);
                Type("ge");
                string raw = "ve" + choice.TrimEnd() + "yigevelihc";
                Require(lab.Input() == raw && !lab.CaretAtEnd() &&
                    inlineShapes.ModelKeys == "veyigevelihc" && !pickingInlineGlyph && draft.Text == "",
                    "锁字后 Tab 应只定位，后续拼音不能变成辅码");
                Require(PressDraftShortcut(Keys.Enter) && draft.Text == raw && !HasComposition && !popup.IsShowing,
                    "句中回车未一次上屏含辅码和后续音节的完整原码");
                DraftEditor.DocumentText = "";
            }
            Type("xkxzxz ");
            string prefix = selectedPreeditPrefix;
            Require(prefix.Length > 0 && lab.ConfirmedKeyCount() == 2 && SendNavigation(LeftKey) &&
                !lab.CaretAtEnd() && PressDraftShortcut(Keys.Enter) && draft.Text == prefix + "xzxz" &&
                !HasComposition, "句中回车丢失了已选字或未选原码");
            DraftEditor.DocumentText = "";
            Type(keys);
            Require(DraftCompactCandidates, "未进入长句候选");
            Move(10);
            Type("/");
            var page = CandidateEntries();
            Require(!DraftCompactCandidates && page.Count >= 3 && page.Select(e => e.Text).Distinct().Count() == page.Count &&
                page.All(e => e.Text.EnumerateRunes().Count() == 1) &&
                popup.ShapeHintAt(page.FindIndex(e => e.Text == "这")) == "qc" &&
                popup.ShapeHintAt(page.FindIndex(e => e.Text == "者")) == "qe", "长句中间未按字显示间接辅和形码");
            int selected = page.FindIndex(e => e.Text == "者");
            for (int i = 0; i < selected; i++) Require(SendNavigation(DownKey), "无法选择下一个单字");
            Type(" ");
            Require(draft.Text.Length == 0 && lab.CaretAtEnd() && selectedPreeditPrefix == "" && DraftCompactCandidates &&
                lab.Input() == head + "ve/" + tail && inlineShapes.Fixed == ".........者...." && inlineShapes.ModelKeys == keys &&
                CandidatePreedit().Contains("jiu 者 wang") && nativeCandidates.All(s => s[9] == '者'),
                "空格锁字后提前上屏、前文被确认或后续音节被吞掉");
            Move(1);
            Require(inlineShapes.RawLeft?.EndsWith("者 wh") == true, "句中手选后 Tab 没有落到相邻的未选音节");
            Require(SendNavigation(HomeKey), "不能返回拼音开头");
            Move(1);
            Type("/");
            var first = CandidateEntries().First();
            Choose(first, TrialDraftSession.Selection.Pointer);
            Require(inlineShapes.Fixed == first.Text + "........者...." && inlineShapes.ModelKeys == keys &&
                selectedPreeditPrefix == "" && draft.Text.Length == 0, "先选后面的字，再选前面的字时位置错乱");
            Move(9);
            Type("/");
            Require(pickingInlineGlyph && lab.Input().Count(c => c == '/') == 2 && selectedPreeditPrefix == "",
                "重新筛同一音节插入了额外斜杠");
            Type("qd");
            Require(inlineShapes.Fixed == first.Text + "........着...." && inlineShapes.ModelKeys == keys,
                "重选一字时其他已选位置丢失");
            Type("de");
            string final = CurrentCandidate();
            Require(final?.Length == 15 && final.StartsWith(first.Text, StringComparison.Ordinal) && final[9] == '着',
                "继续输入丢失手选字");
            Type(" ");
            Require(draft.Text == final && lab.Input().Length == 0 && inlineShapes.Fixed == null, "锁定后整句上屏有残留");
            var recorded = draft.CodesFor(0, draft.Text.Length);
            Require(recorded.Length == 15 && recorded[0].Keys == "yi/" && recorded[9].Keys == "ve/qd" &&
                recorded.Where(c => c.AutoProtected).Select(c => c.Start).SequenceEqual(new[] { 0, 9 }),
                "手选保护没有精确对应到两个已锁定的字");
            DraftEditor.DocumentText = "";
            Type("yierve" + tail);
            Move(3);
            Type("/q");
            page = CandidateEntries();
            int number = page.FindIndex(e => e.Text == "着");
            Require(number >= 0 && page.All(e => popup.ShapeHintAt(page.IndexOf(e))?.StartsWith("q") == true),
                "单码过滤后的形码提示不符");
            Type(((char)('1' + number)).ToString());
            Require(inlineShapes.Fixed == "..着...." && lab.CaretAtEnd() && lab.Input() == "yierve/q" + tail &&
                CurrentCandidate()?[2] == '着' && draft.Text == "", "数字选字确认了前文或改变了原键序");
            Move(1);
            Require(PressDraftShortcut(Keys.Shift | Keys.Tab), "不能反向回到刚选过的字");
            Require(SendNavigation(BackSpace) && inlineShapes.Fixed == null && pickingInlineGlyph, "回删辅码未释放当前字");
            Type("qe");
            Require(inlineShapes.Fixed == "..者...." && draft.Text == "", "同一音节重新锁字失败");
            Require(SendNavigation(BackSpace) && !lab.CaretAtEnd() && inlineShapes.Fixed == null &&
                lab.Input() == "yierve/q" + tail && CandidateEntries().Count > 1 &&
                popup.DisplayedPreedit == ("yi er zhe/q " + tail, "yi er zhe/q".Length),
                "撤销句中自动锁字后，拼音、候选或光标位置错误");
            Type("e");
            Move(1);
            Require(PressDraftShortcut(Keys.Shift | Keys.Tab), "自动锁字后不能反向重选");
            Type("/");
            Require(pickingInlineGlyph && lab.Input() == "yierve/" + tail && inlineShapes.Fixed == null &&
                CandidateEntries().Count > 1, "重新打开已有两位辅码的候选时误改后续音节");
            Type("qe.");
            Require(draft.Text.Length == 8 && draft.Text[2] == '者' && draft.Text.EndsWith("。") && lab.Input() == "",
                "句中补码后直接按标点时丢失后半句");
            DraftEditor.DocumentText = "";
            foreach (string filter in new[] { "/", "/q" })
            {
                Type("vewhlo");
                Move(1);
                Type(filter + " de");
                for (int i = 0; i < 6; i++) Require(SendNavigation(BackSpace), "锁字后回删后文失败");
                string fixedGlyph = inlineShapes.Fixed;
                Require(!pickingInlineGlyph && CurrentCandidate() == fixedGlyph, "回删后文重新打开了已锁字的筛选");
                Type("de");
                Require(fixedGlyph != null && inlineShapes.Fixed == fixedGlyph + "." && inlineShapes.ModelKeys == "vede" &&
                    CurrentCandidate()?.Length == 2, "删除后文再续写时拼音被当成辅码");
                CancelComposition();
            }
            Type(head + "ve");
            Require(DraftCompactCandidates, "句尾筛选前长句未折叠");
            Type("/");
            page = CandidateEntries();
            Require(pickingInlineGlyph && !DraftCompactCandidates && page.Count == ToneModeNumberedChoices &&
                page.Select(e => e.Text).Distinct().Count() == page.Count &&
                page.All(e => e.Text.EnumerateRunes().Count() == 1 && e.Phrase.Length == 10 && e.Phrase.EndsWith(e.Text, StringComparison.Ordinal)) &&
                popup.ShapeHintAt(page.FindIndex(e => e.Text == "这")) == "qc" &&
                popup.ShapeHintAt(page.FindIndex(e => e.Text == "者")) == "qe", "长句尾部只显示整句或单字形码不匹配");
            Require(SendNavigation(PageDownKey), "句尾单字不能翻页");
            var next = CandidateEntries();
            Require(next.Count > 0 && next.All(e => e.Text.EnumerateRunes().Count() == 1 && page.All(p => p.Text != e.Text)),
                "句尾单字翻页后出现词组或重复项");
            string picked = next[0].Text;
            Type("1");
            final = CurrentCandidate();
            Require(draft.Text == "" && final.EndsWith(picked, StringComparison.Ordinal) &&
                CandidateEntries() is [{ Glyph: null }] && inlineShapes.Fixed.EndsWith(picked, StringComparison.Ordinal),
                "翻页选字提前上屏或没有恢复整句");
            Type(" ");
            Require(draft.Text == final && lab.Input() == "", "翻页选字后没有提交显示的整句");
            DraftEditor.DocumentText = "";
            Type(head + "ve/q");
            page = CandidateEntries();
            number = page.FindIndex(e => e.Text == "着");
            Require(number >= 0 && page.Count >= 3 && page.All(e => popup.ShapeHintAt(page.IndexOf(e))?.StartsWith("q") == true),
                "句尾单码未按当前字筛选");
            Type(((char)('1' + number)).ToString());
            final = CurrentCandidate();
            Require(draft.Text == "" && inlineShapes.Fixed == ".........着" && CandidateEntries()[0].Text == final,
                "句尾按数字没有先锁字并显示整句");
            Type(" ");
            Require(draft.Text == final && draft.Text.EndsWith("着") && lab.Input() == "", "句尾按数字漏掉前文或选错字");
            DraftEditor.DocumentText = "";
            Type("yierve/q");
            string chosen = CandidateEntries()[0].Text;
            Type(" ");
            Require(draft.Text == "" && !pickingInlineGlyph && inlineShapes.Fixed == ".." + chosen &&
                CandidateEntries().All(item => item.Text.EndsWith(chosen, StringComparison.Ordinal)) &&
                popup.DisplayedPreedit == ("yi er " + chosen, 6 + chosen.Length), "句尾第一次空格提前提交或仍然只显示末字");
            Require(SendNavigation(BackSpace) && inlineShapes.Fixed == null && lab.Input() == "yierve/q" &&
                pickingInlineGlyph && CandidateEntries().Count > 1, "手选后退格删除了辅码或拼音");
            Type(" ");
            final = CurrentCandidate();
            Type(" ");
            Require(draft.Text == final && lab.Input() == "", "句尾第二次空格没有提交可见整句");
            DraftEditor.DocumentText = "";
            Type("yierve/qc");
            final = CurrentCandidate();
            Require(!pickingInlineGlyph && final?.EndsWith("这", StringComparison.Ordinal) == true &&
                draft.Text == "" && CandidateEntries()[0].Text == final && inlineShapes.Fixed == "..这" &&
                popup.DisplayedPreedit == ("yi er 这", 7), "句尾双码唯一时未自动锁字");
            Move(1);
            Require(popup.DisplayedPreedit == ("yi er 这", 2), "切到前面音节时，锁定的末字又显示为原始形码");
            Require(SendNavigation(EndKey) && lab.CaretAtEnd(), "无法返回已锁定的末字");
            final = CurrentCandidate();
            Type(" ");
            Require(draft.Text == final && lab.Input().Length == 0, "句尾间接辅未一次上屏");
            DraftEditor.DocumentText = "";
            Type("yiwh/ de");
            Require(SendNavigation(BackSpace) && SendNavigation(BackSpace) && inlineShapes.Fixed != null &&
                SendNavigation(BackSpace) && pickingInlineGlyph && lab.Input() == "yiwh/" &&
                draft.Text == "", "回删后续音节后继续退格丢失了手选末字的筛选入口");
            CancelComposition();
            Type("yiveve");
            Move(2);
            Type("/qe/qc");
            Require(inlineShapes.Fixed == ".者这" && draft.Text == "" && CurrentCandidate().EndsWith("者这"),
                "句中锁字后不能自动锁定末字");
            Require(SendNavigation(BackSpace) && inlineShapes.Fixed == ".者." && pickingInlineGlyph &&
                lab.Input() == "yive/qeve/q" && CandidateEntries().All(c => c.Phrase[1] == '者'),
                "重新筛选末字时破坏了前面的锁字");
            Type("c");
            final = CurrentCandidate();
            Type(".");
            Require(draft.Text == final + "。" && lab.Input() == "", "句尾间接辅按标点丢失锁字或标点");
            DraftEditor.DocumentText = "";
            Type("ma/q");
            Require(draft.Text == "码" && lab.Input() == "" && !popup.IsShowing, "单音节一码唯一时未自动上屏");
            foreach (string order in new[] { "ve/q9", "ve9/q" })
            {
                DraftEditor.DocumentText = "";
                Type(order);
                Require(draft.Text == "者" && lab.Input() == "" && !popup.IsShowing,
                    "声调与首位形码共同筛至唯一时未自动上屏 · " + order);
            }
            DraftEditor.DocumentText = "";
            Type("yive/q0");
            Require(pickingInlineGlyph && CandidateEntries().Count > 1 && draft.Text == "", "声调筛选仍有多字时误选");
            Type("99");
            Require(inlineShapes.Fixed == ".者" && lab.Input() == "yive9/q" && draft.Text == "",
                "修改声调后未自动锁字或重复声调键解除了锁字");
            Require(SendNavigation(BackSpace) && lab.Input() == "yive0/q" && pickingInlineGlyph && CandidateEntries().Count > 1,
                "声调改到唯一后退格未恢复原声调和形码");
            CancelComposition();
            Type("yivewh");
            Move(2);
            Type("/q9");
            Require(inlineShapes.Fixed == ".者." && lab.CaretAtEnd() && draft.Text == "",
                "句中补声调时未锁定对应的单字");
            Require(SendNavigation(BackSpace) && lab.Input() == "yive/qwh" && !lab.CaretAtEnd() &&
                inlineShapes.Slot == 1 && pickingInlineGlyph && CandidateEntries().Count > 1,
                "句中声调锁字后退格没有保留原形码、选字位置和后续拼音");
            CancelComposition();
            DraftEditor.DocumentText = "";
            Type("veve");
            Move(1);
            Type("/qc/q");
            string whole = "这" + CandidateEntries()[0].Text;
            Type(" ");
            Require(draft.Text == whole && lab.Input() == "", "手选最后一个未锁定的字时未直接上屏");
            DraftEditor.DocumentText = "";
            const int count = 10;
            Type(string.Concat(Enumerable.Repeat("ve", count)));
            for (int i = 1; i <= count; i++)
            {
                Require(draft.Text == "", "长句还有未选音节时提前上屏");
                Move(1);
                Type(i % 2 == 1 ? "/qc" : "/qe");
            }
            Require(draft.Text == string.Concat(Enumerable.Repeat("这者", count / 2)) && lab.Input() == "" &&
                draft.CodesFor(0, count).Count(c => c.AutoProtected) == count,
                "长句全部锁定后未按原顺序自动上屏或丢失锁字保护");
            DraftEditor.DocumentText = "";
            Type(head + "ve/q");
            Require(SendNavigation(BackSpace) && CandidateEntries().Count == ToneModeNumberedChoices &&
                SendNavigation(BackSpace) && !pickingInlineGlyph && DraftCompactCandidates && lab.Input() == head + "ve",
                "删掉句尾辅码入口后没有恢复长句候选");
            Type("/qcde");
            Require(!pickingInlineGlyph && DraftCompactCandidates && CurrentCandidate()?[9] == '这',
                "句尾筛字后继续输入仍停留在单字页");
            CancelComposition();
            Type("whlowfti");
            Move(2);
            Type("0");
            Require(PressDraftShortcut(Keys.Shift | Keys.Tab) && !lab.CaretAtEnd() && CurrentCandidate()?.Length == 1,
                "改码后 Shift+Tab 不再反向切换");
            CancelComposition();
        }

        void VerifyRearShapeChoices()
        {
            void Type(string keys)
            {
                foreach (char key in keys) Require(DispatchEditorCharacter(key), "后辅筛丢键");
            }
            DraftEditor.DocumentText = "";
            try
            {
                Type("vegeyiersjsiwulq");
                Require(DraftCompactCandidates && CandidateEntries().Count == 1, "普通长句未收起候选");
                Type(";");
                var page = CandidateEntries();
                int slot = page.FindIndex(item => item.Text == "这");
                Require(!DraftCompactCandidates && page.Count == ToneModeNumberedChoices && page[0].Text.Length > 1 &&
                    page.Skip(1).Take(3).All(item => item.Text.Length == 1) && popup.ShapeHintAt(0) == null &&
                    slot > 0 && popup.ShapeHintAt(slot) == "qc",
                    "长句后辅筛没有同时显示词组、首个待选音节的单字和形码");
                Require(SendNavigation(PageDownKey) && CandidateEntries().Count != 0 &&
                    SendNavigation(PageUpKey) && CandidateEntries().SequenceEqual(page), "后辅筛翻页后未还原候选顺序");
                Require(SendNavigation(BackSpace) && DraftCompactCandidates, "撤销后辅筛后没有恢复长句首选");
                CancelComposition();

                Type("vewhlo;qc");
                var matches = CandidateEntries();
                Require(matches.Count >= 2 && matches[0].Text.Length > 1 && matches[1].Text == "这" &&
                    popup.ShapeHintAt(1) == "qc" && matches.All(item => item.Text.Contains('这')), "后辅码没有同时过滤整词和单字");
                Type("2");
                var next = CandidateEntries();
                int index = next.FindIndex(item => item.Text == "网");
                Require(selectedPreeditPrefix == "这" && lab.Input() == "vewhlo;" && draft.Text == "" &&
                    index > 0 && popup.ShapeHintAt(index) == "qb", "选首字后未将后辅筛移到下一音节");
                Require(SendNavigation(BackSpace) && string.IsNullOrEmpty(selectedPreeditPrefix) &&
                    CandidateEntries().Any(item => item.Text == "者"), "后辅筛退格未返回单字选择");
                Choose(CandidateEntries().First(item => item.Text == "这"), TrialDraftSession.Selection.Pointer);
                string remaining = CandidateEntries()[0].Text;
                Type(" ");
                Require(draft.Text == "这" + remaining && lab.Input().Length == 0, "后辅筛点选单字后整句上屏与显示不符");
            }
            finally { CancelComposition(); DraftEditor.DocumentText = ""; }
        }

        void VerifyCombinedShapes()
        {
            void Type(string keys)
            {
                foreach (char key in keys)
                    Require(key switch
                    {
                        '\t' => PressDraftShortcut(Keys.Tab),
                        '\b' => SendNavigation(BackSpace),
                        _ => DispatchEditorCharacter(key)
                    }, "混合辅码丢键");
            }

            var originalOptions = draftInputOptions;
            DraftEditor.DocumentText = "";
            try
            {
                // 中=xy, 网=qb and 种=xz/ya. Never combine two positions or
                // two alternative codes for the same glyph.
                Type("vswh;xb .");
                Require(CandidateEntries().Count == 0 && draft.Text == "" && lab.Input() == "vswh;xb",
                    "后辅筛跨字拼码或无匹配时上屏了原码");
                Type("\b\bqb");
                Require(CurrentCandidate() == "中网", "后辅筛没有匹配非首字的完整形码");
                CancelComposition();
                Type("vs;xa");
                Require(CandidateEntries().Count == 0, "同一字的两组形码被拼成了第三组");
                Type("\b\bya");
                Require(CurrentCandidate() == "种", "同字第二组形码无效");
                CancelComposition();

                Type("vewhlo;qc2qb2\t");
                Require(selectedPreeditPrefix == "这网" && !lab.CaretAtEnd() &&
                    PressDraftShortcut(Keys.Shift | Keys.Tab) && lab.CaretAtEnd(),
                    "后辅筛连选后反向轮询误停在已选字上");
                Type("\b");
                Require(selectedPreeditPrefix == "这" && lab.Input() == "vewhlo;" &&
                    CandidateEntries().Any(c => c.Text == "网"), "轮询后退格未撤销最后一次后辅筛选字");
                Type("\t/qb\b");
                Require(pickingInlineGlyph && selectedPreeditPrefix == "这" && lab.Input() == "vewh/qlo;" &&
                    CandidateEntries().Any(c => c.Text == "网"), "后辅筛之后的间接辅未跳过前文或无法退格重选");
                Type("\b\b");
                Require(SendNavigation(EndKey) && SendNavigation(BackSpace) && selectedPreeditPrefix.Length == 0 &&
                    lab.Input() == "vewhlo;" && CandidateEntries().Any(c => c.Text == "者"),
                    "撤销间接辅后无法继续撤销后辅筛选字");
                Type("qc2");
                Require(SendNavigation(HomeKey), "无法定位到待选拼音开头");
                Type("9");
                Require(lab.Input() == "vewh9lo;" && selectedPreeditPrefix == "这" &&
                    SendNavigation(BackSpace) && SendNavigation(HomeKey), "已选字截走了下一音节的声调");
                Type("/");
                Require(pickingInlineGlyph && lab.Input() == "vewh/lo;" &&
                    CandidateEntries().Any(c => c.Text == "网"), "在已选和待选交界处使用间接辅误入符号候选");
                Type("qb");
                Require(SendNavigation(HomeKey) && SendNavigation(BackSpace) && selectedPreeditPrefix.Length == 0 &&
                    inlineShapes.Fixed == ".网." && CandidateEntries().Any(c => c.Text == "者"),
                    "撤回后辅筛选字时丢失了后面的间接辅锁字");
                Type("/qe");
                Require(inlineShapes.Fixed == "者网." && draft.Text == "", "重选前字时破坏了后面的锁字");
                CancelComposition();

                Type("vewhlowfti\t/qc;qc");
                Require(inlineShapes.Fixed == "这...." && CandidateEntries().Count == 0,
                    "后辅筛仍在匹配首个已锁定的字");
                Type("\bb");
                var page = CandidateEntries();
                int word = page.FindIndex(entry => entry.Text == "网络");
                int glyph = page.FindIndex(entry => entry.Text == "网");
                Require(word > 0 && glyph > 0 && popup.ShapeHintAt(glyph) == "qb" &&
                    page[0].Text == "这网络问题", "同串后辅筛缺少整句、分词或单字提示");
                Choose(page[word], TrialDraftSession.Selection.Pointer);
                Require(selectedPreeditPrefix == "这网络" && lab.Input() == "ve/qcwhlowfti;" &&
                    CurrentCandidate() == "问题" && draft.Text == "", "后辅筛选词时消耗了错误的拼音区间");
                Type(" ");
                Require(draft.Text == "这网络问题" && lab.Input() == "", "带锁字的分词上屏与候选不符");

                DraftEditor.DocumentText = "";
                Type("vewhlo;qc\t\t/q");
                Require(pickingInlineGlyph && !filteringRearShapes && CandidateEntries().Any(c => c.Text == "网"),
                    "右侧后辅码干扰了句中选字");
                Type("b");
                Require(inlineShapes.Fixed == ".网." && filteringRearShapes && lab.Input() == "vewh/qblo;qc" &&
                    CandidateEntries() is [{ Text: "这网络" }, { Text: "这" }, ..], "锁定后未恢复后辅筛");
                Type("\b");
                Require(pickingInlineGlyph && lab.Input() == "vewh/qlo;qc", "退格撤销锁字时误删了后辅码");
                Type("b2qc\b\b");
                Require(selectedPreeditPrefix == "这" && inlineShapes.Fixed == "网." &&
                    lab.Input() == "vewh/qblo;", "补相同后辅码后退格撤销了前面的选择");
                Type("qb");
                Require(CandidateEntries().Count == 0, "已选前缀造成锁字位置偏移");
                Type("\b\b\b");
                Require(selectedPreeditPrefix.Length == 0 && inlineShapes.Fixed == ".网.", "不能回退到选字状态");
                Type("qc.");
                Require(draft.Text == "这网络。" && lab.Input() == "", "混合辅码标点上屏错误");

                DraftEditor.DocumentText = "";
                Type("whwh/qb;qb");
                Require(popup.DisplayedPreedit.Text.EndsWith("网;qb", StringComparison.Ordinal) &&
                    CandidateEntries() is [{ Text: "网网" }, { Text: "网" }, ..],
                    "同字另一位置被错误排除，或锁定末字后隐藏了后辅码");
                Type("2");
                Require(draft.Text == "网网" && lab.Input() == "", "选完后仍要求再次确认已锁的末字");
                DraftEditor.DocumentText = "";
                Type("veve\t/qc;qe/qe");
                Require(draft.Text == "这者" && lab.Input() == "", "后辅筛期间不能直接补末字或全部锁定未上屏");

                DraftEditor.DocumentText = "";
                Type("vewhve\t/qc\t/qb;qf");
                Require(CandidateEntries() is [{ Text: "这网遮" }] && popup.ShapeHintAt(0) == "qf",
                    "连续锁字后遗漏首屏以外的末字或形码");
                Type(" ");
                Require(draft.Text == "这网遮" && lab.Input() == "", "补末字后未保留连续锁定的前文");

                DraftEditor.DocumentText = "";
                ApplyDraftInputOptions(new Dictionary<string, DraftInputOptions>
                {
                    [RimeLab.XiaoheSchema] = new(RearShapeTrigger: "/", InlineShapeTrigger: ";")
                });
                Type("vewhlo/qc\t\t;qb");
                Require(inlineShapes.Fixed == ".网." && lab.Input() == "vewh/qblo;qc" &&
                    CandidateEntries().Any(entry => entry.Text == "这"), "交换辅码入口后无法混用");
            }
            finally { CancelComposition(); ApplyDraftInputOptions(originalOptions); DraftEditor.DocumentText = ""; }
        }

        void VerifyShapeEmojiFiltering()
        {
            // The emoji dictionary expands a syllable and the whole word.
            // Only distinct selectable glyphs count, even across candidate pages.
            Require(RimeLab.UniqueInlineChoice(new[] { "🀄", "甲中", "乙中" }, 1) is (1, "中") &&
                RimeLab.UniqueInlineChoice(new[] { "中", "🀄", "种" }, 0) == null &&
                RimeLab.UniqueInlineChoice(new[] { "🇨🇳", "🀄" }, 0) == null, "间接辅唯一性与可选字不一致");
            void Type(string keys)
            {
                foreach (char key in keys)
                    Require(key == '\t' ? PressDraftShortcut(Keys.Tab) : DispatchEditorCharacter(key), "表情筛选检查丢键");
            }
            var emoji = lab.GetOption("emoji_suggestion");
            try
            {
                DraftEditor.DocumentText = "";
                lab.SetOption("emoji_suggestion", true);
                Type("vs");
                Require(lab.Candidates().Contains("🀄"), "普通拼音没有保留表情");
                Type("/");
                Require(lab.Candidates().Length == ToneModeNumberedChoices && CandidateEntries().Count == ToneModeNumberedChoices &&
                    !lab.Candidates().Contains("🀄"), "表情占用了间接辅的选字位置");
                Type("x");
                Require(pickingInlineGlyph && CandidateEntries().Count == 2 && draft.Text == "", "多个同码字被误判为唯一");
                Type("y");
                Require(draft.Text == "中" && lab.Input() == "", "表情阻止了唯一汉字上屏");
                DraftEditor.DocumentText = "";
                Type("vsgo\t/xy");
                Require(inlineShapes.Fixed == "中." && draft.Text == "" && !lab.Candidates().Contains("🇨🇳"),
                    "首字补码后整词仍混入表情或提前上屏");
                Require(SendNavigation(BackSpace) && pickingInlineGlyph && lab.Input() == "vs/xgo" &&
                    CandidateEntries().Count == 2, "首字退格未恢复可选汉字");
                CancelComposition();
                Type("yivsma\t\t/xy");
                Require(inlineShapes.Fixed == ".中." && draft.Text == "", "句中补码未单独锁字");
                CancelComposition();
                Type("vsvs/xy\t");
                Require(inlineShapes.Fixed == ".中" && !lab.Candidates().Contains("🀄"), "句尾锁字后回改前文又出现表情");
                CancelComposition();
                Type("vs;");
                Require(!lab.Candidates().Contains("🀄") && lab.Candidates().Length == ToneModeNumberedChoices,
                    "后辅筛的表情占用了选字位置");
            }
            finally
            {
                CancelComposition();
                lab.SetOption("emoji_suggestion", emoji);
                DraftEditor.DocumentText = "";
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetActiveWindow")]
        static extern IntPtr RestoreTestEditor(IntPtr window);

        async Task VerifyExternalSyllableTab()
        {
            using var host = new SystemComposition(lab, Path.GetDirectoryName(draftPreferencesPath), () => this);
            ValueTask<SystemInputReply> Send(int key, int modifiers = 0) =>
                host.HandleAsync(new(1, 1, SystemInputCommand.Key, key, modifiers, new Rectangle(100, 100, 2, 20), () => true));
            Require(!(await Send(TabKey)).Handled, "外置输入空闲时拦截了 Tab");
            foreach (char key in "vegeyiersjsiwulq;")
                Require((await Send(key)).Composing, "外置输入后辅筛前提前上屏");
            var rear = host.SmokeVisibleChoices();
            Require(rear.Length == ToneModeNumberedChoices && rear[0].Text.Length > 1 &&
                rear.Contains(("这", "qc")) && (await Send(' ')).Commit == rear[0].Text,
                "外置长句后辅筛整词首选、单字形码或空格上屏异常");
            foreach (char key in "vewhlo;qc") Require((await Send(key)).Composing, "外置输入后辅码丢键");
            Require(host.SmokeVisibleChoices() is [({ Length: > 1 }, null), ("这", "qc"), ..] &&
                (await Send('2')) is { Composing: true, Commit.Length: 0 }, "外置输入后辅筛未单独确认首字");
            var rest = host.SmokeVisibleChoices();
            Require(rest.Contains(("网", "qb")) && (await Send(' ')).Commit == "这" + rest[0].Text,
                "外置输入后辅筛未保留前文或下一音节形码");
            async Task Mixed(string keys)
            {
                foreach (char key in keys)
                {
                    var reply = await Send(key switch { '\t' => TabKey, '\b' => BackSpace, _ => key });
                    Require(reply.Handled && reply.Composing && reply.Commit.Length == 0, "外置混合辅码丢键或提前上屏");
                }
            }
            await Mixed("vswh;xb ");
            Require(host.SmokeVisibleChoices().Length == 0, "外置后辅筛跨字匹配");
            await Mixed("\b\bqb");
            Require((await Send(' ')).Commit == "中网", "外置后辅筛删码重选失败");
            foreach (string choice in new[] { "/qc", "/q " })
            {
                await Mixed("yivewhveve\t\t" + choice + "\t/qb\t/qe");
                Require((await Send(' ')).Commit is { Length: 5 } chain && chain[2..4] == "网者",
                    "外置锁字后单次 Tab 未从刚锁定的字继续向后定位");
                await Mixed("yivewhve\t\t" + choice + "/qe");
                Require((await Send(' ')).Commit is { Length: 4 } direct && direct[3] == '者',
                    "外置锁字后直接按间接辅键没有筛选末字");
                await Mixed("veyivelihc\t" + choice + "\tge");
                var raw = await Send(ReturnKey);
                Require(raw.Handled && !raw.Composing && raw.Commit == "ve" + choice.TrimEnd() + "yigevelihc",
                    "外置锁字后在句中插入拼音再直接回车，辅码或后文丢失");
            }
            await Mixed("vewhlo;qc2qb2\t");
            Require((await Send(TabKey, 1)).Composing && (await Send(BackSpace)).Composing &&
                host.SmokeVisibleChoices().Contains(("网", "qb")), "外置后辅筛轮询后未能撤回第二次选择");
            await Mixed("\t/qb\b");
            Require(host.SmokeVisibleChoices().Contains(("网", "qb")), "外置间接辅未跳过后辅筛已选字或不能退格重选");
            await Mixed("\b\b");
            Require((await Send(EndKey)).Composing && (await Send(BackSpace)).Composing &&
                host.SmokeVisibleChoices().Contains(("这", "qc")), "外置混合辅码不能继续撤回前面的选字");
            await Mixed("qc2");
            Require((await Send(HomeKey)).Composing, "外置输入不能回到待选拼音开头");
            await Mixed("/qb");
            Require((await Send(' ')).Commit == "这网络", "外置间接辅在已选字边界误入符号候选");
            await Mixed("vewhlo;qc\t\t/q");
            Require(host.SmokeVisibleChoices().Contains(("网", "qb")), "外置后辅筛遮蔽间接辅候选");
            await Mixed("b2qb ");
            Require(host.SmokeVisibleChoices().Length == 0, "外置后辅筛命中了已锁字");
            await Mixed("\b\b");
            Require((await Send('.')).Commit == "这网络。", "外置混合锁字或标点上屏异常");
            await Mixed("vewhlowfti\t/qc;qb");
            var mixedPage = host.SmokeVisibleChoices();
            int word = Array.FindIndex(mixedPage, item => item.Text == "网络");
            Require(word > 0 && mixedPage[0].Text == "这网络问题" && mixedPage.Contains(("网", "qb")) &&
                (await Send('1' + word)).Composing && (await Send(' ')).Commit == "这网络问题",
                "外置混合辅码缺少整句、分词、单字或选词丢失前后文");
            foreach (var (edit, expected) in new[] { ("9", "wh9"), ("/q", "wh/q"), ("\bo", "wo") })
            {
                foreach (char key in "whlowfti\t" + edit + "\tde")
                {
                    var result = await Send(key switch { '\t' => TabKey, '\b' => BackSpace, _ => key });
                    Require(result.Handled && result.Composing && result.Commit == "", "外置输入改码时提前上屏或丢键");
                }
                var reply = await Send(ReturnKey);
                Require(reply.Handled && !reply.Composing && reply.Commit == expected + "lowftide",
                    "外置输入改码后 Tab 未回到末尾 · " + reply.Commit);
            }
            foreach (char key in "yiersjsiwulqqibajqvewhlowfti" + new string('\t', 10) + "/qede")
            {
                var pending = await Send(key == '\t' ? TabKey : key);
                Require(pending.Handled && pending.Composing && pending.Commit.Length == 0, "外置输入句中选字提前上屏");
            }
            var resultText = await Send(' ');
            Require(resultText.Handled && !resultText.Composing && resultText.Commit.Length == 15 && resultText.Commit[9] == '者',
                "外置输入句中选字没有保留完整前后文");
            foreach (char key in "vevewhlo\t\t/qc")
                Require((await Send(key == '\t' ? TabKey : key)).Composing, "外置输入无法定位中间音节");
            var punctuated = await Send('.');
            Require(!punctuated.Composing && punctuated.Commit.Length == 5 && punctuated.Commit[1] == '这' &&
                punctuated.Commit.EndsWith("。"), "外置输入句中按标点截断整句");
            foreach (char key in "yiersjsiwulqqibajqve/")
                Require((await Send(key)).Composing, "外置输入句尾筛选提前上屏");
            var page = host.SmokeVisibleChoices();
            Require(page.Length >= 3 && page.All(e => e.Text.EnumerateRunes().Count() == 1) &&
                page.Contains(("这", "qc")) && page.Contains(("者", "qe")), "外置输入句尾没有单字或形码提示");
            Require((await Send('q')).Composing && (await Send(' ')) is { Composing: true, Commit.Length: 0 } &&
                host.SmokeVisibleChoices() is [( { Length: 10 }, null)], "外置输入句尾单码手选未先显示整句");
            Require((await Send(BackSpace)).Composing && host.SmokeVisibleChoices().Contains(("这", "qc")),
                "外置输入手动锁字后退格未返回候选");
            Require((await Send('c')).Composing && host.SmokeVisibleChoices() is [( { Length: 10 }, null)] &&
                (await Send(BackSpace)).Composing && host.SmokeVisibleChoices().Contains(("这", "qc")) &&
                (await Send('c')) is { Composing: true, Commit.Length: 0 }, "外置输入句尾双码锁字或退格重选错误");
            var tailCommit = await Send(' ');
            Require(tailCommit.Handled && !tailCommit.Composing && tailCommit.Commit.Length == 10 &&
                tailCommit.Commit.EndsWith("这"), "外置输入句尾确认没有上屏整句");
            foreach (char key in "xkma/qan") Require((await Send(key)).Composing, "外置输入一码锁定后未接受后续拼音");
            var continued = await Send(' ');
            Require(!continued.Composing && continued.Commit.Length == 3 && continued.Commit[1] == '码',
                "外置输入把下一音节当成了第二位形码");
            foreach (char key in "veve\t/qc/q") Require((await Send(key == '\t' ? TabKey : key)).Composing,
                "外置输入全部锁定前提前上屏");
            Require((await Send('e')) is { Handled: true, Composing: false, Commit: "这者" },
                "外置输入全部锁定后没有直接上屏");
            foreach (char key in "vs/x") Require((await Send(key)).Composing, "外置输入筛选同码汉字时提前上屏");
            Require(host.SmokeVisibleChoices().Length == 2 && (await Send('y')) is { Handled: true, Composing: false, Commit: "中" },
                "外置输入的表情干扰了间接辅唯一上屏");
            foreach (char key in "ve/q") Require((await Send(key)).Composing, "外置输入补调以前提前上屏");
            Require((await Send('9')) is { Handled: true, Composing: false, Commit: "者" },
                "外置输入在形码后补声调至唯一时没有自动上屏");
            foreach (char key in "yive/q9") Require((await Send(key)) is { Composing: true, Commit.Length: 0 },
                "外置输入还有未选拼音时提前上屏");
            Require((await Send(BackSpace)).Composing && host.SmokeVisibleChoices().Contains(("这", "qc")) &&
                (await Send('9')).Composing && (await Send(' ')).Commit.EndsWith("者"),
                "外置输入声调锁字后无法退格重选并确认整句");

            int priorCount = CommittedWordCount("erwwma", "二维码");
            foreach (char key in "qkscmnerwwma/q")
                Require((await Send(key)).Composing, "外置输入句尾学词时提前上屏");
            Require((await Send(' ')).Commit == "请扫描二维码" &&
                CommittedWordCount("erwwma", "二维码") == priorCount + 1, "外置输入未与编辑器共享锁字对应的整词计数");

            foreach (char c in "ui") Require((await Send(c)).Composing, "外置输入候选翻页前无法组字");
            var first = host.SmokeVisibleChoices();
            var floating = Application.OpenForms.OfType<CandidatePopup.Floating>().Single(window => window.Visible);
            Control row = floating;
            var at = new Point(floating.Width / 2, floating.Height / 2);
            while (row.GetChildAtPoint(at) is { } child)
            {
                at.Offset(-child.Left, -child.Top);
                row = child;
            }
            at = row.PointToScreen(at);
            SendDraftSmokeMessage(row.Handle, 0x020A, (IntPtr)(-120 << 16), (IntPtr)((at.Y << 16) | (at.X & 0xffff)));
            var second = host.SmokeVisibleChoices();
            Require(second.Length > 0 && !second.SequenceEqual(first) && (await Send(' ')).Commit == second[0].Text,
                "外置候选框滚轮翻页后的首选与实际提交不同");

            foreach (char c in "xkxzxz d") Require((await Send(c)).Composing, "外置输入分选后无法续写");
            Require(host.SmokeVisibleChoices().Length == 0 && (await Send(TabKey)).Composing &&
                (await Send(EndKey)).Composing && (await Send(BackSpace)).Composing &&
                host.SmokeVisibleChoices().Length == 0 && (await Send(BackSpace)).Composing &&
                host.SmokeVisibleChoices().Length > 0 && (await Send(ReturnKey)).Commit == "xkxzxz",
                "外置输入追加后未能恢复全部拼音");

            foreach (var (keys, expected) in new[] { ("test'nihc", "test你好"), ("ni'API'\b'hc", "你API好"),
                ("niapihc", "你API好"), ("ni'Open API 'hc", "你Open API好") })
            {
                foreach (char key in keys)
                    Require(await Send(key == '\b' ? BackSpace : key) is { Handled: true, Composing: true, Commit: "" },
                        "外置中英文分隔提前写入正文");
                Require(host.SmokeVisibleChoices()[0].Text == expected, "外置输入只显示了英文后面的半句");
                var mixed = await Send(' ');
                Require(!mixed.Composing && mixed.Commit == expected, "外置中英文分隔没有按候选框内容上屏");
            }

            await Mixed("ni'Open API ");
            Require((await Send(' ')) is { Composing: false, Commit: "你Open API" }, "外置英文双空格确认错误");
            ValueTask<SystemInputReply> SearchKey(int key) => host.HandleAsync(new(1, 2, SystemInputCommand.Key, key,
                0, new Rectangle(100, 100, 2, 20), () => true, ClientPopup: true));
            using var initialFrame = (await SearchKey('u')).Frame;
            using var firstFrame = (await SearchKey('i')).Frame;
            string top = host.SmokeVisibleChoices()[0].Text;
            using var nextFrame = (await SearchKey(PageDownKey)).Frame;
            Require(firstFrame != null && nextFrame != null && top != host.SmokeVisibleChoices()[0].Text,
                "独立绘制的候选框未翻到下一页");
            using var previousFrame = (await SearchKey(PageUpKey)).Frame;
            Require(previousFrame != null && host.SmokeVisibleChoices()[0].Text == top && (await SearchKey(' ')).Commit == top,
                "独立绘制的候选框回到前页时确认内容错误");
        }

        (int Line, int Paragraph) MeasureDraftSpacing()
        {
            DraftEditor.SetSourceSelection(0, 0);
            editor.ScrollToCaret();
            int first = DraftEditor.GetPositionFromSourceIndex(0).Y;
            int secondLine = DraftEditor.GetPositionFromSourceIndex(draft.Text.IndexOf('\n') + 1).Y;
            int nextParagraph = DraftEditor.GetPositionFromSourceIndex(draft.Paragraphs[1].Start).Y;
            return (secondLine - first, nextParagraph - secondLine);
        }

        async Task VerifyChoiceToggle()
        {
            // Post through the WinForms filter. SendMessage or PerformClick
            // alone misses the AppClicked dismissal before mouse-down.
            using var host = new Form { StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(40, 40, 300, 240) };
            using var field = new DraftSettingsChoice(this, cloud: false) { Bounds = new Rectangle(12, 12, 160, 34) };
            field.SetOptions(new[] { "待办", "引用" }, 0);
            host.Controls.Add(field);
            host.Show(this);
            field.Focus();
            int releases = 0;
            field.MouseUp += (_, _) => releases++;
            var point = (IntPtr)((field.Height / 2 << 16) | field.Width / 2);
            for (int press = 1; press <= 3; press++)
            {
                Require(PostClick(field.Handle, 0x0201, (IntPtr)1, point) &&
                    PostClick(field.Handle, 0x0202, IntPtr.Zero, point), "无法模拟下拉框点击");
                await WaitUntil(() => releases == press);
                Require(field.ContextMenuStrip.Visible == (press % 2 == 1) && field.SelectedIndex == 0,
                    $"下拉框第 {press} 次单击开合或选项异常");
            }
            field.ContextMenuStrip.Close();
            host.Close();
            DraftEditor.Focus();

            [DllImport("user32.dll", EntryPoint = "PostMessageW")]
            static extern bool PostClick(IntPtr window, int message, IntPtr key, IntPtr state);
        }

        static async Task WaitUntil(Func<bool> condition,
            Func<string> details = null,
            [System.Runtime.CompilerServices.CallerArgumentExpression("condition")] string expected = null)
        {
            long deadline = Environment.TickCount64 + 2500;
            while (!condition() && Environment.TickCount64 < deadline) await Task.Delay(10);
            if (!condition()) throw new InvalidOperationException("等待编辑器状态超时，预期 " + (details?.Invoke() ?? expected));
        }
    }
}
