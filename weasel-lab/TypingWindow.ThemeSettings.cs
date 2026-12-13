using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed class DraftThemeSettingsControl : TableLayoutPanel
    {
        private readonly DraftThemeSample sample;
        private readonly TableLayoutPanel colors;
        private readonly DraftSettingsButton background;
        private readonly DraftSettingsButton ink;
        private readonly DraftSettingsButton accent;

        public DraftThemeSettings Selection { get; private set; }

        public DraftThemeSettingsControl(TypingWindow window, DraftThemeSettings settings, Func<int, int> px)
        {
            Selection = settings ?? DraftThemeSettings.Default;
            DraftPalette palette = DraftPalette.FromSettings(Selection);
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            ColumnCount = 1;
            RowCount = 4;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            RowStyles.Add(new RowStyle(SizeType.Absolute, px(66)));
            RowStyles.Add(new RowStyle(SizeType.Absolute, px(38)));
            RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var preset = new DraftSettingsChoice(window, cloud: false, cycleWithArrow: true)
            {
                AccessibleName = "主题", Dock = DockStyle.Top, Height = px(28), UseMnemonic = false,
                Margin = new Padding(0, 0, 0, px(10))
            };
            var presets = DraftThemeSettings.Presets;
            preset.SetOptions(presets.Select(theme => theme.Name).ToArray(),
                Math.Max(0, Array.FindIndex(presets, item => item.Id == Selection.Preset)));
            preset.SelectedIndexChanged += (_, _) =>
            {
                Selection = Selection with { Preset = presets[preset.SelectedIndex].Id };
                RefreshSample();
            };
            Controls.Add(preset, 0, 0);

            sample = new DraftThemeSample
            {
                AccessibleName = "主题预览", Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, px(8)), TabStop = false
            };
            Controls.Add(sample, 0, 1);

            colors = new TableLayoutPanel { ColumnCount = 3, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
            for (int i = 0; i < 3; i++) colors.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
            background = AddColor("背景", 0, () => Selection.Background, value => Selection with { Background = value });
            ink = AddColor("文字", 1, () => Selection.Text, value => Selection with { Text = value });
            accent = AddColor("强调色", 2, () => Selection.Accent, value => Selection with { Accent = value });
            Controls.Add(colors, 0, 2);
            RefreshSample();

            DraftSettingsButton AddColor(string label, int column, Func<string> read, Func<string, DraftThemeSettings> update)
            {
                var button = new DraftSettingsButton
                {
                    Text = label, Dock = DockStyle.Fill, VisualStyle = DraftSettingsButtonStyle.Outline,
                    Margin = new Padding(0, 0, column < 2 ? px(8) : 0, 0)
                };
                button.Click += (_, _) =>
                {
                    using var input = new ColorDialog { Color = ReadColor(read(), button.Swatch ?? palette.Paper), FullOpen = true };
                    if (input.ShowDialog(FindForm()) != DialogResult.OK) return;
                    Selection = update($"#{input.Color.R:X2}{input.Color.G:X2}{input.Color.B:X2}");
                    RefreshSample();
                };
                colors.Controls.Add(button, column, 0);
                return button;
            }
        }

        private void RefreshSample()
        {
            bool custom = Selection.Preset == "custom";
            DraftPalette palette = DraftPalette.FromSettings(Selection);
            sample.Apply(palette.Paper, palette.Ink, palette.LocalSignal);
            colors.Visible = custom;
            if (!custom) return;
            SetSwatch(background, ReadColor(Selection.Background, palette.Paper));
            SetSwatch(ink, ReadColor(Selection.Text, palette.Ink));
            SetSwatch(accent, ReadColor(Selection.Accent, palette.LocalSignal));
        }

        private static Color ReadColor(string value, Color fallback) =>
            DraftThemeSettings.TryParseColor(value, out Color color) ? color : fallback;

        private static void SetSwatch(DraftSettingsButton button, Color color)
        {
            button.Swatch = color;
            button.Invalidate();
            button.AccessibleName = $"{button.Text} #{color.R:X2}{color.G:X2}{color.B:X2}";
        }
    }

    private sealed class DraftThemeSample : Control
    {
        private Color paper;
        private Color text;
        private Color accent;

        public DraftThemeSample()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void Apply(Color paper, Color text, Color accent)
        {
            this.paper = paper;
            this.text = text;
            this.accent = accent;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            float scale = DeviceDpi / 96f * DraftControlUiScale(this);
            var bounds = new RectangleF(scale, scale, Width - 2 * scale, Height - 2 * scale);
            if (bounds.Width <= 1 || bounds.Height <= 1) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var shape = DraftChromeShape(bounds, scale * 7);
            using var fill = new SolidBrush(paper);
            using var border = new Pen(Color.FromArgb(80, text), scale);
            e.Graphics.FillPath(fill, shape);
            e.Graphics.DrawPath(border, shape);

            using var sampleInk = new SolidBrush(text);
            using var accentInk = new SolidBrush(accent);
            using var label = new StringFormat
            {
                FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter,
                LineAlignment = StringAlignment.Center
            };
            var textArea = new RectangleF(14 * scale, 8 * scale, bounds.Width - 27 * scale, 25 * scale);
            if (textArea.Width > 0) e.Graphics.DrawString("Aa 汉字 123", Font, sampleInk, textArea, label);
            var accentArea = new RectangleF(textArea.Left, bounds.Bottom - 14 * scale, 34 * scale, 4 * scale);
            using var accentShape = DraftChromeShape(accentArea, 2 * scale);
            e.Graphics.FillPath(accentInk, accentShape);
        }
    }
}
