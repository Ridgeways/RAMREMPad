using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Text;
using System.Windows.Forms;

public sealed partial class TrialDocumentEditor
{
    internal DraftImageLibrary ImageLibrary { get; set; }
    // RichEdit owns the undo stack, which can restore an old image link even
    // after a save. Hold those copies until this document is closed.
    internal HashSet<string> ImageHistory { get; } = new();
    private sealed record ImageLine(string Id, int End, Size Size);
    private readonly Dictionary<int, ImageLine> imageLines = new();
    private readonly Dictionary<string, Bitmap> imageBitmaps = new();
    private readonly Dictionary<string, Size> imageSizes = new();
    private (int Width, int Dpi, float Zoom) imageLayout;

    private void ClearImageBitmaps()
    {
        foreach (var bitmap in imageBitmaps.Values) bitmap.Dispose();
        imageBitmaps.Clear();
    }

    private Bitmap ImageBitmap(string id)
    {
        if (imageBitmaps.TryGetValue(id, out var bitmap)) return bitmap;
        bitmap = ImageLibrary.Preview(id);
        if (bitmap == null) return null;
        // Keep full-resolution data on disk and only bounded previews in memory.
        while (imageBitmaps.Count >= 24 ||
            imageBitmaps.Values.Sum(item => item.Width * item.Height) + bitmap.Width * bitmap.Height > 6_000_000)
        {
            var oldest = imageBitmaps.First();
            imageBitmaps.Remove(oldest.Key);
            oldest.Value.Dispose();
        }
        imageBitmaps.Add(id, bitmap);
        return bitmap;
    }

    private void ReadImageLines(string text)
    {
        imageLines.Clear();
        if (ImageLibrary == null) return;
        ImageHistory.UnionWith(ImageLibrary.References(text));
        if (IsRendered)
        {
            foreach (var (start, end) in DraftImageText.Ranges(text))
            {
                if ((start > 0 && text[start - 1] != '\n') || (end < text.Length && text[end] != '\n') ||
                    !ImageLibrary.TryPath(text.AsSpan(start, end - start), out string id, out _) ||
                    IsCodeBlockPosition(start) || InMath(start) || InTable(start)) continue;
                if (!imageSizes.TryGetValue(id, out var size))
                {
                    imageSizes[id] = size = ImageBitmap(id)?.Size ?? Size.Empty;
                }
                imageLines[start] = new ImageLine(id, end, size);
            }
        }
        if (imageLines.Count == 0)
        {
            ClearImageBitmaps();
            imageSizes.Clear();
        }
        imageLayout = (ImageWidth, DeviceDpi, ZoomFactor);
    }

    private int ImageInset => (int)Math.Round(EditorMargin(ZoomFactor) * ZoomFactor);
    private int ImageWidth => Math.Max(1, NativeTextClientWidth - previewMargin - 2 * ImageInset);

    private Size DisplaySize(Size size)
    {
        if (size.IsEmpty) return new Size(Math.Min(ImageWidth, CodePixels(200)), WritingLineHeight);
        double scale = Math.Min(1, Math.Min((double)ImageWidth / size.Width, (double)CodePixels(520) / size.Height));
        return new Size(Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
    }

    private int ImageSpacing(int line)
    {
        if (!IsRendered || !imageLines.TryGetValue(line, out var image)) return 0;
        int height = DisplaySize(image.Size).Height + 2 * CodePixels(7);
        return (int)Math.Ceiling(Math.Max(WritingLineHeight, height) * 1440.0 / (DeviceDpi * ZoomFactor));
    }

    private void ResizeImageLines()
    {
        if (formatting || !IsRendered || imageLines.Count == 0 || TextLength != lastDocument.Length ||
            imageLayout == (ImageWidth, DeviceDpi, ZoomFactor)) return;
        imageLayout = (ImageWidth, DeviceDpi, ZoomFactor);
        WithFormattingPaused(SelectionStart, SelectionLength, () =>
        {
            foreach (var (line, image) in imageLines) SpaceParagraphs(lastDocument, line, image.End);
        });
    }

    private void PaintImageLine(Graphics g, Brush paper, ImageLine image, int line, int selected, int length)
    {
        int top = GetPositionFromSourceIndex(line).Y, bottom = AfterBlockLine(image.End);
        if (bottom <= top) return;
        int left = ImageInset, right = left + ImageWidth;
        var size = DisplaySize(image.Size);
        var rect = new Rectangle(left + (right - left - size.Width) / 2, top + (bottom - top - size.Height) / 2,
            size.Width, size.Height);
        bool highlighted = length != 0 && selected < image.End && selected + length > line;
        var state = g.Save();
        try
        {
            g.IntersectClip(new Rectangle(left, top, right - left, bottom - top));
            g.FillRectangle(paper, left, top, right - left, bottom - top);
            if (!image.Size.IsEmpty && ImageBitmap(image.Id) is { } bitmap)
            {
                if (size == bitmap.Size) g.DrawImageUnscaled(bitmap, rect.Location);
                else
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bitmap, rect, 0, 0, bitmap.Width, bitmap.Height, GraphicsUnit.Pixel);
                }
            }
            else
            {
                TextRenderer.DrawText(g, "图片无法读取", Font, rect, SecondaryInk, TextFormatFlags.HorizontalCenter |
                    TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping);
            }
            if (highlighted)
            {
                using var border = new Pen(DraftPalette.Current.LocalSignal, CodePixels(2)) { Alignment = PenAlignment.Inset };
                g.DrawRectangle(border, rect);
            }
        }
        finally { g.Restore(state); }
    }

    internal bool DeleteImage(bool backward)
    {
        if (ReadOnly || !IsRendered || imageLines.Count == 0 || TextLength != lastDocument.Length) return false;
        int start = SelectionStart, end = start + SelectionLength;
        foreach (var (line, image) in imageLines)
        {
            bool hit = end > start ? start == line && end == image.End :
                backward ? start == image.End || start == image.End + 1 :
                start == line || start == line - 1;
            if (!hit) continue;
            int after = Math.Min(image.End + 1, lastDocument.Length);
            ReplaceSourceRange(line, after - line, "");
            return true;
        }
        return false;
    }

    private string ImagePathsForCopy(string source)
    {
        if (ImageLibrary == null || !source.Contains(DraftImageText.Prefix)) return source;
        StringBuilder output = null;
        int from = 0;
        foreach (var (start, end) in DraftImageText.Ranges(source))
        {
            if (!ImageLibrary.TryPath(source.AsSpan(start, end - start), out _, out string path)) continue;
            (output ??= new StringBuilder(source.Length)).Append(source, from, start - from).Append(path);
            from = end;
        }
        return output?.Append(source, from, source.Length - from).ToString() ?? source;
    }
}
