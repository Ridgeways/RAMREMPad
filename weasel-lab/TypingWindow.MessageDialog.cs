using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private enum DraftMessageKind { Notice, ConfirmOverwrite, SaveChanges, Update, Progress, Proofread }

    private sealed class DraftMessageForm : Form
    {
        private const int SetRedraw = 0x000B;
        private Rectangle bodyClip;
        private Size resizeStart;
        private TableLayoutPanel sizingBody;
        private Bitmap sizingImage;
        private int footerHeight;
        private Timer layoutTimer;
        private bool previewUnavailable;
        internal int ResizeMargin { get; init; }
        internal bool UserResized { get; private set; }
        internal Rectangle Heading { get; set; }
        internal Label Body { get; set; }
        internal int Radius { get; set; }
        internal bool CompactHeading { get; init; }

        internal DraftMessageForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        protected override void OnResizeBegin(EventArgs e)
        {
            resizeStart = Size;
            previewUnavailable = false;
            base.OnResizeBegin(e);
        }

        protected override void OnResizeEnd(EventArgs e)
        {
            if (!resizeStart.IsEmpty && resizeStart != Size) UserResized = true;
            resizeStart = Size.Empty;
            FinishSizing();
            base.OnResizeEnd(e);
        }

        // Keep the native editor controls alive, but avoid laying out dozens of
        // child HWNDs on every WM_SIZE. Render only this dialog's own content.
        private Bitmap CreateSizingImage(TableLayoutPanel body)
        {
            // Windows may deliver the whole change as one step. At that point
            // the old viewport is a poor preview and costs an extra full paint.
            var area = DisplayRectangle;
            if (previewUnavailable || body.Width < 1 || body.Height < 1 ||
                Math.Abs(area.Width - body.Width) > body.Width / 4 ||
                Math.Abs(area.Height - body.Height) > body.Height / 4) return null;
            Bitmap image = null;
            try
            {
                image = new Bitmap(body.Width, body.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                body.DrawToBitmap(image, body.ClientRectangle);
                return image;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
            {
                // Native controls and unusually large surfaces can reject WM_PRINT.
                // Leave the live layout intact for the rest of this resize.
                image?.Dispose();
                previewUnavailable = true;
                return null;
            }
        }

        private void BeginSizing()
        {
            var body = Controls.OfType<TableLayoutPanel>().FirstOrDefault(c => c.Dock == DockStyle.Fill && c.Visible);
            if (body == null || !body.IsHandleCreated) return;
            sizingImage = CreateSizingImage(body);
            sizingBody = body;
            if (sizingImage != null)
            {
                footerHeight = body.GetRowHeights().LastOrDefault() + body.Padding.Bottom;
                layoutTimer = new Timer { Interval = 100 };
                layoutTimer.Tick += (_, _) => FinishSizing();
                body.SuspendLayout();
            }
            SendDraftWindowMessage(body.Handle, SetRedraw, IntPtr.Zero, IntPtr.Zero);
        }

        private void FinishSizing(bool redraw = true)
        {
            if (sizingBody is not { } body) return;
            sizingBody = null;
            layoutTimer?.Dispose();
            layoutTimer = null;
            bool preview = sizingImage != null;
            try { if (preview && !body.IsDisposed) body.ResumeLayout(redraw); }
            finally
            {
                sizingImage?.Dispose();
                sizingImage = null;
                if (body.IsHandleCreated)
                {
                    SendDraftWindowMessage(body.Handle, SetRedraw, (IntPtr)1, IntPtr.Zero);
                    if (redraw)
                    {
                        if (preview) body.Refresh();
                        else Refresh();
                    }
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) FinishSizing(redraw: false);
            base.Dispose(disposing);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            if (ResizeMargin > 0 && !resizeStart.IsEmpty && Visible && sizingBody == null)
                BeginSizing();
            try
            {
                base.OnSizeChanged(e);
                if (Radius > 0) ShapeDraftPopup(this, Radius);
            }
            finally
            {
                if (sizingBody != null && sizingImage == null) FinishSizing();
            }
            if (layoutTimer == null) return;
            layoutTimer.Stop();
            layoutTimer.Start();
            Update();
        }

        private void PaintSizingContent(Graphics graphics, Bitmap image)
        {
            var area = DisplayRectangle;
            int footer = Math.Min(footerHeight, Math.Min(area.Height, image.Height));
            int width = Math.Min(area.Width, image.Width);
            if (width < 3 || area.Height <= 0) return;
            // Keep the content at its normal scale when there is room, and
            // preserve its aspect ratio if the user narrows the window.
            int height = Math.Min(image.Height - footer, (int)((long)(area.Height - footer) * image.Width / width));
            if (height > 0)
            {
                var target = new Rectangle(area.Left + (area.Width - width) / 2, area.Top,
                    width, Math.Max(1, (int)((long)height * width / image.Width)));
                graphics.DrawImage(image, target, new Rectangle(0, 0, image.Width, height), GraphicsUnit.Pixel);
            }
            // The last row contains the action buttons, aligned to the edges.
            if (footer <= 0) return;
            int left = width / 3, right = width - left;
            int from = image.Height - footer, to = area.Bottom - footer;
            graphics.DrawImage(image, new Rectangle(area.Left, to, left, footer),
                new Rectangle(0, from, left, footer), GraphicsUnit.Pixel);
            // Extend the gap between button groups, including any separator.
            if (width < area.Width)
                graphics.DrawImage(image, new Rectangle(area.Left + left, to, area.Width - width, footer),
                    new Rectangle(left, from, 1, footer), GraphicsUnit.Pixel);
            graphics.DrawImage(image, new Rectangle(area.Right - right, to, right, footer),
                new Rectangle(image.Width - right, from, right, footer), GraphicsUnit.Pixel);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            const int inset = 2; // Outline plus its antialiased inner edge.
            if (!CompactHeading || Radius <= inset || ClientSize.Width <= 2 * inset || ClientSize.Height <= 2 * inset) return;
            if (bodyClip.IsEmpty && ResizeMargin > 0 && Padding.Left >= ResizeMargin &&
                Padding.Right >= ResizeMargin && Padding.Bottom >= ResizeMargin) return;

            // A docked panel paints in its own window, after the form's outline.
            // Clip it to the inner curve without changing the layout of its controls.
            foreach (Control body in Controls)
            {
                if (body.Dock != DockStyle.Fill) continue;
                var inner = Rectangle.Inflate(ClientRectangle, -inset, -inset);
                inner.Offset(-body.Left, -body.Top);
                if (inner == bodyClip && body.Region != null) return;
                bodyClip = inner;
                using var shape = DraftPopupFrame(inner, Radius - inset);
                body.Region = new Region(shape);
                return;
            }
        }

        internal void AddCloseButton(int side, DialogResult result)
        {
            Controls.Add(new DraftMessageClose
            {
                AccessibleName = "关闭", TabStop = false, DialogResult = result,
                Bounds = new Rectangle(ClientSize.Width - side, 0, side, side),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            });
        }

        // The child window covers the top-right corner. Paint that section of
        // the same outline in its coordinates, including while the button is hot.
        internal void PaintFrame(Graphics graphics, Point origin, Color? fill = null)
        {
            var bounds = new Rectangle(-origin.X, -origin.Y, ClientSize.Width - 1, ClientSize.Height - 1);
            using var frame = DraftPopupFrame(bounds, Radius);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (fill is Color color)
            {
                using var brush = new SolidBrush(color);
                graphics.FillPath(brush, frame);
            }
            using var edge = new Pen(SystemInformation.HighContrast ? ForeColor : DraftPopupEdge);
            graphics.DrawPath(edge, frame);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width <= 2 || Height <= 2 || Radius <= 0) return;
            if (sizingImage != null) PaintSizingContent(e.Graphics, sizingImage);
            PaintFrame(e.Graphics, Point.Empty);
            using var heading = CompactHeading ? null : new Font(Font.FontFamily, Font.SizeInPoints * 1.32f, FontStyle.Bold);
            TextRenderer.DrawText(e.Graphics, Text, heading ?? Font, Heading, ForeColor,
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        internal int BorderHit(Point point)
        {
            int edge = ResizeMargin;
            if (edge == 0 || !ClientRectangle.Contains(point)) return 0;
            const int left = 10, right = 11, bottom = 15, bottomLeft = 16, bottomRight = 17;
            int corner = edge * 3;
            int x = point.X, y = point.Y, w = ClientSize.Width, h = ClientSize.Height;
            if (x < edge || x >= w - edge)
            {
                if (y < corner) return x < edge ? ResizeTopLeft : ResizeTopRight;
                if (y >= h - corner) return x < edge ? bottomLeft : bottomRight;
                return x < edge ? left : right;
            }
            if (y < edge) return x < corner ? ResizeTopLeft : x >= w - corner ? ResizeTopRight : ResizeTop;
            if (y >= h - edge) return x < corner ? bottomLeft : x >= w - corner ? bottomRight : bottom;
            return 0;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == CaptionHitTestMessage)
            {
                Point p = PointToClient(CaptionMessagePoint(m.LParam));
                int hit = BorderHit(p);
                if (hit == 0 && ClientRectangle.Contains(p) && p.Y < Heading.Bottom) hit = CaptionDrag;
                if (hit != 0) { m.Result = (IntPtr)hit; return; }
            }
            base.WndProc(ref m);
        }
    }

    private sealed class DraftMessageClose : DraftSettingsButton
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == CaptionHitTestMessage && Parent is DraftMessageForm dialog &&
                dialog.BorderHit(dialog.PointToClient(CaptionMessagePoint(m.LParam))) != 0)
            {
                m.Result = (IntPtr)CaptionTransparent;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            bool hot = Hot || Pressed;
            var dialog = (DraftMessageForm)Parent;
            e.Graphics.Clear(dialog.BackColor);
            dialog.PaintFrame(e.Graphics, Location, hot ? CloseButtonFill(Pressed) : null);
            // Snap the outer edges of the round caps to whole pixels on both diagonals.
            float weight = Math.Max(1f, MathF.Round(Height / 13f) / 2f);
            float inset = MathF.Round((Height - weight) / 2f - Height / 7f);
            float near = inset + (weight - 1f) / 2f, far = Height - 1f - near;
            Color ink = hot ? CloseButtonInk : SystemInformation.HighContrast ? SystemColors.WindowText : DraftPalette.Current.SecondaryInk;
            using var stroke = new Pen(ink, weight)
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
            e.Graphics.DrawLine(stroke, near, near, far, far);
            e.Graphics.DrawLine(stroke, near, far, far, near);
        }

        internal void VerifyCorner(Action<bool, string> require)
        {
            var dialog = (DraftMessageForm)Parent;
            require(Top == 0 && Right == dialog.ClientSize.Width && Width == Height &&
                dialog.Heading.Right <= Left, "关闭按钮未贴合右上角、悬停区不对称或遮挡标题");
            using var face = new Bitmap(Width, Height);
            OnMouseEnter(EventArgs.Empty);
            try { DrawToBitmap(face, ClientRectangle); }
            finally { OnMouseLeave(EventArgs.Empty); }
            int fill = CloseButtonFill(false).ToArgb();
            int mid = Width / 2;
            require(face.GetPixel(mid, 1).ToArgb() == fill && face.GetPixel(Width - 2, mid).ToArgb() == fill &&
                face.GetPixel(1, mid).ToArgb() == fill && face.GetPixel(mid, Height - 2).ToArgb() == fill,
                "关闭按钮的悬停底色没有覆盖整个方形区域");
            int top = Height, right = Width;
            // Ignore the window outline and allow one antialiasing pixel.
            for (int y = Height / 4; y < Height - Height / 4; y++)
                for (int x = Width / 4; x < Width - Width / 4; x++)
                    if (face.GetPixel(x, y).ToArgb() != fill)
                    {
                        top = Math.Min(top, y);
                        right = Math.Min(right, Width - 1 - x);
                    }
            require(top < mid && Math.Abs(top - right) <= 1, "关闭叉号缺失或上下、左右不对称");
        }
    }

    private int DraftDialogCloseSide => Math.Max(DraftPopupPixels(32), Font.Height + DraftPopupPixels(8));

    // Keep the same draggable heading and accessible close action as our message
    // dialogs. A native caption would also display a separate system tooltip.
    private DraftMessageForm CreateDraftToolDialog(string caption, Size body, Color ink, Color paper,
        AutoScaleMode scale = AutoScaleMode.None, Size minimum = default)
    {
        int Px(int units) => DraftPopupPixels(units);
        int height = DraftDialogCloseSide;
        int edge = minimum.IsEmpty ? 1 : Px(5);
        var dialog = new DraftMessageForm
        {
            ResizeMargin = minimum.IsEmpty ? 0 : edge,
            Text = caption, Font = Font, ForeColor = ink, BackColor = paper, CompactHeading = true,
            AutoScaleMode = scale, StartPosition = FormStartPosition.CenterParent,
            ShowIcon = false, ShowInTaskbar = false, MaximizeBox = false, MinimizeBox = false,
            Radius = Px(9), Padding = new Padding(edge, height, edge, edge),
            ClientSize = new Size(body.Width + 2, body.Height + height + 1),
            Heading = new Rectangle(Px(12), 0, body.Width - height - Px(20), height)
        };
        if (!minimum.IsEmpty)
        {
            dialog.MinimumSize = new Size(Math.Min(minimum.Width, dialog.Width), Math.Min(minimum.Height, dialog.Height));
            int right = dialog.Width - dialog.Heading.Right;
            dialog.ClientSizeChanged += (_, _) => dialog.Heading = new Rectangle(Px(12), 0,
                Math.Max(1, dialog.ClientSize.Width - right - Px(12)), height);
        }
        dialog.AddCloseButton(height, DialogResult.Cancel);
        return dialog;
    }

    private DialogResult ShowDraftMessage(string message, string caption, DraftMessageKind kind = DraftMessageKind.Notice)
    {
        using var dialog = CreateDraftMessage(message, caption, kind);
        var answer = dialog.ShowDialog(this);
        // The title-bar close button must be as safe as Escape.
        return answer == DialogResult.Cancel ? dialog.CancelButton.DialogResult : answer;
    }

    private static DialogResult DraftMessageShortcut(DraftMessageKind kind, Keys keys)
    {
        if (kind is not (DraftMessageKind.SaveChanges or DraftMessageKind.ConfirmOverwrite) ||
            (keys & Keys.Control) != 0) return DialogResult.None;
        return (keys & Keys.KeyCode) switch
        {
            Keys.Y => DialogResult.Yes,
            Keys.N => DialogResult.No,
            _ => DialogResult.None
        };
    }

    private DraftMessageForm CreateDraftMessage(string message, string caption, DraftMessageKind kind, int preferredWidth = 396)
    {
        (string Text, DialogResult Result)[] actions = kind switch
        {
            DraftMessageKind.Notice => new[] { ("确定", DialogResult.OK) },
            DraftMessageKind.Update => new[] { ("更新并重启", DialogResult.Yes), ("稍后", DialogResult.Cancel) },
            DraftMessageKind.Progress => new[] { ("取消", DialogResult.Cancel) },
            DraftMessageKind.Proofread => new[] { ("开始校对", DialogResult.Yes), ("取消", DialogResult.Cancel) },
            DraftMessageKind.ConfirmOverwrite => new[] { ("仍要保存", DialogResult.Yes), ("取消", DialogResult.No) },
            DraftMessageKind.SaveChanges => new[] { ("保存", DialogResult.Yes), ("不保存", DialogResult.No), ("取消", DialogResult.Cancel) },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        int primary = kind is DraftMessageKind.ConfirmOverwrite or DraftMessageKind.Proofread ? 1 : 0;
        int Px(int units) => DraftPopupPixels(units);
        var palette = DraftPalette.Current;
        bool contrast = SystemInformation.HighContrast;
        var dialog = new DraftMessageForm
        {
            Text = caption, Font = Font, AccessibleRole = AccessibleRole.Alert, AccessibleDescription = message,
            BackColor = contrast ? SystemColors.Window : palette.PopupPaper,
            ForeColor = contrast ? SystemColors.WindowText : palette.Ink,
            StartPosition = FormStartPosition.CenterParent, Radius = Px(12),
            AutoScaleMode = AutoScaleMode.None, MaximizeBox = false, MinimizeBox = false,
            ShowIcon = false, ShowInTaskbar = false, KeyPreview = true
        };
        dialog.KeyDown += (_, e) =>
        {
            var choice = DraftMessageShortcut(kind, e.KeyData);
            if (choice == DialogResult.None) return;
            e.SuppressKeyPress = true;
            dialog.DialogResult = choice;
        };

        Rectangle work = Screen.FromControl(this).WorkingArea;
        int width = Math.Min(Px(preferredWidth), work.Width - Px(28));
        int margin = Px(22), gap = Px(8), buttonHeight = Math.Max(Px(34), Font.Height + Px(10));
        int contentWidth = width - 2 * margin;
        int closeSize = DraftDialogCloseSide;
        dialog.Heading = new Rectangle(margin, Px(17), contentWidth - closeSize, Math.Max(Px(27), Font.Height * 3 / 2));
        int bodyTop = dialog.Heading.Bottom + Px(6);

        // GDI+ also wraps long filenames with no word boundaries. Keep the actions
        // outside the scrolling region when the document name spans many lines.
        var body = new Label
        {
            Text = message, Font = Font, UseMnemonic = false, UseCompatibleTextRendering = true,
            ForeColor = contrast ? SystemColors.WindowText : palette.SecondaryInk,
            TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
        };
        int bodyWidth = contentWidth;
        int maxHeight = Math.Max(Px(24), work.Height - bodyTop - Px(72) - buttonHeight);
        int BodyHeight(int w) => Math.Max(Px(24), body.GetPreferredSize(new Size(w, 0)).Height + Px(2));
        int bodyHeight = BodyHeight(bodyWidth);
        if (bodyHeight > maxHeight)
        {
            bodyWidth = Math.Max(1, bodyWidth - SystemInformation.VerticalScrollBarWidth - Px(2));
            bodyHeight = BodyHeight(bodyWidth);
        }
        int visibleHeight = Math.Min(bodyHeight, maxHeight);
        int buttonTop = bodyTop + visibleHeight + Px(24);
        dialog.ClientSize = new Size(width, buttonTop + buttonHeight + Px(18));
        dialog.AddCloseButton(closeSize, actions[^1].Result);
        var viewport = new Panel { AutoScroll = true };
        dialog.Body = body;
        body.Size = new Size(bodyWidth, bodyHeight);
        viewport.Controls.Add(body);
        dialog.Controls.Add(new DraftScrollFrame(viewport, horizontal: true)
        {
            Bounds = new Rectangle(margin, bodyTop, contentWidth, visibleHeight)
        });

        int buttonWidth = Math.Min(Px(kind == DraftMessageKind.Update ? 104 : 82),
            (contentWidth - gap * (actions.Length - 1)) / actions.Length);
        for (int i = 0; i < actions.Length; i++)
        {
            bool discard = kind == DraftMessageKind.SaveChanges && i == 1;
            int x = width - margin - buttonWidth;
            if (discard) x = margin - gap;
            else if (i != primary) x -= buttonWidth + gap;
            var action = new DraftSettingsButton
            {
                Text = actions[i].Text, DialogResult = actions[i].Result, TabIndex = i,
                VisualStyle = i == primary && kind != DraftMessageKind.Progress ? DraftSettingsButtonStyle.Primary :
                    discard ? DraftSettingsButtonStyle.Subtle : DraftSettingsButtonStyle.Outline,
                Bounds = new Rectangle(x, buttonTop, buttonWidth, buttonHeight)
            };
            dialog.Controls.Add(action);
            if (i == primary)
            {
                dialog.AcceptButton = action;
                dialog.ActiveControl = action;
            }
            if (i == actions.Length - 1) dialog.CancelButton = action;
        }
        return dialog;
    }

    private void VerifyDraftMessageDialogs(Action<bool, string> require)
    {
        using var link = CreateDraftLinkDialog(out var field);
        var close = link.Controls.OfType<DraftMessageClose>().Single();
        require(link.FormBorderStyle == FormBorderStyle.None && !close.TabStop && close.AccessibleName == "关闭" &&
            close.DialogResult == DialogResult.Cancel && link.AcceptButton.DialogResult == DialogResult.OK &&
            link.Controls.Cast<Control>().All(c => c == close || c.Top >= close.Bottom) &&
            string.IsNullOrEmpty(draftTabPathTip.GetToolTip(close)), "工具窗口出现原生标题提示、关闭操作异常或遮住输入区");
        close.VerifyCorner(require);
        using var resizable = CreateDraftToolDialog("窗口", new Size(400, 260), ForeColor, BackColor,
            minimum: new Size(280, 180));
        resizable.Show(this);
        var corner = resizable.Controls.OfType<DraftMessageClose>().Single();
        Size initial = resizable.Size;
        foreach (Size size in new[] { initial, resizable.MinimumSize, initial })
        {
            resizable.Size = size;
            corner.VerifyCorner(require);
            int edge = resizable.ResizeMargin;
            require(resizable.BorderHit(new Point(corner.Right - edge - 1, edge + 1)) == 0 &&
                resizable.BorderHit(new Point(corner.Right - edge, edge)) == ResizeTopRight,
                "关闭按钮点击区和右上角缩放边界不符");
        }
        resizable.Close();
        using var save = CreateDraftMessage(new string('甲', 256), "保存更改", DraftMessageKind.SaveChanges);
        var saveClose = save.Controls.OfType<DraftMessageClose>().Single();
        saveClose.VerifyCorner(require);
        var buttons = save.Controls.OfType<Button>().Where(item => item.TabStop).OrderBy(item => item.TabIndex).ToArray();
        require(save.FormBorderStyle == FormBorderStyle.None && saveClose.DialogResult == DialogResult.Cancel,
            "确认框出现系统边框或关闭操作异常");
        require(buttons.Select(item => (item.Text, item.DialogResult)).SequenceEqual(new[]
            { ("保存", DialogResult.Yes), ("不保存", DialogResult.No), ("取消", DialogResult.Cancel) }) &&
            save.AcceptButton == buttons[0] && save.CancelButton == buttons[2] &&
            buttons[1].Right < buttons[2].Left && buttons[2].Right < buttons[0].Left &&
            save.Controls.OfType<DraftScrollFrame>().Single().Bottom < buttons[0].Top &&
            buttons.All(item => save.ClientRectangle.Contains(item.Bounds)), "保存确认的按钮、默认操作或长文件名布局不符");
        using var overwrite = CreateDraftMessage("覆盖", "文件已变化", DraftMessageKind.ConfirmOverwrite);
        require(overwrite.AcceptButton.DialogResult == DialogResult.No && overwrite.CancelButton.DialogResult == DialogResult.No,
            "覆盖确认的默认操作或取消操作不安全");
        using var notice = CreateDraftMessage("提示", "提示", DraftMessageKind.Notice);
        require(notice.AcceptButton.DialogResult == DialogResult.OK && notice.CancelButton.DialogResult == DialogResult.OK &&
            DraftMessageShortcut(DraftMessageKind.Notice, Keys.Y) == DialogResult.None, "单按钮提示响应了确认快捷键");
        foreach (var kind in new[] { DraftMessageKind.SaveChanges, DraftMessageKind.ConfirmOverwrite })
            require(DraftMessageShortcut(kind, Keys.Y) == DialogResult.Yes && DraftMessageShortcut(kind, Keys.N) == DialogResult.No &&
                DraftMessageShortcut(kind, Keys.Alt | Keys.Y) == DialogResult.Yes && DraftMessageShortcut(kind, Keys.Alt | Keys.N) == DialogResult.No &&
                DraftMessageShortcut(kind, Keys.Control | Keys.N) == DialogResult.None, "确认窗口的 Y/N 快捷键异常");
    }
}
