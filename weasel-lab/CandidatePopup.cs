using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

/// <summary>A candidate surface owned by the current text field.</summary>
public sealed partial class CandidatePopup : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CaretPoint { public int X, Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCaretPos(out CaretPoint position);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private class PopupPanel : Panel
    {
        internal Func<Message, bool> Wheel { get; init; }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x020A && Wheel?.Invoke(message) == true) return;
            base.WndProc(ref message);
        }
    }

    private sealed class Surface : PopupPanel
    {
        internal bool Tray { get; init; }
        internal int Radius { get; set; }

        public Surface()
        {
            SetStyle(ControlStyles.Selectable, false);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!Tray || Width < 2 || Height < 2) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var border = new Pen(DraftPalette.Current.CandidateBorder);
            using var shape = RoundedPath(new Rectangle(0, 0, Width - 1, Height - 1), Radius);
            e.Graphics.DrawPath(border, shape);
        }

        internal void UpdateOutline()
        {
            using var shape = RoundedPath(ClientRectangle, Radius);
            Region previous = Region;
            Region = new Region(shape);
            previous?.Dispose();
        }

        internal void PaintFrame(Graphics graphics)
        {
            using var paint = new PaintEventArgs(graphics, ClientRectangle);
            OnPaint(paint);
        }
    }

    private sealed class TrayCell : Label
    {
        internal string Number { get; set; }
        internal int NumberAdvance { get; set; }
        internal (string Text, Font Font, int Offset, int Height) ShapeHint { get; set; }
        internal bool Active { get; set; }
        internal bool Wrap { get; set; }
        internal int PreeditCaret { get; set; } = -1;
        internal bool CaretVisible { get; set; } = true;
        private Rectangle caretBounds;
        internal void InvalidateCaret()
        {
            if (!caretBounds.IsEmpty) Invalidate(caretBounds);
        }
        internal bool Divider { get; set; }
        internal int Inset { get; set; }
        internal int VerticalInset { get; set; }
        internal int Radius { get; set; }
        private bool hovered;

        public TrayCell()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }

        internal void PaintFrame(Graphics graphics)
        {
            using var paint = new PaintEventArgs(graphics, ClientRectangle);
            OnPaint(paint);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Active || (hovered && Cursor == Cursors.Hand))
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var shape = RoundedPath(ClientRectangle, Radius);
                using var fill = new SolidBrush(Active ? DraftPalette.Current.Selected : TrialDocumentEditor.Hover);
                e.Graphics.FillPath(fill, shape);
            }
            var bounds = Rectangle.Inflate(ClientRectangle, -Inset, -VerticalInset);
            if (bounds.Width <= 1) return;
            Color color = Active ? DraftPalette.Current.SelectedInk : ForeColor;
            e.Graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using var format = TrayTextFormat(Wrap);
            if (Number != null)
            {
                using var key = new SolidBrush(Active ? color : TrialDocumentEditor.SecondaryInk);
                var numberBounds = new Rectangle(bounds.X, bounds.Y, NumberAdvance, bounds.Height);
                e.Graphics.DrawString(Number, Font, key, numberBounds, format);
                bounds.X += NumberAdvance;
                bounds.Width -= NumberAdvance;
            }
            if (ShapeHint.Text != null && bounds.Width > 1)
            {
                var hintBounds = bounds;
                bool separateLine = ShapeHint.Height > 0;
                if (separateLine)
                {
                    hintBounds.Y = bounds.Bottom - ShapeHint.Height;
                    hintBounds.Height = ShapeHint.Height;
                    bounds.Height -= ShapeHint.Height;
                }
                else
                {
                    hintBounds.X += ShapeHint.Offset;
                    hintBounds.Width -= ShapeHint.Offset;
                    bounds.Width = Math.Min(bounds.Width, ShapeHint.Offset);
                }
                if (hintBounds.Width > 1)
                {
                    using var hintBrush = new SolidBrush(Active ? color : TrialDocumentEditor.SecondaryInk);
                    using var hintFormat = TrayTextFormat(separateLine);
                    e.Graphics.DrawString(ShapeHint.Text, ShapeHint.Font, hintBrush, hintBounds, hintFormat);
                }
            }
            if (bounds.Width > 1 && !EmojiText.TryDraw(e.Graphics, Text, Font, color, bounds, Wrap))
            {
                using var textBrush = new SolidBrush(color);
                e.Graphics.DrawString(Text, Font, textBrush, bounds, format);
            }
            if (CaretVisible && PreeditCaret >= 0 && Text.Length > 0)
            {
                caretBounds = CaretBounds(e.Graphics, bounds, format);
                using var brush = new SolidBrush(DraftPalette.Blend(DraftPalette.Current.LocalSignal, TrialDocumentEditor.Accent, 0.3));
                e.Graphics.FillRectangle(brush, caretBounds);
            }
            if (Divider)
            {
                using var divider = new Pen(DraftPalette.Current.Rule);
                e.Graphics.DrawLine(divider, 2, Height - 1, Width - 2, Height - 1);
            }
        }

        // Use the actual glyph run (including fallback fonts and soft wraps).
        // This is a painted marker, not a second Windows input caret.
        internal Rectangle CaretBounds(Graphics graphics, Rectangle bounds, StringFormat format)
        {
            int at = Math.Min(PreeditCaret, Text.Length);
            bool before = at == 0 || at < Text.Length && char.IsWhiteSpace(Text[at - 1]);
            int start = before ? at : at - 1;
            if (start > 0 && char.IsLowSurrogate(Text[start])) start--;
            int length = System.Globalization.StringInfo.GetNextTextElementLength(Text, start);
            format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
            format.SetMeasurableCharacterRanges(new[] { new CharacterRange(start, length) });
            using var region = graphics.MeasureCharacterRanges(Text, Font, bounds, format)[0];
            RectangleF glyph = region.GetBounds(graphics);
            if (glyph.IsEmpty) return Rectangle.Empty;
            int width = Math.Max(1, (int)Math.Round(Font.Size / 11f));
            int height = Math.Min(bounds.Height, (int)Math.Ceiling(Font.Size));
            int x = (int)Math.Round(before ? glyph.Left : glyph.Right);
            if (before) x -= width;
            else if (at == Text.Length || char.IsWhiteSpace(Text[at])) x += width;
            else x -= width / 2;
            int y = (int)Math.Round(glyph.Top + (glyph.Height - height) / 2);
            return new Rectangle(x, y, width, height);
        }
    }

    private sealed class TrayViewport : PopupPanel
    {
        public TrayViewport()
        {
            AutoScroll = true;
            TabStop = false;
            SetStyle(ControlStyles.Selectable, false);
        }
    }

    private static StringFormat TrayTextFormat(bool wrap)
    {
        var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags &= ~(StringFormatFlags.NoClip | StringFormatFlags.LineLimit | StringFormatFlags.NoWrap);
        if (!wrap) format.FormatFlags |= StringFormatFlags.NoWrap;
        format.LineAlignment = wrap ? StringAlignment.Near : StringAlignment.Center;
        format.Trimming = StringTrimming.None;
        return format;
    }

    private static GraphicsPath RoundedPath(Rectangle bounds, int radius)
    {
        var shape = new GraphicsPath();
        int diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (diameter < 2)
        {
            shape.AddRectangle(bounds);
            return shape;
        }
        shape.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        shape.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        shape.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        shape.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        shape.CloseFigure();
        return shape;
    }

    private sealed class Menu
    {
        public string Preedit { get; }
        public int PreeditCaret { get; }
        public string[] Candidates { get; }
        public string[] ShapeHints { get; }
        public int Highlight { get; }
        public Action<int> Choose { get; }

        public Menu(string preedit, int caret, string[] candidates, int highlight, Action<int> choose, string[] shapeHints)
        {
            Preedit = preedit;
            PreeditCaret = caret;
            Candidates = candidates;
            ShapeHints = shapeHints;
            Highlight = highlight;
            Choose = choose;
        }

        public string ShapeHintAt(int index) => index >= 0 && index < ShapeHints.Length ? ShapeHints[index] : null;

        public string ShapeSuffixAt(int index) => ShapeHintAt(index) is { Length: > 0 } hint ? $"({hint})" : null;

        public string CandidateLabelAt(int index) =>
            ShapeSuffixAt(index) is { } suffix ? Candidates[index] + " " + suffix : Candidates[index];
    }

    private readonly Form owner;
    // Same cells and layout as the editor. The system host only supplies a
    // screen-space caret and a top-level surface that can never take focus.
    internal sealed class Floating : Form
    {
        internal Rectangle Caret { get; set; }
        internal bool ClientPainted { get; set; }
        internal Floating()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            ImeMode = ImeMode.Disable;
            AccessibleName = "RAMREMPad 输入候选";
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var style = base.CreateParams;
                style.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return style;
            }
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0021) { m.Result = (IntPtr)3; return; } // MA_NOACTIVATE
            base.WndProc(ref m);
        }

        internal void Place(Rectangle bounds, int radius)
        {
            if (Bounds == bounds && Region != null) return;
            bool resize = Size != bounds.Size || Region == null;
            Bounds = bounds;
            if (!resize) return;
            using var path = RoundedPath(ClientRectangle, radius);
            var old = Region;
            Region = new Region(path);
            old?.Dispose();
        }
    }
    private TextBoxBase editor;
    private readonly Surface surface;
    private readonly Control popupHost;
    private readonly TrayViewport trayRows;
    private readonly DraftScrollFrame trayViewport;
    private readonly TrayCell trayHeader;
    private readonly List<TrayCell> trayChoices = new();
    private readonly bool quietStyle;
    private readonly int numberedRows;
    private Menu current;
    private Menu queued;
    private Label pressed;
    private Font choiceFont;
    private Font preeditFont;
    private float lastTrayScale;
    private int reservedTrayWidth;
    private int[] reservedChoiceWidths = Array.Empty<int>();
    private Rectangle lastTrayCaret;
    private Rectangle lastTrayViewport;
    private bool trayAbove;
    private bool verticalLayout;
    private bool placementPending;
    private bool disposed;

    internal Func<bool, bool> TurnPage { get; set; }
    private int wheelRemainder;
    private long lastWheel;

    // Some wheel messages target the focused text field, others a child of
    // the non-activating candidate window. Always hit test in screen space.
    internal bool FilterWheel(Message message)
    {
        if (message.Msg != 0x020A || disposed || current == null || !quietStyle ||
            !surface.Visible || owner is Floating { ClientPainted: true } || TurnPage == null) return false;
        var point = surface.PointToClient(new Point(unchecked((int)message.LParam.ToInt64())));
        if (!surface.ClientRectangle.Contains(point) || surface.Region?.IsVisible(point) == false)
        {
            wheelRemainder = 0;
            return false;
        }
        int delta = unchecked((short)(message.WParam.ToInt64() >> 16));
        if (delta == 0) return true;
        if (pressed != null) CancelPress();
        if (current?.Choose == null) return true;

        long now = Environment.TickCount64;
        if (now - lastWheel > 500 || Math.Sign(delta) != Math.Sign(wheelRemainder)) wheelRemainder = 0;
        lastWheel = now;
        int unit = SystemInformation.MouseWheelScrollDelta;
        wheelRemainder += delta;
        int steps = Math.Abs(wheelRemainder / unit);
        wheelRemainder %= unit;
        bool forward = delta < 0;
        for (int i = 0; i < steps; i++)
            if (!ScrollCandidatePage(forward)) break;
        return true;
    }

    internal bool ScrollCandidatePage(bool forward)
    {
        if (current?.Choose == null || TurnPage == null) return false;
        // Visit clipped rows before asking the engine for another page.
        int top = -trayRows.AutoScrollPosition.Y;
        int height = trayViewport.Height;
        int limit = Math.Max(0, trayRows.AutoScrollMinSize.Height - height);
        int stride = Math.Max(1, height - choiceFont.Height);
        int next = Math.Clamp(top + (forward ? stride : -stride), 0, limit);
        if (next == top) return TurnPage(forward);
        trayRows.AutoScrollPosition = new Point(0, next);
        if (owner is Floating { ClientPainted: true }) AdvanceFrameRevision();
        return true;
    }

    private readonly Timer caretBlink = new();

    private void ResetPreeditCaret()
    {
        caretBlink.Stop();
        trayHeader.CaretVisible = true;
        if (current == null || current.PreeditCaret < 0 || current.Preedit.Length == 0) return;
        int interval = SystemInformation.CaretBlinkTime;
        if (interval <= 0) return; // Respect the system's steady-caret preference.
        caretBlink.Interval = interval;
        caretBlink.Start();
    }

    private void BlinkPreeditCaret(object sender, EventArgs e)
    {
        bool clientPainted = owner is Floating { ClientPainted: true };
        if (!IsShowing || (!clientPainted && !trayHeader.Visible))
        {
            caretBlink.Stop();
            return;
        }
        trayHeader.CaretVisible = !trayHeader.CaretVisible;
        if (!clientPainted) trayHeader.InvalidateCaret();
    }

    public CandidatePopup(Form owner, TextBoxBase editor, int numberedRows, bool quietStyle = false)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        this.numberedRows = numberedRows;
        this.quietStyle = quietStyle;
        surface = new Surface
        {
            Wheel = FilterWheel,
            Tray = quietStyle,
            TabStop = false,
            AutoScroll = !quietStyle,
            BackColor = quietStyle ? TrialDocumentEditor.Paper : Color.White,
            ForeColor = quietStyle ? TrialDocumentEditor.Ink : Color.FromArgb(31, 42, 61),
            BorderStyle = quietStyle ? BorderStyle.None : BorderStyle.FixedSingle,
            AccessibleName = "光标旁的输入候选"
        };
        popupHost = quietStyle ? surface : new DraftScrollFrame(surface) { BackColor = surface.BackColor };
        popupHost.LocationChanged += (_, _) => VisibleBoundsChanged?.Invoke();
        popupHost.SizeChanged += (_, _) => VisibleBoundsChanged?.Invoke();
        popupHost.VisibleChanged += (_, _) => VisibleBoundsChanged?.Invoke();
        popupHost.Hide();
        owner.Controls.Add(popupHost);
        if (owner is not Floating) owner.ClientSizeChanged += PlacementChanged;
        if (quietStyle)
        {
            trayRows = new TrayViewport { Wheel = FilterWheel, AccessibleName = "候选词列表" };
            trayHeader = new TrayCell { ForeColor = TrialDocumentEditor.SecondaryInk };
            caretBlink.Tick += BlinkPreeditCaret;
            trayRows.Controls.Add(trayHeader);
            trayViewport = new DraftScrollFrame(trayRows);
            surface.Controls.Add(trayViewport);
            if (owner is not Floating) owner.LocationChanged += PlacementChanged;
        }
        if (owner is not Floating) SetEditor(editor);
    }

    internal void SetEditor(TextBoxBase document)
    {
        if (document == null) throw new ArgumentNullException(nameof(document));
        if (document == editor) return;
        if (editor != null)
        {
            Hide();
            BindEditorPlacement(attach: false);
        }
        editor = document;
        BindEditorPlacement(attach: true);
    }

    private void BindEditorPlacement(bool attach)
    {
        if (attach)
        {
            editor.LocationChanged += PlacementChanged;
            editor.SizeChanged += PlacementChanged;
            if (!quietStyle) return;
            editor.DpiChangedAfterParent += PlacementChanged;
            if (editor is RichTextBox rich)
            {
                rich.VScroll += PlacementChanged;
                rich.HScroll += PlacementChanged;
                rich.SelectionChanged += PlacementChanged;
            }
            if (editor is TrialDocumentEditor document) document.NativeTextClientWidthChanged += EditorViewportChanged;
        }
        else
        {
            editor.LocationChanged -= PlacementChanged;
            editor.SizeChanged -= PlacementChanged;
            if (!quietStyle) return;
            editor.DpiChangedAfterParent -= PlacementChanged;
            if (editor is RichTextBox rich)
            {
                rich.VScroll -= PlacementChanged;
                rich.HScroll -= PlacementChanged;
                rich.SelectionChanged -= PlacementChanged;
            }
            if (editor is TrialDocumentEditor document) document.NativeTextClientWidthChanged -= EditorViewportChanged;
        }
    }

    public bool IsShowing => !disposed && (popupHost.Visible ||
        owner is Floating { ClientPainted: true } && current != null);
    private int frameRevision;
    partial void ClearSearchFrame();
    private void AdvanceFrameRevision() => frameRevision = frameRevision == int.MaxValue ? 1 : frameRevision + 1;
    internal event Action VisibleBoundsChanged;
    internal Rectangle VisibleBounds => IsShowing ? popupHost.Bounds : Rectangle.Empty;

    internal string ShapeHintAt(int index) => current?.ShapeHintAt(index);
    internal (string Text, int Caret) DisplayedPreedit => (current?.Preedit, current?.PreeditCaret ?? -1);

    internal int DisplayedHighlight => trayChoices.FindIndex(cell => cell.Visible && cell.Active);

    internal void ApplyCurrentTheme()
    {
        if (disposed || !quietStyle) return;
        surface.BackColor = TrialDocumentEditor.Paper;
        surface.ForeColor = TrialDocumentEditor.Ink;
        trayHeader.ForeColor = TrialDocumentEditor.SecondaryInk;
        foreach (var row in trayChoices) row.ForeColor = TrialDocumentEditor.Ink;
        surface.Invalidate(true);
    }

    internal bool VerticalLayout
    {
        get => verticalLayout;
        set
        {
            if (verticalLayout == value || disposed) return;
            verticalLayout = value;
            ResetTrayLayout();
            if (current != null && pressed == null) Draw(current);
        }
    }

    internal string FormatCandidate(int index, string text) => index < numberedRows ? $"{index + 1}  {text}" : text;

    // Match a whole preedit syllable, leaving numeric input and /xx or ;xx shape codes alone.
    private static readonly Regex TonedToken = new(
        @"(?<![^\s'·`])\p{Ll}[\p{Ll}\p{M}]{0,9}[7890](?=$|[\s'·`;/])");
    private static readonly Regex PinyinSpelling = new(
        @"^(?:(?:[zcs]h|[bpmfdtnlgkhjqxrzcsyw])?(?:a|ai|an|ang|ao|e|ê|ei|en|eng|er|o|ong|ou|" +
        @"i|ia|ian|iang|iao|ie|in|ing|iong|iu|u|ua|uai|uan|uang|ue|ui|un|uo|ü|üe)|h?(?:m|n|ng))$");

    internal static string FormatPreedit(string preedit)
    {
        int caret = -1;
        return FormatPreedit(preedit, ref caret);
    }

    private static string FormatPreedit(string preedit, ref int caret)
    {
        if (string.IsNullOrEmpty(preedit)) return preedit;
        int start = 0;
        while (start < preedit.Length && Rune.TryGetRuneAt(preedit, start, out var rune) && HanText.IsHan(rune.Value))
            start += rune.Utf16SequenceLength;
        if (start > 0 && start < preedit.Length && char.IsLower(preedit[start]))
        {
            preedit = preedit.Insert(start, " ");
            if (caret > start) caret++;
        }
        if (preedit.AsSpan().IndexOfAny("7890") < 0) return preedit;
        int position = caret, shift = 0;
        string display = TonedToken.Replace(preedit, match =>
        {
            string converted = MarkTone(match);
            if (position >= match.Index + match.Length) shift += converted.Length - match.Length;
            return converted;
        });
        caret += shift;
        return display;
    }

    private static string MarkTone(Match token)
    {
        string text = token.Value;
        string syllable = text[..^1];
        // A schema may already supply a tone mark. Keep the diaeresis in ü and the circumflex in ê.
        if (!Ascii.IsValid(syllable))
            syllable = syllable.Normalize(NormalizationForm.FormD)
                .Replace("\u0304", "").Replace("\u0301", "").Replace("\u030c", "").Replace("\u0300", "").Normalize();
        syllable = syllable.Replace('v', syllable[0] is 'j' or 'q' or 'x' or 'y' ? 'u' : 'ü');
        if (!PinyinSpelling.IsMatch(syllable)) return text;

        int vowel = syllable.AsSpan().IndexOfAny("aeoê");
        if (vowel < 0) vowel = syllable.AsSpan().LastIndexOfAny("iuü"); // liú, guì
        if (vowel < 0) vowel = syllable.AsSpan().IndexOfAny('m', 'n');
        string mark = text[^1] switch { '7' => "\u0304", '8' => "\u0301", '9' => "\u030c", _ => "\u0300" };
        return syllable.Insert(vowel + 1, mark).Normalize();
    }

    internal static void ClearRows(Control container)
    {
        var rows = new Control[container.Controls.Count];
        container.Controls.CopyTo(rows, 0);
        // Detach first: an accessibility callback may process window messages
        // before Dispose has finished destroying a row's native handle.
        container.Controls.Clear();
        foreach (var row in rows) row.Dispose();
    }

    public void Present(string preedit, string[] candidates, int highlight, Action<int> choose,
        string[] shapeHints = null, int preeditCaret = -1)
    {
        if (disposed) return;
        preedit ??= "";
        candidates ??= Array.Empty<string>();
        if (preedit.Length == 0 && candidates.Length == 0)
        {
            Hide();
            return;
        }
        // Only the view gets accents. Measurement, wrapping and accessibility all use the same text.
        string display = FormatPreedit(preedit, ref preeditCaret);
        var menu = new Menu(display, preeditCaret, (string[])candidates.Clone(), highlight, choose,
            shapeHints == null ? Array.Empty<string>() : (string[])shapeHints.Clone());
        if (pressed != null)
        {
            queued = menu;
            return;
        }
        Draw(menu);
        if (quietStyle && owner is not Floating) PlacementChanged(null, EventArgs.Empty);
    }

    public void Hide()
    {
        if (disposed) return;
        pressed = null;
        queued = null;
        current = null;
        caretBlink.Stop();
        ClearSearchFrame();
        ResetTrayLayout();
        popupHost.Hide();
        if (owner is Floating) owner.Hide();
    }

    private void ResetTrayLayout()
    {
        wheelRemainder = 0;
        reservedTrayWidth = 0;
        Array.Clear(reservedChoiceWidths);
        trayAbove = false;
    }

    private float PixelScale => owner.DeviceDpi / 96f *
        (quietStyle && owner is TypingWindow window ? window.DraftUiScale : 1f);

    private int Pixels(int value) => Math.Max(1, (int)Math.Round(value * PixelScale));

    internal void RefreshScale() => PlacementChanged(null, EventArgs.Empty);

    private void EditorViewportChanged() => PlacementChanged(null, EventArgs.Empty);

    private Point CaretInOwner()
    {
        Point position;
        if (editor.Focused && GetCaretPos(out var caret))
            position = new Point(caret.X, caret.Y);
        else if (editor.TextLength > 0)
            position = editor.GetPositionFromCharIndex(Math.Min(editor.SelectionStart, editor.TextLength));
        else
            position = new Point(Pixels(3), Pixels(3));
        position.X = Math.Clamp(position.X, 0, Math.Max(0, editor.ClientSize.Width - 1));
        position.Y = Math.Clamp(position.Y, 0, Math.Max(0, editor.ClientSize.Height - 1));
        if (owner.Visible && owner.IsHandleCreated && editor.IsHandleCreated)
            return owner.PointToClient(editor.PointToScreen(position));
        for (Control control = editor; control != null && control != owner; control = control.Parent)
            position.Offset(control.Left, control.Top);
        return position;
    }

    private bool TryGetTrayPlacement(out Rectangle visible, out Rectangle caret)
    {
        if (owner is Floating floating)
        {
            caret = floating.Caret;
            visible = Screen.GetWorkingArea(caret);
            visible.Inflate(-Pixels(6), -Pixels(6));
            return !caret.IsEmpty && visible.Width >= Pixels(132) && visible.Height >= Pixels(35);
        }
        if (editor is TrialDocumentEditor document)
        {
            Size viewport = document.ClientSize;
            viewport.Width = Math.Min(viewport.Width, document.NativeTextClientWidth);
            visible = EditorRectangleInOwner(new Rectangle(Point.Empty, viewport));
            if (!document.TryGetCompositionCaret(out Rectangle nativeCaret))
            {
                caret = Rectangle.Empty;
                return false;
            }
            caret = EditorRectangleInOwner(nativeCaret);
        }
        else
        {
            visible = EditorRectangleInOwner(editor.ClientRectangle);
            caret = new Rectangle(CaretInOwner(), new Size(1, Math.Max(1, editor.Font.Height)));
        }
        visible.Intersect(owner.ClientRectangle);
        if (!visible.IntersectsWith(caret)) return false;
        if (owner.Visible && owner.IsHandleCreated)
        {
            Rectangle screenArea = Screen.GetWorkingArea(owner.PointToScreen(caret.Location));
            visible.Intersect(owner.RectangleToClient(screenArea));
            if (!visible.IntersectsWith(caret)) return false;
        }
        int edge = Pixels(6);
        visible.Inflate(-edge, -edge);
        return visible.Width >= Pixels(132) && visible.Height >= Pixels(35);
    }

    private Rectangle EditorRectangleInOwner(Rectangle bounds)
    {
        if (owner.Visible && owner.IsHandleCreated && editor.IsHandleCreated)
            return owner.RectangleToClient(editor.RectangleToScreen(bounds));
        for (Control control = editor; control != null && control != owner; control = control.Parent)
            bounds.Offset(control.Left, control.Top);
        return bounds;
    }

    private void Draw(Menu menu)
    {
        Menu previous = current;
        current = menu;
        surface.SuspendLayout();
        try
        {
            if (quietStyle)
            {
                DrawTray(menu, previous);
                return;
            }
            ClearRows(surface);
            surface.AutoScrollMinSize = Size.Empty;
            surface.AutoScrollPosition = Point.Empty;
            int rowHeight = Math.Max(Pixels(29), owner.Font.Height + Pixels(8));
            int inset = Pixels(5);
            int rows = menu.Candidates.Length + (menu.Preedit.Length == 0 ? 0 : 1);
            var caret = CaretInOwner();
            caret.Y = Math.Clamp(caret.Y, 0, Math.Max(0, owner.ClientSize.Height - 1));
            int edge = Pixels(6);
            int gap = Pixels(4);
            int belowStart = caret.Y + editor.Font.Height + gap;
            int below = Math.Max(0, owner.ClientSize.Height - edge - belowStart);
            int above = Math.Max(0, caret.Y - gap - edge);
            int desiredHeight = rows * rowHeight + 2 * inset + 2;
            bool placeAbove = below < desiredHeight && above > below;
            int height = Math.Min(desiredHeight, placeAbove ? above : below);
            int maxWidth = owner.ClientSize.Width - 2 * edge;
            if (height < rowHeight || maxWidth < Pixels(100))
            {
                popupHost.Hide();
                return;
            }

            int contentWidth = TextWidth(menu.Preedit);
            for (int i = 0; i < menu.Candidates.Length; i++)
                contentWidth = Math.Max(contentWidth, TextWidth(FormatCandidate(i, menu.CandidateLabelAt(i))));
            int width = Math.Min(maxWidth, Math.Clamp(contentWidth + Pixels(27), Pixels(205), Pixels(550)));
            int x = Math.Clamp(caret.X, edge, maxWidth + edge - width);
            int y = Math.Clamp(placeAbove ? caret.Y - gap - height : belowStart,
                edge, owner.ClientSize.Height - edge - height);
            popupHost.Bounds = new Rectangle(x, y, width, height);
            int rowWidth = surface.ClientSize.Width - 2 * inset - (height < desiredHeight ? SystemInformation.VerticalScrollBarWidth : 0);
            int rowTop = inset;
            if (menu.Preedit.Length > 0)
            {
                var header = AddRow(menu.Preedit, rowTop, rowWidth, rowHeight, inset);
                header.ForeColor = Color.FromArgb(76, 95, 123);
                header.AccessibleName = "正在输入的拼读 " + menu.Preedit;
                rowTop += rowHeight;
            }
            for (int i = 0; i < menu.Candidates.Length; i++, rowTop += rowHeight)
            {
                int index = i;
                string text = menu.CandidateLabelAt(i);
                var row = AddRow(FormatCandidate(i, text), rowTop, rowWidth, rowHeight, inset);
                row.AccessibleName = $"候选 {i + 1} {text}";
                row.Cursor = Cursors.Hand;
                if (i == menu.Highlight)
                {
                    row.BackColor = Color.FromArgb(40, 86, 171);
                    row.ForeColor = Color.White;
                }
                WireChoice(row, index);
            }
            surface.AutoScrollMinSize = new Size(0, rowTop + inset);
            popupHost.Show();
            popupHost.BringToFront();
        }
        finally { surface.ResumeLayout(); }
    }

    private void UpdateTrayFocus(Menu previous, Menu menu)
    {
        if (previous.Highlight != menu.Highlight)
        {
            SetActive(previous.Highlight, false);
            SetActive(menu.Highlight, true);
        }
        if (previous.PreeditCaret != menu.PreeditCaret || !caretBlink.Enabled)
        {
            trayHeader.PreeditCaret = menu.PreeditCaret;
            ResetPreeditCaret();
            trayHeader.Invalidate();
        }

        void SetActive(int index, bool active)
        {
            if ((uint)index >= (uint)menu.Candidates.Length) return;
            var cell = trayChoices[index];
            cell.Active = active;
            cell.Invalidate();
        }
    }

    private void DrawTray(Menu menu, Menu previous)
    {
        if (!TryGetTrayPlacement(out var visible, out var caret))
        {
            caretBlink.Stop();
            surface.Hide();
            if (owner is Floating) owner.Hide();
            return;
        }
        bool sameText = previous != null && previous.Preedit == menu.Preedit;
        bool sameSpelling = sameText && previous.PreeditCaret == menu.PreeditCaret;
        if (!sameSpelling) wheelRemainder = 0;
        bool sameLabels = sameText && previous.Candidates.SequenceEqual(menu.Candidates) &&
            previous.ShapeHints.SequenceEqual(menu.ShapeHints);
        // Draw has already replaced the click handler. If the whole page fits,
        // moving the highlight or caret cannot change any measured bounds.
        if (sameLabels && reservedTrayWidth > 0 && surface.Visible && owner is not Floating { ClientPainted: true } &&
            lastTrayScale == PixelScale && lastTrayCaret == caret && lastTrayViewport == visible &&
            trayRows.AutoScrollMinSize.Height <= trayViewport.Height)
        {
            UpdateTrayFocus(previous, menu);
            return;
        }
        // A search flyout may replace a bottom field with an upper one
        // without ending composition. Remember the side only on the same row.
        if (owner is Floating { ClientPainted: true } &&
            (caret.Top >= lastTrayCaret.Bottom || caret.Bottom <= lastTrayCaret.Top))
            trayAbove = false;
        lastTrayCaret = caret;
        lastTrayViewport = visible;
        int edge = Pixels(6);
        bool sameContent = sameSpelling && sameLabels && previous.Highlight == menu.Highlight;
        int scrollOffset = -trayRows.AutoScrollPosition.Y;
        Size previousViewport = trayViewport.Size;
        Font oldChoiceFont = null, oldPreeditFont = null;
        if (lastTrayScale != PixelScale)
        {
            oldChoiceFont = choiceFont;
            oldPreeditFont = preeditFont;
            choiceFont = new Font("Microsoft YaHei UI", Pixels(18), FontStyle.Regular, GraphicsUnit.Pixel);
            preeditFont = new Font("Segoe UI", Pixels(14), FontStyle.Regular, GraphicsUnit.Pixel);
            lastTrayScale = PixelScale;
            ResetTrayLayout();
        }

        int inset = Pixels(7);
        int cellInset = Pixels(8);
        int lineInset = Pixels(5);
        int gap = Pixels(3);
        int hintGap = Pixels(5);
        int compactCellLimit = Pixels(238);
        int rowHeight = Math.Max(Pixels(35), choiceFont.Height + Pixels(8));
        int minimumHeaderHeight = Math.Max(Pixels(25), preeditFont.Height + Pixels(6));
        int maximumWidth = Math.Min(Pixels(740), visible.Width - inset * 2);
        int length = menu.Candidates.Length;
        string[] numbers = Enumerable.Range(1, length).Select(i => i <= numberedRows ? i.ToString() : null).ToArray();
        using var graphics = surface.CreateGraphics();
        graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using var singleLine = TrayTextFormat(wrap: false);
        using var wrap = TrayTextFormat(wrap: true);
        int[] advances = numbers.Select(number => number == null ? 0 : NaturalWidth(number, choiceFont) + Pixels(6)).ToArray();
        string[] hints = Enumerable.Range(0, length).Select(menu.ShapeSuffixAt).ToArray();
        int[] textWidths = menu.Candidates.Select(candidate => NaturalWidth(candidate, choiceFont)).ToArray();
        int[] widths = textWidths.Select((textWidth, i) => Math.Max(Pixels(57),
            textWidth + cellInset * 2 + advances[i] + Pixels(2) +
            (hints[i] == null ? 0 : hintGap + NaturalWidth(hints[i], preeditFont)))).ToArray();
        if (reservedChoiceWidths.Length < length) Array.Resize(ref reservedChoiceWidths, length);
        int candidateWidth = 0;
        int compactRunWidth = 0;
        for (int i = 0; i < length; i++)
        {
            // A rank keeps its allocated width and stays on its own row once the
            // text has outgrown a compact cell. Refinements no longer reshuffle it.
            int reserved = reservedChoiceWidths[i];
            bool ownRow = verticalLayout || reserved < 0 || widths[i] > compactCellLimit || menu.Candidates[i].Contains('\n');
            if (ownRow)
            {
                reservedChoiceWidths[i] = -1;
                candidateWidth = Math.Max(candidateWidth, widths[i]);
                compactRunWidth = 0;
            }
            else
            {
                reservedChoiceWidths[i] = Math.Max(reserved, widths[i]);
                compactRunWidth += reservedChoiceWidths[i] + (compactRunWidth == 0 ? 0 : gap);
                candidateWidth = Math.Max(candidateWidth, compactRunWidth);
            }
        }
        int headerWidth = NaturalWidth(menu.Preedit, preeditFont) + cellInset * 2 + Pixels(2);
        int preferredWidth = Math.Max(candidateWidth, Math.Min(headerWidth, Pixels(verticalLayout ? 360 : 480)));
        reservedTrayWidth = Math.Max(reservedTrayWidth, Math.Min(maximumWidth, Math.Max(Pixels(verticalLayout ? 184 : 158), preferredWidth)));
        int contentWidth = Math.Min(maximumWidth, reservedTrayWidth);
        var (header, headerWrap, cells, bodyHeight) = PackRows(contentWidth);

        int belowStart = Math.Max(visible.Top, caret.Bottom + edge);
        int aboveEnd = Math.Min(visible.Bottom, caret.Top - edge);
        int freeBelow = Math.Max(0, visible.Bottom - belowStart);
        int freeAbove = Math.Max(0, aboveEnd - visible.Top);
        int desiredHeight = inset * 2 + bodyHeight;
        int minimumHeight = inset * 2 + (length > 0 ? rowHeight : minimumHeaderHeight);
        // Once moved above the caret, stay there until the caret moves too far
        // to fit a row. Changing between long and short predictions shouldn't
        // send the panel back and forth across the insertion point.
        trayAbove = freeAbove >= minimumHeight && (trayAbove || freeBelow < desiredHeight && freeAbove > freeBelow);
        int availableHeight = trayAbove ? freeAbove : freeBelow;
        if (availableHeight < minimumHeight) availableHeight = visible.Height;
        int viewportHeight = Math.Min(bodyHeight, availableHeight - inset * 2);
        if (bodyHeight > viewportHeight)
        {
            const int VerticalScrollbarWidth = 2;
            int bar = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)
                ? GetSystemMetricsForDpi(VerticalScrollbarWidth, (uint)owner.DeviceDpi) : Pixels(17);
            (header, headerWrap, cells, bodyHeight) = PackRows(Math.Max(1, contentWidth - bar));
        }

        int width = contentWidth + inset * 2;
        int height = inset * 2 + viewportHeight;
        int x = Math.Clamp(caret.X - inset, visible.Left, visible.Right - width);
        int y = Math.Clamp(trayAbove ? aboveEnd - height : belowStart, visible.Top, visible.Bottom - height);
        bool shapeChanged = surface.Width != width || surface.Height != height || surface.Radius != Pixels(10);
        surface.Radius = Pixels(10);
        if (owner is Floating floating)
        {
            floating.Place(new Rectangle(x, y, width, height), surface.Radius);
            surface.Bounds = new Rectangle(0, 0, width, height);
        }
        else surface.Bounds = new Rectangle(x, y, width, height);
        if (shapeChanged) surface.UpdateOutline();
        trayRows.SuspendLayout();
        try
        {
            if (scrollOffset > 0) trayRows.AutoScrollPosition = Point.Empty;
            trayViewport.Bounds = new Rectangle(inset, inset, contentWidth, viewportHeight);
            trayHeader.Visible = !header.IsEmpty;
            trayHeader.Font = preeditFont;
            if (!header.IsEmpty)
            {
                trayHeader.Text = menu.Preedit;
                trayHeader.PreeditCaret = menu.PreeditCaret;
                trayHeader.Wrap = headerWrap;
                trayHeader.Divider = length > 0;
                trayHeader.AccessibleName = "正在输入的拼读 " + menu.Preedit;
                trayHeader.Inset = cellInset;
                trayHeader.VerticalInset = headerWrap ? lineInset : 0;
                trayHeader.Bounds = header;
            }
            while (trayChoices.Count < length)
            {
                var cell = new TrayCell
                {
                    Cursor = Cursors.Hand, ForeColor = TrialDocumentEditor.Ink, Visible = false
                };
                WireChoice(cell, trayChoices.Count);
                trayChoices.Add(cell);
                trayRows.Controls.Add(cell);
            }
            for (int i = 0; i < trayChoices.Count; i++)
            {
                TrayCell cell = trayChoices[i];
                cell.Font = choiceFont;
                cell.Visible = i < length;
                if (i >= length) continue;
                var (bounds, wrapText, hintHeight) = cells[i];
                string candidate = menu.Candidates[i];
                cell.Text = candidate;
                cell.Number = numbers[i];
                cell.NumberAdvance = advances[i];
                cell.ShapeHint = (hints[i], preeditFont, textWidths[i] + hintGap, hintHeight);
                cell.Wrap = wrapText;
                cell.AccessibleName = $"候选 {i + 1} {menu.CandidateLabelAt(i)}";
                cell.Active = i == menu.Highlight;
                cell.Inset = cellInset;
                cell.VerticalInset = wrapText ? lineInset : 0;
                cell.Radius = Pixels(6);
                cell.Bounds = bounds;
            }
            trayRows.AutoScrollMinSize = new Size(0, bodyHeight);
        }
        finally
        {
            trayRows.ResumeLayout();
            oldChoiceFont?.Dispose();
            oldPreeditFont?.Dispose();
        }
        surface.Show();
        surface.BringToFront();
        if (owner is Floating { ClientPainted: false } && !owner.Visible) owner.Show();
        if (!sameSpelling || !caretBlink.Enabled) ResetPreeditCaret();
        if (bodyHeight > viewportHeight)
        {
            if (!sameContent || previousViewport != trayViewport.Size)
            {
                scrollOffset = bodyHeight - viewportHeight;
                if (length > 0)
                {
                    Rectangle active = cells[Math.Clamp(menu.Highlight, 0, length - 1)].Bounds;
                    // Leave room for the recent pinyin when the whole active choice cannot fit.
                    int contextHeight = Math.Min(viewportHeight / 4, preeditFont.Height * 3);
                    int choiceHeight = Math.Min(active.Height, Math.Max(rowHeight, viewportHeight - contextHeight));
                    scrollOffset = Math.Max(0, active.Top + choiceHeight - viewportHeight);
                }
                // Tab can jump several wrapped lines above the candidate.
                // Follow the spelling only when it changes, so paging through
                // a tall menu still keeps the highlighted candidate visible.
                if (!sameSpelling && headerWrap && menu.PreeditCaret >= 0 && scrollOffset > header.Top)
                {
                    using var caretFormat = TrayTextFormat(wrap: true);
                    var caretBox = trayHeader.CaretBounds(graphics,
                        Rectangle.Inflate(trayHeader.ClientRectangle, -cellInset, -lineInset), caretFormat);
                    if (!caretBox.IsEmpty)
                        scrollOffset = Math.Min(scrollOffset, Math.Max(0, header.Top + caretBox.Top - lineInset));
                }
            }
            trayRows.AutoScrollPosition = new Point(0, Math.Min(scrollOffset, bodyHeight - viewportHeight));
        }
        if (owner is Floating { ClientPainted: true }) AdvanceFrameRevision();
        surface.Invalidate(true);

        int NaturalWidth(string text, Font font) => (int)Math.Ceiling(
            EmojiText.TryMeasure(graphics, text, font, 100_000, wrap: false, out var size)
                ? size.Width : graphics.MeasureString(text, font, PointF.Empty, singleLine).Width);

        int WrappedHeight(string text, Font font, int width)
        {
            width = Math.Max(1, width);
            float height = EmojiText.TryMeasure(graphics, text, font, width, wrap: true, out var size)
                ? size.Height : graphics.MeasureString(text, font, new SizeF(width, 1_000_000), wrap).Height;
            return (int)Math.Ceiling(height) + lineInset * 2 + Pixels(2);
        }

        (Rectangle Header, bool HeaderWrap, List<(Rectangle Bounds, bool Wrap, int HintHeight)> Cells, int Height) PackRows(int availableWidth)
        {
            bool wrapHeader = headerWidth > availableWidth || menu.Preedit.Contains('\n');
            int headerHeight = menu.Preedit.Length == 0 ? 0 : minimumHeaderHeight;
            if (headerHeight > 0 && wrapHeader)
                headerHeight = Math.Max(headerHeight, WrappedHeight(menu.Preedit, preeditFont, availableWidth - cellInset * 2));
            var headerBounds = headerHeight == 0 ? Rectangle.Empty : new Rectangle(0, 0, availableWidth, headerHeight);
            var rows = new List<(Rectangle, bool, int)>(length);
            int left = 0, top = headerHeight > 0 ? headerHeight + gap : 0;
            for (int i = 0; i < length; i++)
            {
                int reservedWidth = reservedChoiceWidths[i];
                bool wrapText = widths[i] > availableWidth || menu.Candidates[i].Contains('\n');
                bool fullRow = reservedWidth < 0 || reservedWidth > availableWidth;
                if (left > 0 && (fullRow || left + reservedWidth > availableWidth))
                {
                    left = 0;
                    top += rowHeight + gap;
                }
                int cellWidth = fullRow ? availableWidth : reservedWidth;
                int textWidth = cellWidth - cellInset * 2 - advances[i];
                int cellHeight = wrapText ? Math.Max(rowHeight, WrappedHeight(menu.Candidates[i], choiceFont, textWidth)) : rowHeight;
                int hintHeight = hints[i] != null && widths[i] > cellWidth
                    ? WrappedHeight(hints[i], preeditFont, textWidth) : 0;
                cellHeight += hintHeight;
                rows.Add((new Rectangle(left, top, cellWidth, cellHeight), wrapText, hintHeight));
                if (fullRow) top += cellHeight + gap;
                else left += cellWidth + gap;
            }
            return (headerBounds, wrapHeader, rows, rows.Count == 0 ? headerHeight : rows[^1].Item1.Bottom);
        }
    }

    private void WireChoice(Label row, int index)
    {
        row.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) pressed = row; };
        row.MouseUp += (_, e) => FinishPress(row, e, index);
        row.MouseCaptureChanged += (_, _) =>
        {
            // WinForms can release capture before dispatching MouseUp.
            if (pressed == row && !row.Capture && owner.IsHandleCreated && !owner.IsDisposed && !owner.Disposing)
                owner.BeginInvoke((Action)(() => { if (pressed == row) CancelPress(); }));
        };
    }

    private int TextWidth(string text) => TextRenderer.MeasureText(text, owner.Font,
        Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;

    private Label AddRow(string text, int top, int width, int height, int inset)
    {
        var row = new Label
        {
            Text = text,
            Font = owner.Font,
            Bounds = new Rectangle(inset, top, width, height),
            Padding = new Padding(Pixels(7), 0, Pixels(4), 0),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            UseMnemonic = false
        };
        surface.Controls.Add(row);
        return row;
    }

    private void FinishPress(Label row, MouseEventArgs e, int index)
    {
        if (e.Button != MouseButtons.Left || pressed != row) return;
        if (!row.ClientRectangle.Contains(e.Location)) { CancelPress(); return; }
        pressed = null;
        queued = null;
        current?.Choose?.Invoke(index);
    }

    private void CancelPress()
    {
        pressed = null;
        Menu next = queued;
        queued = null;
        if (next != null && !disposed) Draw(next);
    }

    private void PlacementChanged(object sender, EventArgs e)
    {
        if (current == null || pressed != null || disposed) return;
        if (!quietStyle || !owner.IsHandleCreated)
        {
            Draw(current);
            return;
        }
        if (placementPending || owner.IsDisposed || owner.Disposing) return;
        // WinForms can notify resize before RichEdit has scrolled or repositioned its caret.
        placementPending = true;
        try
        {
            owner.BeginInvoke((Action)(() =>
            {
                placementPending = false;
                if (current == null || pressed != null || disposed) return;
                if (TryGetTrayPlacement(out var viewport, out var caret))
                {
                    if (surface.Visible && caret == lastTrayCaret && viewport == lastTrayViewport &&
                        Math.Abs(lastTrayScale - PixelScale) < 0.001f) return;
                    Draw(current);
                }
                else surface.Hide();
            }));
        }
        catch (InvalidOperationException) when (!owner.IsHandleCreated || owner.IsDisposed || owner.Disposing)
        {
            placementPending = false;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        Hide();
        disposed = true;
        caretBlink.Dispose();
        owner.ClientSizeChanged -= PlacementChanged;
        if (quietStyle) owner.LocationChanged -= PlacementChanged;
        if (editor != null) BindEditorPlacement(attach: false);
        Region outline = surface.Region;
        popupHost.Dispose();
        outline?.Dispose();
        choiceFont?.Dispose();
        preeditFont?.Dispose();
    }
}
