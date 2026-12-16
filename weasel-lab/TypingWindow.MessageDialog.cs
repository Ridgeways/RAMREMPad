using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private enum DraftMessageKind { Notice, ConfirmOverwrite, SaveChanges, Update, Install, Progress }

    private sealed class DraftMessageForm : Form
    {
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

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (Radius > 0) ShapeDraftPopup(this, Radius);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width <= 2 || Height <= 2 || Radius <= 0) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var frame = DraftPopupFrame(new Rectangle(0, 0, Width - 1, Height - 1), Radius);
            using var edge = new Pen(SystemInformation.HighContrast ? ForeColor : DraftPopupEdge);
            e.Graphics.DrawPath(edge, frame);
            using var heading = CompactHeading ? null : new Font(Font.FontFamily, Font.SizeInPoints * 1.32f, FontStyle.Bold);
            TextRenderer.DrawText(e.Graphics, Text, heading ?? Font, Heading, ForeColor,
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            // The painted heading doubles as the drag handle. The close
            // button is a separate child window with its own hit test.
            if (m.Msg == 0x0084 && m.Result == (IntPtr)1 &&
                PointToClient(new Point(unchecked((int)m.LParam.ToInt64()))).Y < Heading.Bottom)
                m.Result = (IntPtr)2; // WM_NCHITTEST: HTCLIENT -> HTCAPTION
        }
    }

    private sealed class DraftMessageClose : DraftSettingsButton
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            bool hot = Hot || Pressed;
            if (!hot || SystemInformation.HighContrast) base.OnPaint(e);
            else
            {
                e.Graphics.Clear(Parent.BackColor);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var shape = DraftChromeShape(new RectangleF(0, 0, Width, Height), Width / 5f);
                using var fill = new SolidBrush(CloseButtonFill(Pressed));
                e.Graphics.FillPath(fill, shape);
            }
            float x = Width / 2f, y = Height / 2f, d = Width / 6f;
            Color ink = hot ? CloseButtonInk : SystemInformation.HighContrast ? SystemColors.WindowText : DraftPalette.Current.SecondaryInk;
            using var stroke = new Pen(ink, Math.Max(1, Width / 23f))
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawLine(stroke, x - d, y - d, x + d, y + d);
            e.Graphics.DrawLine(stroke, x - d, y + d, x + d, y - d);
        }
    }

    // Keep the same draggable heading and accessible close action as our message
    // dialogs. A native caption would also display a separate system tooltip.
    private DraftMessageForm CreateDraftToolDialog(string caption, Size body, Color ink, Color paper,
        AutoScaleMode scale = AutoScaleMode.None)
    {
        int Px(int units) => DraftPopupPixels(units);
        int height = Math.Max(Px(32), Font.Height + Px(8));
        int side = height - Px(4);
        var dialog = new DraftMessageForm
        {
            Text = caption, Font = Font, ForeColor = ink, BackColor = paper, CompactHeading = true,
            AutoScaleMode = scale, StartPosition = FormStartPosition.CenterParent,
            ShowIcon = false, ShowInTaskbar = false, MaximizeBox = false, MinimizeBox = false,
            Radius = Px(9), Padding = new Padding(1, height, 1, 1),
            ClientSize = new Size(body.Width + 2, body.Height + height + 1),
            Heading = new Rectangle(Px(12), 0, body.Width - side - Px(20), height)
        };
        dialog.Controls.Add(new DraftMessageClose
        {
            AccessibleName = "关闭", TabStop = false, DialogResult = DialogResult.Cancel,
            Bounds = new Rectangle(dialog.ClientSize.Width - side - Px(4), Px(2), side, side),
            Anchor = AnchorStyles.Top | AnchorStyles.Right
        });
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

    private DraftMessageForm CreateDraftMessage(string message, string caption, DraftMessageKind kind)
    {
        (string Text, DialogResult Result)[] actions = kind switch
        {
            DraftMessageKind.Notice => new[] { ("确定", DialogResult.OK) },
            DraftMessageKind.Update => new[] { ("更新并重启", DialogResult.Yes), ("稍后", DialogResult.Cancel) },
            DraftMessageKind.Install => new[] { ("安装公开版", DialogResult.Yes), ("稍后", DialogResult.Cancel) },
            DraftMessageKind.Progress => new[] { ("取消", DialogResult.Cancel) },
            DraftMessageKind.ConfirmOverwrite => new[] { ("仍要保存", DialogResult.Yes), ("取消", DialogResult.No) },
            DraftMessageKind.SaveChanges => new[] { ("保存", DialogResult.Yes), ("不保存", DialogResult.No), ("取消", DialogResult.Cancel) },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        int primary = kind == DraftMessageKind.ConfirmOverwrite ? 1 : 0;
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
        int width = Math.Min(Px(396), work.Width - Px(28));
        int margin = Px(22), gap = Px(8), buttonHeight = Math.Max(Px(34), Font.Height + Px(10));
        int contentWidth = width - 2 * margin;
        int closeSize = Px(30);
        dialog.Heading = new Rectangle(margin, Px(17), contentWidth - closeSize, Math.Max(Px(27), Font.Height * 3 / 2));
        int bodyTop = dialog.Heading.Bottom + Px(6);
        var close = new DraftMessageClose
        {
            AccessibleName = "关闭", TabStop = false, DialogResult = actions[^1].Result,
            Bounds = new Rectangle(width - Px(9) - closeSize, Px(9), closeSize, closeSize)
        };
        dialog.Controls.Add(close);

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
        var viewport = new Panel { AutoScroll = true };
        dialog.Body = body;
        body.Size = new Size(bodyWidth, bodyHeight);
        viewport.Controls.Add(body);
        dialog.Controls.Add(new DraftScrollFrame(viewport, horizontal: true)
        {
            Bounds = new Rectangle(margin, bodyTop, contentWidth, visibleHeight)
        });

        int buttonWidth = Math.Min(Px(kind is DraftMessageKind.Update or DraftMessageKind.Install ? 104 : 82),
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
        using var save = CreateDraftMessage(new string('甲', 256), "保存更改", DraftMessageKind.SaveChanges);
        var buttons = save.Controls.OfType<Button>().Where(item => item.TabStop).OrderBy(item => item.TabIndex).ToArray();
        require(save.FormBorderStyle == FormBorderStyle.None &&
            save.Controls.OfType<DraftMessageClose>().Single().DialogResult == DialogResult.Cancel,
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
