using System;
using System.Collections.Generic;

internal readonly record struct DraftCodeBlock(int Start, int BodyStart, int BodyEnd, int End,
    string Language, char Marker, int FenceLength, bool IsClosed)
{
    internal static List<DraftCodeBlock> Parse(string source)
    {
        var blocks = new List<DraftCodeBlock>();
        if (source.IndexOf("```", StringComparison.Ordinal) < 0 && source.IndexOf("~~~", StringComparison.Ordinal) < 0)
            return blocks;

        DraftCodeBlock? open = null;
        for (int start = 0; start < source.Length;)
        {
            int newline = source.IndexOf('\n', start);
            int end = newline < 0 ? source.Length : newline;
            int next = newline < 0 ? end : end + 1;
            var line = source.AsSpan(start, end - start);
            int indent = 0;
            while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
            if (indent <= 3 && line.Length - indent >= 3 && line[indent] is '`' or '~')
            {
                char marker = line[indent];
                int after = indent + 1;
                while (after < line.Length && line[after] == marker) after++;
                int width = after - indent;
                var info = line[after..].Trim();
                if (open is { } block)
                {
                    if (marker == block.Marker && width >= block.FenceLength && info.IsEmpty)
                    {
                        blocks.Add(block with { BodyEnd = start, End = end, IsClosed = true });
                        open = null;
                    }
                }
                else if (width >= 3 && (marker != '`' || !info.Contains('`')))
                {
                    int languageLength = 0;
                    while (languageLength < info.Length && !char.IsWhiteSpace(info[languageLength])) languageLength++;
                    open = new DraftCodeBlock(start, next, source.Length, source.Length,
                        info[..languageLength].ToString(), marker, width, false);
                }
            }
            start = next;
        }
        if (open.HasValue) blocks.Add(open.Value);
        return blocks;
    }

    internal static int Find(IReadOnlyList<DraftCodeBlock> blocks, int position)
    {
        int index = FirstEndingAfter(blocks, position);
        return index < blocks.Count && blocks[index].Start <= position ? index : -1;
    }

    internal static int FirstEndingAfter(IReadOnlyList<DraftCodeBlock> blocks, int position)
    {
        int low = 0, high = blocks.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (blocks[middle].End <= position) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}
