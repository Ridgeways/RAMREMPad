using System;
using System.Drawing;
using System.Globalization;

internal sealed record DraftThemeSettings(string Preset = "default", string Background = "#F5F6F8",
    string Text = "#292E36", string Accent = "#8EBCF6")
{
    internal static readonly Color RemBlue = Color.FromArgb(142, 188, 246);
    // Keep the two intermediate hues independent of the selected paper preset.
    internal static readonly Color DefaultSentenceSignal = Color.FromArgb(241, 156, 235);
    internal static readonly Color DefaultBatchSignal = Color.FromArgb(172, 153, 246);
    public string AutoSentenceColor { get; init; }
    public string AutoBatchColor { get; init; }
    internal static readonly DraftThemeSettings Default = new();
    internal static readonly (string Id, string Name)[] Presets =
        { ("default", "素白"), ("warm", "暖纸"), ("dark", "深色"), ("custom", "自定义") };

    internal bool TryGetColors(out Color background, out Color text, out Color accent)
    {
        background = text = accent = Color.Empty;
        // Keep the custom swatches available when switching between built-in themes.
        if (Preset == "custom")
            return TryParseColor(Background, out background) && TryParseColor(Text, out text) && TryParseColor(Accent, out accent);
        (background, text, accent) = Preset switch
        {
            "default" => (Color.White, Color.FromArgb(32, 36, 42), RemBlue),
            "warm" => (Color.FromArgb(251, 246, 233), Color.FromArgb(58, 45, 36), RemBlue),
            "dark" => (Color.FromArgb(29, 34, 42), Color.FromArgb(232, 237, 243), RemBlue),
            _ => (Color.Empty, Color.Empty, Color.Empty)
        };
        return !background.IsEmpty;
    }

    internal static bool TryParseColor(string value, out Color color)
    {
        color = Color.Empty;
        ReadOnlySpan<char> hex = value.AsSpan().Trim();
        if (hex.Length == 7 && hex[0] == '#') hex = hex[1..];
        if (hex.Length != 6 || !int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
            return false;
        color = Color.FromArgb(unchecked((int)0xff000000) | rgb);
        return true;
    }
}

internal enum DraftReviewHighlight { Local, Cloud, AutoSentence, AutoBatch }

internal sealed class DraftPalette
{
    internal static DraftPalette Current { get; set; } = FromSettings(DraftThemeSettings.Default);
    private DraftPalette footer;
    internal DraftPalette Footer => LocalSignal == DraftThemeSettings.RemBlue ? this :
        (footer ??= new DraftPalette(Paper, Ink, DraftThemeSettings.RemBlue, AutoSentenceSignal, AutoBatchSignal, standard: false));

    internal Color Paper { get; }
    internal Color Ink { get; }
    internal Color Accent { get; }
    internal Color LocalSignal { get; }
    internal Color SecondaryInk { get; }
    internal Color SourcePaper { get; }
    internal Color SourceInk { get; }
    internal Color Chrome { get; }
    internal Color TabStrip { get; }
    internal Color Sidebar { get; }
    internal Color Rule { get; }
    internal Color Hover { get; }
    internal Color Selected { get; }
    internal Color SelectedInk { get; }
    internal Color Segment { get; }
    internal Color ToggleOff { get; }
    internal Color OnLocalSignal { get; }
    internal Color Border { get; }
    internal Color PopupPaper { get; }
    internal Color PopupEdge { get; }
    internal Color CandidateBorder { get; }
    internal Color StylePaper { get; }
    internal Color CodePaper { get; }
    internal Color CodeInk { get; }
    internal Color CodeBlockPaper { get; }
    internal Color QuoteInk { get; }
    internal Color LinkInk { get; }
    internal Color Highlight { get; }
    internal Color CloudPaper { get; }
    internal Color CloudSelected { get; }
    internal Color AutoSentenceSignal { get; }
    internal Color AutoBatchSignal { get; }
    internal Color AutoSentenceSelected { get; }
    internal Color AutoBatchSelected { get; }
    internal Color LocalReviewPaper { get; }
    internal Color LocalReviewSelected { get; }
    internal Color LocalReviewEmphasis { get; }
    internal Color CloudSelectedInk { get; }
    internal Color CloudEmphasis { get; }
    internal Color CloudEmphasisInk { get; }
    internal Color CloudFocus { get; }
    internal Color CloudSignal { get; } = Color.FromArgb(251, 161, 180);
    internal Color CloudBorder { get; }
    internal Color CopiedInk { get; }
    internal Color CopiedPaper { get; }
    internal Color QuietIcon { get; }
    internal Color NavigationMark { get; }
    internal Color DestructiveInk { get; }
    internal bool IsDark { get; }

    internal Color ReviewBackground(DraftReviewHighlight kind) => kind switch
    {
        DraftReviewHighlight.Local => LocalReviewSelected,
        DraftReviewHighlight.AutoSentence => AutoSentenceSelected,
        DraftReviewHighlight.AutoBatch => AutoBatchSelected,
        _ => CloudSelected
    };

    private DraftPalette(Color paper, Color ink, Color accent, Color sentence, Color batch, bool standard)
    {
        Paper = paper;
        Ink = ink;
        IsDark = Luminance(paper) < 0.24;
        LocalSignal = accent;
        // Labels keep the theme's text colour. Colour the surface and the
        // focus indicator separately, including on custom low-contrast themes.
        Selected = Blend(paper, LocalSignal, IsDark ? 0.23 : 0.30);
        SelectedInk = Readable(Ink, Selected, 4.5);
        Accent = ReadableAccent(LocalSignal, Paper, Selected);
        Chrome = standard ? Rgb(250, 251, 252) : Blend(paper, ink, IsDark ? 0.045 : 0.035);
        TabStrip = standard ? Rgb(243, 245, 248) : Chrome;
        Sidebar = standard ? Rgb(247, 248, 250) : Chrome;
        SourcePaper = standard ? Rgb(252, 252, 253) : Blend(paper, accent, 0.07);
        SourceInk = standard ? Rgb(56, 62, 70) : Readable(Blend(ink, accent, 0.2), SourcePaper, 4.5);
        SecondaryInk = standard ? Rgb(86, 94, 103) : Readable(Blend(ink, paper, IsDark ? 0.22 : 0.31), Chrome, 4.5);
        Rule = standard ? Rgb(224, 228, 233) : Blend(Chrome, ink, IsDark ? 0.14 : 0.12);
        Hover = Blend(paper, LocalSignal, IsDark ? 0.15 : 0.17);
        Segment = Blend(Chrome, LocalSignal, 0.08);
        ToggleOff = standard ? Rgb(212, 217, 224) : Blend(Chrome, ink, IsDark ? 0.23 : 0.18);
        OnLocalSignal = InkOnSignal(LocalSignal);
        Border = standard ? Rgb(210, 216, 224) : Blend(Chrome, ink, IsDark ? 0.26 : 0.23);
        PopupPaper = standard ? Color.White : Blend(paper, ink, 0.025);
        PopupEdge = standard ? Rgb(214, 219, 226) : Border;
        CandidateBorder = standard ? Rgb(205, 213, 223) : Border;
        StylePaper = standard ? Rgb(244, 246, 248) : Blend(PopupPaper, Accent, 0.08);
        CodePaper = Blend(Paper, Ink, IsDark ? 0.14 : 0.065);
        CodeInk = Readable(Blend(Ink, Paper, IsDark ? 0.12 : 0.22), CodePaper, 4.5);
        CodeBlockPaper = Blend(Paper, Ink, IsDark ? 0.10 : 0.045);
        QuoteInk = standard ? Rgb(85, 96, 108) : SecondaryInk;
        LinkInk = Accent;
        Highlight = standard ? Rgb(255, 241, 194) : Blend(Paper, Rgb(236, 184, 73), IsDark ? 0.25 : 0.32);
        Color cloudBase = IsDark ? Paper : Neutral(Paper);
        CloudPaper = Blend(IsDark ? PopupPaper : Neutral(PopupPaper), CloudSignal, IsDark ? 0.10 : 0.13);
        CloudSelected = Blend(cloudBase, CloudSignal, IsDark ? 0.24 : 0.30);
        AutoSentenceSignal = sentence;
        AutoBatchSignal = batch;
        AutoSentenceSelected = Blend(cloudBase, sentence, IsDark ? 0.28 : 0.34);
        AutoBatchSelected = Blend(cloudBase, batch, IsDark ? 0.28 : 0.34);
        LocalReviewPaper = Blend(IsDark ? PopupPaper : Neutral(PopupPaper), DraftThemeSettings.RemBlue, IsDark ? 0.10 : 0.13);
        LocalReviewSelected = Blend(cloudBase, DraftThemeSettings.RemBlue, IsDark ? 0.24 : 0.30);
        LocalReviewEmphasis = Blend(cloudBase, DraftThemeSettings.RemBlue, IsDark ? 0.34 : 0.52);
        CloudSelectedInk = Readable(Ink, CloudSelected, 4.5);
        CloudEmphasis = Blend(cloudBase, CloudSignal, IsDark ? 0.34 : 0.52);
        CloudEmphasisInk = Readable(Ink, CloudEmphasis, 4.5);
        CloudFocus = Readable(IsDark ? CloudSignal : Rgb(205, 62, 92), CloudSelected, 3.0);
        CloudBorder = Blend(CloudPaper, CloudSignal, IsDark ? 0.22 : 0.42);
        CopiedInk = Accent;
        CopiedPaper = Blend(Paper, LocalSignal, IsDark ? 0.17 : 0.22);
        QuietIcon = standard ? Rgb(102, 113, 125) : SecondaryInk;
        NavigationMark = standard ? Rgb(157, 175, 197) : Blend(Paper, Accent, 0.60);
        DestructiveInk = standard ? Rgb(153, 56, 49) : Readable(IsDark ? Rgb(241, 158, 148) : Rgb(153, 56, 49), PopupPaper, 4.5);
    }

    internal static DraftPalette FromSettings(DraftThemeSettings settings)
    {
        if (settings == null || !settings.TryGetColors(out Color paper, out Color ink, out Color accent))
        {
            settings = DraftThemeSettings.Default;
            settings.TryGetColors(out paper, out ink, out accent);
        }
        if (!DraftThemeSettings.TryParseColor(settings.AutoSentenceColor, out Color sentence))
            sentence = DraftThemeSettings.DefaultSentenceSignal;
        if (!DraftThemeSettings.TryParseColor(settings.AutoBatchColor, out Color batch))
            batch = DraftThemeSettings.DefaultBatchSignal;
        return new DraftPalette(paper, ink, accent, sentence, batch, settings.Preset == "default");
    }

    private static Color Rgb(int r, int g, int b) => Color.FromArgb(r, g, b);

    private static Color Neutral(Color color)
    {
        int level = (int)Math.Round(0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B);
        return Rgb(level, level, level);
    }

    internal static Color Blend(Color from, Color to, double amount)
    {
        int Mix(int a, int b) => (int)Math.Round(a + (b - a) * amount);
        return Rgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    private static double Luminance(Color color)
    {
        double Linear(byte value)
        {
            double component = value / 255.0;
            return component <= 0.04045 ? component / 12.92 : Math.Pow((component + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    internal static Color Opposite(Color color) => Luminance(color) > 0.179 ? Color.Black : Color.White;

    internal Color InkOnSignal(Color fill)
    {
        // A light button still needs dark text on a dark theme. Prefer the
        // theme's existing dark/light pair before adjusting for contrast.
        bool useDarkText = Opposite(fill) == Color.Black;
        return Readable(useDarkText == IsDark ? Paper : Ink, fill, 4.5);
    }

    private static Color ReadableAccent(Color signal, Color surface, Color selected)
    {
        double primary = Luminance(surface);
        double tinted = Luminance(selected);
        bool onDark = primary <= 0.179;
        Color limiting = onDark == (tinted >= primary) ? selected : surface;
        return Readable(signal, limiting, 4.5);
    }

    internal static Color Readable(Color ink, Color paper, double ratio)
    {
        double surface = Luminance(paper) + 0.05;
        for (int step = 0; step <= 10; step++)
        {
            Color candidate = Blend(ink, Opposite(paper), step / 10.0);
            double foreground = Luminance(candidate) + 0.05;
            if (Math.Max(surface, foreground) / Math.Min(surface, foreground) >= ratio) return candidate;
        }
        return Opposite(paper);
    }
}
