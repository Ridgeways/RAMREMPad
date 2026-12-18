using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

internal sealed class DraftReviewMotion
{
    private const int Tail = 48;
    private readonly PointF[] ribbon = new PointF[2 * (Tail + 1)];
    private static readonly PointF[] Local = Trace(new(-27, 3),
        (35, new(-19, -5), new(-11, -5), new(0, 3)),
        (17, new(-8, -5), new(-8, 7), new(0, 3)),
        (17, new(8, -1), new(8, 11), new(0, 3)),
        (8, new(-3, 0), new(-1, -1), new(2, -0.5f)),
        (32, new(11, 3), new(17, 1), new(27, -3)));

    private static PointF[] Trace(PointF start, params (int Steps, PointF B, PointF C, PointF D)[] curves)
    {
        var line = new List<PointF> { start };
        foreach (var (steps, b, c, d) in curves)
        {
            PointF a = line[^1];
            for (int i = 1; i <= steps; i++)
            {
                float t = (float)i / steps, u = 1 - t;
                float p = u * u * u, q = 3 * u * u * t, r = 3 * u * t * t, s = t * t * t;
                line.Add(new PointF(p * a.X + q * b.X + r * c.X + s * d.X,
                    p * a.Y + q * b.Y + r * c.Y + s * d.Y));
            }
        }
        return line.ToArray();
    }

    internal void Draw(Graphics g, Rectangle bounds, Color paper, bool compact, bool local, double phase)
    {
        float width = compact ? (local ? 29f : 42f) : 62f;
        float unit = Math.Min(bounds.Width / width, bounds.Height / (local ? 24f : 26f));
        if (unit <= 0) return;
        if (!local)
        {
            DrawWind(g, bounds, unit, compact, phase);
            return;
        }
        var state = g.Save();
        g.SetClip(bounds, CombineMode.Intersect);
        g.TranslateTransform(bounds.Left + bounds.Width * 0.5f, bounds.Top + bounds.Height * 0.5f);
        g.ScaleTransform(unit, unit);
        DrawLocal(g, paper, compact, phase);
        g.Restore(state);
    }

    private readonly record struct WindSample(PointF Point, float Arrival, float Radius, float Opacity);

    // One stroke enters along the base, curls over the crown and sweeps out.
    // The same position can be visited twice, at different times.
    private static readonly WindSample[] Wind = SampleWind(Trace(new(-27, -2),
        (72, new(-19, 5), new(-5, 6), new(7.5f, 6)),
        (20, new(11, 6), new(13.3f, 3.6f), new(12, 0.5f)),
        (13, new(11.4f, -1.1f), new(10, -3), new(8, -3)),
        (46, new(6, -11), new(-4, -11.5f), new(-6, -3.5f)),
        (16, new(-9, -4), new(-10.2f, -2.7f), new(-11.6f, 0)),
        (20, new(-13, 2.2f), new(-12.4f, 6), new(-7, 6)),
        (72, new(6, 6), new(18, 6), new(27, -4.5f))));
    private int[] coverage = Array.Empty<int>();

    private static float Ease(float t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static WindSample[] SampleWind(PointF[] path)
    {
        // Measure distance once so neither speed nor fading changes at a Bézier join.
        var distances = new float[path.Length];
        for (int i = 1; i < path.Length; i++)
        {
            float dx = path[i].X - path[i - 1].X, dy = path[i].Y - path[i - 1].Y;
            distances[i] = distances[i - 1] + MathF.Sqrt(dx * dx + dy * dy);
        }
        int steps = (int)MathF.Ceiling(distances[^1] / 0.16f);
        var samples = new WindSample[steps + 1];
        int segment = 1;
        for (int i = 0; i <= steps; i++)
        {
            float u = (float)i / steps, distance = u * distances[^1];
            while (distances[segment] < distance) segment++;
            float t = (distance - distances[segment - 1]) / (distances[segment] - distances[segment - 1]);
            PointF a = path[segment - 1], b = path[segment];
            var point = new PointF(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y));
            float edge = Math.Min(u, 1 - u);
            float arrival = 0.94f * u - 0.056f * MathF.Sin(u * MathF.Tau);
            samples[i] = new WindSample(point, arrival, 0.98f + 0.95f * (1 - Ease(edge / 0.19f)), Ease(edge / 0.098f));
        }
        return samples;
    }

    private void DrawWind(Graphics g, Rectangle bounds, float unit, bool compact, double phase)
    {
        int width = bounds.Width, height = bounds.Height, count = width * height;
        if (coverage.Length < count) coverage = new int[count];
        else Array.Clear(coverage, 0, count);

        float time = (float)((phase / Math.Tau + 0.373) % 1);
        // Let the previous trail dissipate across the loop boundary.
        PaintWind(time + 1, width, height, unit, compact);
        PaintWind(time, width, height, unit, compact);

        int pink = DraftPalette.Current.CloudSignal.ToArgb() & 0xffffff;
        for (int i = 0; i < count; i++) coverage[i] = (coverage[i] << 24) | pink;
        using var frame = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var data = frame.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, frame.PixelFormat);
        try { Marshal.Copy(coverage, 0, data.Scan0, count); }
        finally { frame.UnlockBits(data); }
        g.DrawImageUnscaled(frame, bounds.Location);
    }

    private void PaintWind(float time, int width, int height, float unit, bool compact)
    {
        const float lifetime = 0.79f;
        float exit = Math.Max(0, time - 0.83f);
        float dispersed = 2.45f * exit * exit;
        if (time - Wind[^1].Arrival + dispersed >= lifetime) return;
        float x0 = (width - 1) * 0.5f + (time - 0.52f) * (compact ? 2.3f : 3.7f) * unit;
        // The crown rises farther above the path origin than the base falls below it.
        float y0 = (height - 1) * 0.5f + (1.6f + MathF.Cos(time * MathF.Tau) * 0.55f) * unit;
        float angle = -0.05f * MathF.Sin(time * MathF.Tau - 0.9f);
        float cos = MathF.Cos(angle) * unit, sin = MathF.Sin(angle) * unit;
        foreach (var sample in Wind)
        {
            float age = time - sample.Arrival;
            if (age < 0) break;
            if (age + dispersed >= lifetime) continue;
            float opacity = sample.Opacity * Ease(age / 0.043f) * Ease((lifetime - age - dispersed) / 0.60f)
                * (1 - 0.16f * Ease(age / 0.20f));
            // Bring the outer ends inside a narrow gutter without clipping them.
            float along = sample.Point.X;
            if (compact) along /= MathF.Sqrt(1 + along * along / (20 * 20));
            float x = x0 + along * cos - sample.Point.Y * sin;
            float y = y0 + along * sin + sample.Point.Y * cos;
            float radius = (sample.Radius + (compact ? 0.30f : 0)) * unit;
            CoverWind(x, y, radius, opacity * 255, width, height);
        }
    }

    private void CoverWind(float cx, float cy, float radius, float alpha, int width, int height)
    {
        // Use one antialiased mask. Crossing an older part of the stroke must
        // not darken it a second time or leave an edge between the two passes.
        float r = radius + 0.5f;
        int left = Math.Max(0, (int)MathF.Ceiling(cx - r)), right = Math.Min(width - 1, (int)(cx + r));
        int top = Math.Max(0, (int)MathF.Ceiling(cy - r)), bottom = Math.Min(height - 1, (int)(cy + r));
        for (int y = top; y <= bottom; y++)
        {
            float dy = y - cy;
            for (int x = left; x <= right; x++)
            {
                int index = y * width + x;
                if (coverage[index] >= alpha) continue;
                float dx = x - cx;
                float amount = Math.Min(1, r - MathF.Sqrt(dx * dx + dy * dy));
                coverage[index] = Math.Max(coverage[index], (int)(alpha * amount + 0.5f));
            }
        }
    }

    private void DrawLocal(Graphics g, Color paper, bool compact, double phase)
    {
        var palette = DraftPalette.Current;
        Color ink = palette.Footer.LocalSignal;
        if (!palette.IsDark)
            ink = Color.FromArgb(Math.Max(0, (int)(255 - (255 - ink.R) * 1.4f)),
                Math.Max(0, (int)(255 - (255 - ink.G) * 1.4f)), Math.Max(0, (int)(255 - (255 - ink.B) * 1.4f)));
        var path = Local;
        using var pen = new Pen(DraftPalette.Blend(paper, ink, 0.74), 1.55f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawBezier(pen, 0, 3, -8, -5, -8, 7, 0, 3);
        g.DrawBezier(pen, 0, 3, 8, -1, 8, 11, 0, 3);

        // A faint wake moves continuously while the loop tightens.
        if (!compact)
        {
            pen.Color = DraftPalette.Blend(paper, ink, 0.43);
            pen.Width = 1.15f;
            float sway = (float)Math.Sin(phase);
            g.DrawBezier(pen, -24 + sway, -1, -21, 0, -19, -3, -16 + sway, -3);
            g.DrawBezier(pen, 16 - sway, 4, 19, 4, 21, 1, 24 - sway, 1);
        }

        float head = (float)(phase / Math.Tau % 1) * (path.Length + Tail);
        BuildRibbon(path, head - Tail, head, 1.45f);
        using var fill = new SolidBrush(ink);
        g.FillPolygon(fill, ribbon, FillMode.Winding);
    }

    private void BuildRibbon(PointF[] path, float start, float end, float width)
    {
        for (int i = 0; i <= Tail; i++)
        {
            float t = i / (float)Tail;
            float pos = Math.Clamp(start + (end - start) * t, 0, path.Length - 1.001f);
            int k = (int)pos;
            PointF a = path[k], b = path[k + 1];
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float x = a.X + (pos - k) * dx, y = a.Y + (pos - k) * dy;
            float r = width * MathF.Sin(t * MathF.PI) / Math.Max(0.01f, MathF.Sqrt(dx * dx + dy * dy));
            ribbon[i] = new PointF(x - dy * r, y + dx * r);
            ribbon[ribbon.Length - 1 - i] = new PointF(x + dy * r, y - dx * r);
        }
    }
}
