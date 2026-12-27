using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

/// <summary>Two editable views of the same Markdown text and native edit history.</summary>
public sealed partial class TrialDocumentEditor : RichTextBox
{
    internal static Color Paper => DraftPalette.Current.Paper;
    internal static Color SourcePaper => DraftPalette.Current.SourcePaper;
    internal static Color Ink => DraftPalette.Current.Ink;
    internal static Color SecondaryInk => DraftPalette.Current.SecondaryInk;
    internal static Color Accent => DraftPalette.Current.Accent;
    internal static Color Hover => DraftPalette.Current.Hover;
    internal static Color Chrome => DraftPalette.Current.Chrome;
    internal static Color Rule => DraftPalette.Current.Rule;

    private const int SetRedraw = 0x000B;
    private const int SetNativeSelection = 0x00B1;
    private const int SetMargins = 0x00D3;
    private const int PasteMessage = 0x0302;
    private const int SetCharacterFormat = 0x0444;
    private const int SetParagraphFormat = 0x0447;
    private const int GetOleInterface = 0x043C;
    private const int GetScrollPosition = 0x04DD;
    private const int SetScrollPosition = 0x04DE;
    private const int PositionFromChar = 0x0426; // RichEdit EM_POSFROMCHAR
    private const int CharFromPosition = 0x0427; // RichEdit EM_CHARFROMPOS
    private const int FormatSelection = 1;
    private const int FormatAll = 4;
    private const int SuspendUndo = -9999995;
    private const int ResumeUndo = -9999994;
    private const int SelectionStartActive = 1;
    // ITextDocument inherits IDispatch. Its slots expose layout and undo to the native control.
    private const int TextDocumentSelectionSlot = 8;
    private const int TextDocumentFreezeSlot = 18;
    private const int TextDocumentUnfreezeSlot = 19;
    private const int TextDocumentBeginEditCollectionSlot = 20;
    private const int TextDocumentEndEditCollectionSlot = 21;
    private const int TextDocumentUndoSlot = 22;
    private const int TextDocumentRangeSlot = 24;
    private const int TextRangeSetTextSlot = 8;
    private const int TextRangePointSlot = 54;
    private const int TextSelectionFlagsSlot = 58;

    private const uint Bold = 0x00000001;
    private const uint Italic = 0x00000002;
    private const uint Underline = 0x00000004;
    private const uint Strike = 0x00000008;
    private const uint Hidden = 0x00000100;
    private const uint AutomaticBackground = 0x04000000;
    private const uint FaceMask = 0x20000000;
    private const uint AutomaticColor = 0x40000000;
    private const uint SizeMask = 0x80000000;
    private const uint TextStyleMask = Bold | Italic | Underline | Strike;
    private const uint AllStyleMasks = Hidden | TextStyleMask | SizeMask | AutomaticColor | AutomaticBackground;

    private static readonly Guid TextDocumentId = new Guid("8cc497c0-a1df-11ce-8098-00aa0047be5d");
    private static readonly Regex Heading = new Regex(@"^[ ]{0,3}(?<level>#{1,6})[\t ]+(?=\S)", RegexOptions.Compiled);
    private static readonly Regex TaskPrefix = new Regex(@"^[ ]{0,3}[-+*][\t ]+\[(?<state>[ xX])\](?:[\t ]+|$)", RegexOptions.Compiled);
    private static readonly Regex OrderedPrefix = new Regex(@"^(?<indent>[ ]{0,3})(?<number>[0-9]{1,9})(?<separator>[.)])(?:[\t ]+|$)", RegexOptions.Compiled);
    private static readonly Regex Bullet = new Regex(@"^[ ]{0,3}[-+*][\t ]+(?!\[(?: |x|X)\][\t ])(?=\S)", RegexOptions.Compiled);
    private static readonly Regex Inline = new Regex(
        @"(?<!\\)(?:`(?<code>[^`\n]+)`|" +
        @"\*\*\*(?<both>[^*\n]+)\*\*\*|" +
        @"\*\*(?<bold>(?:[^*\n]|\*(?!\*)[^*\n]+\*)+)\*\*|" +
        @"__(?<bold>(?:[^_\n]|_(?!_)[^_\n]+_)+)__|" +
        @"~~(?<strike>[^~\n]+)~~|" +
        @"<u>(?<underline>[^\n]+?)</u>|" +
        @"==(?<highlight>[^=\n]+)==|" +
        @"(?<!\*)\*(?!\*)(?<italic>(?:[^*\n]|\*\*(?!\*)[^*\n]+\*\*)+)\*(?!\*)|" +
        @"(?<![\w_])_(?<italic>(?:[^_\n]|__(?!_)[^_\n]+__)+)_(?![\w_])|" +
        @"\[(?<link>[^\[\]\n]+)\]\((?:[^()\n]|\([^()\n]*\))+\))",
        RegexOptions.Compiled);
    private static readonly string[] InlineGroups = { "code", "both", "bold", "strike", "underline", "highlight", "italic", "link" };
    private static readonly float[] HeadingScale = { 1.63f, 1.40f, 1.23f, 1.12f, 1.05f, 1f };
    private static readonly char[] MarkdownMarkers = { '#', '*', '_', '~', '`', '-', '+', '>', '[', '<', '=', '\\' };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CharacterFormat
    {
        public uint StructSize;
        public uint Mask;
        public uint Effects;
        public int Height;
        public int Offset;
        public int TextColor;
        public byte CharacterSet;
        public byte PitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FaceName;
        public ushort Weight;
        public short Spacing;
        public int BackgroundColor;
        public uint Locale;
        public uint Reserved;
        public short Style;
        public ushort Kerning;
        public byte UnderlineType;
        public byte Animation;
        public byte RevisionAuthor;
        public byte ReservedByte;
    }

    // PARAFORMAT2. Only the fields selected by Mask are written.
    [StructLayout(LayoutKind.Explicit, Size = 188)]
    private struct ParagraphFormat
    {
        [FieldOffset(0)] public uint StructSize;
        [FieldOffset(4)] public uint Mask;
        [FieldOffset(8)] public ushort Numbering;
        [FieldOffset(12)] public int StartIndent;
        [FieldOffset(16)] public int RightIndent;
        [FieldOffset(20)] public int HangingIndent;
        [FieldOffset(164)] public int LineSpacing;
        [FieldOffset(170)] public byte LineSpacingRule;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }


    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UndoCommand(IntPtr document, int count, out int actual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FreezeCommand(IntPtr document, out int count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EditCollectionCommand(IntPtr document);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int OpenTextRange(IntPtr document, int start, int end, out IntPtr range);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetRangeText(IntPtr range, [MarshalAs(UnmanagedType.BStr)] string value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetRangePoint(IntPtr range, int options, out int x, out int y);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetTextSelection(IntPtr document, out IntPtr selection);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetSelectionFlags(IntPtr selection, out int flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HideCaret(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCaretPos(out Point position);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out NativeRectangle rectangle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUpdateRect(IntPtr window, out NativeRectangle rectangle, bool erase);

    [DllImport("gdi32.dll")]
    private static extern int GetPixel(IntPtr dc, int x, int y);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr parameter, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr parameter, ref CharacterFormat data);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr parameter, ref ParagraphFormat data);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr parameter, ref NativePoint data);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, ref NativePoint point, IntPtr index);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr parameter, out IntPtr data);

    private (int Start, int Length, DraftReviewHighlight Kind)[] reviewHighlights = Array.Empty<(int, int, DraftReviewHighlight)>();
    private string lastDocument = "";
    private bool replacingDocument;
    private bool formatting;
    private bool hasEmoji;
    private readonly Dictionary<(string Text, Size Bounds, Color Paper, int FontSize), Bitmap> emojiImages = new();
    private bool hasBullets;
    private int previewMargin;
    private int lastNativeTextClientWidth = -1;
    private bool adjustingCaret;
    private bool settingSourceSelection;
    private int lastCaret;
    private int editableBlankLine = -1;
    private enum TailClick { None, Continue, Append }
    private (Rectangle Area, TailClick Target) tailClick;
    private string numberedSource;
    private readonly Dictionary<int, int> orderedNumbers = new();
    private DraftPalette appliedPalette;

    internal void ApplyCurrentTheme()
    {
        // Activating a restored tab immediately follows its initial formatting.
        // Reformat only if the palette changed while the tab was hidden.
        if (ReferenceEquals(appliedPalette, DraftPalette.Current)) return;
        ClearEmojiImages();
        if (IsHandleCreated) RefreshFormatting(applyTheme: true);
        else SetThemeColors();
    }

    private void SetThemeColors()
    {
        BackColor = IsRendered ? Paper : SourcePaper;
        ForeColor = Ink;
        appliedPalette = DraftPalette.Current;
    }

    // A process exit can pump WM_PAINT while WinForms is releasing native
    // handles on another thread, without first disposing the form.
    private static volatile bool exiting;
    static TrialDocumentEditor() => AppDomain.CurrentDomain.ProcessExit += (_, _) => exiting = true;

    public TrialDocumentEditor()
    {
        DetectUrls = false;
        EnableAutoDragDrop = false;
        BorderStyle = BorderStyle.None;
        ScrollBars = RichTextBoxScrollBars.None;
        HideSelection = false;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int NoOleDragDrop = 0x00000008;
            CreateParams parameters = base.CreateParams;
            // File drops belong to the host; RichEdit would also insert the native object.
            parameters.Style |= NoOleDragDrop;
            return parameters;
        }
    }

    public string DocumentText
    {
        get => Text;
        set
        {
            // Setting RichEdit.Text replaces the entire formatted buffer, even
            // when the files happen to have identical first or last lines.
            manualTailClearance = null;
            replacingDocument = true;
            try { Text = value ?? ""; }
            finally { replacingDocument = false; }
            // Loading a file can leave the caret at zero without a selection event.
            UpdateInlineEditing();
        }
    }
    public int SourceSelectionStart => SelectionStart;
    public int SourceSelectionLength => SelectionLength;
    private (int Start, int Length, bool Backward)? nativeEditSelection;
    internal (int Start, int Length)? NativeEditRange { get; private set; }

    internal string SourceForCopy(int start, int length)
    {
        string source = lastDocument;
        if (!IsRendered || length == 0) return ImagePathsForCopy(source.Substring(start, length));

        int end = start + length;
        // Include a following line break when the selection ends on its hidden marker.
        int limit = Math.Min(end + 1, source.Length);
        var copiedFrom = start;
        StringBuilder prepared = null;
        for (int newline = source.IndexOf('\n', start, limit - start); newline >= 0;
            newline = source.IndexOf('\n', newline + 1, limit - newline - 1))
        {
            int marker = newline - 1;
            if (marker < start || IsLiteralPosition(marker) || !HasMarkdownLineBreakMarker(source, newline)) continue;
            (prepared ??= new StringBuilder(length)).Append(source, copiedFrom, marker - copiedFrom);
            copiedFrom = newline;
        }
        return ImagePathsForCopy(prepared == null ? source.Substring(start, length) :
            prepared.Append(source, copiedFrom, end - copiedFrom).ToString());
    }

    public bool IsRendered { get; private set; } = true;
    internal Func<Keys, bool> TrialShortcut { get; set; }
    internal Func<bool> PasteImages { get; set; }
    internal Func<Keys, bool> IsSinglePressShortcut { get; set; }
    internal Func<Point?, bool> RequestContextMenu { get; set; }
    internal Func<bool> ActivateWithoutMovingCaret { get; set; }
    internal event Action AppendParagraphRequested;
    internal event Action NativeTextClientWidthChanged;

    internal int NativeTextClientWidth => IsHandleCreated && GetClientRect(Handle, out NativeRectangle rectangle)
        ? rectangle.Right - rectangle.Left : ClientSize.Width;

    protected override bool ProcessCmdKey(ref Message message, Keys keys)
    {
        const long keyWasDown = 1L << 30;
        if ((message.LParam.ToInt64() & keyWasDown) != 0 && TrialShortcut != null &&
            (keys == (Keys.Control | Keys.A) || IsSinglePressShortcut?.Invoke(keys) == true))
            return true;
        if ((keys is Keys.Apps or (Keys.Shift | Keys.F10)) && RequestContextMenu?.Invoke(null) == true)
            return true;
        if (TrialShortcut?.Invoke(keys) == true) return true;

        // RichEdit stores alignment, line spacing and super/subscript in its
        // undo stack, but none are part of the saved text. Check these only
        // after the editor's own commands and user-defined shortcuts.
        if (keys is (Keys.Control | Keys.L) or (Keys.Control | Keys.R) or (Keys.Control | Keys.J)
            or (Keys.Control | Keys.D1) or (Keys.Control | Keys.D2) or (Keys.Control | Keys.D5)
            or (Keys.Control | Keys.Oemplus) or (Keys.Control | Keys.Shift | Keys.Oemplus))
            return true;
        // Ctrl+I generates a TAB character that can overwrite the selection.
        if (keys is (Keys.Control | Keys.I) or (Keys.Control | Keys.Shift | Keys.I)) return true;
        return base.ProcessCmdKey(ref message, keys);
    }

    public bool DispatchCharacter(char key)
    {
        var input = new KeyPressEventArgs(key);
        OnKeyPress(input);
        return input.Handled;
    }

    public void ToggleRendering()
    {
        IsRendered = !IsRendered;
        editingBlock = -1;
        BackColor = IsRendered ? Paper : SourcePaper;
        ApplyEditorMargins();
        TrimRenderedSelection();
        SkipRenderedSeparator();
        RefreshFormatting();
    }

    public void SetSourceSelection(int start, int length)
    {
        start = Math.Clamp(start, 0, TextLength);
        bool previous = settingSourceSelection;
        settingSourceSelection = true;
        try { Select(start, Math.Clamp(length, 0, TextLength - start)); }
        finally { settingSourceSelection = previous; }
    }

    public void ReplaceSourceRange(int start, int length, string text)
    {
        SetSourceSelection(start, length);
        // SelectedText may raise the managed event after its native send returns.
        var previous = nativeEditSelection;
        nativeEditSelection = (SelectionStart, SelectionLength, false);
        try { SelectedText = text ?? ""; }
        finally { nativeEditSelection = previous; }
    }

    // The WinForms coordinate helpers materialize Text on every lookup. Use
    // RichEdit's 32-bit character offsets directly, including past 64K.
    public override int GetCharIndexFromPosition(Point point)
    {
        if (exiting || Disposing || IsDisposed) return 0;
        if (!IsHandleCreated) return base.GetCharIndexFromPosition(point);
        var native = new NativePoint { X = point.X, Y = point.Y };
        int index = (int)SendMessage(Handle, CharFromPosition, IntPtr.Zero, ref native);
        return Math.Clamp(index, 0, Math.Max(0, TextLength - 1));
    }

    public override Point GetPositionFromCharIndex(int index)
    {
        if (exiting || Disposing || IsDisposed) return Point.Empty;
        if (!IsHandleCreated || index < 0 || index > TextLength) return base.GetPositionFromCharIndex(index);
        var point = new NativePoint();
        SendMessage(Handle, PositionFromChar, ref point, new IntPtr(index));
        return new Point(point.X, point.Y);
    }

    public Point GetPositionFromSourceIndex(int index) => GetPositionFromCharIndex(Math.Clamp(index, 0, TextLength));

    internal bool RepeatingDown { get; private set; }

    protected override bool ProcessKeyEventArgs(ref Message message)
    {
        const long keyWasDown = 1L << 30;
        if (message.Msg != 0x0100 || message.WParam != (IntPtr)Keys.Down ||
            (message.LParam.ToInt64() & keyWasDown) == 0) return base.ProcessKeyEventArgs(ref message);
        RepeatingDown = true;
        try { return base.ProcessKeyEventArgs(ref message); }
        finally { RepeatingDown = false; }
    }

    internal bool MoveCaretToEndFromLastLine(int end)
    {
        int caret = SelectionStart;
        if (SelectionLength != 0 || caret >= end) return false;
        int lastLine = GetLineFromCharIndex(end);
        if (GetLineFromCharIndex(caret) != lastLine) return false;
        // A soft wrap shares one source index between the end of the earlier row and the next row's start.
        if (lastLine > 0 && caret == GetFirstCharIndexFromLine(lastLine) && Focused &&
            GetCaretPos(out Point nativeCaret) && nativeCaret.Y < GetPositionFromCharIndex(caret).Y) return false;

        SetSourceSelection(end, 0);
        RevealWritingCaret();
        return true;
    }

    internal static int TaskPrefixLength(string line) => TaskPrefix.Match(line).Length;

    private int FirstBodyCharacter(int start, int prefix)
    {
        string source = lastDocument;
        int body = start + prefix;
        int visible = body;
        // RichEdit can place the caret after all adjacent hidden delimiters
        // and expands edits inside that run. Preserve any inline openers.
        if (body < source.Length && Array.IndexOf(MarkdownMarkers, source[body]) >= 0)
        {
            string line = MaskMath(source[start..LineEnd(source, start)], start);
            foreach (var run in NestedInlineRuns(line, prefix))
                if (run.Start == visible - start) visible = start + run.BodyStart;
        }
        return visible;
    }

    private static Match TaskMarker(string source, int line, int end)
    {
        if (end - line < 5 || source[line] is not ('-' or '+' or '*' or ' ')) return null;
        var match = TaskPrefix.Match(source, line, end - line);
        return match.Success ? match : null;
    }

    internal (int Start, int Length, int Visible)? TaskMarkerAtCaret(bool backward)
    {
        int caret = SelectionStart;
        int line = LineStart(lastDocument, caret);
        int end = LineEnd(lastDocument, line);
        var task = TaskMarker(lastDocument, line, end);
        if (task == null || (!backward && line + task.Length < end) || IsLiteralPosition(line)) return null;
        if (caret > line + task.Length && Array.IndexOf(MarkdownMarkers, lastDocument[caret - 1]) < 0) return null;
        int visible = FirstBodyCharacter(line, task.Length);
        return caret <= visible ? (line, task.Length, visible) : null;
    }

    internal (int Start, int End) TaskLineRange(int index)
    {
        int start = LineStart(lastDocument, Math.Clamp(index, 0, lastDocument.Length));
        return (start, LineEnd(lastDocument, start));
    }

    internal Match TaskStartingAt(int line, int end)
    {
        var item = TaskMarker(lastDocument, line, end);
        return item != null && !IsLiteralPosition(line) ? item : null;
    }

    // A Shift+Enter line belongs to its task until a blank line or another
    // Markdown block. Keep the single LF in the document and indent in layout.
    internal Match TaskItemAt(int position)
    {
        string source = lastDocument;
        if ((uint)position > (uint)source.Length) return null;
        int line = LineStart(source, position);
        int end = LineEnd(source, line);
        while (!IsLiteralPosition(line))
        {
            var item = TaskMarker(source, line, end);
            if (item != null) return item;
            if (line == 0 || !CanContinueTask(source, line, end, line == source.Length || line == editableBlankLine))
                break;
            end = line - 1;
            line = LineStart(source, end);
        }
        return null;
    }

    private static bool CanContinueTask(string source, int start, int end, bool editingEmpty = false)
    {
        var line = source.AsSpan(start, end - start);
        if (line.IsWhiteSpace()) return editingEmpty;
        if (line[0] is not (' ' or '>' or '#' or '_' or '*' or '-' or '+') && !char.IsAsciiDigit(line[0])) return true;
        return QuotePrefixAt(source, start) == 0 && !Heading.IsMatch(line) && !IsRule(line) &&
            !Bullet.IsMatch(line) && !TaskPrefix.IsMatch(line) && !OrderedPrefix.IsMatch(line);
    }

    private static bool TaskBoundaryChanged(string current, string previous, int start, int oldEnd)
    {
        // A checkbox change affects all its soft lines. An ordinary keystroke
        // in the same document should still reformat only the edited line.
        if (previous.AsSpan(start, oldEnd - start).Contains('\n') ||
            current.AsSpan(start, oldEnd - start + current.Length - previous.Length).Contains('\n')) return true;
        int line = LineStart(current, start);
        int before = LineEnd(previous, line), after = LineEnd(current, line);
        var oldItem = TaskMarker(previous, line, before);
        var newItem = TaskMarker(current, line, after);
        if (oldItem != null || newItem != null)
            return oldItem?.Groups["state"].Value != newItem?.Groups["state"].Value;
        return CanContinueTask(previous, line, before) != CanContinueTask(current, line, after);
    }

    internal static Match GetHeadingPrefix(string line) => Heading.Match(line);
    internal static Match GetOrderedPrefix(string line) => OrderedPrefix.Match(line);

    internal static (Match Item, int LineStart, int LineEnd, int BodyStart) OrderedItemAt(string source, int position)
    {
        int start = LineStart(source, position);
        int end = LineEnd(source, start);
        Match item = OrderedPrefix.Match(source, start, end - start);
        if (item.Success) return (item, start, end, start + item.Length);

        int spaces = LeadingSpaces(source, start, end);
        if (spaces < 2) return default;
        int line = start;
        while (line > 0)
        {
            int previous = LineStart(source, line - 1);
            item = OrderedPrefix.Match(source, previous, line - previous - 1);
            if (item.Success)
                return spaces >= item.Length ? (item, start, end, start + item.Length) : default;
            if (LeadingSpaces(source, previous, line - 1) < 2 || source.AsSpan(previous, line - previous - 1).IsWhiteSpace()) break;
            line = previous;
        }
        return default;
    }

    internal int OrderedNumber(string source, Match item)
    {
        if (!ReferenceEquals(numberedSource, source))
        {
            numberedSource = source;
            orderedNumbers.Clear();
        }
        if (orderedNumbers.TryGetValue(item.Index, out int ordinal)) return ordinal;

        var preceding = new List<int>();
        Match entry = item;
        while (!orderedNumbers.TryGetValue(entry.Index, out ordinal))
        {
            preceding.Add(entry.Index);
            Match previous = entry.Index == 0 ? null : OrderedItemAt(source, entry.Index - 1).Item;
            if (previous == null || previous.Index >= entry.Index ||
                previous.Groups["indent"].Length != entry.Groups["indent"].Length ||
                previous.Groups["separator"].ValueSpan[0] != entry.Groups["separator"].ValueSpan[0])
            {
                ordinal = int.Parse(entry.Groups["number"].ValueSpan, CultureInfo.InvariantCulture) - 1;
                break;
            }
            entry = previous;
        }
        for (int i = preceding.Count - 1; i >= 0; i--) orderedNumbers[preceding[i]] = ++ordinal;
        return ordinal;
    }

    internal bool HasListMarkers { get; private set; }
    internal event Action<TrialDocumentEditor, IntPtr, Rectangle> PaintListMarkers;

    internal IEnumerable<(string Number, Point Position)> VisibleOrderedLabels(int from, int to)
    {
        foreach (var marker in VisibleListMarkers(from, to, WritingLineHeight))
            if (marker.Number != null) yield return (marker.Number, marker.Position);
    }

    internal IEnumerable<(Point Position, string Number, int StateIndex, bool Completed)>
        VisibleListMarkers(int from, int to, int lineHeight)
    {
        if (!IsRendered || lastDocument.Length == 0) yield break;
        string source = lastDocument;
        int bottom = ClientSize.Height;
        Point? viewport = WritingWheelActive ? motionViewport ?? GetViewport() : null;
        int next = LineStart(source, from);
        while (next < source.Length && next <= to)
        {
            int line = next;
            int end = LineEnd(source, line);
            next = end + 1;
            // Both patterns allow up to three spaces and have disjoint prefixes.
            int prefix = line;
            while (prefix < end && prefix - line < 3 && source[prefix] == ' ') prefix++;
            if (prefix == end) continue;
            bool ordered = char.IsAsciiDigit(source[prefix]);
            if (!ordered && source[prefix] is not ('-' or '+' or '*')) continue;
            Match item = (ordered ? OrderedPrefix : TaskPrefix).Match(source, line, end - line);
            if (!item.Success || IsLiteralPosition(line)) continue;
            int body = line + item.Length;
            Point position = WritingLabelPosition(body < end ? body : line, viewport);
            if (position.Y <= -2 * lineHeight || position.Y >= bottom) continue;
            if (ordered)
            {
                string number = OrderedNumber(source, item).ToString(CultureInfo.InvariantCulture);
                yield return (position, number + item.Groups["separator"].Value, -1, false);
            }
            else
            {
                int index = item.Groups["state"].Index;
                yield return (position, null, index, source[index] != ' ');
            }
        }
    }

    internal bool TryToggleTask(int index, out bool completed)
    {
        completed = false;
        string source = lastDocument;
        if (ReadOnly || !IsRendered || index < 0 || index >= source.Length || IsLiteralPosition(index)) return false;
        int start = LineStart(source, index);
        int end = source.IndexOf('\n', index);
        if (end < 0) end = source.Length;
        Match task = TaskPrefix.Match(source, start, end - start);
        if (!task.Success || task.Groups["state"].Index != index) return false;

        // Selecting the hidden prefix can snap to a neighbouring emphasis delimiter.
        // Edit the one state character independently of the user's selection.
        completed = source[index] == ' ';
        return TryReplaceRenderedRange(index, 1, completed ? "x" : " ");
    }

    private bool holdingEditView;

    // Unfreezing a TOM range scrolls RichEdit to its live selection. Keep that
    // intermediate view off screen, including during selection restoration.
    internal void EditKeepingViewport(Action edit, Func<int, int> mapPosition = null)
    {
        if (holdingEditView || !IsHandleCreated || !Visible) { edit(); return; }
        StopWritingMotion();
        Point before = GetViewport();
        // Rewrapping a paragraph taller than the window changes the document
        // Y of the text being read. Anchor the first visible row by character.
        int anchor = mapPosition != null && before.Y > 0
            ? GetCharIndexFromPosition(new Point(ClientSize.Width / 2, 0)) : -1;
        int row = anchor < 0 ? 0 : GetPositionFromSourceIndex(anchor).Y;
        holdingEditView = true;
        SendMessage(Handle, SetRedraw, IntPtr.Zero, IntPtr.Zero);
        try
        {
            edit();
            Point target = before;
            if (anchor >= 0)
                target.Y = GetViewport().Y + GetPositionFromSourceIndex(mapPosition(anchor)).Y - row;
            RestoreViewport(target);
        }
        finally
        {
            editFramePending = true;
            SendMessage(Handle, SetRedraw, new IntPtr(1), IntPtr.Zero);
            holdingEditView = false;
            Invalidate();
        }
        if (GetViewport() != before) OnVScroll(EventArgs.Empty);
    }

    // Edit independently of RichEdit's live selection. A visible Select/SelectedText
    // pair can paint a full paragraph of selection before TextChanged even fires.
    internal bool TryReplaceRenderedRange(int start, int length, string text)
    {
        if (ReadOnly || !IsRendered) return false;
        StopWritingMotion();
        IntPtr document = OpenTextDocument();
        if (document == IntPtr.Zero) return false;
        try { return SetRenderedRange(document, start, length, text, freeze: true); }
        finally { Marshal.Release(document); }
    }

    private bool SetRenderedRange(IntPtr document, int start, int length, string text, bool freeze)
    {
        IntPtr range = IntPtr.Zero;
        bool frozen = false;
        try
        {
            var open = TextDocumentMethod<OpenTextRange>(document, TextDocumentRangeSlot);
            if (open(document, start, start + length, out range) < 0 || range == IntPtr.Zero) return false;
            if (freeze)
                frozen = TextDocumentMethod<FreezeCommand>(document, TextDocumentFreezeSlot)(document, out int count) == 0 && count > 0;
            var set = TextDocumentMethod<SetRangeText>(range, TextRangeSetTextSlot);
            editFramePending = true;
            return set(range, text.Replace('\n', '\r')) == 0;
        }
        finally
        {
            if (frozen) TextDocumentMethod<FreezeCommand>(document, TextDocumentUnfreezeSlot)(document, out _);
            if (range != IntPtr.Zero) Marshal.Release(range);
        }
    }

    internal void ReplaceStyleMarkers(List<TrialDraftSession.StyleEdit> edits)
    {
        if (edits.Count == 1)
        {
            var edit = edits[0];
            if (!TryReplaceRenderedRange(edit.Start, edit.Before.Length, edit.After))
                ReplaceSourceRange(edit.Start, edit.Before.Length, edit.After);
            return;
        }

        IntPtr document = OpenTextDocument();
        if (document != IntPtr.Zero)
        {
            try
            {
                var begin = TextDocumentMethod<EditCollectionCommand>(document, TextDocumentBeginEditCollectionSlot);
                var finish = TextDocumentMethod<EditCollectionCommand>(document, TextDocumentEndEditCollectionSlot);
                if (begin(document) == 0)
                {
                    // Group just the marker changes. Don't reparse, move the
                    // caret, or notify autosave for each intermediate edit.
                    bool frozen = false;
                    formatting = true;
                    try
                    {
                        frozen = TextDocumentMethod<FreezeCommand>(document, TextDocumentFreezeSlot)(document, out int count) == 0 && count > 0;
                        for (int i = edits.Count - 1; i >= 0; --i)
                        {
                            var edit = edits[i];
                            if (!SetRenderedRange(document, edit.Start, edit.Before.Length, edit.After, freeze: false))
                                ReplaceSourceRange(edit.Start, edit.Before.Length, edit.After);
                        }
                    }
                    finally
                    {
                        try
                        {
                            if (frozen) TextDocumentMethod<FreezeCommand>(document, TextDocumentUnfreezeSlot)(document, out _);
                            finish(document);
                        }
                        finally { formatting = false; }
                        OnTextChanged(EventArgs.Empty);
                    }
                    return;
                }
            }
            finally { Marshal.Release(document); }
        }

        // Older RichEdit implementations may lack edit collections.
        int start = edits[0].Start, end = edits[^1].Start + edits[^1].Before.Length;
        var replacement = new StringBuilder();
        int position = start;
        foreach (var edit in edits)
        {
            replacement.Append(lastDocument, position, edit.Start - position).Append(edit.After);
            position = edit.Start + edit.Before.Length;
        }
        if (!TryReplaceRenderedRange(start, end - start, replacement.ToString()))
            ReplaceSourceRange(start, end - start, replacement.ToString());
    }

    private static int LineStart(string text, int index) => index <= 0 ? 0 : text.LastIndexOf('\n', index - 1) + 1;

    private static int LineEnd(string text, int start)
    {
        int end = text.IndexOf('\n', start);
        return end < 0 ? text.Length : end;
    }

    private static int LeadingSpaces(string text, int start, int end)
    {
        int current = start;
        while (current < end && text[current] == ' ') current++;
        return current - start;
    }

    public Point GetViewport()
    {
        if (!IsHandleCreated) return Point.Empty;
        var position = new NativePoint();
        SendMessage(Handle, GetScrollPosition, IntPtr.Zero, ref position);
        return new Point(position.X, position.Y);
    }

    public void RestoreViewport(Point position)
    {
        StopWritingMotion();
        if (!IsHandleCreated) return;
        SetWritingViewport(position, GetViewport());
    }

    private Point SetWritingViewport(Point position, Point before)
    {
        var point = new NativePoint { X = position.X, Y = Math.Clamp(position.Y, 0, WritingScrollMaximum) };
        if (point.X == before.X && point.Y == before.Y) return before;
        SendMessage(Handle, SetScrollPosition, IntPtr.Zero, ref point);
        Point after = GetViewport();
        if (after != before) OnVScroll(EventArgs.Empty);
        return after;
    }

    private (int Start, int Length, bool Local)[] pendingReviews = Array.Empty<(int, int, bool)>();

    internal bool IsPendingReviewAt(int index) =>
        pendingReviews.Any(range => index >= range.Start && index < range.Start + range.Length);

    public bool SetReviewHighlights(IEnumerable<(int Start, int Length)> ranges,
        IEnumerable<(int Start, int Length, bool Local)> pending = null, IEnumerable<(int Start, int Length)> local = null)
    {
        var localMarks = (local ?? Array.Empty<(int, int)>()).Select(r => (r.Item1, r.Item2, DraftReviewHighlight.Local));
        var cloudMarks = (ranges ?? Array.Empty<(int, int)>()).Select(r => (r.Item1, r.Item2, DraftReviewHighlight.Cloud));
        return SetReviewHighlights(localMarks.Concat(cloudMarks), pending);
    }

    internal bool SetReviewHighlights(IEnumerable<(int Start, int Length, DraftReviewHighlight Kind)> ranges,
        IEnumerable<(int Start, int Length, bool Local)> pending)
    {
        var next = ranges.Where(range => range.Start >= 0 && range.Length > 0).ToArray();
        var waiting = pending?.ToArray() ?? Array.Empty<(int, int, bool)>();
        if (reviewHighlights.SequenceEqual(next) && pendingReviews.SequenceEqual(waiting)) return false;
        pendingReviews = waiting;
        motionViewport = null;
        reviewHighlights = next;
        RefreshFormatting();
        return true;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // RichEdit can enable word snapping even when WinForms reports
        // AutoWordSelection == false. Clear just that bit on each new handle.
        const int EmSetOptions = 0x044D, EcoOpAnd = 3, EcoAutoWordSelection = 1;
        SendMessage(Handle, EmSetOptions, (IntPtr)EcoOpAnd, (IntPtr)~EcoAutoWordSelection);
        ApplyEditorMargins();
        if (reviewHighlights != null) RefreshFormatting(applyTheme: true);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        ApplyEditorMargins();
        base.OnSizeChanged(e);
    }

    private void ApplyEditorMargins()
    {
        if (!IsHandleCreated || changingZoom) return;
        motionViewport = null;
        writingLabelPositions.Clear();
        paragraphCenterOffsets.Clear();
        writingDocumentBottom = -1;
        // RichEdit's formatting rectangle uses client pixels. Reserve the full rail width at every zoom level.
        float zoom = ZoomFactor;
        int margin = EditorMargin(zoom);
        int rightMargin = margin + previewMargin;
        SendMessage(Handle, SetMargins, new IntPtr(3), new IntPtr(margin | (rightMargin << 16)));
        ResizeImageLines();
    }

    private int EditorMargin(float zoom) => Math.Min((int)(ClientSize.Width / (12 * zoom)),
        (int)Math.Round(DeviceDpi * (IsRendered ? 24.0 : 13.0) / 96));

    private bool changingZoom;
    private bool zoomPreview;
    private bool editFramePending;

    internal void SetZoomPreview(bool active)
    {
        if (zoomPreview == active) return;
        zoomPreview = active;
        if (active)
        {
            ClearPaintedCaret();
            return;
        }
        ReleaseMotionFrame();
        RestartCaretBlink();
        if (!Disposing) Invalidate();
    }

    internal void BeginZoomLayout()
    {
        StopWritingMotion();
        changingZoom = true;
    }

    internal void EndZoomLayout()
    {
        changingZoom = false;
        ApplyEditorMargins();
    }

    internal void SetDraftUiZoom(float scale)
    {
        if (Math.Abs(ZoomFactor - scale) < 0.001f) return;
        ZoomFactor = scale;
        ClearEmojiImages();
        ApplyEditorMargins();
        Invalidate();
    }

    internal void ReservePreviewMargin(int pixels)
    {
        if (previewMargin == pixels) return;
        previewMargin = pixels;
        ApplyEditorMargins();
    }

    protected override void OnTextChanged(EventArgs e)
    {
        if (formatting) return;
        int before = lastDocument.Length;
        SetZoomPreview(false);
        StopWritingMotion();
        RefreshFormatting(localEdit: !replacingDocument);
        var previous = NativeEditRange;
        NativeEditRange = null;
        if (!replacingDocument && nativeEditSelection is { } edit)
        {
            // Deleting a word or surrogate pair can remove several UTF-16 units.
            int removed = before - lastDocument.Length;
            if (removed <= edit.Length)
                NativeEditRange = (edit.Start, edit.Length);
            else if (edit.Length == 0)
            {
                int start = edit.Backward ? edit.Start - removed : edit.Start;
                if (start >= 0 && start == SelectionStart) NativeEditRange = (start, removed);
            }
        }
        try { base.OnTextChanged(e); }
        finally { NativeEditRange = previous; }
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        UpdateInlineEditing();
        RestartCaretBlink();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        motionViewport = null;
        base.OnLostFocus(e);
        UpdateInlineEditing();
        StopCaretBlink();
    }

    protected override void OnSelectionChanged(EventArgs e)
    {
        motionViewport = null;
        if (formatting || adjustingCaret) return;
        RestartCaretBlink();
        // A text edit can move the native selection before TextChanged updates the source snapshot.
        if (TextLength == lastDocument.Length)
        {
            if (!settingSourceSelection)
            {
                // Let RichEdit keep its original anchor while the user extends the selection.
                if ((MouseButtons & MouseButtons.Left) == 0 && (ModifierKeys & Keys.Shift) == 0)
                    TrimRenderedSelection();
                SkipRenderedSeparator();
            }
            if (EditableBlankLine(lastDocument, SelectionStart, SelectionLength) != editableBlankLine)
                RefreshFormatting();
            else if ((MouseButtons & MouseButtons.Left) == 0)
                UpdateInlineEditing();
            UpdateBlockEditing();
        }
        lastCaret = SelectionStart;
        base.OnSelectionChanged(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        StopWritingMotion();
        tailClick = default;
        if (e.Button == MouseButtons.Left && e.Clicks == 1 && ModifierKeys == Keys.None &&
            AppendParagraphRequested != null)
        {
            TailClick target = GetTailClick(e.Location);
            if (target != TailClick.None)
            {
                Size drag = SystemInformation.DragSize;
                tailClick = (new Rectangle(e.X - drag.Width / 2, e.Y - drag.Height / 2, drag.Width, drag.Height), target);
            }
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!tailClick.Area.Contains(e.Location)) tailClick = default;
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        var click = tailClick;
        tailClick = default;
        if (e.Button == MouseButtons.Left)
        {
            FinishRenderedSelection();
            UpdateInlineEditing();
        }
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || ModifierKeys != Keys.None ||
            !click.Area.Contains(e.Location) || GetTailClick(e.Location) != click.Target) return;

        // RichEdit projects a click below the last row onto its horizontal position.
        // Only snap a completed click, so the native drag anchor stays intact.
        if (click.Target == TailClick.Continue)
        {
            int end = TextLength;
            // Typing after a hidden closing fence would turn it into code.
            if (IsRendered && CodeBlockAt(end - 1) is { IsClosed: true } block)
            {
                if (block.BodyStart == block.BodyEnd)
                {
                    AppendParagraphRequested?.Invoke();
                    return;
                }
                end = block.BodyEnd - 1;
            }
            SetSourceSelection(end, 0);
        }
        else if (click.Target == TailClick.Append && SelectionLength == 0)
            AppendParagraphRequested?.Invoke();
    }

    private TailClick GetTailClick(Point location)
    {
        if (ReadOnly || location.X < 0 || location.X >= NativeTextClientWidth ||
            location.Y < 0 || location.Y >= ClientSize.Height || lastDocument.AsSpan().IsWhiteSpace())
            return TailClick.None;

        // Measure the end caret just like the scrolling viewport. Existing blank
        // lines, soft wraps and hidden Markdown fences remain part of the document.
        if (!TryGetDocumentLineBottom(lastDocument.Length, out int bottom) || location.Y < bottom)
            return TailClick.None;

        // Leave a little more room for starting a new paragraph at any zoom.
        return location.Y - bottom < WritingContinueHeight ? TailClick.Continue : TailClick.Append;
    }

    internal bool TryGetDocumentLineBottom(int position, out int bottom)
    {
        bottom = 0;
        IntPtr document = OpenTextDocument();
        if (document == IntPtr.Zero) return false;
        try
        {
            var open = TextDocumentMethod<OpenTextRange>(document, TextDocumentRangeSlot);
            if (open(document, position, position, out IntPtr range) < 0 || range == IntPtr.Zero) return false;
            try
            {
                const int client = 256, allowOffClient = 512, start = 32, bottomEdge = 8;
                var point = TextDocumentMethod<GetRangePoint>(range, TextRangePointSlot);
                return point(range, client | allowOffClient | start | bottomEdge, out _, out bottom) == 0;
            }
            finally { Marshal.Release(range); }
        }
        finally { Marshal.Release(document); }
    }

    internal int BreaksToAppendParagraph()
    {
        string source = lastDocument;
        int start = LineStart(source, source.Length);
        if (!source.AsSpan(start).IsWhiteSpace()) return 2;
        return start == 0 || AtParagraphSeparator(source, start - 1) ? 0 : 1;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey)
            FinishRenderedSelection();
        base.OnKeyUp(e);
    }

    private void FinishRenderedSelection()
    {
        if (!formatting && !adjustingCaret && TextLength == lastDocument.Length && TrimRenderedSelection())
            OnSelectionChanged(EventArgs.Empty);
    }

    private bool TrimRenderedSelection()
    {
        if (!IsRendered || SelectionLength == 0) return false;
        string source = lastDocument;
        int originalStart = SelectionStart;
        int originalEnd = originalStart + SelectionLength;
        if (originalEnd > source.Length) return false;

        int start = originalStart;
        int end = originalEnd;
        while (start < end && AtParagraphSeparator(source, start)) start++;
        while (end > start && AtParagraphSeparator(source, end - 1)) end--;
        if (start == originalStart && end == originalEnd) return false;

        bool backward = HasBackwardSelection();
        if (start == end)
        {
            if (backward)
            {
                start = originalStart;
                while (start > 0 && AtParagraphSeparator(source, start - 1)) start--;
            }
            else
            {
                while (start < source.Length && AtParagraphSeparator(source, start)) start++;
            }
            end = start;
        }
        adjustingCaret = true;
        try { RestoreSelection(start, end - start, backward); }
        finally { adjustingCaret = false; }
        return true;
    }

    private bool AtParagraphSeparator(string source, int index)
    {
        char value = source[index];
        if (!char.IsWhiteSpace(value) || IsLiteralPosition(index)) return false;
        return IsTerminatedBlankLine(source, LineStart(source, index)) ||
            (value == '\n' && IsTerminatedBlankLine(source, index + 1));
    }

    internal bool IsIntraParagraphBreak(int index) =>
        (uint)index < (uint)lastDocument.Length && lastDocument[index] == '\n' &&
        !IsLiteralPosition(index) && !AtParagraphSeparator(lastDocument, index);

    internal bool IsCaretInEmptyParagraph()
    {
        if (!IsRendered || SelectionLength != 0 || IsLiteralPosition(SelectionStart)) return false;
        int start = LineStart(lastDocument, SelectionStart);
        int end = LineEnd(lastDocument, start);
        // A soft break after visible text still belongs to that paragraph.
        return lastDocument.AsSpan(start, end - start).IsWhiteSpace() &&
            (start == 0 || AtParagraphSeparator(lastDocument, start - 1));
    }

    internal int ParagraphBreakLengthBeforeCaret()
    {
        int caret = SelectionStart;
        if (!IsRendered || SelectionLength != 0 || caret < 2 || lastDocument[caret - 1] != '\n' || IsLiteralPosition(caret)) return 0;

        int start = caret - 1;
        int lineStart = LineStart(lastDocument, start);
        while (lineStart > 0 && lastDocument.AsSpan(lineStart, start - lineStart).IsWhiteSpace())
        {
            start = lineStart - 1;
            lineStart = LineStart(lastDocument, start);
        }
        return caret - start > 1 ? caret - start : 0;
    }

    private static bool IsTerminatedBlankLine(string source, int start)
    {
        int end = LineEnd(source, start);
        return end < source.Length && source.AsSpan(start, end - start).IsWhiteSpace();
    }

    private bool HasBackwardSelection()
    {
        IntPtr document = OpenTextDocument();
        if (document == IntPtr.Zero) return false;
        try
        {
            var getSelection = TextDocumentMethod<GetTextSelection>(document, TextDocumentSelectionSlot);
            if (getSelection(document, out IntPtr selection) < 0 || selection == IntPtr.Zero) return false;
            try
            {
                var getFlags = TextDocumentMethod<GetSelectionFlags>(selection, TextSelectionFlagsSlot);
                return getFlags(selection, out int flags) >= 0 && (flags & SelectionStartActive) != 0;
            }
            finally { Marshal.Release(selection); }
        }
        finally { Marshal.Release(document); }
    }

    private void RestoreSelection(int start, int length, bool backward)
    {
        if (backward && length > 0)
            SendMessage(Handle, SetNativeSelection, new IntPtr(start + length), new IntPtr(start));
        else
            SetSourceSelection(start, length);
    }

    private int EditableBlankLine(string source, int position, int length)
    {
        if (!IsRendered || length != 0 || position >= source.Length) return -1;
        int start = LineStart(source, position);
        return !IsLiteralPosition(start) && IsTerminatedBlankLine(source, start) ? start : -1;
    }

    private void SkipRenderedSeparator()
    {
        string source = lastDocument;
        int position = SelectionStart;
        int start = EditableBlankLine(source, position, SelectionLength);
        if (start < 0) return;
        int end = LineEnd(source, start);

        int target = end + 1;
        if (position < lastCaret && start > 0)
        {
            target = start - 1;
            while (target > 0 && !IsLiteralPosition(target) &&
                source.AsSpan(LineStart(source, target), target - LineStart(source, target)).IsWhiteSpace())
                target = Math.Max(0, LineStart(source, target) - 1);
        }
        else
        {
            while (target < source.Length)
            {
                end = LineEnd(source, target);
                if (end == source.Length || IsLiteralPosition(target) || !source.AsSpan(target, end - target).IsWhiteSpace()) break;
                target = end + 1;
            }
        }
        adjustingCaret = true;
        try { Select(target, 0); }
        finally { adjustingCaret = false; }
    }

    protected override void OnVScroll(EventArgs e)
    {
        if (!formatting && !holdingEditView) base.OnVScroll(e);
    }

    private (int Start, int End) paragraphHover;
    private (int Start, int End)[] checkedParagraphs = Array.Empty<(int, int)>();
    private bool HasParagraphWashes => paragraphHover.End > 0 || checkedParagraphs.Length > 0;
    internal Color CheckedParagraphPaper => DraftPalette.Blend(BackColor, Hover, 0.65);
    internal Color ParagraphHoverPaper => checkedParagraphs.Length == 0 ? Hover :
        DraftPalette.Blend(BackColor, DraftPalette.Current.LocalSignal, DraftPalette.Current.IsDark ? 0.28 : 0.37);
    private Rectangle paragraphDropLine;

    // Keep the drop indicator in viewport coordinates. Drawing it into the
    // scrolling bitmap would carry it up or down with the retained text.
    internal void SetParagraphDropLine(int? y)
    {
        Rectangle next = Rectangle.Empty;
        int thickness = CodePixels(2);
        if (y.HasValue && ClientSize.Height >= thickness)
        {
            int inset = Math.Max(1, EditorMargin(ZoomFactor) - CodePixels(8));
            int top = Math.Clamp(y.Value - thickness / 2, 0, ClientSize.Height - thickness);
            next = new Rectangle(inset, top, Math.Max(1, NativeTextClientWidth - previewMargin - 2 * inset), thickness);
        }
        if (next == paragraphDropLine) return;
        if (!paragraphDropLine.IsEmpty) Invalidate(paragraphDropLine);
        paragraphDropLine = next;
        if (!next.IsEmpty) Invalidate(next);
    }

    private void PaintParagraphDropLine(IntPtr dc)
    {
        if (paragraphDropLine.IsEmpty) return;
        using var graphics = Graphics.FromHdc(dc);
        using var ink = new SolidBrush(DraftPalette.Current.LocalSignal);
        graphics.FillRectangle(ink, paragraphDropLine);
    }

    internal void SetCheckedParagraphs(TrialParagraphVisual[] paragraphs, IReadOnlySet<long> selected)
    {
        if (IsDisposed || Disposing || (selected.Count == 0 && checkedParagraphs.Length == 0)) return;
        var ranges = selected.Count == 0 ? Array.Empty<(int Start, int End)>() :
            paragraphs.Where(p => selected.Contains(p.Id) && p.SourceRange.End > p.SourceRange.Start)
                .Select(p => p.SourceRange).ToArray();
        if (checkedParagraphs.AsSpan().SequenceEqual(ranges)) return;
        checkedParagraphs = ranges;
        motionViewport = null;
        Invalidate();
    }

    internal void SetParagraphHover((int Start, int End) range)
    {
        if (paragraphHover == range || IsDisposed || Disposing) return;
        // A scroll frame may still contain the previous paragraph's wash.
        motionViewport = null;
        InvalidateHover();
        paragraphHover = range;
        InvalidateHover();

        void InvalidateHover()
        {
            if (!IsHandleCreated) return;
            Rectangle visible = Rectangle.Intersect(ParagraphHoverBounds(), ClientRectangle);
            if (visible.Width > 0 && visible.Height > 0) Invalidate(visible);
        }
    }

    internal bool ParagraphHoverVisible => ParagraphHoverBounds().IntersectsWith(ClientRectangle);

    private Rectangle ParagraphHoverBounds()
    {
        int width = NativeTextClientWidth - previewMargin, height = ClientSize.Height;
        if (paragraphHover.End <= 0 || width <= 0 || height <= 0) return Rectangle.Empty;
        return ParagraphWashBounds(paragraphHover, width, height, GetCharIndexFromPosition(Point.Empty),
            GetCharIndexFromPosition(new Point(width - 1, height - 1)));
    }

    private Rectangle ParagraphWashBounds((int Start, int End) range, int width, int height, int first, int last)
    {
        var (start, end) = range;
        if (start < 0 || end <= start || end > lastDocument.Length || end <= first || start > last)
            return Rectangle.Empty;
        // The copy tool can be pinned to the visible portion of a long paragraph.
        // Use the source boundaries, including any wrapped lines, for the wash.
        int radius = CodePixels(6);
        int top = start < first ? -radius : GetPositionFromSourceIndex(start).Y;
        int bottom = end - 1 > last ? height + radius : AfterBlockLine(end);
        int inset = Math.Max(1, EditorMargin(ZoomFactor) - CodePixels(8));
        return Rectangle.FromLTRB(inset, top, width - inset, bottom);
    }

    private void PaintParagraphWashes(IntPtr dc, Rectangle dirty)
    {
        int width = NativeTextClientWidth - previewMargin, height = ClientSize.Height;
        if (width <= 0 || height <= 0) return;
        int first = GetCharIndexFromPosition(Point.Empty);
        int last = GetCharIndexFromPosition(new Point(width - 1, height - 1));
        int low = 0, high = checkedParagraphs.Length;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (checkedParagraphs[mid].End <= first) low = mid + 1;
            else high = mid;
        }
        using var graphics = Graphics.FromHdc(dc);
        using var wash = new SolidBrush(CheckedParagraphPaper);
        for (int i = low; i < checkedParagraphs.Length && checkedParagraphs[i].Start <= last; i++)
            if (checkedParagraphs[i] != paragraphHover) PaintRange(checkedParagraphs[i]);
        if (paragraphHover.End > 0)
        {
            wash.Color = ParagraphHoverPaper;
            PaintRange(paragraphHover);
        }

        void PaintRange((int Start, int End) range)
        {
            Rectangle bounds = ParagraphWashBounds(range, width, height, first, last);
            Rectangle visible = Rectangle.Intersect(bounds, dirty);
            if (visible.Width > 0 && visible.Height > 0)
                PaintPaperSurface(graphics, bounds, visible, wash, CodePixels(6));
        }
    }

    protected override void WndProc(ref Message message)
    {
        const int SetCursorMessage = 0x0020, ClientHit = 1;
        const int ContextMenuMessage = 0x007B;
        const int PaintMessage = 0x000F;
        const int PrintClientMessage = 0x0318;
        const int WindowPositionChangedMessage = 0x0047;
        const int NonClientPaintMessage = 0x0085;
        // A final native paint can arrive while RichEdit is tearing down.
        // Accessing Control.Handle at that point attempts to create a new HWND.
        if (message.Msg is PaintMessage or PrintClientMessage &&
            (exiting || Disposing || IsDisposed || !IsHandleCreated))
        {
            if (message.Msg == PaintMessage && message.WParam == IntPtr.Zero)
            {
                BeginPaint(message.HWnd, out var closing);
                EndPaint(message.HWnd, ref closing);
            }
            return;
        }
        // WM_MOUSEACTIVATE precedes the mouse-down that would move the insertion point.
        if (message.Msg == 0x0021 && ((message.LParam.ToInt64() >> 16) & 0xffff) == 0x0201 &&
            ActivateWithoutMovingCaret?.Invoke() == true)
        {
            message.Result = new IntPtr(2); // MA_ACTIVATEANDEAT
            return;
        }
        // A click back from the caption or toolbar in the already active
        // window has no WM_MOUSEACTIVATE. Resume the same unfinished input.
        if (message.Msg == 0x0201 && !Focused && ActivateWithoutMovingCaret?.Invoke() == true)
        {
            Focus();
            return;
        }
        // RichEdit sets its line-selection arrow over the left margin and
        // indents, then WinForms replaces it with the I-beam in the same
        // WM_SETCURSOR. Resolve the client cursor once, before either write.
        if (message.Msg == SetCursorMessage && message.WParam == message.HWnd &&
            (message.LParam.ToInt64() & 0xffff) == ClientHit)
        {
            Cursor.Current = mayHaveLinks && ModifierKeys is Keys.None or Keys.Control &&
                LinkAt(PointToClient(Cursor.Position)) != null ? Cursors.Hand : Cursor;
            message.Result = new IntPtr(1);
            return;
        }
        if ((mayHaveLinks || pressedLink != null) && HandleLinkMouse(ref message)) return;
        if (message.Msg == WritingFrameClock.MessageId)
        {
            DispatchWritingFrame(message.WParam);
            return;
        }
        if (message.Msg == 0x0201 && !formatting && HasBlockPreview && ModifierKeys == Keys.None &&
            BeginBlockEdit(new Point(unchecked((int)message.LParam.ToInt64())))) return;
        // RichEdit may synchronously request another paint while resolving a
        // range for WM_PRINTCLIENT. The outer paint still owns the buffer DC.
        if (message.Msg == PaintMessage && paintingMotionFrame) return;
        // RichEdit can scroll and paint the inserted text before EN_CHANGE.
        // Its live offsets do not yet address the Markdown snapshot. The
        // completed edit invalidates the view in WithFormattingPaused.
        bool paint = !formatting && (message.Msg is PaintMessage or PrintClientMessage);
        if (paint && TextLength != lastDocument.Length)
        {
            if (message.Msg == PaintMessage && message.WParam == IntPtr.Zero)
            {
                BeginPaint(Handle, out var pending);
                EndPaint(Handle, ref pending);
            }
            else base.WndProc(ref message);
            return;
        }
        if (WritingWheelActive && message.Msg == 0x0100) StopWritingMotion();
        if (ScrollWritingWheel(message)) return;
        // Native idle paints can change a subset of the displayed text
        // without updating the offscreen scroll surface.
        if (message.Msg == PaintMessage && !WritingWheelActive) motionViewport = null;
        // A selection drag invalidates one cell at a time. Do not expose the
        // native monochrome glyph between painting its selection and color layer.
        if ((editFramePending || zoomPreview || WritingWheelActive || hasEmoji || HasBlockPreview || HasParagraphWashes) &&
            (!formatting || editFramePending) && ClientSize.Width > 0 && ClientSize.Height > 0)
        {
            if (message.Msg == 0x0014) // The buffered frame includes its own background.
            {
                message.Result = new IntPtr(1);
                return;
            }
            if (message.Msg == PaintMessage && message.WParam == IntPtr.Zero)
            {
                // A synchronous paint while RichEdit is styling the line must
                // leave the last frame intact. WithFormattingPaused invalidates
                // the completed view after restoring the user's selection.
                if (formatting)
                {
                    BeginPaint(Handle, out var deferred);
                    EndPaint(Handle, ref deferred);
                    return;
                }
                paintingMotionFrame = true;
                try { PaintMotionFrame(message.HWnd); }
                finally { paintingMotionFrame = false; editFramePending = false; }
                if (Focused && !WritingWheelActive) PaintEditorCaret();
                return;
            }
        }
        if (message.Msg == ContextMenuMessage && RequestContextMenu != null)
        {
            int coordinates = unchecked((int)message.LParam.ToInt64());
            Point? position = coordinates == -1 ? null : new Point((short)coordinates, (short)(coordinates >> 16));
            if (RequestContextMenu(position)) return;
        }
        // RichEdit can move the selection before it notifies us of a change.
        // Repeated characters make the old selection impossible to infer from
        // the text alone. Undo and redo need not operate at this selection.
        const int ReplaceSelection = 0x00C2, PasteSpecial = 0x0440, StreamIn = 0x0449;
        const int KeyDownMessage = 0x0100, CharacterMessage = 0x0102;
        const int CutMessage = 0x0300, ClearMessage = 0x0303;
        int key = unchecked((int)message.WParam.ToInt64());
        bool editsSelection = message.Msg switch
        {
            ReplaceSelection or CutMessage or PasteMessage or PasteSpecial or ClearMessage => true,
            StreamIn => (key & 0x8000) != 0, // SFF_SELECTION
            KeyDownMessage => (Keys)key is Keys.Back or Keys.Delete ||
                (Keys)key == Keys.Insert && ModifierKeys.HasFlag(Keys.Shift) ||
                ((Keys)key is Keys.X or Keys.V) && ModifierKeys.HasFlag(Keys.Control),
            CharacterMessage => key is 8 or 9 or 10 or 13 or 22 or 24 or >= 32,
            _ => false
        };
        if (editsSelection && !formatting && !replacingDocument)
        {
            var previous = nativeEditSelection;
            bool backward = message.Msg == KeyDownMessage && (Keys)key == Keys.Back ||
                message.Msg == CharacterMessage && key is 8 or 127;
            nativeEditSelection = (SelectionStart, SelectionLength, backward);
            try
            {
                if (message.Msg == PasteMessage && !ReadOnly)
                {
                    if (PasteImages?.Invoke() != true) Paste(DataFormats.GetFormat(DataFormats.UnicodeText));
                }
                else base.WndProc(ref message);
            }
            finally { nativeEditSelection = previous; }
            return;
        }
        bool paintEmoji = paint && hasEmoji;
        bool paintCode = paint && IsRendered && codeBlocks.Count > 0;
        bool paintInlineCode = paint && IsRendered && mayHaveInlineCode;
        bool paintQuotes = paint && IsRendered && hasQuotes;
        Rectangle dirty = message.Msg == PrintClientMessage && motionStrip is Rectangle strip
            ? strip : ClientRectangle;
        if ((paintCode || paintInlineCode || paintQuotes) && message.Msg == PaintMessage && message.WParam == IntPtr.Zero)
        {
            if (!GetUpdateRect(Handle, out NativeRectangle updated, false)) paintCode = paintInlineCode = paintQuotes = false;
            dirty = Rectangle.FromLTRB(updated.Left, updated.Top, updated.Right, updated.Bottom);
        }
        string paintSource = lastDocument;
        base.WndProc(ref message);
        // Native painting may itself dispatch a document change.
        if (paint && (exiting || Disposing || !IsHandleCreated || !ReferenceEquals(paintSource, lastDocument) ||
            TextLength != paintSource.Length)) return;
        if (paintQuotes) PaintQuotes(message.WParam, dirty);
        if (paintCode) PaintCodeBlocks(message.WParam, dirty);
        if (paintInlineCode) PaintInlineCode(message.WParam, dirty);
        if (paintEmoji) PaintEmoji(message.WParam, dirty);
        // Include the list gutter in the same offscreen strip as the text.
        // The native click targets are stationary-only controls.
        if (paint && message.Msg == PrintClientMessage && IsRendered && HasListMarkers &&
            message.WParam != IntPtr.Zero)
            PaintListMarkers?.Invoke(this, message.WParam, dirty);
        if (paint && message.Msg == PrintClientMessage && HasBlockPreview && message.WParam != IntPtr.Zero)
            PaintMarkdownBlocks(message.WParam, dirty);
        if (paint && message.Msg == PrintClientMessage && HasParagraphWashes && message.WParam != IntPtr.Zero)
            PaintParagraphWashes(message.WParam, dirty);
        if (paint && message.Msg == PrintClientMessage && !paintingMotionFrame && message.WParam != IntPtr.Zero)
            PaintParagraphDropLine(message.WParam);
        if (paint && message.Msg == PaintMessage && message.WParam == IntPtr.Zero && Focused)
            PaintEditorCaret();
        // RichEdit can show or hide its native scrollbar without changing the WinForms control size.
        if (message.Msg is WindowPositionChangedMessage or NonClientPaintMessage or PaintMessage)
        {
            int width = NativeTextClientWidth;
            if (width == lastNativeTextClientWidth) return;
            lastNativeTextClientWidth = width;
            NativeTextClientWidthChanged?.Invoke();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePaint
    {
        public IntPtr Dc;
        public int Erase;
        public NativeRectangle Bounds;
        public int Restore, Update;
        private long reserved1, reserved2, reserved3, reserved4;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hwnd, out NativePaint paint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hwnd, ref NativePaint paint);

    private bool paintingMotionFrame;
    private BufferedGraphicsContext motionBuffer;
    private BufferedGraphics motionFrame;
    private Point? motionViewport;
    private Rectangle? motionStrip;
    private int motionTop;
    internal event Action<int> WritingFramePresented;

    private void ReleaseMotionFrame()
    {
        motionViewport = null;
        motionTop = 0;
        motionFrame?.Dispose();
        motionFrame = null;
        motionBuffer?.Dispose();
        motionBuffer = null;
    }

    private void PaintMotionFrame(IntPtr window)
    {
        IntPtr target = BeginPaint(window, out NativePaint paint);
        try
        {
            if (target == IntPtr.Zero || paint.Bounds.Left >= paint.Bounds.Right || !IsHandleCreated || Disposing) return;
            if (motionFrame == null || motionBuffer.MaximumBuffer != ClientSize)
            {
                ReleaseMotionFrame();
                motionBuffer = new BufferedGraphicsContext { MaximumBuffer = ClientSize };
                motionFrame = motionBuffer.Allocate(target, ClientRectangle);
            }
            if (WritingWheelActive && !zoomPreview) DrawScrollFrame(motionFrame.Graphics);
            else
            {
                motionViewport = null;
                motionTop = 0;
                DrawWritingFrame(motionFrame.Graphics, window);
                if (exiting || !IsHandleCreated || Disposing || motionFrame == null) return;
                // A completed idle frame already contains the entire document
                // viewport, even if Windows requested a smaller update region.
                if ((hasEmoji || HasBlockPreview || HasParagraphWashes) && !zoomPreview) motionViewport = GetViewport();
            }
            PresentMotionFrame(target);
            PaintParagraphDropLine(target);
        }
        finally
        {
            EndPaint(window, ref paint);
        }
        if (WritingWheelActive && motionViewport is Point viewport) WritingFramePresented?.Invoke(viewport.Y);
    }

    [DllImport("gdi32.dll")]
    private static extern int SaveDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern bool RestoreDC(IntPtr dc, int state);
    [DllImport("gdi32.dll")]
    private static extern int IntersectClipRect(IntPtr dc, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")]
    private static extern bool SetViewportOrgEx(IntPtr dc, int x, int y, IntPtr previous);

    // The offscreen bitmap is a circular buffer of scanlines. A scroll changes
    // its origin instead of copying a screenful of pixels inside the buffer.
    private void PresentMotionFrame(IntPtr target)
    {
        if (motionTop == 0)
        {
            motionFrame.Render(target);
            return;
        }
        int width = ClientSize.Width, split = ClientSize.Height - motionTop;
        IntPtr source = motionFrame.Graphics.GetHdc();
        try
        {
            BitBlt(target, 0, 0, width, split, source, 0, motionTop, CopyPixels);
            BitBlt(target, 0, split, width, motionTop, source, 0, 0, CopyPixels);
        }
        finally { motionFrame.Graphics.ReleaseHdc(source); }
    }

    private void DrawScrollFrame(Graphics graphics)
    {
        Point viewport = GetViewport();
        Point? previous = motionViewport;
        motionViewport = viewport;
        // Only reuse pixels from our own completed frame. The window itself may
        // have been covered by the inline toolbar or another child control.
        if (previous is Point old && old.X == viewport.X && old.Y != viewport.Y &&
            DrawScrollStrip(graphics, viewport.Y - old.Y)) return;
        motionTop = 0;
        DrawWritingFrame(graphics);
    }

    private bool DrawScrollStrip(Graphics graphics, int delta)
    {
        int width = ClientSize.Width, height = ClientSize.Height;
        int strip = Math.Abs(delta);
        if (strip >= height) return false;
        int top = delta > 0 ? height - strip : 0;
        motionTop = (motionTop + delta + height) % height;
        int split = height - motionTop;
        IntPtr dc = graphics.GetHdc();
        try
        {
            return PaintBand(top, Math.Min(top + strip, split), motionTop) &&
                PaintBand(Math.Max(top, split), top + strip, -split);
        }
        finally { graphics.ReleaseHdc(dc); }

        bool PaintBand(int y, int bottom, int offset)
        {
            if (y >= bottom) return true;
            int state = SaveDC(dc);
            if (state == 0) return false;
            try
            {
                if (!SetViewportOrgEx(dc, 0, offset, IntPtr.Zero) ||
                    IntersectClipRect(dc, 0, y, width, bottom) == 0) return false;
                // WM_PRINTCLIENT is synchronous. Give the custom layers the same
                // clip as RichEdit so they don't repaint the retained pixels.
                motionStrip = new Rectangle(0, y, width, bottom - y);
                SendMessage(Handle, 0x0318, dc, new IntPtr(4));
                return true;
            }
            finally
            {
                motionStrip = null;
                RestoreDC(dc, state);
            }
        }
    }

    private void PaintEmoji(IntPtr dc, Rectangle dirty)
    {
        string text = lastDocument;
        if (ClientSize.Width == 0 || ClientSize.Height == 0 || text.Length == 0) return;
        int from = Math.Clamp(GetCharIndexFromPosition(new Point(0, dirty.Top)), 0, text.Length - 1);
        int to = Math.Min(text.Length, GetCharIndexFromPosition(new Point(ClientSize.Width - 1, dirty.Bottom - 1)) + 1);
        if (from > 0 && char.IsLowSurrogate(text[from])) from--;
        if (to > from && to < text.Length && char.IsHighSurrogate(text[to - 1])) to++;
        if (to <= from || !EmojiText.HasEmoji(text.AsSpan(from, to - from))) return;

        IntPtr document = OpenTextDocument();
        if (document == IntPtr.Zero) return;
        try
        {
            using var graphics = dc == IntPtr.Zero ? Graphics.FromHwnd(Handle) : Graphics.FromHdc(dc);
            graphics.IntersectClip(dirty);
            float size = TextHeight * DeviceDpi / (20f * 72f) * ZoomFactor;
            using var font = new Font(EmojiText.FontFamily, size, FontStyle.Regular, GraphicsUnit.Pixel);
            var openRange = TextDocumentMethod<OpenTextRange>(document, TextDocumentRangeSlot);
            for (int index = from; index < to;)
            {
                int length = StringInfo.GetNextTextElementLength(text.AsSpan(index));
                var element = text.AsSpan(index, length);
                if (EmojiText.HasEmoji(element) && !element.Contains('\ufe0e') &&
                    openRange(document, index, index + length, out var range) == 0)
                {
                    try
                    {
                        var bounds = EmojiBounds(range);
                        if (bounds.Height < font.Height * 2.5f && dirty.IntersectsWith(bounds))
                            PaintEmojiElement(graphics, element.ToString(), font, bounds);
                    }
                    finally { Marshal.Release(range); }
                }
                index += length;
            }
        }
        finally { Marshal.Release(document); }
    }

    private static Rectangle EmojiBounds(IntPtr range)
    {
        const int client = 256, allowOffClient = 512, start = 32, right = 2, bottom = 8;
        var point = TextDocumentMethod<GetRangePoint>(range, TextRangePointSlot);
        // The range end is exclusive. Asking for its right edge consumes
        // the next glyph too, which would make neighboring color tiles overlap.
        if (point(range, client | allowOffClient | start, out int left, out int top) != 0 ||
            point(range, client | allowOffClient | bottom, out int end, out int lower) != 0) return Rectangle.Empty;
        // At a soft wrap the next insertion point can be on the following row.
        if (end <= left && point(range, client | allowOffClient | start | right | bottom, out end, out lower) != 0)
            return Rectangle.Empty;
        return end > left && lower > top ? Rectangle.FromLTRB(left, top, end, lower) : Rectangle.Empty;
    }

    private void PaintEmojiElement(Graphics graphics, string text, Font font, Rectangle bounds)
    {
        Color paper = EmojiPaper(graphics, Rectangle.Intersect(bounds, ClientRectangle));
        var key = (text, bounds.Size, paper, (int)Math.Round(font.Size * 16));
        if (!emojiImages.TryGetValue(key, out var image))
        {
            var tile = new Bitmap(bounds.Width, bounds.Height);
            using (var tileGraphics = Graphics.FromImage(tile))
            {
                if (!EmojiText.TryDraw(tileGraphics, text, font, ForeColor, new Rectangle(Point.Empty, bounds.Size),
                    wrap: false, fit: true, paper: paper))
                {
                    tile.Dispose();
                    return;
                }
            }
            if (emojiImages.Count >= 64) ClearEmojiImages();
            emojiImages.Add(key, tile);
            image = tile;
        }
        graphics.DrawImageUnscaled(image, bounds.Location);
    }

    private Color EmojiPaper(Graphics graphics, Rectangle visible)
    {
        // The native cell already contains the right paper color, including
        // selection and Markdown backgrounds. Read around the glyph's ink.
        int left = visible.Left, right = visible.Right - 1;
        int top = visible.Top, bottom = visible.Bottom - 1;
        int middle = top + visible.Height / 2;
        Span<int> samples = stackalloc int[6];
        IntPtr dc = graphics.GetHdc();
        try
        {
            samples[0] = GetPixel(dc, left, top);
            samples[1] = GetPixel(dc, right, top);
            samples[2] = GetPixel(dc, left, middle);
            samples[3] = GetPixel(dc, right, middle);
            samples[4] = GetPixel(dc, left, bottom);
            samples[5] = GetPixel(dc, right, bottom);
        }
        finally { graphics.ReleaseHdc(dc); }
        int pixel = -1, bestCount = 0;
        for (int index = 0; index < samples.Length; index++)
        {
            if (samples[index] < 0) continue;
            int count = 0;
            foreach (int sample in samples[index..]) if (sample == samples[index]) count++;
            if (count <= bestCount) continue;
            pixel = samples[index];
            bestCount = count;
        }
        return pixel < 0 ? BackColor : ColorTranslator.FromWin32(pixel);
    }

    private void ClearEmojiImages()
    {
        foreach (var image in emojiImages.Values) image.Dispose();
        emojiImages.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopCaretBlink();
            caretTimer?.Dispose();
            caretTimer = null;
            SetZoomPreview(false);
            StopWritingFrames();
            ReleaseMotionFrame();
            writingWheelTimer?.Dispose();
            writingWheelTimer = null;
            ClearEmojiImages();
            ClearImageBitmaps();
        }
        base.Dispose(disposing);
    }

    private void FormatEmoji(string document, int start, int end, bool localEdit)
    {
        bool affectsEmoji = EmojiText.HasEmoji(document.AsSpan(start, end - start));
        hasEmoji = affectsEmoji || (localEdit && hasEmoji && EmojiText.HasEmoji(document));
        if (!hasEmoji && !HasBlockPreview && !WritingWheelActive && !zoomPreview) ReleaseMotionFrame();
        if (!affectsEmoji) return;
        for (int index = start; index < end;)
        {
            int length = StringInfo.GetNextTextElementLength(document.AsSpan(index));
            var element = document.AsSpan(index, length);
            if (EmojiText.HasEmoji(element) && !element.Contains('\ufe0e'))
            {
                Select(index, length);
                SetFormat(FormatSelection, FaceMask, 0, face: EmojiText.FontFamily);
            }
            index += length;
        }
    }

    private void RefreshFormatting(bool localEdit = false, bool applyTheme = false)
    {
        if (formatting || !IsHandleCreated) return;
        string document = Text;
        string previous = lastDocument;
        lastDocument = document;
        if (localEdit && document == previous) return;
        var previousBlocks = codeBlocks;
        var previousMath = mathSpans;
        var previousTables = tables;
        if (document != previous)
        {
            inlineLineStart = -1;
            codeBlocks = DraftCodeBlock.Parse(document);
            mathSpans = DraftMath.Parse(document, codeBlocks);
            tables = DraftTable.Parse(document, codeBlocks, mathSpans);
            tableWidths.Clear();
            editingBlock = localEdit && IsRendered ? TableAt(SelectionStart)?.Start ?? -1 : -1;
            mayHaveInlineCode = document.IndexOf('`') >= 0;
            mayHaveLinks = document.Contains("](", StringComparison.Ordinal);
            linkLineStart = -1;
        }
        int start = SelectionStart;
        int length = SelectionLength;
        ReadImageLines(document);
        int nextBlankLine = EditableBlankLine(document, start, length);
        if (editableBlankLine >= 0 && nextBlankLine != editableBlankLine) localEdit = false;
        editableBlankLine = nextBlankLine;
        (int start, int end) affected = (0, document.Length);
        if (localEdit)
        {
            affected = EditedLines(document, previous, out int changeStart, out int previousEnd);
            if (IsRendered && (CodeStructureChanged(previousBlocks, changeStart, previousEnd, document.Length - previous.Length) ||
                previousTables.Count != tables.Count ||
                (previousMath.Count != mathSpans.Count &&
                    (hasRules || hasQuotes || HasListMarkers || hasBullets))))
            {
                localEdit = false;
                affected = (0, document.Length);
            }
            else if (IsRendered)
            {
                affected = ExpandBlockEdit(affected, previousMath, previousTables,
                    changeStart, previousEnd, document.Length - previous.Length);
                int first = DraftCodeBlock.FirstEndingAfter(codeBlocks, Math.Max(0, affected.start - 1));
                for (int index = first; index < codeBlocks.Count && codeBlocks[index].Start <= affected.end; index++)
                {
                    affected.start = Math.Min(affected.start, codeBlocks[index].Start);
                    affected.end = Math.Max(affected.end, codeBlocks[index].End);
                }
                if (affected.end < document.Length &&
                    (HasListMarkers || document.AsSpan(affected.start, affected.end - affected.start).Contains('[')) &&
                    TaskBoundaryChanged(document, previous, changeStart, previousEnd))
                {
                    while (affected.end + 1 < document.Length && document[affected.end] == '\n')
                    {
                        int next = affected.end + 1;
                        int stop = LineEnd(document, next);
                        if (IsLiteralPosition(next) || !CanContinueTask(document, next, stop)) break;
                        affected.end = stop;
                    }
                }
            }
        }
        int affectedLength = affected.end - affected.start;
        // Unfreezing RichEdit can paint synchronously, before the viewport
        // and custom Markdown layers are restored. Present the completed
        // edit once, including key repeats and deletions spanning lines.
        if (document != previous && !replacingDocument && Visible) editFramePending = true;
        WithFormattingPaused(start, length, () =>
        {
            if (applyTheme) SetThemeColors();
            if (localEdit) Select(affected.start, affectedLength);
            SetFormat(localEdit ? FormatSelection : FormatAll, AllStyleMasks | FaceMask, AutomaticBackground,
                TextHeight, foreground: IsRendered ? ForeColor : DraftPalette.Current.SourceInk, face: Font.FontFamily.Name);
            if (hasBullets)
            {
                Select(affected.start, affectedLength);
                SelectionBullet = false;
                if (!localEdit) hasBullets = false;
            }
            if (affected.start == 0 && affected.end == document.Length)
            {
                hasQuotes = false;
                hasRules = false;
                HasListMarkers = false;
            }
            SpaceParagraphs(document, affected.start, affected.end);
            if (IsRendered) FormatMarkdown(document, affected.start, affected.end, length == 0 ? start : -1);
            if (!IsRendered) FormatMonospaceAscii(document, affected.start, affected.end);
            FormatEmoji(document, affected.start, affected.end, localEdit);
            foreach (var range in pendingReviews)
                PaintReviewRange(range.Start, range.Length, range.Local ? DraftPalette.Current.LocalReviewPaper : DraftPalette.Current.CloudPaper);
            foreach (var range in reviewHighlights)
                PaintReviewRange(range.Start, range.Length, DraftPalette.Current.ReviewBackground(range.Kind));
            exposedInline = EditableDelimiters(start, length);
            RevealInlineDelimiters();

            void PaintReviewRange(int offset, int count, Color background)
            {
                int highlightStart = Math.Max(affected.start, offset);
                int highlightLength = (int)Math.Min((long)offset + count, affected.end) - highlightStart;
                if (highlightLength <= 0) return;
                Select(highlightStart, highlightLength);
                SetFormat(FormatSelection, AutomaticBackground, 0, background: background);
            }
        });
    }

    private void WithFormattingPaused(int start, int length, Action paint)
    {
        bool backward = length > 0 && HasBackwardSelection();
        bool modified = Modified;
        Point viewport = GetViewport();
        bool pauseRedraw = false;
        motionViewport = null;
        writingLabelPositions.Clear();
        paragraphCenterOffsets.Clear();
        formatting = true;
        IntPtr textDocument = IntPtr.Zero;
        UndoCommand undo = null;
        FreezeCommand unfreeze = null;
        try
        {
            textDocument = OpenTextDocument();
            if (textDocument != IntPtr.Zero)
            {
                undo = TextDocumentMethod<UndoCommand>(textDocument, TextDocumentUndoSlot);
                if (undo(textDocument, SuspendUndo, out _) < 0) undo = null;
                var freeze = TextDocumentMethod<FreezeCommand>(textDocument, TextDocumentFreezeSlot);
                if (freeze(textDocument, out int count) == 0 && count > 0)
                    unfreeze = TextDocumentMethod<FreezeCommand>(textDocument, TextDocumentUnfreezeSlot);
            }
            if (unfreeze == null && Visible && !holdingEditView)
            {
                pauseRedraw = true;
                SendMessage(Handle, SetRedraw, IntPtr.Zero, IntPtr.Zero);
            }
            paint();
        }
        finally
        {
            RestoreSelection(start, length, backward);
            if (length == 0) SetFormat(FormatSelection, Hidden, 0);
            Modified = modified;
            if (unfreeze != null) unfreeze(textDocument, out _);
            writingDocumentBottom = -1;
            RestoreViewport(viewport);
            if (undo != null) undo(textDocument, ResumeUndo, out _);
            if (textDocument != IntPtr.Zero) Marshal.Release(textDocument);
            if (pauseRedraw) SendMessage(Handle, SetRedraw, new IntPtr(1), IntPtr.Zero);
            formatting = false;
            Invalidate();
        }
    }

    private int TextHeight => (int)Math.Round(Font.SizeInPoints * (IsRendered ? 20 : 17.6));

    private void FormatMonospaceAscii(string document, int start, int end, int sourceOffset = 0)
    {
        for (int offset = start; offset < end;)
        {
            if (document[offset] is < ' ' or > '~')
            {
                offset++;
                continue;
            }
            int first = offset++;
            while (offset < end && document[offset] is >= ' ' and <= '~') offset++;
            Select(sourceOffset + first, offset - first);
            SetFormat(FormatSelection, FaceMask, 0, face: "Consolas");
        }
    }

    private void SpaceParagraphs(string document, int start, int end)
    {
        const int gapTwips = 155;
        // Editing a prefix can change the shared indent of the blank lines on
        // either side. Only include adjacent separators, not their text runs.
        if (IsRendered)
        {
            while (start > 0)
            {
                int previous = LineStart(document, start - 1);
                if (!IsSeparator(previous, start - 1)) break;
                start = previous;
            }
            while (end < document.Length && document[end] == '\n')
            {
                int next = document.IndexOf('\n', end + 1);
                if (!IsSeparator(end + 1, next)) break;
                end = next;
            }
        }
        Match task = IsRendered && start > 0 && HasListMarkers ? TaskItemAt(start - 1) : null;
        int runEnd = start, spacing = gapTwips, gapIndent = 0;
        for (int offset = start; offset <= end;)
        {
            int stop = document.IndexOf('\n', offset);
            DraftCodeBlock? code = IsRendered ? CodeBlockAt(offset) : null;
            DraftTable table = IsRendered ? TableAt(offset) : null;
            int imageSpacing = ImageSpacing(offset);
            bool literal = code != null || table != null || InMath(offset) || imageSpacing != 0;
            bool quote = IsRendered && !literal && QuotePrefixAt(document, offset) > 0;
            hasQuotes |= quote;
            bool separator = IsRendered && !literal && offset != editableBlankLine && stop >= 0 &&
                document.AsSpan(offset, stop - offset).IsWhiteSpace();
            bool continuation = false;
            if (IsRendered)
            {
                int lineEnd = stop < 0 ? document.Length : stop;
                continuation = task != null && !literal && !separator && CanContinueTask(document, offset, lineEnd, true);
                if (!continuation)
                    task = !literal && !separator ? TaskMarker(document, offset, lineEnd) : null;
                else if (task.Groups["state"].Value != " " && lineEnd > offset)
                {
                    Select(offset, lineEnd - offset);
                    SetFormat(FormatSelection, AutomaticColor, 0, foreground: SecondaryInk);
                }
            }
            if (separator && offset >= runEnd)
            {
                // A run of Markdown separators represents one paragraph gap.
                // A blank line currently being edited keeps its full height.
                int count = 1;
                runEnd = stop + 1;
                while (runEnd <= end)
                {
                    int next = document.IndexOf('\n', runEnd);
                    if (!IsSeparator(runEnd, next)) break;
                    count++;
                    runEnd = next + 1;
                }
                spacing = Math.Max(1, (gapTwips + count / 2) / count);
                // The native selection paints the separator at its own text origin.
                // Keep it inside both neighbours, even when their list widths differ.
                int above = offset > 0 ? ParagraphBodyIndent(document, LineStart(document, offset - 1)) : 0;
                gapIndent = above == 0 ? 0 : Math.Min(above, ParagraphBodyIndent(document, runEnd));
            }
            bool opening = code is { } block && offset == block.Start;
            bool closing = code is { IsClosed: true } closed && offset == closed.BodyEnd;
            int fenceHeight = opening && code.Value.Language.Length > 0 ? TextHeight * 5 / 4 : 125;
            Select(offset, 0);
            var paragraph = new ParagraphFormat
            {
                StructSize = 188,
                Mask = 0x00000100 | 0x00000001 | 0x00000002 | 0x00000004,
                // Native paragraphs keep their line break. Empty delimiter lines in the rendered view
                // work as compact paragraph spacing, while source uses a full-height blank line.
                LineSpacingRule = (byte)(separator || opening || closing || imageSpacing != 0 ? 4 : 5),
                LineSpacing = imageSpacing != 0 ? imageSpacing : opening || closing ? fenceHeight : separator ? spacing :
                    table != null && offset > table.SeparatorEnd ? 32 : 20,
                StartIndent = separator ? gapIndent : code != null ? CodeInsetTwips : quote ? TextHeight :
                    continuation ? ListIndentTwips : 0,
                RightIndent = code != null ? CodeInsetTwips : 0
            };
            SendMessage(Handle, SetParagraphFormat, IntPtr.Zero, ref paragraph);
            if (stop < 0) break;
            offset = stop + 1;
        }

        bool IsSeparator(int line, int newline) => newline >= 0 && line != editableBlankLine &&
            document.AsSpan(line, newline - line).IsWhiteSpace() && !IsLiteralPosition(line);
    }

    private static T TextDocumentMethod<T>(IntPtr document, int slot) where T : Delegate
    {
        IntPtr table = Marshal.ReadIntPtr(document);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, slot * IntPtr.Size));
    }

    private IntPtr OpenTextDocument()
    {
        SendMessage(Handle, GetOleInterface, IntPtr.Zero, out IntPtr ole);
        if (ole == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            var id = TextDocumentId;
            return Marshal.QueryInterface(ole, in id, out IntPtr document) >= 0 ? document : IntPtr.Zero;
        }
        finally { Marshal.Release(ole); }
    }

    private static (int Start, int End) EditedLines(string current, string previous, out int commonStart, out int priorEnd)
    {
        commonStart = 0;
        int commonLimit = Math.Min(current.Length, previous.Length);
        while (commonStart < commonLimit && current[commonStart] == previous[commonStart]) commonStart++;

        int end = current.Length;
        priorEnd = previous.Length;
        while (end > commonStart && priorEnd > commonStart && current[end - 1] == previous[priorEnd - 1])
        {
            end--;
            priorEnd--;
        }

        // Repeated breaks make the diff ambiguous. RichEdit can merge the first
        // break with a compact separator even when the common prefix includes
        // both. Restore the preceding text line and every intervening separator.
        int first = LineStart(current, commonStart);
        // Clearing or refilling a line also joins or splits adjacent separators.
        // Ordinary typing in a non-empty line only needs that line reformatted.
        bool affectsGap = current.AsSpan(commonStart, end - commonStart).Contains('\n') ||
            previous.AsSpan(commonStart, priorEnd - commonStart).Contains('\n') ||
            IsTerminatedBlankLine(current, first) || IsTerminatedBlankLine(previous, first);
        if (affectsGap)
        {
            while (first > 0 && char.IsWhiteSpace(current[first - 1])) first--;
            first = LineStart(current, first);
        }
        int nextBreak = current.IndexOf('\n', end);
        while (nextBreak >= 0 && nextBreak + 1 < current.Length &&
            (current[nextBreak + 1] == ' ' || (affectsGap && IsTerminatedBlankLine(current, nextBreak + 1))))
            nextBreak = current.IndexOf('\n', nextBreak + 1);
        // A lone '>' depends on the quote markers on both neighboring lines.
        if (first > 1 && current[first - 2] == '>')
        {
            int prior = LineStart(current, first - 1);
            if (BareMarker(current.AsSpan(prior))) first = prior;
        }
        if (nextBreak >= 0 && BareMarker(current.AsSpan(nextBreak + 1)))
            nextBreak = current.IndexOf('\n', nextBreak + 1);
        return (first, nextBreak < 0 ? current.Length : nextBreak);
    }

    private void FormatMarkdown(string document, int start, int end, int caret)
    {
        for (int offset = start; offset < end;)
        {
            if (CodeBlockAt(offset) is { } block)
            {
                FormatCodeBlock(document, block);
                offset = block.End + 1;
                continue;
            }
            int stop = document.IndexOf('\n', offset, end - offset);
            if (stop < 0) stop = end;
            if (stop > offset) FormatMarkdownLine(document, stop, offset, caret,
                stop < document.Length && document[stop] == '\n');
            offset = stop + 1;
        }
    }

    private const int ListIndentTwips = 555;

    // Give the bullet and the following wrapped lines the same text origin.
    private int BulletIndentTwips => TextHeight * 3 / 4;

    private int ParagraphBodyIndent(string document, int start)
    {
        if (start < 0 || start >= document.Length || IsLiteralPosition(start)) return 0;
        int end = LineEnd(document, start);
        ReadOnlySpan<char> line = document.AsSpan(start, end - start);
        if (line.IsWhiteSpace()) return 0;
        if (QuotePrefixAt(document, start) > 0) return TextHeight;
        if (line[0] is '-' or '+' or '*' or ' ')
        {
            if (TaskPrefix.IsMatch(line)) return ListIndentTwips;
            if (Bullet.IsMatch(line) && !IsRule(line)) return BulletIndentTwips;
        }
        if (start > 0 && TaskItemAt(start) != null) return ListIndentTwips;
        if (line[0] != ' ' && !char.IsAsciiDigit(line[0])) return 0;
        return OrderedItemAt(document, start).Item is Match item ? OrderedIndentTwips(document, item) : 0;
    }

    private int OrderedIndentTwips(string document, Match item) => ListIndentTwips +
        125 * Math.Max(0, OrderedNumber(document, item).ToString(CultureInfo.InvariantCulture).Length - 3);

    private void IndentListBody(int offset, int indent, bool bullet = false)
    {
        Select(offset, 0);
        var paragraph = new ParagraphFormat
        {
            StructSize = 188, Mask = 0x00000001 | 0x00000004 | 0x00000020,
            Numbering = (ushort)(bullet ? 1 : 0),
            StartIndent = bullet ? 0 : indent,
            HangingIndent = bullet ? indent : 0
        };
        SendMessage(Handle, SetParagraphFormat, IntPtr.Zero, ref paragraph);
    }

    private void FormatMarkdownLine(string document, int end, int offset, int caret, bool endsWithNewline)
    {
        if (imageLines.ContainsKey(offset))
        {
            // Preserve a native line box and an addressable source position.
            Select(offset, 1);
            SetFormat(FormatSelection, AutomaticColor, 0, foreground: BackColor);
            HideMarkdown(offset + 1, end - offset - 1);
            return;
        }
        if (TableAt(offset) != null) return;
        // A whitespace-only separator can also match an ordered continuation.
        // Leave its spacing and indent to SpaceParagraphs.
        if (endsWithNewline && offset != editableBlankLine && document.AsSpan(offset, end - offset).IsWhiteSpace()) return;
        string line = MaskMath(document[offset..end], offset);
        if (IsRule(line))
        {
            hasRules = true;
            return;
        }
        var (heading, task, bullet, quote, ordered, prefix) = LineMarkup(document, offset, line);
        if (heading.Success)
        {
            Select(offset + prefix, line.Length - prefix);
            int height = (int)Math.Round(TextHeight * HeadingScale[heading.Groups["level"].Length - 1]);
            SetFormat(FormatSelection, SizeMask | Bold, Bold, height);
        }
        else if (task.Success)
        {
            HasListMarkers = true;
            IndentListBody(offset, ListIndentTwips);
            if (task.Groups["state"].Value != " " && line.Length > prefix)
            {
                Select(offset + prefix, line.Length - prefix);
                SetFormat(FormatSelection, AutomaticColor, 0, foreground: SecondaryInk);
            }
        }
        else if (bullet.Success)
        {
            IndentListBody(offset, BulletIndentTwips, bullet: true);
            hasBullets = true;
        }
        else if (quote > 0)
        {
            if (line.Length > prefix)
            {
                Select(offset + prefix, line.Length - prefix);
                SetFormat(FormatSelection, AutomaticColor, 0, foreground: DraftPalette.Current.QuoteInk);
            }
        }
        else if (ordered != null)
        {
            HasListMarkers = true;
            IndentListBody(offset, OrderedIndentTwips(document, ordered));
        }
        // Keep the insertion point out of a hidden run. Typing '>' before
        // an existing space must not hide the space on the other side of it.
        bool hardBreak = endsWithNewline && HasMarkdownLineBreakMarker(line, line.Length);
        int hide = prefix;
        if (quote > 0)
        {
            if (caret > offset && caret < offset + quote) hide = caret - offset;
            else if ((hardBreak && line.Length == quote + 1) ||
                (caret == offset + quote && quote < line.Length && line.IndexOfAny(MarkdownMarkers, quote, 1) == quote))
                hide--; // The next Markdown delimiter can itself be hidden.
        }
        if (hide > 0) HideMarkdown(offset, hide);

        if (line.IndexOfAny(MarkdownMarkers) >= 0) FormatInlineMarkdown(line, offset, prefix);
        if (hardBreak) HideMarkdown(offset + line.Length - 1, 1);
    }

    private static bool HasMarkdownLineBreakMarker(string source, int newline)
    {
        int firstSlash = newline;
        while (firstSlash > 0 && source[firstSlash - 1] == '\\') firstSlash--;
        return ((newline - firstSlash) & 1) == 1;
    }

    private void FormatInlineMarkdown(string line, int offset, int prefix)
    {
        foreach (var run in NestedInlineRuns(line, prefix))
        {
            Select(offset + run.BodyStart, run.BodyEnd - run.BodyStart);
            switch (run.Kind)
            {
                case "both": SetFormat(FormatSelection, Bold | Italic, Bold | Italic); break;
                case "bold": SetFormat(FormatSelection, Bold, Bold); break;
                case "italic": SetFormat(FormatSelection, Italic, Italic); break;
                case "strike": SetFormat(FormatSelection, Strike, Strike); break;
                case "underline": SetFormat(FormatSelection, Underline, Underline); break;
                case "highlight": SetFormat(FormatSelection, AutomaticBackground, 0, background: DraftPalette.Current.Highlight); break;
                case "code":
                    SetFormat(FormatSelection, FaceMask | AutomaticColor | AutomaticBackground | SizeMask | TextStyleMask,
                        AutomaticBackground, CodeTextHeight, foreground: DraftPalette.Current.CodeInk, face: CodeFont);
                    break;
                case "link": SetFormat(FormatSelection, Underline | AutomaticColor, Underline, foreground: DraftPalette.Current.LinkInk); break;
            }
            HideMarkdown(offset + run.Start, run.BodyStart - run.Start);
            HideMarkdown(offset + run.BodyEnd, run.End - run.BodyEnd);
        }
    }

    internal static IEnumerable<InlineRun> NestedInlineRuns(string line, int prefix)
    {
        var nested = new Stack<(int Start, int Length)>();
        nested.Push((prefix, line.Length - prefix));
        while (nested.TryPop(out var range))
        {
            foreach (var run in InlineRuns(line, range.Start, range.Length))
            {
                yield return run;
                if (run.Kind != "code" && line.IndexOfAny(MarkdownMarkers, run.BodyStart, run.BodyEnd - run.BodyStart) >= 0)
                    nested.Push((run.BodyStart, run.BodyEnd - run.BodyStart));
            }
        }
    }

    internal readonly record struct InlineRun(string Kind, int Start, int BodyStart, int BodyEnd, int End);

    internal static IEnumerable<InlineRun> InlineRuns(string line, int start, int length)
    {
        for (Match match = Inline.Match(line, start, length); match.Success; match = match.NextMatch())
        {
            string kind = InlineGroups.First(group => match.Groups[group].Success);
            Group body = match.Groups[kind];
            yield return new InlineRun(kind, match.Index, body.Index, body.Index + body.Length, match.Index + match.Length);
        }
    }

    private void HideMarkdown(int start, int length)
    {
        Select(start, length);
        SetFormat(FormatSelection, Hidden, Hidden);
    }

    private void SetFormat(int target, uint mask, uint effects, int height = 0, Color foreground = default, Color background = default,
        string face = null)
    {
        var format = new CharacterFormat
        {
            StructSize = 116,
            Mask = mask,
            Effects = effects,
            Height = height,
            TextColor = ColorTranslator.ToWin32(foreground),
            BackgroundColor = ColorTranslator.ToWin32(background),
            FaceName = face ?? ""
        };
        SendMessage(Handle, SetCharacterFormat, new IntPtr(target), ref format);
    }
}
