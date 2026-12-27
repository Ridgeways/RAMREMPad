using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

// Coordinates always refer to the original Markdown. Find image boundaries
// before taking a short context or splitting a selection into model requests.
internal static class DraftImageText
{
    internal const string Prefix = "![图片](<";
    internal const string Suffix = ">)";
    internal static string Markdown(string path) => Prefix + path.Replace('\\', '/') + Suffix;

    private static readonly ConditionalWeakTable<string, List<(int Start, int End)>> cache = new();
    internal static IReadOnlyList<(int Start, int End)> Ranges(string text) => cache.GetValue(text, Parse);

    internal static bool MayContainImage(ReadOnlySpan<char> text) => text.Contains("![", StringComparison.Ordinal) ||
        text.Contains("images", StringComparison.OrdinalIgnoreCase) || text.Contains("data:image/", StringComparison.OrdinalIgnoreCase);

    // An unlinked application can supply only a short, already clipped
    // context. A copied PNG address may have lost its entire directory.
    internal static bool ContainsImageFragment(string context)
    {
        if (Ranges(context).Count > 0) return true;
        int digits = 0;
        for (int i = 0; i < context.Length; i++)
        {
            if (char.IsAsciiHexDigit(context[i])) { digits++; continue; }
            if (digits >= 16 && context.AsSpan(i).StartsWith(".png", StringComparison.OrdinalIgnoreCase)) return true;
            digits = 0;
        }
        return false;
    }

    internal static bool Intersects(string text, int start, int end)
    {
        foreach (var span in Ranges(text))
        {
            if (span.Start >= end) break;
            if (span.End > start) return true;
        }
        return false;
    }

    // A window wholly inside a path is empty. From either side keep only the
    // contiguous prose beside the target, so offsets and stable prefixes agree.
    internal static void Clip(string text, ref int start, ref int end, bool before)
    {
        foreach (var span in Ranges(text))
        {
            if (span.Start >= end) break;
            if (span.End <= start) continue;
            if (before) start = Math.Min(end, span.End);
            else { end = Math.Max(start, span.Start); break; }
        }
    }

    private static List<(int Start, int End)> Parse(string text)
    {
        var result = new List<(int, int)>();
        if (!MayContainImage(text)) return result;
        for (int start = 0; start < text.Length;)
        {
            int end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            int pos = start, count = result.Count;
            while (pos < end)
            {
                int image = text.IndexOf("![", pos, end - pos, StringComparison.Ordinal);
                int stop = image < 0 ? end : image;
                var plain = text.AsSpan(pos, stop - pos);
                if (plain.Contains("data:image/", StringComparison.OrdinalIgnoreCase) ||
                    plain.Contains("/images/", StringComparison.OrdinalIgnoreCase) ||
                    plain.Contains(@"\images\", StringComparison.OrdinalIgnoreCase))
                {
                    // A pasted plain path may contain spaces. Don't infer a
                    // drive or user name from an already truncated fragment.
                    result.RemoveRange(count, result.Count - count);
                    result.Add((start, end));
                    break;
                }
                if (image < 0) break;
                int close = text.IndexOf(']', image + 2, end - image - 2);
                if (close < 0) { result.Add((image, end)); break; }
                pos = close + 1;
                if (pos == end || text[pos] != '(') continue;
                int depth = 1;
                bool angle = false;
                while (++pos < end)
                {
                    char c = text[pos];
                    if (c == '\\' && pos + 1 < end) { pos++; continue; }
                    if (c == '<') angle = true;
                    else if (c == '>') angle = false;
                    else if (!angle && c == '(') depth++;
                    else if (!angle && c == ')' && --depth == 0) { pos++; break; }
                }
                result.Add((image, pos));
            }
            start = end + 1;
        }
        return result;
    }
}
