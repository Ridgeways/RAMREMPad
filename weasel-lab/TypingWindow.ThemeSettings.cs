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
        private readonly DraftSettingsButton sentence;
        private readonly DraftSettingsButton batch;
        private readonly DraftSettingsButton reset;

        public DraftThemeSettings Selection { get; private set; }

        public DraftThemeSettingsControl(TypingWindow window, DraftThemeSettings settings, Func<int, int> px)
        {
            Selection = settings ?? DraftThemeSettings.Default;
            Dock = DockStyle.Top;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = Padding.Empty;
            ColumnCount = 1;
            RowCount = 5;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            RowStyles.Add(new RowStyle(SizeType.Absolute, px(84)));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            RowStyles.Add(new RowStyle(SizeType.Absolute, px(38)));
            RowStyles.Add(new RowStyle(SizeType.Absolute, px(34)));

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

            colors = Swatches(3, 2);
            background = AddColor(colors, "背景", 0, value => Selection with { Background = value });
            ink = AddColor(colors, "文字", 1, value => Selection with { Text = value });
            accent = AddColor(colors, "强调色", 2, value => Selection with { Accent = value });

            var header = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, px(4), 0, px(2)) };
            header.Controls.Add(new Label
            {
                Text = "自动修正高亮", TextAlign = ContentAlignment.MiddleLeft,
                Dock = DockStyle.Fill, ForeColor = TrialDocumentEditor.SecondaryInk
            });
            reset = new DraftSettingsButton
            {
                Text = "恢复默认", AccessibleName = "恢复自动修正的默认高亮色",
                Dock = DockStyle.Right, Width = px(86), VisualStyle = DraftSettingsButtonStyle.Subtle
            };
            reset.Click += (_, _) =>
            {
                Selection = Selection with { AutoSentenceColor = null, AutoBatchColor = null };
                RefreshSample();
            };
            header.Controls.Add(reset);
            Controls.Add(header, 0, 3);
            var reviews = Swatches(2, 4);
            batch = AddColor(reviews, "自动批量校对", 0, value => Selection with { AutoBatchColor = value });
            sentence = AddColor(reviews, "自动改句", 1, value => Selection with { AutoSentenceColor = value });
            RefreshSample();

            TableLayoutPanel Swatches(int count, int row)
            {
                var group = new TableLayoutPanel
                {
                    ColumnCount = count, RowCount = 1, Dock = DockStyle.Top, Height = px(34), Margin = Padding.Empty
                };
                for (int i = 0; i < count; i++) group.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / count));
                Controls.Add(group, 0, row);
                return group;
            }

            DraftSettingsButton AddColor(TableLayoutPanel group, string label, int column, Func<string, DraftThemeSettings> update)
            {
                var button = new DraftSettingsButton
                {
                    Text = label, Dock = DockStyle.Fill, VisualStyle = DraftSettingsButtonStyle.Outline,
                    Margin = new Padding(0, 0, column + 1 < group.ColumnCount ? px(8) : 0, 0)
                };
                button.Click += (_, _) =>
                {
                    using var input = new ColorDialog { Color = button.Swatch ?? DraftPalette.Current.Paper, FullOpen = true };
                    if (input.ShowDialog(FindForm()) != DialogResult.OK) return;
                    Selection = update($"#{input.Color.R:X2}{input.Color.G:X2}{input.Color.B:X2}");
                    RefreshSample();
                };
                group.Controls.Add(button, column, 0);
                return button;
            }
        }

        private void RefreshSample()
        {
            bool custom = Selection.Preset == "custom";
            DraftPalette palette = DraftPalette.FromSettings(Selection);
            sample.Apply(palette);
            SetSwatch(sentence, palette.AutoSentenceSignal);
            SetSwatch(batch, palette.AutoBatchSignal);
            reset.Enabled = Selection.AutoSentenceColor != null || Selection.AutoBatchColor != null;
            colors.Visible = custom;
            if (!custom) return;
            SetSwatch(background, palette.Paper);
            SetSwatch(ink, palette.Ink);
            SetSwatch(accent, palette.LocalSignal);
        }

        private static void SetSwatch(DraftSettingsButton button, Color color)
        {
            button.Swatch = color;
            button.Invalidate();
            button.AccessibleName = $"{button.Text} #{color.R:X2}{color.G:X2}{color.B:X2}";
        }
    }

    private sealed class DraftThemeSample : Control
    {
        private DraftPalette palette;

        public DraftThemeSample()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void Apply(DraftPalette next)
        {
            palette = next;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            float scale = DeviceDpi / 96f * DraftControlUiScale(this);
            var bounds = new RectangleF(scale, scale, Width - 2 * scale, Height - 2 * scale);
            if (palette == null || bounds.Width <= 1 || bounds.Height <= 1) return;
            Color paper = palette.Paper, text = palette.Ink, accent = palette.LocalSignal;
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
            var accentArea = new RectangleF(textArea.Left, textArea.Bottom, 34 * scale, 3 * scale);
            using var accentShape = DraftChromeShape(accentArea, 2 * scale);
            e.Graphics.FillPath(accentInk, accentShape);

            var row = new RectangleF(textArea.Left, 44 * scale, textArea.Width, 22 * scale);
            label.Alignment = StringAlignment.Center;
            void Mark(int index, string caption, Color background)
            {
                float cell = row.Width / 4;
                var area = new RectangleF(row.X + index * cell, row.Y, cell, row.Height);
                float width = Math.Min(cell - 3 * scale, e.Graphics.MeasureString(caption, Font, PointF.Empty, label).Width);
                if (width <= 0) return;
                using var mark = new SolidBrush(background);
                e.Graphics.FillRectangle(mark, area.X + (cell - width) / 2, area.Y, width, area.Height);
                e.Graphics.DrawString(caption, Font, sampleInk, area, label);
            }
            Mark(0, "本地预测", palette.LocalReviewSelected);
            Mark(1, "批量校对", palette.AutoBatchSelected);
            Mark(2, "自动改句", palette.AutoSentenceSelected);
            Mark(3, "手动改句", palette.CloudSelected);
        }
    }
}
