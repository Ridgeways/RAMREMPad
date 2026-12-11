using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text.RegularExpressions;

internal static class DraftCodeSyntax
{
    private const string CStyleComments = @"//[^\r\n]*|/\*[\s\S]*?(?:\*/|\z)";
    private const string PythonComments = @"#[^\r\n]*";
    private const string DoubleQuoted = """
        "(?:\\[^\r\n]|[^"\\\r\n])*"
        """;
    private const string SingleQuoted = """'(?:\\[^\r\n]|[^'\\\r\n])*'""";
    private const string JavascriptTemplate = """`(?:\\[\s\S]|[^`\\])*`""";
    private const string CSharpVerbatim = """
        @"(?:""|[^"])*"
        """;
    private const string PythonTripleQuoted = """"
        (?:'''[\s\S]*?'''|"""[\s\S]*?""")
        """";

    private static readonly Language CSharp = new(CStyleComments,
        CSharpVerbatim + "|" + DoubleQuoted + "|" + SingleQuoted,
        "abstract as async await base bool break byte case catch char checked class const continue decimal default delegate " +
        "do double else enum event explicit extern false finally fixed float for foreach from get global goto if implicit in " +
        "init int interface internal is lock long namespace new null object operator out override params partial private " +
        "protected public readonly record ref required return sbyte sealed set short sizeof stackalloc static string struct " +
        "switch this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while with yield");

    private static readonly Language Javascript = new(CStyleComments,
        DoubleQuoted + "|" + SingleQuoted + "|" + JavascriptTemplate,
        "abstract any as async await boolean break case catch class const constructor continue debugger declare default delete " +
        "do else enum export extends false finally for from function get if implements import in infer instanceof interface " +
        "keyof let namespace never new null number of override private protected public readonly return satisfies set static " +
        "string super switch this throw true try type typeof undefined unknown var void while with yield");

    private static readonly Language Python = new(PythonComments,
        PythonTripleQuoted + "|" + DoubleQuoted + "|" + SingleQuoted,
        "False None True and as assert async await break class continue def del elif else except finally for from global " +
        "if import in is lambda nonlocal not or pass raise return try while with yield");

    private static readonly Language Json = new(null, DoubleQuoted, "true false null");

    private sealed class Language
    {
        internal Regex Tokens { get; }
        internal HashSet<string> Keywords { get; }

        internal Language(string comments, string strings, string keywords)
        {
            const string number = @"(?:0[xX][0-9a-fA-F_]+|0[bB][01_]+|(?:[0-9][0-9_]*(?:\.[0-9_]*)?|\.[0-9][0-9_]*)(?:[eE][-+]?[0-9][0-9_]*)?)";
            string comment = comments == null ? "" : $"(?<comment>{comments})|";
            Tokens = new Regex($@"{comment}(?<literal>{strings})|(?<word>[$\p{{L}}_][$\w]*)|(?<number>{number})",
                RegexOptions.Compiled | RegexOptions.CultureInvariant);
            Keywords = new HashSet<string>(keywords.Split(' '), StringComparer.Ordinal);
        }
    }

    internal static IEnumerable<(int Start, int Length, Color Color)> Runs(string language, string document, int start, int end)
    {
        Language syntax = language?.Trim().ToLowerInvariant() switch
        {
            "cs" or "csharp" or "c#" => CSharp,
            "js" or "javascript" or "jsx" or "ts" or "typescript" or "tsx" => Javascript,
            "py" or "python" or "python3" => Python,
            "json" => Json,
            _ => null
        };
        if (syntax == null || start >= end) yield break;

        Color paper = DraftPalette.Current.CodeBlockPaper;
        bool dark = DraftPalette.Opposite(paper) == Color.White;
        Color Shade(int lightValue, int darkValue) => DraftPalette.Readable(
            Color.FromArgb(unchecked((int)0xFF000000) | (dark ? darkValue : lightValue)), paper, 4.5);
        Color comment = Shade(0x4F625A, 0xA2B3A7);
        Color literal = Shade(0x894017, 0xF4BB91);
        Color number = Shade(0x40612D, 0xB3D79E);
        Color keyword = Shade(0x574098, 0xC7B3F7);

        for (Match token = syntax.Tokens.Match(document, start, end - start); token.Success; token = token.NextMatch())
        {
            Color color = token.Groups["comment"].Success ? comment : token.Groups["literal"].Success ? literal :
                token.Groups["number"].Success ? number : syntax.Keywords.Contains(token.Value) ? keyword : Color.Empty;
            if (color.IsEmpty) continue;

            // Separate native paragraphs even when the comment or string spans several source lines.
            int tokenEnd = token.Index + token.Length;
            for (int line = token.Index; line < tokenEnd;)
            {
                int lineEnd = document.IndexOf('\n', line, tokenEnd - line);
                if (lineEnd < 0) lineEnd = tokenEnd;
                int textEnd = lineEnd > line && document[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
                if (textEnd > line) yield return (line, textEnd - line, color);
                line = lineEnd + 1;
            }
        }
    }
}
