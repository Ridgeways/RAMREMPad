using System;
using System.Drawing;
using System.Drawing.Drawing2D;

// Each page of the copy glyph has a matching strand. Only the waves travel;
// the center stays in view independently of the paragraph spacing.
internal sealed class DraftScrollRibbon
{
    private const int Steps = 64;
    private readonly PointF[] strip = new PointF[2 * (Steps + 1)];

    internal void Draw(Graphics g, Rectangle viewport, float center, float middle, float size,
        float opacity, float speed, double phase)
    {
        float span = viewport.Height * 0.46f;
        float gap = size * 0.34f;
        if (size < 6 || span - gap < 2) return;
        for (int edge = -1; edge <= 1; edge += 2)
        {
            float inner = middle + edge * gap;
            float outer = viewport.Top + viewport.Height * 0.5f + edge * span;
            DrawStrand(g, center, inner, outer, size, DraftPalette.Current.CloudSignal, -1, opacity, speed, phase);
            DrawStrand(g, center, inner, outer, size, DraftPalette.Current.LocalSignal, 1, opacity, speed, phase);
        }
    }

    private void DrawStrand(Graphics g, float center, float inner, float outer, float size, Color ink,
        int side, float opacity, float speed, double phase)
    {
        float span = outer - inner;
        if (Math.Abs(span) < 1) return;
        float turns = Math.Clamp(Math.Abs(span) / (size * 4.6f), 0.6f, 1.85f);
        for (int i = 0; i <= Steps; i++)
        {
            float t = i / (float)Steps;
            double a = phase - Math.Sign(span) * Math.Tau * turns * t;
            float sweep = (float)Math.Sin(a + side * 0.34);
            float envelope = (float)Math.Sin(Math.PI * t);
            // The two ends nearest the glyph stay on their own page's side.
            float x = center + size * side * (0.085f * (1 - t) + envelope * 0.27f * sweep);
            float y = inner + span * t;
            float radius = size * (0.015f * (1 - t) + envelope * (0.033f + 0.014f * speed)) *
                (1 + 0.40f * (float)Math.Cos(a));
            strip[i] = new PointF(x - radius, y);
            strip[strip.Length - 1 - i] = new PointF(x + radius, y);
        }
        Color Tint(float amount) => Color.FromArgb((int)(255 * opacity * amount), ink);
        using var brush = new LinearGradientBrush(new PointF(center, inner), new PointF(center, outer), ink, ink);
        brush.InterpolationColors = new ColorBlend
        {
            Positions = new[] { 0f, 0.23f, 0.58f, 1f },
            Colors = new[] { Tint(0), Tint(0.66f), Tint(0.46f), Tint(0) }
        };
        g.FillPolygon(brush, strip);
    }
}
