using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    // Keep the native edit control for IME, selection, undo and accessibility.
    // Its host owns the border and focus state for every settings dialog.
    private Panel DraftFieldSurface(TextBox input, int height = 36, bool cloud = false, string unit = null,
        Font unitFont = null, Func<bool> cloudSource = null)
    {
        int Px(int units) => DraftPopupPixels(units);
        var palette = cloudSource == null ? DraftPalette.Current : DraftPalette.Current.Footer;
        bool contrast = SystemInformation.HighContrast;
        Color field = contrast ? SystemColors.Window : palette.PopupPaper;
        Color ink = contrast ? SystemColors.WindowText : palette.Ink;
        Color secondary = contrast ? SystemColors.WindowText : palette.SecondaryInk;
        var surface = new Panel
        {
            Margin = Padding.Empty, Dock = DockStyle.Top, Height = Px(height),
            Padding = new Padding(Px(11), 0, Px(unit == null ? 11 : 33), 0)
        };
        input.BorderStyle = BorderStyle.None;
        input.BackColor = field;
        input.ForeColor = ink;
        input.Margin = Padding.Empty;
        input.Dock = DockStyle.Top;
        BindDraftEditMenu(input, cloud, cloudSource);
        surface.Layout += (_, _) =>
        {
            int top = Math.Max(0, (surface.Height - input.PreferredHeight) / 2);
            if (surface.Padding.Top != top)
                surface.Padding = new Padding(surface.Padding.Left, top, surface.Padding.Right, 0);
        };
        // The native cue banner and disabled text use system gray even on a
        // custom paper colour. Keep the editor in the tab order underneath.
        var hint = new Label
        {
            BackColor = field, ForeColor = secondary, Visible = false, UseMnemonic = false,
            TextAlign = input.TextAlign == HorizontalAlignment.Center ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft,
            AutoSize = false
        };
        void RefreshHint(object sender, EventArgs args)
        {
            if (input.IsDisposed || hint.IsDisposed) return;
            bool disabled = !input.Enabled;
            string text = input.TextLength == 0 ? input.PlaceholderText :
                disabled && !input.UseSystemPasswordChar && input.PasswordChar == '\0' ? input.Text : "";
            bool show = !contrast && !input.Focused && text.Length != 0;
            if (show)
            {
                hint.Text = text;
                hint.Cursor = disabled ? Cursors.Default : Cursors.IBeam;
                hint.ContextMenuStrip = disabled ? null : input.ContextMenuStrip;
                hint.Bounds = input.Bounds;
            }
            hint.Visible = show;
        }
        hint.Click += (_, _) => input.Focus();
        input.GotFocus += RefreshHint;
        input.LostFocus += RefreshHint;
        input.EnabledChanged += RefreshHint;
        input.TextChanged += RefreshHint;
        input.Invalidated += RefreshHint;
        input.SizeChanged += RefreshHint;
        input.LocationChanged += RefreshHint;
        input.Enter += (_, _) => surface.Invalidate();
        input.Leave += (_, _) => surface.Invalidate();
        surface.Click += (_, _) => input.Focus();
        surface.Paint += (_, e) =>
        {
            if (surface.Width < 2 || surface.Height < 2) return;
            Color edge = contrast ? SystemColors.WindowText : !input.Focused ? palette.Border :
                (cloudSource?.Invoke() ?? cloud) ? palette.CloudFocus : palette.Accent;
            using var brush = new SolidBrush(field);
            using var border = new Pen(edge, input.Focused ? Math.Max(1, Px(1)) : 1);
            float inset = border.Width / 2;
            using var shape = DraftChromeShape(new RectangleF(inset, inset,
                surface.Width - border.Width, surface.Height - border.Width), Px(7));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillPath(brush, shape);
            e.Graphics.DrawPath(border, shape);
            if (unit != null)
                TextRenderer.DrawText(e.Graphics, unit, unitFont ?? input.Font,
                    new Rectangle(surface.Width - Px(30), 0, Px(26), surface.Height), secondary,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
        };
        surface.Controls.Add(input);
        surface.Controls.Add(hint);
        hint.BringToFront();
        RefreshHint(null, EventArgs.Empty);
        return surface;
    }

    private void BindDraftEditMenu(TextBoxBase input, bool cloud = false, Func<bool> cloudSource = null)
    {
        var menu = CreateDraftPopupMenu(cloud, cloudSource: cloudSource, modelColors: () => cloudSource != null);
        ToolStripMenuItem Command(string text, string keys, Action action)
        {
            var item = new ToolStripMenuItem(text) { ShortcutKeyDisplayString = keys };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
        bool Protected() => input is TextBox box && (box.UseSystemPasswordChar || box.PasswordChar != '\0');
        menu.SuspendLayout();
        var undo = Command("撤销", "Ctrl+Z", input.Undo);
        menu.Items.Add(new ToolStripSeparator());
        var cut = Command("剪切", "Ctrl+X", () => { if (!Protected() && !input.ReadOnly) input.Cut(); });
        var copy = Command("复制", "Ctrl+C", () => { if (!Protected()) input.Copy(); });
        var paste = Command("粘贴", "Ctrl+V", input.Paste);
        var delete = Command("删除", "Del", () => input.SelectedText = "");
        menu.Items.Add(new ToolStripSeparator());
        var all = Command("全选", "Ctrl+A", input.SelectAll);
        menu.ResumeLayout(false);
        menu.Opening += (_, _) =>
        {
            bool selected = input.SelectionLength != 0;
            bool editable = !input.ReadOnly;
            undo.Enabled = editable && input.CanUndo;
            copy.Enabled = selected && !Protected();
            cut.Enabled = editable && copy.Enabled;
            paste.Enabled = editable && Clipboard.ContainsText();
            delete.Enabled = editable && selected;
            all.Enabled = input.TextLength > 0;
        };
        input.ContextMenuStrip = menu;
        input.Disposed += (_, _) => menu.Dispose();
    }
}
