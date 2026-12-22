using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private enum DraftSettingsButtonStyle { Subtle, Outline, Primary, Navigation }

    private class DraftSettingsButton : DraftPopupButton
    {
        private bool hovered;
        private bool spacePressed;
        private bool selected;
        protected bool Hot => Enabled && hovered;
        protected bool Pressed => Enabled && (spacePressed || (hovered && Capture && (MouseButtons & MouseButtons.Left) != 0));

        public DraftSettingsButtonStyle VisualStyle { get; init; }
        public Color? Swatch { get; set; }
        public bool Chevron { get; init; }
        private bool cloud;
        public bool ModelColors { get; set; }
        public bool Cloud
        {
            get => cloud;
            set { if (cloud == value) return; cloud = value; Invalidate(); }
        }
        public bool Selected
        {
            get => selected;
            set { if (selected == value) return; selected = value; Invalidate(); }
        }

        public DraftSettingsButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Invalidate(); }
        protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); spacePressed = false; Invalidate(); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space) { spacePressed = true; Invalidate(); }
            base.OnKeyDown(e);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space) { spacePressed = false; Invalidate(); }
            base.OnKeyUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var palette = ModelColors ? DraftPalette.Current.Footer : DraftPalette.Current;
            bool contrast = SystemInformation.HighContrast;
            bool hot = Hot;
            bool pressed = Pressed;
            bool primary = VisualStyle == DraftSettingsButtonStyle.Primary;
            bool outlined = VisualStyle == DraftSettingsButtonStyle.Outline;
            bool leftAligned = VisualStyle == DraftSettingsButtonStyle.Navigation || Chevron;
            Color surface = contrast ? SystemColors.Window : Parent?.BackColor ?? palette.Paper;
            Color signal = Cloud ? palette.CloudSignal : palette.LocalSignal;
            Color accent = Cloud ? palette.CloudFocus : palette.Accent;
            Color selection = Cloud ? palette.CloudSelected : palette.Selected;
            Color hover = Cloud ? palette.CloudPaper : palette.Hover;
            Color fill = pressed || Selected ? selection : hot ? hover : outlined ? palette.PopupPaper : surface;
            Color ink = pressed || Selected ? (Cloud ? palette.CloudSelectedInk : palette.SelectedInk)
                : hot || outlined ? palette.Ink : palette.SecondaryInk;
            Color border = outlined ? (hot ? palette.SecondaryInk : palette.Border) : Color.Empty;
            if (primary && Enabled)
            {
                fill = pressed ? DraftPalette.Blend(signal, accent, 0.18) :
                    hot ? DraftPalette.Blend(signal, Color.White, 0.18) : signal;
                ink = palette.InkOnSignal(fill);
            }
            if (!Enabled)
            {
                fill = primary || outlined ? palette.Chrome : surface;
                ink = palette.QuietIcon;
            }
            if (contrast)
            {
                bool highlighted = Enabled && (primary || Selected || hot || pressed);
                fill = highlighted ? SystemColors.Highlight : SystemColors.Window;
                ink = !Enabled ? SystemColors.GrayText : highlighted ? SystemColors.HighlightText : SystemColors.WindowText;
                border = primary || outlined ? ink : Color.Empty;
            }

            Graphics graphics = e.Graphics;
            graphics.Clear(surface);
            float scale = DeviceDpi / 96f * DraftControlUiScale(this);
            float inset = Math.Max(0.5f, scale / 2);
            var box = new RectangleF(inset, inset, Width - 2 * inset, Height - 2 * inset);
            if (box.Width <= 0 || box.Height <= 0) return;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var shape = DraftChromeShape(box, 6 * scale);
            using var background = new SolidBrush(fill);
            graphics.FillPath(background, shape);
            if (!border.IsEmpty)
            {
                using var stroke = new Pen(border, scale);
                graphics.DrawPath(stroke, shape);
            }
            if (Selected && VisualStyle == DraftSettingsButtonStyle.Navigation && Height > 10 * scale)
            {
                float x = 4 * scale;
                using var marker = new Pen(contrast ? ink : signal, 2 * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                graphics.DrawLine(marker, x, 6 * scale, x, Height - 6 * scale);
            }

            if (Focused && ShowFocusCues)
            {
                var focus = RectangleF.Inflate(box, -2 * scale, -2 * scale);
                if (focus.Width > 0 && focus.Height > 0)
                {
                    using var focusShape = DraftChromeShape(focus, 4 * scale);
                    using var focusStroke = new Pen(primary || contrast ? ink : accent, 1.25f * scale);
                    graphics.DrawPath(focusStroke, focusShape);
                }
            }

            int padding = (int)Math.Ceiling(11 * scale);
            var label = new Rectangle(padding, 0, Width - padding - (Chevron ? 2 * padding : padding), Height);
            if (Swatch is Color swatch)
            {
                float diameter = Math.Min(15 * scale, Height * 0.55f);
                float gap = 6 * scale;
                int textWidth = TextRenderer.MeasureText(graphics, Text, Font, Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
                float start = Math.Max(4 * scale, (Width - diameter - gap - textWidth) * 0.5f);
                var dot = new RectangleF(start, (Height - diameter) / 2, diameter, diameter);
                using var sample = new SolidBrush(swatch);
                using var rim = new Pen(contrast ? ink : palette.Border, scale);
                graphics.FillEllipse(sample, dot);
                graphics.DrawEllipse(rim, dot);
                label.X = (int)Math.Round(dot.Right + gap);
                label.Width = Width - label.X - (int)Math.Round(start);
            }
            var flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPadding | (leftAligned ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter);
            if (!UseMnemonic) flags |= TextFormatFlags.NoPrefix;
            else if (!ShowKeyboardCues) flags |= TextFormatFlags.HidePrefix;
            if (label.Width > 0 && Text.Length > 0) TextRenderer.DrawText(graphics, Text, Font, label, ink, flags);
            if (Chevron && Width > 2 * padding)
            {
                float x = Width - 13 * scale;
                float y = Height / 2f - scale;
                using var arrow = new Pen(ink, 1.25f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                graphics.DrawLines(arrow, new[] { new PointF(x - 3 * scale, y), new PointF(x, y + 3 * scale), new PointF(x + 3 * scale, y) });
            }
        }
    }
}
