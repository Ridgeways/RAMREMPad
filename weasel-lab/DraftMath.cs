using System;
using System.Buffers;
using System.Collections.Generic;

// Absolute UTF-16 offsets, including both delimiters. End is exclusive.
internal readonly record struct DraftMathSpan(int Start, int End);

internal static class DraftMath
{
    private static readonly SearchValues<char> Boundaries = SearchValues.Create("$\\`\r\n");

    internal static List<DraftMathSpan> Parse(string document, IReadOnlyList<DraftCodeBlock> codeBlocks)
    {
        var spans = new List<DraftMathSpan>();
        if (document.AsSpan().IndexOfAny('$', '\\') < 0) return spans;

        int start = 0;
        for (int block = 0; block <= codeBlocks.Count; block++)
        {
            int end = block == codeBlocks.Count ? document.Length : codeBlocks[block].Start;
            Scan(document.AsSpan(start, end - start), start, spans);
            if (block < codeBlocks.Count) start = codeBlocks[block].End;
        }
        return spans;
    }

    private static void Scan(ReadOnlySpan<char> text, int offset, List<DraftMathSpan> spans)
    {
        for (int i = 0; i < text.Length;)
        {
            int ahead = text[i..].IndexOfAny('$', '\\', '`');
            if (ahead < 0) return;
            i += ahead;
            if (text[i] == '`')
            {
                i = SkipCode(text, i);
                continue;
            }
            if (i + 1 == text.Length) return;
            char next = text[i + 1];
            if (text[i] == '\\' && next is not ('(' or '['))
            {
                // Consume escapes in pairs, including escaped backslashes.
                i += 2;
                continue;
            }
            int width = text[i] == '$' && next != '$' ? 1 : 2;
            int end = FindEnd(text, i, width);
            if (end < 0) i += width;
            else
            {
                spans.Add(new DraftMathSpan(offset + i, offset + end));
                i = end;
            }
        }
    }

    private static int FindEnd(ReadOnlySpan<char> text, int start, int width)
    {
        int body = start + width;
        char opener = text[body - 1];
        bool display = width == 2 && opener != '(';
        if (width == 1 && char.IsWhiteSpace(text[body])) return -1;
        int line = body;
        for (int i = body; i < text.Length; i++)
        {
            int ahead = text[i..].IndexOfAny(Boundaries);
            if (ahead < 0) return -1;
            i += ahead;
            char c = text[i];
            if (c == '`') return -1;
            if (c is '\r' or '\n')
            {
                // An unfinished display must not swallow the next paragraph.
                if (!display || (line > body && text[line..i].Trim().IsEmpty)) return -1;
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                line = i + 1;
                continue;
            }
            if (c == '\\')
            {
                if (i + 1 == text.Length) return -1;
                char next = text[i + 1];
                if (next is '(' or '[') return -1;
                if (next is not (')' or ']'))
                {
                    if (next is not ('\r' or '\n')) i++;
                    continue;
                }
                if (!((opener == '(' && next == ')') || (opener == '[' && next == ']'))) return -1;
            }
            else
            {
                if (opener != '$') return -1;
                if (width == 2)
                {
                    if (i + 1 == text.Length || text[i + 1] != '$') return -1;
                    // Prefer a fresh $$x$$ at line start over closing a
                    // previous, unfinished display with its opening marker.
                    if (line > body && text[line..i].Trim().IsEmpty)
                    {
                        var rest = text[(i + 2)..];
                        int marker = rest.IndexOfAny('$', '\r', '\n');
                        if (marker > 0 && !char.IsWhiteSpace(rest[0]) && rest[marker..].StartsWith("$$")) return -1;
                    }
                }
                else
                {
                    // A closing dollar cannot start a new price. Also avoid
                    // joining a price to a formula after a list separator.
                    if (char.IsWhiteSpace(text[i - 1]) ||
                        (i + 1 < text.Length && char.IsDigit(text[i + 1]))) return -1;
                    if (char.IsDigit(text[body]) && text[i - 1] is ',' or ';' or '，' or '；' or '、' or '。') return -1;
                }
            }
            return text[body..i].Trim().IsEmpty ? -1 : i + width;
        }
        return -1;
    }

    internal static int SkipCode(ReadOnlySpan<char> text, int start)
    {
        int body = start + 1;
        while (body < text.Length && text[body] == '`') body++;
        for (int i = body; i < text.Length && text[i] is not ('\r' or '\n');)
        {
            if (text[i] != '`') { i++; continue; }
            int marker = i++;
            while (i < text.Length && text[i] == '`') i++;
            if (i - marker == body - start) return i;
        }
        return body;
    }

    internal static void Verify(Action<bool, string> require)
    {
        Check(@"🙂 $a$$b$ $$c$$\(d\)\[e\]", "$a$", "$b$", "$$c$$", @"\(d\)", @"\[e\]");
        Check("$$\r\na+b\r\n=c\r\n$$\n\\[\nx\n\\]", "$$\r\na+b\r\n=c\r\n$$", "\\[\nx\n\\]");
        Check(@"\$x\$ $5-$10 $20.50 $n+1$ $a\$b$ \\$c$", "$n+1$", @"$a\$b$", "$c$");
        Check("$5，$10，$x$ $2+2$ $$a$$$$b$$", "$x$", "$2+2$", "$$a$$", "$$b$$");
        Check("`$a$` ``b ` $c$ ``\n~~~\n$d$\n~~~\n$e$\n```\n$f$", "$e$");
        Check("$$\nx\n\n$y$\n\\(z\nq\\)\n$w$", "$y$", "$w$");
        Check("$$\nx\n$$y$$", "$$y$$");

        void Check(string source, params string[] expected)
        {
            var actual = Parse(source, DraftCodeBlock.Parse(source));
            require(actual.Count == expected.Length, "公式数量或代码区排除不正确");
            int from = 0;
            for (int i = 0; i < expected.Length; i++)
            {
                int start = source.IndexOf(expected[i], from, StringComparison.Ordinal);
                from = start + expected[i].Length;
                require(actual[i] == new DraftMathSpan(start, from), "公式源码范围或定界符不正确");
            }
        }
    }
}
