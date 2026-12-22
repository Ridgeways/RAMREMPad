using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

internal sealed class DraftReviewMotion
{
    internal const int CloudWidth = 48;
    internal const int LocalWidth = 62;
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
        // The gutter can be just eight physical pixels wide. Reserve a pixel on each side.
        float fit = local ? bounds.Width / (compact ? 29f : LocalWidth)
            : compact ? (bounds.Width - 3) / 45f : bounds.Width / (float)CloudWidth;
        float unit = Math.Min(fit, bounds.Height / 24f);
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

    private readonly record struct WindSample(PointF Point, float Draw, float Crest, float Fade,
        float Taper, float FrontDuration, float TailDuration);

    private static readonly WindSample[] Wind = SampleWind();
    private int[] coverage = Array.Empty<int>();

    private static float Ease(float t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    // The narrow gust crosses the space between the outgoing and incoming traces.
    private static readonly PointF[] Gust = Trace(new(0f, 0.52f),
        (111, new(0.165f, 0.52f), new(0.285f, 2.22f), new(0.47f, 2.22f)),
        (141, new(0.722f, 2.22f), new(0.776f, -2.75f), new(1f, -2.75f)));

    private static WindSample[] SampleWind()
    {
        // One fixed trajectory. Follow the base, trace the cloud, return along
        // the same base and sweep out to the right. Nothing reverses or pivots.
        var left = new PointF(-8.6f, 6.5f);
        var bend = (22, new PointF(-14.3f, 4.6f), new PointF(-12, 6.32f), left);
        var bottom = (32, new PointF(-3, 6.8f), new PointF(3, 6.8f), new PointF(8.8f, 6.5f));
        var path = Trace(new(-22f, 5.5f),
            (36, new(-15.5f, 4.5f), new(-14.7f, 6.17f), left),
            bottom,
            (22, new(12, 6.33f), new(14.2f, 4.4f), new(14.2f, 1.6f)),
            (22, new(14.2f, -1.4f), new(11.7f, -3.9f), new(8.1f, -3.3f)),
            (46, new(5.6f, -10.9f), new(-5.5f, -9.9f), new(-7.2f, -2.9f)),
            (24, new(-11.3f, -3.7f), new(-14.3f, -1.2f), new(-14.3f, 1.9f)),
            bend, bottom,
            (36, new(15.1f, 6.16f), new(17.68f, 0.9f), new(22.25f, 0.8f)));

        // Measure distance once so neither speed nor fading changes at a Bézier join.
        var distances = new float[path.Length];
        for (int i = 1; i < path.Length; i++)
        {
            float dx = path[i].X - path[i - 1].X, dy = path[i].Y - path[i - 1].Y;
            distances[i] = distances[i - 1] + MathF.Sqrt(dx * dx + dy * dy);
        }
        var root = new PointF(8.8f, 6.5f);
        float offset = distances[Array.IndexOf(path, root)];
        float perimeter = distances[Array.LastIndexOf(path, root)] - offset;
        int steps = (int)MathF.Ceiling(distances[^1] / 0.16f);
        var samples = new WindSample[steps + 1];
        // s = 0 at the right foot, s = 1 back at the same point after a full
        // turn. Times outside [0,1] continue across the animation boundary.
        static float DrawAt(float s)
        {
            if (s < 0) return s * 0.481f - 0.033f - 0.447f * Math.Min(0, s + 0.239f);
            if (s >= 1) return 0.567f + (s - 1) * 0.608f + 0.117f * Ease((s - 1) / 0.086f);
            return -0.033f + 0.267f * s + 0.055f * Ease(s / 0.108f) + 0.278f * Ease((s - 0.76f) / 0.24f);
        }

        int segment = 1;
        for (int i = 0; i <= steps; i++)
        {
            float distance = ((float)i / steps) * distances[^1];
            float s = (distance - offset) / perimeter;
            while (distances[segment] < distance) segment++;
            float t = (distance - distances[segment - 1]) / (distances[segment] - distances[segment - 1]);
            PointF a = path[segment - 1], b = path[segment];
            var point = new PointF(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y));

            // Fade the first pass only when the second has reached it. Keep
            // the crest separate from both fades so it never cuts a white gap.
            float draw = DrawAt(s);
            float crest = 0.050f + (s < 0 ? 0.56f : 0.754f) * s;
            float fade = s < 0 ? DrawAt(s + 1) + 0.066f :
                0.633f + 0.281f * s - 0.035f * Ease((s - 0.36f) / 0.26f) * Ease((0.86f - s) / 0.215f);
            fade += 0.044f * Ease((s - 0.65f) / 0.089f) * Ease((1.087f - s) / 0.124f);
            fade -= 0.195f * Ease((-s - 0.226f) / 0.061f);
            float taper = Ease(distance / 8.5f) * Ease((distances[^1] - distance) / 9f);
            float frontDuration = 0.057f + 0.058f * Ease((s - 0.752f) / 0.151f) * Ease((1.145f - s) / 0.094f);
            float tailDuration = 0.103f - 0.040f * Ease((s - 1) / 0.17f);
            samples[i] = new WindSample(point, draw, crest, fade, taper, frontDuration, tailDuration);
        }
        return samples;
    }

    private void DrawWind(Graphics g, Rectangle bounds, float unit, bool compact, double phase)
    {
        int width = bounds.Width, height = bounds.Height, count = width * height;
        if (coverage.Length < count) coverage = new int[count];
        else Array.Clear(coverage, 0, count);

        // Start with a recognizable cloud, even for very short requests.
        float time = (float)((phase / Math.Tau + 0.29) % 1);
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
        float x0 = (width - 1) * 0.5f;
        float y0 = (height - 1) * 0.5f + 0.72f * unit;
        float stretch = compact ? 1.36f : 1;
        foreach (ref readonly var sample in Wind.AsSpan())
        {
            float now = time + MathF.Ceiling(sample.Draw - time);
            float front = Ease((now - sample.Draw) / sample.FrontDuration);
            float tail = 1 - Ease((now - sample.Fade) / sample.TailDuration);
            float shine = Ease(1 - Math.Abs(now - sample.Crest) / 0.181f);
            float opacity = sample.Taper * front * tail * (0.6f + 0.40f * shine);
            if (opacity <= 0) continue;
            float radius = (0.27f + 0.78f * sample.Taper + (compact ? 0.30f : 0)) * unit;
            float x = x0 + sample.Point.X * unit;
            float y = y0 + sample.Point.Y * unit * stretch;
            if (compact) radius = Math.Max(0.49f, radius);
            CoverWind(x, y, radius, opacity * 255, width, height);
        }

        // The small gutter has room for the main stroke only.
        if (compact) return;
        float clock = time < 0.47f ? time + 1 : time;
        if (clock < 0.88f || clock >= 1.088f) return;
        foreach (var wave in Gust)
        {
            float u = wave.X;
            float t = clock - 0.880f - 0.121f * u;
            float pressure = Ease(t / 0.026f) * (1 - Ease((t - 0.004f) / 0.083f));
            float rim = Ease(u / 0.154f) * Ease((1 - u) / 0.128f);
            float alpha = pressure * rim;
            if (alpha <= 0) continue;
            float x = x0 + (u - 0.5f) * 43f * unit;
            CoverWind(x, y0 + wave.Y * unit, (0.28f + 0.47f * alpha) * unit, 236f * alpha, width, height);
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
