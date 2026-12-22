using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// The Search UI and its candidate have to be in the same window stack.
// Reuse the existing layout, glyphs, palette and selection callbacks. Only
// opaque candidate pixels go to this TSF view. No editor or screen capture.
public sealed partial class CandidatePopup
{
    private (int Revision, bool CaretVisible, Rectangle[] Cells, Action<int> Choose) sentFrame;

    partial void ClearSearchFrame() => sentFrame = default;

    internal sealed class SearchFrame : IDisposable
    {
        internal const int Header = 24;
        internal readonly byte[] Buffer;
        internal readonly int Length;

        internal SearchFrame(Rectangle bounds, int radius, int revision)
        {
            Length = Header + bounds.Width * bounds.Height * 4;
            Buffer = ArrayPool<byte>.Shared.Rent(Length);
            Write(0, bounds.X);
            Write(4, bounds.Y);
            Write(8, bounds.Width);
            Write(12, bounds.Height);
            Write(16, radius);
            Write(20, revision);
            void Write(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(Buffer.AsSpan(offset), value);
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(Buffer, clearArray: true);
    }

    internal SearchFrame RenderSearch(int seen)
    {
        if (owner is not Floating { ClientPainted: true } floating || current == null || disposed) return null;
        if (lastTrayCaret != floating.Caret) Draw(current);
        // A blink changes only the pixels. Keep the revision stable so it
        // cannot invalidate a click that began on the same candidate.
        if ((frameRevision == seen && sentFrame.CaretVisible == trayHeader.CaretVisible) ||
            surface.Width is <= 0 or > 4096 || surface.Height is <= 0 or > 4096 ||
            surface.Width * surface.Height > 4096 * 1024) return null;
        using var bitmap = new Bitmap(surface.Width, surface.Height, PixelFormat.Format32bppRgb);
        var cells = new Rectangle[current.Candidates.Length];
        using (var canvas = Graphics.FromImage(bitmap))
        {
            canvas.Clear(surface.BackColor);
            surface.PaintFrame(canvas);
            canvas.SetClip(trayViewport.Bounds);
            void PaintCell(TrayCell cell)
            {
                int x = trayViewport.Left + cell.Left, y = trayViewport.Top + cell.Top;
                if (!trayViewport.Bounds.IntersectsWith(new Rectangle(x, y, cell.Width, cell.Height))) return;
                // DirectWrite binds to the bitmap DC, which ignores the GDI+
                // transform and clip. Keep colour glyphs in their own cell.
                if (EmojiText.HasEmoji(cell.Text))
                {
                    using var tile = new Bitmap(cell.Width, cell.Height, PixelFormat.Format32bppRgb);
                    using (var local = Graphics.FromImage(tile))
                    {
                        local.Clear(surface.BackColor);
                        cell.PaintFrame(local);
                    }
                    canvas.DrawImageUnscaled(tile, x, y);
                    return;
                }
                var state = canvas.Save();
                canvas.TranslateTransform(x, y);
                canvas.IntersectClip(cell.ClientRectangle);
                cell.PaintFrame(canvas);
                canvas.Restore(state);
            }
            if (current.Preedit.Length != 0) PaintCell(trayHeader);
            for (int i = 0; i < cells.Length; ++i)
            {
                PaintCell(trayChoices[i]);
                var bounds = trayChoices[i].Bounds;
                bounds.Offset(trayViewport.Location);
                cells[i] = Rectangle.Intersect(trayViewport.Bounds, bounds);
            }
        }
        var data = bitmap.LockBits(surface.ClientRectangle, ImageLockMode.ReadOnly, bitmap.PixelFormat);
        try
        {
            if (data.Stride != bitmap.Width * 4) return null;
            var frame = new SearchFrame(new Rectangle(owner.Location, bitmap.Size), surface.Radius, frameRevision);
            Marshal.Copy(data.Scan0, frame.Buffer, SearchFrame.Header, frame.Length - SearchFrame.Header);
            // REM may finish between two view updates. Preserve the hit map
            // and the exact entries that the user has actually been shown.
            sentFrame = (frameRevision, trayHeader.CaretVisible, cells, current.Choose);
            return frame;
        }
        finally { bitmap.UnlockBits(data); }
    }

    internal void PickSearch(int revision, Point point)
    {
        // A newer *delivered* frame invalidates an old click. The captured
        // callback also checks that the underlying spelling still matches.
        if (owner is not Floating { ClientPainted: true } || current == null || disposed ||
            sentFrame.Cells == null || revision != sentFrame.Revision) return;
        for (int i = 0; i < sentFrame.Cells.Length; ++i)
        {
            if (!sentFrame.Cells[i].Contains(point)) continue;
            sentFrame.Choose?.Invoke(i);
            return;
        }
    }
}
