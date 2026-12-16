using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

// The cloud is always legible. Only a short length of the ribbon travels,
// entering from the left, tracing the contour, tying a bow and drifting away.
internal sealed class DraftReviewMotion
{
    private const int Tail = 48;
    private readonly PointF[] ribbon = new PointF[2 * (Tail + 1)];
    private static readonly PointF[] Cloud = MakePath(true);
    private static readonly PointF[] Local = MakePath(false);

    private static PointF[] MakePath(bool cloud)
    {
        var line = new List<PointF> { new(-27, 3) };
        void Curve(int steps, float x1, float y1, float x2, float y2, float x3, float y3)
        {
            PointF a = line[^1];
            for (int i = 1; i <= steps; i++)
            {
                float t = (float)i / steps, u = 1 - t;
                float p = u * u * u, q = 3 * u * u * t, r = 3 * u * t * t, s = t * t * t;
                line.Add(new PointF(p * a.X + q * x1 + r * x2 + s * x3,
                    p * a.Y + q * y1 + r * y2 + s * y3));
            }
        }
        if (cloud)
        {
            Curve(24, -20, 3, -17, 6, -7, 6);
            Curve(16, -14, 6, -14, -4, -6, -3.5f);
            Curve(25, -4, -11.5f, 6, -11, 8, -3);
            Curve(16, 14, -3, 14, 6, 7, 6);
            Curve(9, 3, 6, 2, 5, 0, 3);
        }
        else Curve(35, -19, -5, -11, -5, 0, 3);
        Curve(17, -8, -5, -8, 7, 0, 3);
        Curve(17, 8, -1, 8, 11, 0, 3);
        Curve(8, -3, 0, -1, -1, 2, -0.5f);
        Curve(32, 11, 3, 17, 1, 27, -3);
        return line.ToArray();
    }

    internal void Draw(Graphics g, Rectangle bounds, Color paper, bool compact, bool local, double phase)
    {
        var palette = DraftPalette.Current;
        Color ink = local ? palette.Footer.LocalSignal : palette.CloudSignal;
        if (!palette.IsDark)
            ink = Color.FromArgb(Math.Max(0, (int)(255 - (255 - ink.R) * 1.4f)),
                Math.Max(0, (int)(255 - (255 - ink.G) * 1.4f)), Math.Max(0, (int)(255 - (255 - ink.B) * 1.4f)));
        float unit = Math.Min(bounds.Width / (compact ? 29f : 62f), bounds.Height / 24f);
        if (unit <= 0) return;
        var state = g.Save();
        g.SetClip(bounds, CombineMode.Intersect);
        g.TranslateTransform(bounds.Left + bounds.Width * 0.5f, bounds.Top + bounds.Height * 0.5f);
        g.ScaleTransform(unit, unit);
        var path = local ? Local : Cloud;
        using var pen = new Pen(DraftPalette.Blend(paper, ink, 0.74), 1.55f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round };
        if (!local)
        {
            g.DrawBezier(pen, -7, 6, -14, 6, -14, -4, -6, -3.5f);
            g.DrawBezier(pen, -6, -3.5f, -4, -11.5f, 6, -11, 8, -3);
            g.DrawBezier(pen, 8, -3, 14, -3, 14, 6, 7, 6);
            g.DrawLine(pen, -7, 6, 7, 6);
        }
        else
        {
            g.DrawBezier(pen, 0, 3, -8, -5, -8, 7, 0, 3);
            g.DrawBezier(pen, 0, 3, 8, -1, 8, 11, 0, 3);
        }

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
        for (int i = 0; i <= Tail; i++)
        {
            float t = i / (float)Tail;
            float pos = Math.Clamp(head - Tail + i, 0, path.Length - 1.001f);
            int k = (int)pos;
            PointF a = path[k], b = path[k + 1];
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float x = a.X + (pos - k) * dx, y = a.Y + (pos - k) * dy;
            float r = 1.45f * MathF.Sin(t * MathF.PI) / Math.Max(0.01f, MathF.Sqrt(dx * dx + dy * dy));
            ribbon[i] = new PointF(x - dy * r, y + dx * r);
            ribbon[ribbon.Length - 1 - i] = new PointF(x + dy * r, y - dx * r);
        }
        using var fill = new SolidBrush(ink);
        g.FillPolygon(fill, ribbon, FillMode.Winding);
        g.Restore(state);
    }
}
