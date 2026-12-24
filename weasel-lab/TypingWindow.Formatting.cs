using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private static Color DraftPopupPaper => DraftPalette.Current.PopupPaper;
    private static Color DraftPopupEdge => DraftPalette.Current.PopupEdge;
    private static Color DraftStylePaper => DraftPalette.Current.StylePaper;
    private const string DraftCodeMarker = "```";
    private static readonly Regex DraftBlockPrefix = new(@"^\s*(?:#{1,6}[ \t]+|[-+*][ \t]+(?:\[(?: |x|X)\][ \t]+)?|\d+[.)][ \t]+)");
    private ToolStripDropDown draftParagraphMenu;
    private ToolStrip draftInlineBar;
    private (int Start, string Text) draftInlineSelection;
    private (int Length, int First, int Last) draftInlineRange;
    private bool draftInlinePending;
    private bool updatingDraftFormat;

    private void InitializeDraftFormatTools()
    {
        draftInlineBar = new ToolStrip
        {
            GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.None, AutoSize = false, Visible = false,
            LayoutStyle = ToolStripLayoutStyle.HorizontalStackWithOverflow, ShowItemToolTips = false,
            BackColor = DraftPopupPaper, ForeColor = TrialDocumentEditor.Ink,
            CanOverflow = false, TabStop = false,
            AccessibleName = "选中文字的格式工具"
        };
        draftInlineBar.Renderer = new DraftPopupRenderer(this);
        AddMark(DraftIcon.Bold, "加粗", "**", "**");
        AddMark(DraftIcon.Italic, "斜体", "*", "*");
        AddMark(DraftIcon.Underline, "下划线", "<u>", "</u>");
        AddMark(DraftIcon.Strike, "删除线", "~~", "~~");
        draftInlineBar.Items.Add(new ToolStripSeparator { Margin = Padding.Empty, AutoSize = false });
        AddMark(DraftIcon.Highlight, "高亮", "==", "==");
        AddMark(DraftIcon.Code, "行内代码", "`", "`");
        AddAction(DraftIcon.Link, "插入链接", InsertDraftLink);
        AddAction(DraftIcon.Clear, "清除选区的格式", ClearDraftInline);
        Controls.Add(draftInlineBar);
        SizeDraftInlineBar();
        DpiChanged += (_, _) => RefreshDraftPopupSizing();
        ClientSizeChanged += (_, _) => SizeDraftInlineBar();
        BindDraftInlineEditor(activeDraftTab);
        Deactivate += (_, _) => draftInlineBar.Hide();

        void AddMark(DraftIcon icon, string name, string open, string close) =>
            AddAction(icon, name, () => ToggleDraftInline(open, close)).Tag = (open, close);

        DraftInlineButton AddAction(DraftIcon icon, string name, Action action)
        {
            var button = new DraftInlineButton(icon, name);
            button.Click += (_, _) => action();
            draftInlineBar.Items.Add(button);
            return button;
        }
    }

    private void ResetDraftInlineSelection()
    {
        if (draftInlineSelection.Text == null) return;
        // Surrounding Markdown can change even when the selection itself is identical.
        draftInlineSelection = default;
        QueueDraftInlineBar();
    }

    private static void BindDraftInlineEditor(DraftTab tab)
    {
        var document = tab.Document;
        document.WritingMotionChanged += () =>
        {
            if (!tab.Active) return;
            if (document.WritingWheelActive) tab.Owner.HideDraftInlineForMotion();
            else tab.Owner.QueueDraftInlineBar();
        };
        document.TextChanged += (_, _) => { if (tab.Active) tab.Owner.ResetDraftInlineSelection(); };
        document.SelectionChanged += (_, _) => tab.Owner.QueueDraftInlineBar();
        document.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) tab.Owner.QueueDraftInlineBar(); };
        document.VScroll += (_, _) => tab.Owner.QueueDraftInlineBar();
        document.SizeChanged += (_, _) => tab.Owner.QueueDraftInlineBar();
        document.LostFocus += (_, _) => tab.Owner.Post(() =>
        {
            if (tab.Active && !document.Focused && !tab.Owner.draftInlineBar.ContainsFocus) tab.Owner.draftInlineBar.Hide();
        });
    }

    private int DraftPopupPixels(int units) => (int)Math.Round(units * DeviceDpi / 96.0 * DraftUiScale);

    private void RefreshDraftPopupSizing()
    {
        SizeDraftInlineBar();
        draftParagraphMenu?.Dispose();
        draftParagraphMenu = null;
        draftCloudUsagePopup?.Dispose();
        draftCloudUsagePopup = null;
        foreach (ContextMenuStrip menu in new[] { draftFileMenu, draftBodyMenu, draftMenu })
        {
            if (menu == null || menu.IsDisposed) continue;
            SizeDraftContextMenu(menu);
        }
        QueueDraftInlineBar();
    }

    private void SizeDraftInlineBar()
    {
        int pad = DraftPopupPixels(5);
        int width = pad * 2;
        int height = DraftPopupPixels(33);
        int preferredWidth = pad * 2 + draftInlineBar.Items.Cast<ToolStripItem>()
            .Sum(item => DraftPopupPixels(item is ToolStripSeparator ? 9 : 34));
        int usableWidth = Math.Max(1, ClientSize.Width - DraftPopupPixels(14) - width);
        double fit = Math.Min(1.0, usableWidth / (double)Math.Max(1, preferredWidth - width));
        foreach (ToolStripItem item in draftInlineBar.Items)
        {
            int itemWidth = Math.Max(1, (int)Math.Floor(DraftPopupPixels(item is ToolStripSeparator ? 9 : 34) * fit));
            item.Size = new Size(itemWidth, height);
            width += itemWidth;
        }
        draftInlineBar.Padding = new Padding(pad);
        draftInlineBar.Size = new Size(width, height + pad * 2);
        ShapeDraftPopup(draftInlineBar, DraftPopupPixels(12));
    }

    private static readonly object DraftCloudMenuItemTag = new();
    private static readonly object DraftLocalMenuItemTag = new();

    private ContextMenuStrip CreateDraftPopupMenu(bool cloud = false, Func<int> minimumWidth = null,
        Func<bool> cloudSource = null, Func<bool> modelColors = null)
    {
        var menu = new DraftContextMenu
        {
            BackColor = cloud ? DraftPalette.Current.CloudPaper : DraftPopupPaper, ForeColor = TrialDocumentEditor.Ink, Font = Font,
            ShowImageMargin = false, Renderer = new DraftPopupRenderer(this, cloud)
        };
        StyleDraftDropDown(menu);
        menu.Opening += (_, _) =>
        {
            if (cloudSource != null)
            {
                cloud = cloudSource();
                menu.Renderer = new DraftPopupRenderer(this, cloud, modelColors?.Invoke() == true);
            }
            menu.BackColor = cloud ? DraftPalette.Current.CloudPaper : DraftPopupPaper;
            menu.ForeColor = TrialDocumentEditor.Ink;
            SizeDraftContextMenu(menu, minimumWidth?.Invoke() ?? 0);
        };
        return menu;
    }

    private void SizeDraftContextMenu(ContextMenuStrip menu, int minimumWidth = 0)
    {
        menu.Font = Font;
        menu.Padding = new Padding(DraftPopupPixels(5));
        if (menu is not DraftContextMenu draftContext) return;

        ToolStripMenuItem[] items = menu.Items.OfType<ToolStripMenuItem>().Where(item => item.Available).ToArray();
        if (items.Length == 0) return;
        const TextFormatFlags measure = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        Size SizeOf(string text) => string.IsNullOrEmpty(text) ? Size.Empty : TextRenderer.MeasureText(text, Font, Size.Empty, measure);
        var withShortcuts = items.Where(HasDraftMenuShortcut).ToArray();
        draftContext.ShortcutWidth = withShortcuts.Select(item => SizeOf(item.ShortcutKeyDisplayString).Width).DefaultIfEmpty(0).Max();
        int labelWidth = withShortcuts.Select(item => SizeOf(item.Text).Width).DefaultIfEmpty(0).Max();
        int plainWidth = items.Where(item => !HasDraftMenuShortcut(item)).Select(item => SizeOf(item.Text).Width).DefaultIfEmpty(0).Max();
        int side = DraftPopupPixels(11);
        int gap = draftContext.ShortcutWidth == 0 ? 0 : DraftPopupPixels(18);
        int height = Math.Max(DraftPopupPixels(31), SizeOf("RAMREMPad").Height + DraftPopupPixels(12));
        int workWidth = Screen.FromControl(this).WorkingArea.Width;
        int contentWidth = side * 2 + Math.Max(plainWidth, labelWidth + gap + draftContext.ShortcutWidth);
        int width = Math.Min(workWidth, Math.Max(minimumWidth, contentWidth));
        draftContext.RowWidth = width;
        foreach (ToolStripMenuItem item in items)
        {
            item.AutoSize = false;
            item.Padding = Padding.Empty;
            item.Size = new Size(width, height);
        }
    }

    private static bool HasDraftMenuShortcut(ToolStripMenuItem item) =>
        item.ShowShortcutKeys && !string.IsNullOrEmpty(item.ShortcutKeyDisplayString);

    // WinForms dismisses a drop-down before dispatching the same mouse-down
    // to its button. Consume that press only, so mouse-up cannot reopen it.
    private class DraftPopupButton : Button
    {
        internal int? DismissedOnPress { get; set; }

        protected override void WndProc(ref Message message)
        {
            const int LeftDown = 0x0201, LeftDoubleClick = 0x0203;
            if (message.Msg is LeftDown or LeftDoubleClick && DismissedOnPress is int time)
            {
                DismissedOnPress = null;
                if (time == GetMessageTime()) return;
            }
            base.WndProc(ref message);
        }
    }

    private sealed class DraftContextMenu : ContextMenuStrip
    {
        public int ShortcutWidth { get; set; }
        public int RowWidth { get; set; }

        protected override void OnClosed(ToolStripDropDownClosedEventArgs e)
        {
            if (e.CloseReason == ToolStripDropDownCloseReason.AppClicked && SourceControl is DraftPopupButton button)
                button.DismissedOnPress = GetMessageTime();
            base.OnClosed(e);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            Size preferred = base.GetPreferredSize(proposedSize);
            // The rows supply the measured width. WinForms otherwise includes a submenu arrow gutter.
            if (RowWidth > 0) preferred.Width = RowWidth;
            return preferred;
        }
    }

    private void StyleDraftDropDown(ToolStripDropDown menu)
    {
        menu.DropShadowEnabled = false;
        menu.ShowItemToolTips = false;
        menu.SizeChanged += (_, _) => ShapeDraftPopup(menu, DraftPopupPixels(12));
        menu.Opened += (_, _) => ShapeDraftPopup(menu, DraftPopupPixels(12));
    }

    private sealed class DraftPopupRenderer : ToolStripProfessionalRenderer
    {
        private readonly TypingWindow window;
        private readonly bool cloud;

        private readonly bool modelColors;
        public DraftPopupRenderer(TypingWindow window, bool cloud = false, bool modelColors = false)
        {
            this.modelColors = modelColors;
            this.window = window;
            this.cloud = cloud;
            RoundedEdges = false;
        }

        private int Px(int units) => window.DraftPopupPixels(units);

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) =>
            e.Graphics.Clear(cloud ? DraftPalette.Current.CloudPaper : DraftPopupPaper);

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            Rectangle bounds = e.ToolStrip.ClientRectangle;
            if (bounds.Width < 4 || bounds.Height < 4) return;
            var palette = DraftPalette.Current;
            Color edge = cloud ? palette.CloudBorder : e.ToolStrip is ToolStripDropDown ? palette.Border : DraftPopupEdge;
            using var border = new Pen(edge);
            using var outline = DraftPopupFrame(new Rectangle(0, 0, bounds.Width - 1, bounds.Height - 1), Px(12));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(border, outline);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Selected || e.Item.Pressed)
            {
                FillDraftPopup(e.Graphics, Rectangle.Inflate(new Rectangle(Point.Empty, e.Item.Size), -Px(2), -Px(1)),
                    Px(7), IsCloud(e.Item) ? DraftPalette.Current.CloudSelected :
                        modelColors || ReferenceEquals(e.Item.Tag, DraftLocalMenuItemTag)
                            ? DraftPalette.Current.Footer.Selected : TrialDocumentEditor.Hover);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.ToolStrip is not DraftContextMenu menu || e.Item is not ToolStripMenuItem item)
            {
                base.OnRenderItemText(e);
                return;
            }

            bool hasShortcut = HasDraftMenuShortcut(item);
            bool shortcut = hasShortcut && e.Text == item.ShortcutKeyDisplayString;
            int side = Px(11);
            int right = Math.Min(item.Width, menu.ClientSize.Width - item.Bounds.X) - side;
            int reserved = hasShortcut ? menu.ShortcutWidth + Px(18) : 0;
            Rectangle bounds = shortcut
                ? new Rectangle(right - menu.ShortcutWidth, 0, menu.ShortcutWidth, item.Height)
                : new Rectangle(side, 0, Math.Max(0, right - side - reserved), item.Height);
            Color color = !item.Enabled || shortcut ? TrialDocumentEditor.SecondaryInk :
                (item.Selected || item.Pressed) && IsCloud(item) ? DraftPalette.Current.CloudSelectedInk : TrialDocumentEditor.Ink;
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, bounds, color,
                flags | (shortcut ? TextFormatFlags.Right : TextFormatFlags.Left));
        }

        protected override void OnRenderButtonBackground(ToolStripItemRenderEventArgs e)
        {
            var button = (ToolStripButton)e.Item;
            if (button.Checked || button.Selected || button.Pressed)
                FillDraftPopup(e.Graphics, new Rectangle(Point.Empty, button.Size),
                    Px(7), TrialDocumentEditor.Hover);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var rule = new Pen(cloud ? DraftPalette.Current.CloudBorder : TrialDocumentEditor.Rule);
            if (e.Vertical)
                e.Graphics.DrawLine(rule, e.Item.Width / 2, Px(7), e.Item.Width / 2, e.Item.Height - Px(7));
            else
                e.Graphics.DrawLine(rule, Px(8), e.Item.Height / 2, e.Item.Width - Px(8), e.Item.Height / 2);
        }

        private bool IsCloud(ToolStripItem item) => ReferenceEquals(item.Tag, DraftCloudMenuItemTag) ||
            cloud && !ReferenceEquals(item.Tag, DraftLocalMenuItemTag);
    }

    private static void FillDraftPopup(Graphics graphics, Rectangle bounds, int radius, Color color)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        using var fill = new SolidBrush(color);
        using var shape = DraftPopupFrame(bounds, radius);
        var state = graphics.Save();
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.FillPath(fill, shape);
        graphics.Restore(state);
    }

    private static void ShapeDraftPopup(Control control, int radius)
    {
        if (control.Width < 4 || control.Height < 4) return;
        using var shape = DraftPopupFrame(control.ClientRectangle, radius);
        Region previous = control.Region;
        control.Region = new Region(shape);
        previous?.Dispose();
    }

    private static GraphicsPath DraftPopupFrame(Rectangle bounds, int radius)
    {
        int diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        var shape = new GraphicsPath();
        shape.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        shape.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        shape.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        shape.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        shape.CloseFigure();
        return shape;
    }

    private sealed class DraftInlineButton : ToolStripButton
    {
        private readonly DraftIcon icon;

        public DraftInlineButton(DraftIcon icon, string name) : base(name)
        {
            this.icon = icon;
            AccessibleName = name;
            AutoToolTip = false;
            AutoSize = false;
            DisplayStyle = ToolStripItemDisplayStyle.None;
            Margin = Padding.Empty;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            int size = (int)Math.Round(Math.Min(Width, Height) * 19 / 33.0);
            var area = new Rectangle((Width - size) / 2, (Height - size) / 2, size, size);
            DrawDraftIcon(e.Graphics, icon, area, Checked || Selected || Pressed
                ? TrialDocumentEditor.Accent : TrialDocumentEditor.Ink);
        }
    }

    private sealed class DraftCardButton : Button
    {
        private readonly DraftIcon? icon;
        private readonly string shortcut;
        private readonly bool highlighted;
        private bool hovered;
        public float UiScale { get; init; } = 1f;

        public DraftCardButton(string text, DraftIcon? icon = null, string shortcut = null, bool highlighted = false)
        {
            this.icon = icon;
            this.shortcut = shortcut;
            this.highlighted = highlighted;
            Text = AccessibleName = text;
            AccessibleDescription = shortcut;
            FlatStyle = FlatStyle.Flat;
            Cursor = Cursors.Hand;
            UseVisualStyleBackColor = false;
            BackColor = DraftPopupPaper;
            ForeColor = TrialDocumentEditor.Ink;
            FlatAppearance.BorderSize = 0;
            SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            int Px(int units) => (int)Math.Round(units * DeviceDpi / 96.0 * UiScale);
            bool focus = Focused && ShowFocusCues;
            e.Graphics.Clear(DraftPopupPaper);
            if (highlighted || hovered || focus || icon == null)
                FillDraftPopup(e.Graphics, ClientRectangle, Px(8), highlighted ? DraftPalette.Current.Selected :
                    hovered || focus ? TrialDocumentEditor.Hover : DraftStylePaper);
            Color ink = highlighted && Enabled ? DraftPalette.Current.SelectedInk : ForeColor;
            const TextFormatFlags format = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            if (icon is DraftIcon symbol)
            {
                int size = Px(17);
                DrawDraftIcon(e.Graphics, symbol, new Rectangle(Px(8), (Height - size) / 2, size, size), ink);
                int reserve = shortcut == null ? Px(10) : Px(103);
                var caption = new Rectangle(Px(35), 0, Math.Max(0, Width - Px(35) - reserve), Height);
                TextRenderer.DrawText(e.Graphics, Text, Font, caption, ink, format | TextFormatFlags.Left);
                if (shortcut != null)
                {
                    var badge = new Rectangle(Width - reserve, 0, reserve - Px(9), Height);
                    TextRenderer.DrawText(e.Graphics, shortcut, Font, badge, TrialDocumentEditor.SecondaryInk,
                        format | TextFormatFlags.Right);
                }
            }
            else TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ink, format | TextFormatFlags.HorizontalCenter);
        }
    }

    private enum DraftIcon { Bold, Italic, Underline, Strike, Highlight, Code, Link, Clear, Copy, Add, Table, Delete }

    private static void DrawDraftIcon(Graphics graphics, DraftIcon icon, Rectangle bounds, Color color)
    {
        var state = graphics.Save();
        graphics.TranslateTransform(bounds.X, bounds.Y);
        graphics.ScaleTransform(bounds.Width / 24f, bounds.Height / 24f);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var line = new Pen(color, icon == DraftIcon.Bold ? 2.5f : 1.85f)
        {
            StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
        };
        using var curve = new GraphicsPath();
        switch (icon)
        {
            case DraftIcon.Bold:
                curve.AddLine(7, 20, 7, 4);
                curve.AddLine(7, 4, 12.6f, 4);
                curve.AddBezier(12.6f, 4, 18.7f, 4, 18.6f, 12, 12.4f, 12);
                curve.AddLine(12.4f, 12, 7, 12);
                curve.StartFigure();
                curve.AddLine(7, 12, 13.4f, 12);
                curve.AddBezier(13.4f, 12, 20.4f, 12, 20, 20, 13.5f, 20);
                curve.AddLine(13.5f, 20, 7, 20);
                break;
            case DraftIcon.Italic:
                graphics.DrawLine(line, 11, 4.5f, 19, 4.5f);
                graphics.DrawLine(line, 15, 4.5f, 9, 19.5f);
                graphics.DrawLine(line, 5, 19.5f, 13, 19.5f);
                break;
            case DraftIcon.Underline:
                curve.AddLine(6, 4, 6, 10.5f);
                curve.AddBezier(6, 10.5f, 6, 17.5f, 18, 17.5f, 18, 10.5f);
                curve.AddLine(18, 10.5f, 18, 4);
                graphics.DrawLine(line, 5, 20, 19, 20);
                break;
            case DraftIcon.Strike:
                curve.AddBezier(17, 6.5f, 13, 1.5f, 4, 4.5f, 7, 9.4f);
                curve.AddBezier(7, 9.4f, 8.3f, 11.5f, 15, 11.7f, 16.6f, 14.5f);
                curve.AddBezier(16.6f, 14.5f, 19, 19.5f, 10, 22, 6.5f, 17.5f);
                graphics.DrawLine(line, 3, 12, 21, 12);
                break;
            case DraftIcon.Highlight:
                curve.AddPolygon(new PointF[] { new(5, 15), new(14.4f, 4.2f), new(20, 9.2f), new(10.6f, 20), new(5, 20) });
                graphics.DrawLine(line, 9.2f, 10.4f, 14.8f, 15.4f);
                graphics.DrawLine(line, 3, 20, 16, 20);
                break;
            case DraftIcon.Code:
                graphics.DrawLines(line, new Point[] { new(8, 7), new(3, 12), new(8, 17) });
                graphics.DrawLines(line, new Point[] { new(16, 7), new(21, 12), new(16, 17) });
                graphics.DrawLine(line, 14, 5, 10, 19);
                break;
            case DraftIcon.Link:
                graphics.TranslateTransform(12, 12);
                graphics.RotateTransform(-45);
                graphics.TranslateTransform(-12, -12);
                graphics.DrawArc(line, 2, 8.3f, 9.5f, 7.4f, 49, 262);
                graphics.DrawArc(line, 12.5f, 8.3f, 9.5f, 7.4f, 229, 262);
                graphics.DrawLine(line, 8, 12, 16, 12);
                break;
            case DraftIcon.Clear:
                curve.AddPolygon(new PointF[] { new(3.8f, 13), new(13.9f, 3.4f), new(20.6f, 10.4f), new(11, 20), new(9, 20) });
                graphics.DrawLine(line, 8.6f, 8.5f, 15.4f, 15.5f);
                graphics.DrawLine(line, 11, 20, 21, 20);
                break;
            case DraftIcon.Copy:
                curve.AddLines(new Point[] { new(14, 4), new(4, 4), new(4, 14) });
                graphics.DrawRectangle(line, 8, 8, 12, 12);
                break;
            case DraftIcon.Add:
                graphics.DrawLine(line, 12, 5, 12, 19);
                graphics.DrawLine(line, 5, 12, 19, 12);
                break;
            case DraftIcon.Table:
                graphics.DrawRectangle(line, 3, 4, 18, 16);
                graphics.DrawLine(line, 3, 10, 21, 10);
                graphics.DrawLine(line, 3, 15, 21, 15);
                graphics.DrawLine(line, 12, 4, 12, 20);
                break;
            case DraftIcon.Delete:
                graphics.DrawLine(line, 4, 7, 20, 7);
                graphics.DrawLines(line, new Point[] { new(6, 7), new(7, 20), new(17, 20), new(18, 7) });
                graphics.DrawLines(line, new Point[] { new(9, 7), new(9, 4), new(15, 4), new(15, 7) });
                graphics.DrawLine(line, 10, 11, 10, 16);
                graphics.DrawLine(line, 14, 11, 14, 16);
                break;
        }
        if (curve.PointCount != 0) graphics.DrawPath(line, curve);
        graphics.Restore(state);
    }

    private bool PrepareDraftInlineBar(int start, int length)
    {
        // Text changes and tab switches clear draftInlineSelection. Cache source offsets
        // and button states, never pixel positions or a reference to a previous document.
        if (draftInlineSelection.Text != null && draftInlineSelection.Start == start && draftInlineRange.Length == length)
            return draftInlineRange.First >= 0;

        var bodies = DraftInlineBodies(start, length);
        if (bodies.Count == 0)
        {
            draftInlineSelection = (start, string.Empty);
            draftInlineRange = (length, -1, -1);
            return false;
        }
        draftInlineSelection = (start, draft.Text.Substring(start, length));
        draftInlineRange = (length, bodies[0].Start, bodies[^1].End);
        foreach (DraftInlineButton button in draftInlineBar.Items.OfType<DraftInlineButton>())
            button.Checked = button.Tag is ValueTuple<string, string> mark &&
                bodies.All(body => FindDraftInlineMark(body.Start, body.End, mark.Item1, mark.Item2).HasValue);
        return true;
    }

    private void HideDraftInlineForMotion()
    {
        if (draftInlineBar?.Visible != true) return;
        Rectangle covered = DraftEditor.RectangleToClient(draftInlineBar.RectangleToScreen(draftInlineBar.ClientRectangle));
        draftInlineBar.Hide();
        // The next frame comes from RichEdit, never from the covered screen.
        // Merge this damage with that frame instead of painting twice at wheel-down.
        int line = DraftEditor.WritingLineHeight;
        DraftEditor.Invalidate(new Rectangle(0, covered.Top - line, DraftEditor.Width, covered.Height + 2 * line));
    }

    private void QueueDraftInlineBar()
    {
        if (draftInlinePending || updatingDraftFormat || !IsHandleCreated || IsDisposed ||
            DraftEditor.WritingWheelActive || draftPendingZoom != null) return;
        draftInlinePending = true;
        Post(() =>
        {
            draftInlinePending = false;
            bool hideInline = !DraftEditor.Focused || DraftEditor.WritingWheelActive || draftPendingZoom != null ||
                (Control.MouseButtons & MouseButtons.Left) != 0;
            if (hideInline)
            {
                draftInlineBar.Hide();
                return;
            }
            int start = DraftEditor.SourceSelectionStart;
            int length = DraftEditor.SourceSelectionLength;
            if (length == 0 || start > draft.Text.Length - length || HasComposition || activeDraftTab.Proofread != null ||
                draft.Reviews.Exists(item => item.Start == start && item.RequestedSelectionLength == length &&
                    !item.Stale && (ReviewIsWaiting(item) || !item.PreviewHidden && CanApplyDraftProposal(item))) ||
                !PrepareDraftInlineBar(start, length))
            {
                if (length == 0) draftInlineSelection = default;
                draftInlineBar.Hide();
                return;
            }
            Point first = DraftEditor.GetPositionFromSourceIndex(draftInlineRange.First);
            int viewHeight = DraftEditor.ClientSize.Height;
            if (first.Y < 0 || first.Y >= viewHeight)
            {
                int firstVisible = DraftEditor.GetCharIndexFromPosition(Point.Empty);
                if (firstVisible < start || firstVisible >= start + length)
                {
                    draftInlineBar.Hide();
                    return;
                }
                first = DraftEditor.GetPositionFromSourceIndex(firstVisible);
            }
            Point last = DraftEditor.GetPositionFromSourceIndex(draftInlineRange.Last);

            Rectangle viewport = RectangleToClient(editor.RectangleToScreen(editor.ClientRectangle));
            Size size = draftInlineBar.Size;
            int gap = DraftPopupPixels(7);
            int center = viewport.Left + (last.Y == first.Y ? (first.X + last.X) / 2 : first.X + size.Width / 4);
            int minX = size.Width + gap * 2 <= viewport.Width ? viewport.Left + gap : gap;
            int maxX = Math.Max(minX, Math.Min(viewport.Right, ClientSize.Width) - size.Width - gap);
            int left = Math.Clamp(center - size.Width / 2, minX, maxX);
            int top = viewport.Top + first.Y - size.Height - gap;
            if (top < viewport.Top + gap)
            {
                int lineHeight = (int)Math.Ceiling(editor.Font.GetHeight(DeviceDpi) * DraftEditor.ZoomFactor);
                top = viewport.Top + Math.Max(first.Y, last.Y) + lineHeight + gap;
            }
            top = Math.Clamp(top, viewport.Top, Math.Max(viewport.Top, viewport.Bottom - size.Height - gap));
            draftInlineBar.Location = new Point(left, top);
            if (!draftInlineBar.Visible)
            {
                draftInlineBar.Show();
                draftInlineBar.BringToFront();
            }
        });
    }

    private void ShowDraftParagraphMenu(long id, Point at)
    {
        var paragraph = draft.Paragraphs.Find(item => item.Id == id);
        if (paragraph == null) return;
        draftInlineBar.Hide();
        draftParagraphMenu?.Dispose();
        int Scale(int units) => DraftPopupPixels(units);
        var popup = new ToolStripDropDown
        {
            BackColor = DraftPopupPaper, Padding = new Padding(Scale(1)), ShowItemToolTips = false,
            Renderer = new DraftPopupRenderer(this), AccessibleName = "段落菜单"
        };
        draftParagraphMenu = popup;
        var card = new Panel { BackColor = DraftPopupPaper, Font = Font, Size = new Size(Scale(292), Scale(281)), Margin = Padding.Empty };
        var host = new ToolStripControlHost(card) { AutoSize = false, Size = card.Size, Margin = Padding.Empty, Padding = Padding.Empty };
        popup.Items.Add(host);
        StyleDraftDropDown(popup);
        popup.Closed += (_, _) => { if (ContainsFocus) DraftEditor.Focus(); };

        string currentMarker = DraftParagraphStyle(paragraph);
        var title = new Label { Text = "段落样式", ForeColor = TrialDocumentEditor.SecondaryInk, TextAlign = ContentAlignment.MiddleLeft };
        Put(title, 14, 10, 266, 22);
        for (int i = 1; i <= 6; i++) AddStyle($"H{i}", $"标题 {i}", new string('#', i) + " ", 12 + (i - 1) * 45, 36, 40);
        AddStyle("正文", "正文", "", 12, 77, 40);
        AddStyle("引用", "引用", "> ", 54, 77, 40);
        AddStyle("项目", "项目列表", "- ", 96, 77, 40);
        AddStyle("列表", "有序列表", "1. ", 138, 77, 40);
        AddStyle("待办", "待办列表", "- [ ] ", 180, 77, 40);
        AddStyle("代码块", "代码块", DraftCodeMarker, 222, 77, 58);
        Put(new Panel { BackColor = TrialDocumentEditor.Rule }, 12, 124, 268, 1);
        AddCommand(DraftIcon.Copy, "复制段落", "Ctrl+Shift+C", 133, () => CopyDraftParagraph(id));
        AddCommand(DraftIcon.Add, "在下方新建段落", null, 168, () =>
        {
            if (draft.Paragraphs.Find(item => item.Id == id) is { } span)
                InsertDraftParagraph(span.Start, before: false);
        });
        AddCommand(DraftIcon.Table, "插入表格", null, 203, () =>
        {
            if (draft.Paragraphs.Find(item => item.Id == id) is { } span)
                QueueDraftTablePicker(span.Start, popup.Location);
        });
        AddCommand(DraftIcon.Delete, "删除段落", null, 238, () => DeleteDraftParagraph(id), destructive: true);

        Rectangle work = Screen.FromPoint(at).WorkingArea;
        int gap = Scale(6);
        int menuHeight = card.Height + Scale(2);
        int top = at.Y + gap;
        if (top + menuHeight > work.Bottom) top = at.Y - menuHeight - gap;
        Point position = new Point(Math.Clamp(at.X, work.Left, Math.Max(work.Left, work.Right - card.Width - Scale(2))),
            Math.Clamp(top, work.Top, Math.Max(work.Top, work.Bottom - menuHeight)));
        popup.Show(position);

        void Put(Control control, int x, int y, int width, int height)
        {
            control.SetBounds(Scale(x), Scale(y), Scale(width), Scale(height));
            card.Controls.Add(control);
        }

        void AddStyle(string text, string name, string marker, int x, int y, int width)
        {
            var item = new DraftCardButton(text, highlighted: currentMarker == marker) { UiScale = DraftUiScale };
            item.AccessibleName = name;
            Connect(item, () => ApplyDraftBlock(id, marker));
            Put(item, x, y, width, 34);
        }

        void AddCommand(DraftIcon icon, string text, string shortcut, int y, Action action, bool destructive = false)
        {
            var item = new DraftCardButton(text, icon, shortcut) { UiScale = DraftUiScale };
            if (destructive) item.ForeColor = DraftPalette.Current.DestructiveInk;
            Connect(item, action);
            Put(item, 8, y, 276, 34);
        }

        void Connect(Button item, Action action) =>
            item.Click += (_, _) => { popup.Close(ToolStripDropDownCloseReason.ItemClicked); action(); };
    }

    private void DeleteDraftParagraph(long id)
    {
        int index = draft.Paragraphs.FindIndex(item => item.Id == id);
        if (index < 0) return;
        var span = draft.Paragraphs[index];
        int start = span.Start;
        int end = span.End;
        if (index + 1 < draft.Paragraphs.Count) end = draft.Paragraphs[index + 1].Start;
        else if (index > 0) start = draft.Paragraphs[index - 1].End;
        ReplaceDraftFormatting(start, end - start, "", start, 0);
    }

    private string DraftParagraphStyle(TrialDraftSession.Paragraph span)
    {
        if (DraftCodeBlock.Find(draft.CodeBlocks, span.Start) >= 0) return DraftCodeMarker;
        int end = draft.Text.IndexOf('\n', span.Start, span.Length);
        if (DraftEditor.IsLiteralPosition(span.Start)) return "";
        return DraftLineStyle(draft.Text[span.Start..(end < 0 ? span.End : end)],
            TrialDocumentEditor.QuotePrefixAt(draft.Text, span.Start)).Marker;
    }

    // Menu highlighting and the second click must agree even when the file
    // uses another bullet, a checked task or a non-default list number.
    private static (string Marker, int Length) DraftLineStyle(string line, int quote)
    {
        if (quote > 0) return ("> ", quote);
        int task = TrialDocumentEditor.TaskPrefixLength(line);
        if (task > 0) return ("- [ ] ", task);
        var ordered = TrialDocumentEditor.GetOrderedPrefix(line);
        if (ordered.Success) return ("1. ", ordered.Length);
        var heading = TrialDocumentEditor.GetHeadingPrefix(line);
        if (heading.Success) return (heading.Groups["level"].Value + " ", heading.Length);
        var prefix = DraftBlockPrefix.Match(line);
        return prefix.Success && prefix.Value.TrimStart()[0] is '-' or '+' or '*'
            ? ("- ", prefix.Length) : ("", 0);
    }

    private (StringBuilder Text, List<(int Start, int End, int Destination)> Copied, int BodyEnd, bool PrefixOnly)
        BuildDraftBlock(TrialDraftSession.Paragraph span, string current, string marker, bool singleTask)
    {
        singleTask = singleTask && !HasFollowingListItem(span);
        int first = span.Start, last = span.End;
        if (current == DraftCodeMarker)
        {
            var block = draft.CodeBlocks[DraftCodeBlock.Find(draft.CodeBlocks, first)];
            first = block.BodyStart;
            last = block.BodyEnd;
            if (block.IsClosed && last > first && draft.Text[last - 1] == '\n') last--;
        }

        var changed = new StringBuilder(span.Length);
        var copied = new List<(int Start, int End, int Destination)>();
        string fence = null;
        if (marker == DraftCodeMarker)
        {
            int width = DraftCodeMarker.Length;
            int run = 0;
            foreach (char character in draft.Text.AsSpan(first, last - first))
            {
                run = character == '`' ? run + 1 : 0;
                width = Math.Max(width, run + 1);
            }
            fence = new string('`', width);
            changed.Append(fence).Append('\n');
        }

        bool prefixOnly = current != DraftCodeMarker && fence == null;
        int number = 0;
        for (int source = first; source <= last;)
        {
            int end = draft.Text.IndexOf('\n', source, last - source);
            if (end < 0) end = last;
            string line = draft.Text[source..end];
            if (source > first) changed.Append('\n');
            if (singleTask && source > first)
            {
                copied.Add((source, end, changed.Length));
                changed.Append(line);
                source = end + 1;
                continue;
            }
            int markerStart = changed.Length;
            // Fenced text is literal. Removing a style or wrapping prose in
            // a fence must not strip other styles from a mixed paragraph.
            bool literal = DraftEditor.InTable(source) || DraftEditor.InMath(source);
            var (oldMarker, prefix) = current == DraftCodeMarker || literal ? ("", 0) :
                DraftLineStyle(line, TrialDocumentEditor.QuotePrefixAt(draft.Text, source));
            if ((marker.Length == 0 || fence != null) && current != oldMarker) prefix = 0;
            if (marker == "- [ ] " && oldMarker == marker) prefix = 0;
            else if (!literal && fence == null && line.Length > prefix && (!marker.StartsWith('#') || source == first))
                changed.Append(marker == "1. " ? $"{++number}. " : marker);
            if (source > first && (prefix != 0 || changed.Length != markerStart)) prefixOnly = false;
            copied.Add((source + prefix, end, changed.Length));
            changed.Append(line.AsSpan(prefix));
            source = end + 1;
        }
        int bodyEnd = changed.Length;
        if (fence != null) changed.Append('\n').Append(fence);
        return (changed, copied, bodyEnd, prefixOnly);
    }

    private void PlanDraftBlock(TrialDraftSession.Paragraph span, string current, string marker, bool singleTask,
        List<TrialDraftSession.StyleEdit> edits)
    {
        var (changed, copied, _, _) = BuildDraftBlock(span, current, marker, singleTask);
        int source = span.Start, destination = 0;
        foreach (var part in copied)
        {
            AddMarker(part.Start, part.Destination);
            source = part.End;
            destination = part.Destination + part.End - part.Start;
        }
        AddMarker(span.End, changed.Length);

        void AddMarker(int stop, int target)
        {
            // Only the delimiters between the original body ranges can differ.
            // Leave the native line breaks and the rich text itself in place.
            if (source < stop && destination < target && draft.Text[source] == '\n' && changed[destination] == '\n')
            {
                source++;
                destination++;
            }
            if (source == stop && destination == target) return;
            string before = draft.Text[source..stop], after = changed.ToString(destination, target - destination);
            if (before != after) edits.Add(new(source, before, after));
        }
    }

    private void ApplyDraftBlock(long id, string marker, bool singleTask = false, bool keepViewport = false)
    {
        if (draft.Paragraphs.Find(item => item.Id == id) is not { } span) return;
        string current = DraftParagraphStyle(span);
        if (current == marker) marker = "";
        var (changed, copied, bodyEnd, prefixOnly) = BuildDraftBlock(span, current, marker, singleTask);

        int start = DraftEditor.SourceSelectionStart;
        int finish = start + DraftEditor.SourceSelectionLength;
        if (keepViewport) DraftEditor.EditKeepingViewport(Apply, Move);
        else Apply();

        void Apply()
        {
            int selection = Move(start), end = Move(finish);
            // Replacing an unchanged body can copy the first hidden delimiter's
            // formatting onto the entire range. Preserve its codes and reviews too.
            if (prefixOnly && DraftEditor.IsRendered)
            {
                var part = copied[0];
                ReplaceDraftFormatting(span.Start, part.Start - span.Start, changed.ToString(0, part.Destination),
                    selection, end - selection, paragraphPositions: new Dictionary<long, int> { [id] = span.Start });
                return;
            }
            FinishDraftSourceEdit(span.Start, span.End, changed, copied, selection, end);
        }

        int Move(int position)
        {
            if (position < span.Start) return position;
            if (position > span.End) return position + changed.Length - span.Length;
            foreach (var part in copied)
                if (position <= part.End)
                    return span.Start + part.Destination + Math.Max(0, position - part.Start);
            return span.Start + bodyEnd;
        }
    }

    private bool GetInlineSelection(out int start, out string text)
    {
        (start, text) = draftInlineSelection;
        return !string.IsNullOrEmpty(text) && start >= 0 && start <= draft.Text.Length - text.Length &&
            draft.Text.AsSpan(start, text.Length).SequenceEqual(text);
    }

    private List<(int Start, int End)> DraftInlineBodies(int start, int length)
    {
        var bodies = new List<(int, int)>();
        int end = start + length;
        for (int lineStart = DraftInlineLineStart(start); lineStart < end;)
        {
            int block = DraftCodeBlock.Find(draft.CodeBlocks, lineStart);
            if (block >= 0)
            {
                lineStart = draft.CodeBlocks[block].End + 1;
                continue;
            }
            int lineEnd = DraftInlineLineEnd(lineStart);
            if (DraftEditor.InTable(lineStart))
            {
                lineStart = lineEnd + 1;
                continue;
            }
            var (bodyStart, bodyEnd) = DraftInlineBody(draft.Text[lineStart..lineEnd]);
            int left = Math.Max(start, lineStart + bodyStart);
            int right = Math.Min(end, lineStart + bodyEnd);
            if (left < right && !(DraftEditor.InMath(left) && DraftEditor.InMath(right - 1)) &&
                !draft.Text.AsSpan(left, right - left).IsWhiteSpace()) bodies.Add((left, right));
            lineStart = lineEnd + 1;
        }
        return bodies;
    }

    private int DraftInlineLineStart(int position) => position == 0 ? 0 : draft.Text.LastIndexOf('\n', position - 1) + 1;

    private int DraftInlineLineEnd(int position)
    {
        int end = draft.Text.IndexOf('\n', position);
        return end < 0 ? draft.Text.Length : end;
    }

    private static (int Start, int End) DraftInlineBody(string line)
    {
        int start = TrialDocumentEditor.QuotePrefixLength(line);
        if (start == 0) start = Math.Max(TrialDocumentEditor.GetOrderedPrefix(line).Length,
            Math.Max(TrialDocumentEditor.TaskPrefixLength(line), DraftBlockPrefix.Match(line).Length));
        ReadOnlySpan<char> prefix = line.AsSpan(0, start).Trim();
        // Keep an incomplete task marker at the start of a list item editable as a block prefix.
        if (prefix.Length == 1 && prefix[0] is '-' or '+' or '*' && start + 2 < line.Length &&
            line.AsSpan(start, 2).SequenceEqual("[]") && line[start + 2] is ' ' or '\t') start += 2;
        while (start < line.Length && line[start] is ' ' or '\t') start++;
        int end = line.Length;
        while (end > start && line[end - 1] is ' ' or '\t') end--;
        int suffix = end;
        while (suffix > start && line[suffix - 1] == '\\') suffix--;
        if (((end - suffix) & 1) != 0) end--;
        return (start, end);
    }

    private void VerifyDraftInlineTransforms(Action<bool, string> require)
    {
        DraftEditor.DocumentText = "前**重点**后";
        var bold = draftInlineBar.Items.OfType<DraftInlineButton>().First();
        require(PrepareDraftInlineBar(3, 2) && bold.Checked, "选区未识别两侧的加粗标记");
        string cached = draftInlineSelection.Text;
        require(PrepareDraftInlineBar(3, 2) && ReferenceEquals(cached, draftInlineSelection.Text),
            "相同选区刷新时重复复制了正文");
        DraftEditor.DocumentText = "前  重点  后";
        require(PrepareDraftInlineBar(3, 2) && !bold.Checked, "同位置文字格式改变后仍复用了旧选区");
        DraftEditor.SetSourceSelection(0, DraftEditor.TextLength);
        UpdateDraftCharacterCount();
        require(draftCharacterCount.Text == "选中 4 / 4 字符" && CountDraftCharacters("a\u0301 \t👩‍💻") == 2,
            "全选或组合字符的非空白计数有误");

        DraftEditor.DocumentText = "*一*二*三*";
        draft.RecordCommit(1, "一", "yi", TrialDraftSession.Selection.None, "yi");
        draft.RecordCommit(3, "二", "er", TrialDraftSession.Selection.None, "er");
        draft.RecordCommit(5, "三", "sj", TrialDraftSession.Selection.None, "san");
        DraftEditor.SetSourceSelection(1, 5);
        draftInlineSelection = (DraftEditor.SourceSelectionStart,
            draft.Text.Substring(DraftEditor.SourceSelectionStart, DraftEditor.SourceSelectionLength));
        ClearDraftInline();
        require(draft.Text == "一二三", $"跨格式清除遗留标记 · {draft.Text}");
        require(draft.CodesFor(0, 3).Select(code => (code.Start, code.Keys)).SequenceEqual(new[] { (0, "yi"), (1, "er"), (2, "sj") }),
            "清除格式丢失了原输入键序");

        DraftEditor.DocumentText = "**甲乙丙**";
        draftInlineSelection = (3, "乙");
        ClearDraftInline();
        require(draft.Text == "**甲**乙**丙**", $"清除选区时改变了相邻文字的格式 · {draft.Text}");

        foreach (string prefix in new[] { "- [ ] ", "- [] ", "9. ", "## ", "- " })
        {
            const string lead = "首段\n\n";
            DraftEditor.DocumentText = lead + prefix + "加倾斜";
            draftInlineSelection = (lead.Length, prefix + "加倾斜");
            ToggleDraftInline("*", "*");
            require(draft.Text == lead + prefix + "*加倾斜*", $"格式命令改变了段落标识 · {draft.Text}");
        }

        const string notes = "- [ ] *甲*\\\n  **乙**\n\n字面上的 \\*";
        DraftEditor.DocumentText = notes;
        draftInlineSelection = (0, notes);
        ClearDraftInline();
        require(draft.Text == "- [ ] 甲\\\n  乙\n\n字面上的 \\*", "跨行清除改变了换行、列表语义或转义字符");

        const string wrapped = "首甲乙\\\n  丙丁尾";
        DraftEditor.DocumentText = wrapped;
        draft.RecordCommit(wrapped.IndexOf('甲'), "甲", "jx", TrialDraftSession.Selection.None, "jia");
        draft.RecordCommit(wrapped.IndexOf('丙'), "丙", "bk", TrialDraftSession.Selection.None, "bing");
        SelectBodies();
        require(DraftInlineBodies(draftInlineSelection.Start, draftInlineSelection.Text.Length).Count == 2,
            "同段跨行选区未进入浮动工具栏");
        ToggleDraftInline("**", "**");
        require(draft.Text == "首**甲乙**\\\n  **丙丁**尾", $"跨行格式改变了换行或相邻正文 · {draft.Text}");
        require(draft.CodesFor(0, draft.Text.Length).Select(code => (code.Start, code.Keys)).SequenceEqual(new[]
        {
            (draft.Text.IndexOf('甲'), "jx"), (draft.Text.IndexOf('丙'), "bk")
        }), "跨行格式丢失了原输入键序");
        draftInlineSelection = (DraftEditor.SourceSelectionStart,
            draft.Text.Substring(DraftEditor.SourceSelectionStart, DraftEditor.SourceSelectionLength));
        ToggleDraftInline("**", "**");
        require(draft.Text == wrapped, $"再次点击未取消全部选中行的加粗 · {draft.Text}");

        DraftEditor.DocumentText = "首**甲乙**\n  丙丁尾";
        SelectBodies();
        ToggleDraftInline("**", "**");
        require(draft.Text == "首**甲乙**\n  **丙丁**尾", "给混合选区加粗时改掉了已有格式");
        SelectBodies();
        ClearDraftInline();
        require(draft.Text == "首甲乙\n  丙丁尾", "跨行清除改变了换行或遗漏格式");

        const string surrounded = "第一段\n \n## 中间段\\\n  段内下一行\n\n第三段";
        DraftEditor.DocumentText = surrounded;
        int from = surrounded.IndexOf('\n');
        int to = surrounded.IndexOf("第三段", StringComparison.Ordinal);
        draftInlineSelection = (from, surrounded[from..to]);
        require(DraftInlineBodies(from, to - from).Count == 2 && DraftInlineBodies(from, 3).Count == 0,
            "扩到分隔空行的选区未识别两行正文，或纯分隔行可格式化");
        ToggleDraftInline("**", "**");
        require(draft.Text == "第一段\n \n## **中间段**\\\n  **段内下一行**\n\n第三段",
            "分隔空行进入选区时改坏了段落结构");

        const string multiParagraph = "## 标题\n\n- [ ] 待办\n\n9. 编号";
        DraftEditor.DocumentText = multiParagraph;
        DraftEditor.ClearUndo();
        long[] paragraphIds = draft.Paragraphs.Select(paragraph => paragraph.Id).ToArray();
        draft.SelectParagraphs(paragraphIds[1], extend: false, activeId: null);
        draft.RecordCommit(multiParagraph.IndexOf('待'), "待", "dd", TrialDraftSession.Selection.None, "dai");
        draftInlineSelection = (0, multiParagraph);
        ToggleDraftInline("**", "**");
        require(draft.Text == "## **标题**\n\n- [ ] **待办**\n\n9. **编号**" &&
            draft.Paragraphs.Select(paragraph => paragraph.Id).SequenceEqual(paragraphIds) && draft.Selected.Contains(paragraphIds[1]) &&
            draft.CodesFor(0, draft.Text.Length).Single().Start == draft.Text.IndexOf('待'),
            "跨段加粗改变了段落结构、选择状态或输入键序");
        DraftEditor.Undo();
        require(draft.Text == multiParagraph, "跨段格式不能一次撤销");
        draftInlineSelection = (0, draft.Text);
        ToggleDraftInline("**", "**");
        draftInlineSelection = (0, draft.Text);
        ClearDraftInline();
        require(draft.Text == multiParagraph, "跨段清除格式改变了段落结构");

        const string literal = "甲 = ``` ;\n# **乙**";
        DraftEditor.DocumentText = literal;
        draft.RecordCommit(0, "甲", "jx", TrialDraftSession.Selection.None, "jia");
        long codeParagraph = draft.Paragraphs.Single().Id;
        ApplyDraftBlock(codeParagraph, DraftCodeMarker);
        require(draft.Text == "````\n" + literal + "\n````" && draft.Paragraphs.Single().Id == codeParagraph &&
            draft.CodesFor(0, draft.Text.Length).Single().Start == 5, "代码块未避开内容里的反引号或丢失了输入键序");
        draftInlineSelection = (0, draft.Text);
        ClearDraftInline();
        require(draft.Text == "````\n" + literal + "\n````", "清除行内格式改写了代码字面内容");
        ApplyDraftBlock(codeParagraph, "");
        require(draft.Text == literal && draft.CodesFor(0, draft.Text.Length).Single().Start == 0,
            "代码块转回正文时丢失了字面内容或输入键序");

        const string fenced = "```\n**字面**\n\n# 代码注释\n```";
        DraftEditor.DocumentText = "**开头**\n" + fenced + "\n**末尾**";
        require(draft.Paragraphs.Count == 3 && draft.Paragraphs[1].Length == fenced.Length,
            "代码块内空行被分成段落，或围栏和相邻正文合并");
        draftInlineSelection = (0, draft.Text);
        ClearDraftInline();
        require(draft.Text == "开头\n" + fenced + "\n末尾", "跨代码块清除行内格式改写了代码字面内容");

        const string table = "| 甲 | 乙 |\n| --- | --- |\n| **甲** | $a*b*c$ |";
        DraftEditor.DocumentText = "**前** $a*b*c$\n\n" + table + "\n\n**后**";
        require(DraftInlineBodies(draft.Text.IndexOf('甲'), 1).Count == 0 &&
            DraftInlineBodies(draft.Text.IndexOf('$'), 7).Count == 0, "表格或公式选区不应显示格式栏");
        draftInlineSelection = (0, draft.Text);
        ClearDraftInline();
        require(draft.Text == "前 $a*b*c$\n\n" + table + "\n\n后", "清除格式改写了表格或公式");

        void SelectBodies()
        {
            int start = draft.Text.IndexOf('甲');
            int end = draft.Text.IndexOf('尾');
            DraftEditor.SetSourceSelection(start, end - start);
            draftInlineSelection = (start, draft.Text[start..end]);
        }
    }

    private void ToggleDraftInline(string open, string close)
    {
        if (!GetInlineSelection(out int start, out string text)) return;
        ApplyDraftInlineMark(DraftInlineBodies(start, text.Length), open, close, toggle: true);
    }

    private (int Start, int End, int BodyStart, int BodyEnd)? FindDraftInlineMark(int start, int end, string open, string close)
    {
        bool opensBefore = start >= open.Length && draft.Text.AsSpan(start - open.Length, open.Length).SequenceEqual(open);
        bool closesAfter = end <= draft.Text.Length - close.Length && draft.Text.AsSpan(end, close.Length).SequenceEqual(close);
        if (opensBefore && closesAfter && HasMatchingStars(start, end, open))
            return (start - open.Length, end + close.Length, start, end);
        if (InlineContainsMark(draft.Text.AsSpan(start, end - start), open, close))
            return (start, end, start + open.Length, end - close.Length);
        // A rendered multi-line selection can include one hidden delimiter on its first or final line.
        if (opensBefore && end - start > close.Length && draft.Text.AsSpan(end - close.Length, close.Length).SequenceEqual(close) &&
            HasMatchingStars(start, end - close.Length, open))
            return (start - open.Length, end, start, end - close.Length);
        if (closesAfter && end - start > open.Length && draft.Text.AsSpan(start, open.Length).SequenceEqual(open) &&
            HasMatchingStars(start + open.Length, end, open))
            return (start, end + close.Length, start + open.Length, end);
        return null;
    }

    private static bool InlineContainsMark(ReadOnlySpan<char> text, string open, string close)
    {
        if (text.Length <= open.Length + close.Length || !text.StartsWith(open, StringComparison.Ordinal) ||
            !text.EndsWith(close, StringComparison.Ordinal)) return false;
        if (open != "*" && open != "**") return true;
        int leading = 0, tail = text.Length;
        while (leading < tail && text[leading] == '*') leading++;
        while (tail > leading && text[tail - 1] == '*') tail--;
        return MatchedStarCount(leading, text.Length - tail, open);
    }

    private bool HasMatchingStars(int start, int end, string marker)
    {
        if (marker != "*" && marker != "**") return true;
        int left = start, right = end;
        while (left > 0 && draft.Text[left - 1] == '*') left--;
        while (right < draft.Text.Length && draft.Text[right] == '*') right++;
        return MatchedStarCount(start - left, right - end, marker);
    }

    private static bool MatchedStarCount(int left, int right, string marker) =>
        left == right && (left == marker.Length || left == 3);

    private void ClearDraftInline()
    {
        if (!GetInlineSelection(out int start, out string text)) return;
        var bodies = DraftInlineBodies(start, text.Length);
        if (bodies.Count == 0) return;
        string source = draft.Text;
        start = bodies[0].Start;
        int end = bodies[^1].End;
        int firstLine = DraftInlineLineStart(start), afterLastLine = DraftInlineLineEnd(end - 1);
        var replacement = new StringBuilder(afterLastLine - firstLine);
        var copied = new List<(int Start, int End, int Destination)>();
        int firstSelected = -1, lastSelected = -1;
        for (int lineStart = firstLine; lineStart <= afterLastLine;)
        {
            int afterLine = DraftInlineLineEnd(lineStart);
            string line = source[lineStart..afterLine];
            var (bodyStart, bodyEnd) = DraftInlineBody(line);
            int left = Math.Max(bodyStart, start - lineStart);
            int right = Math.Min(bodyEnd, end - lineStart);
            if (left >= right || DraftEditor.InTable(lineStart) ||
                DraftCodeBlock.Find(draft.CodeBlocks, lineStart) >= 0) AppendOriginal(lineStart, afterLine);
            else
            {
                AppendOriginal(lineStart, lineStart + bodyStart);
                AppendSlice(line, lineStart, bodyStart, bodyEnd, bodyStart, left, keepFormatting: true);
                int selectedStart = replacement.Length;
                AppendSlice(line, lineStart, bodyStart, bodyEnd, left, right, keepFormatting: false);
                if (replacement.Length > selectedStart)
                {
                    if (firstSelected < 0) firstSelected = selectedStart;
                    lastSelected = replacement.Length;
                }
                AppendSlice(line, lineStart, bodyStart, bodyEnd, right, bodyEnd, keepFormatting: true);
                AppendOriginal(lineStart + bodyEnd, afterLine);
            }
            if (afterLine >= afterLastLine) break;
            AppendOriginal(afterLine, afterLine + 1);
            lineStart = afterLine + 1;
        }

        FinishDraftInlineEdit(firstLine, afterLastLine, replacement, copied, firstSelected, lastSelected);

        void AppendOriginal(int first, int after) => AppendDraftInlineSource(replacement, copied, first, after);

        void AppendSlice(string line, int lineStart, int contentStart, int contentEnd, int left, int right, bool keepFormatting)
        {
            if (left >= right) return;
            int position = contentStart;
            foreach (var run in TrialDocumentEditor.InlineRuns(DraftEditor.MaskMath(line, lineStart), contentStart, contentEnd - contentStart))
            {
                AppendOriginal(lineStart + Math.Max(position, left), lineStart + Math.Min(run.Start, right));
                int bodyStart = Math.Max(run.BodyStart, left), bodyEnd = Math.Min(run.BodyEnd, right);
                if (bodyStart < bodyEnd)
                {
                    if (keepFormatting && left <= run.Start && right >= run.End)
                        AppendOriginal(lineStart + run.Start, lineStart + run.End);
                    else
                    {
                        int beforeOpen = replacement.Length;
                        int copiedBeforeOpen = copied.Count;
                        var previousPart = copiedBeforeOpen == 0 ? default : copied[^1];
                        if (keepFormatting) AppendOriginal(lineStart + run.Start, lineStart + run.BodyStart);
                        int afterOpen = replacement.Length;
                        if (run.Kind == "code") AppendOriginal(lineStart + bodyStart, lineStart + bodyEnd);
                        else AppendSlice(line, lineStart, run.BodyStart, run.BodyEnd, bodyStart, bodyEnd, keepFormatting);
                        if (keepFormatting)
                        {
                            if (replacement.Length > afterOpen) AppendOriginal(lineStart + run.BodyEnd, lineStart + run.End);
                            else
                            {
                                replacement.Length = beforeOpen;
                                copied.RemoveRange(copiedBeforeOpen, copied.Count - copiedBeforeOpen);
                                if (copiedBeforeOpen > 0) copied[^1] = previousPart;
                            }
                        }
                    }
                }
                position = run.End;
            }
            AppendOriginal(lineStart + Math.Max(position, left), lineStart + right);
        }
    }

    private Form CreateDraftLinkDialog(out TextBox field)
    {
        int Px(int units) => DraftPopupPixels(units);
        var dialog = CreateDraftToolDialog("插入链接", new Size(Px(385), Px(112)),
            TrialDocumentEditor.Ink, TrialDocumentEditor.Paper);
        int top = dialog.Padding.Top;
        field = new TextBox { PlaceholderText = "https://", AccessibleName = "链接地址" };
        var surface = DraftFieldSurface(field);
        surface.Dock = DockStyle.None;
        surface.SetBounds(Px(16), top + Px(14), Px(353), Px(36));
        var ok = new DraftSettingsButton
        {
            Text = "插入", VisualStyle = DraftSettingsButtonStyle.Primary,
            Left = Px(293), Top = top + Px(64), Size = new Size(Px(76), Px(34)), DialogResult = DialogResult.OK
        };
        var cancel = new DraftSettingsButton
        {
            Text = "取消", Left = Px(209), Top = top + Px(64), Size = new Size(Px(76), Px(34)), DialogResult = DialogResult.Cancel
        };
        dialog.Controls.AddRange(new Control[] { surface, cancel, ok });
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        dialog.ActiveControl = field;
        return dialog;
    }

    private void InsertDraftLink()
    {
        if (!GetInlineSelection(out int start, out string text)) return;
        var bodies = DraftInlineBodies(start, text.Length);
        if (bodies.Count == 0) return;
        using var dialog = CreateDraftLinkDialog(out var field);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (!TryExternalDraftLink(field.Text.Trim(), out var target))
        {
            SetDraftStatus("请输入有效的网址或邮箱链接");
            return;
        }
        string url = target.AbsoluteUri.Replace("(", "%28").Replace(")", "%29");
        if (GetInlineSelection(out int confirmedStart, out string confirmedText) && confirmedStart == start && confirmedText == text)
            ApplyDraftInlineMark(bodies, "[", "](" + url + ")", toggle: false);
    }

    private void ApplyDraftInlineMark(List<(int Start, int End)> bodies, string open, string close, bool toggle)
    {
        if (bodies.Count == 0) return;
        var marks = bodies.Select(body => toggle ? FindDraftInlineMark(body.Start, body.End, open, close) : null).ToArray();
        bool remove = toggle && marks.All(mark => mark.HasValue);
        int firstLine = DraftInlineLineStart(bodies[0].Start);
        int lastLine = DraftInlineLineEnd(bodies[^1].End);
        var replacement = new StringBuilder(lastLine - firstLine);
        var copied = new List<(int Start, int End, int Destination)>();
        int cursor = firstLine, firstSelected = -1, lastSelected = -1;
        for (int i = 0; i < bodies.Count; i++)
        {
            var (left, right) = bodies[i];
            var mark = marks[i];
            // Rendering parses one source line at a time. Keep newlines and block prefixes outside each inline mark.
            AppendDraftInlineSource(replacement, copied, cursor, remove ? mark.Value.Start : left);
            if (!mark.HasValue) replacement.Append(open);
            if (firstSelected < 0) firstSelected = replacement.Length;
            AppendDraftInlineSource(replacement, copied, remove ? mark.Value.BodyStart : left, remove ? mark.Value.BodyEnd : right);
            lastSelected = replacement.Length;
            if (!mark.HasValue) replacement.Append(close);
            cursor = remove ? mark.Value.End : right;
        }
        AppendDraftInlineSource(replacement, copied, cursor, lastLine);
        FinishDraftInlineEdit(firstLine, lastLine, replacement, copied, firstSelected, lastSelected);
    }

    private void AppendDraftInlineSource(StringBuilder replacement, List<(int Start, int End, int Destination)> copied,
        int first, int after)
    {
        if (first >= after) return;
        if (copied.Count > 0 && copied[^1].End == first &&
            copied[^1].Destination + first - copied[^1].Start == replacement.Length)
            copied[^1] = (copied[^1].Start, after, copied[^1].Destination);
        else copied.Add((first, after, replacement.Length));
        replacement.Append(draft.Text.AsSpan(first, after - first));
    }

    private void FinishDraftInlineEdit(int firstLine, int lastLine, StringBuilder replacement,
        List<(int Start, int End, int Destination)> copied, int firstSelected, int lastSelected)
    {
        if (firstSelected < 0) return;
        FinishDraftSourceEdit(firstLine, lastLine, replacement, copied, firstLine + firstSelected, firstLine + lastSelected);
    }

    private void FinishDraftSourceEdit(int firstLine, int lastLine, StringBuilder replacement,
        List<(int Start, int End, int Destination)> copied, int firstSelected, int lastSelected)
    {
        var codes = new List<TrialDraftSession.Code>();
        int partIndex = 0;
        foreach (var code in draft.CodesFor(firstLine, lastLine - firstLine))
        {
            while (partIndex < copied.Count && copied[partIndex].End <= code.Start) partIndex++;
            if (partIndex == copied.Count) break;
            var part = copied[partIndex];
            if (part.Start <= code.Start && part.End >= code.End)
                codes.Add(code with { Start = part.Destination + code.Start - part.Start });
        }
        var paragraphPositions = new Dictionary<long, int>();
        partIndex = 0;
        foreach (var paragraph in draft.Paragraphs)
        {
            if (paragraph.Start < firstLine) continue;
            if (paragraph.Start >= lastLine) break;
            while (partIndex < copied.Count && copied[partIndex].End <= paragraph.Start) partIndex++;
            if (partIndex == copied.Count) break;
            var part = copied[partIndex];
            if (part.Start < paragraph.End)
                paragraphPositions[paragraph.Id] = firstLine + part.Destination + Math.Max(paragraph.Start - part.Start, 0);
        }
        // Replace complete lines because RichEdit can widen selections that touch hidden markers.
        ReplaceDraftFormatting(firstLine, lastLine - firstLine, replacement.ToString(), firstSelected,
            lastSelected - firstSelected, codes, paragraphPositions);
    }

    private void ReplaceDraftFormatting(int start, int length, string text, int selection, int selectionLength,
        IEnumerable<TrialDraftSession.Code> preserved = null, IReadOnlyDictionary<long, int> paragraphPositions = null)
    {
        if (draft.Text.AsSpan(start, length).SequenceEqual(text)) return;
        updatingDraftFormat = true;
        writingEditor = true;
        try
        {
            if (paragraphPositions == null || !DraftEditor.TryReplaceRenderedRange(start, length, text))
                DraftEditor.ReplaceSourceRange(start, length, text);
            UpdateDraftDocument(start, length, paragraphPositions);
            if (preserved != null) draft.RestoreCodes(start, preserved);
            DraftEditor.SetSourceSelection(selection, selectionLength);
            DraftEditor.Focus();
        }
        finally
        {
            updatingDraftFormat = false;
            writingEditor = false;
            draftInlineBar.Hide();
        }
        QueueDraftInlineBar();
    }
}
