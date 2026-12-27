using System;
using System.Text;

// The TSF field check is the first line of defence. These local tests catch
// common credentials composed as ordinary prose. They cannot tell a
// normal word from a password, so they never grant permission to send text.
internal sealed class ApplicationInputPrivacy
{

    // Keep these literal tests bounded to the input under consideration.
    // Test spans directly so linking needs no regex setup or retained runners.
    private static bool Field(ReadOnlySpan<char> s, string label, bool chinese = false)
    {
        if (!s.StartsWith(label, chinese ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) return false;
        var end = s[label.Length..].TrimStart();
        return end.IsEmpty || end[0] is ':' or '=' || chinese && end[0] is '为' or '是';
    }

    private static bool ChineseField(ReadOnlySpan<char> s) => s[0] switch
    {
        '密' => Field(s, "密码", true) || Field(s, "密钥", true),
        '口' => Field(s, "口令", true),
        '验' => Field(s, "验证码", true),
        '动' => Field(s, "动态码", true),
        '校' => Field(s, "校验码", true),
        '私' => Field(s, "私钥", true),
        '安' => Field(s, "安全码", true),
        '助' => Field(s, "助记词", true),
        '访' => Field(s, "访问令牌", true),
        '恢' => Field(s, "恢复码", true),
        '取' => Field(s, "取件码", true),
        '门' => Field(s, "门禁码", true),
        '身' => Field(s, "身份证", true) || Field(s, "身份证号", true),
        '手' => Field(s, "手机号", true),
        '银' => Field(s, "银行卡号", true),
        '家' => s.StartsWith("家庭住址"),
        '收' => s.StartsWith("收货地址") || Field(s, "收件地址", true),
        '病' => s.StartsWith("病历上") || Field(s, "病历号", true),
        '寄' => s.StartsWith("寄到"),
        '我' => s.StartsWith("我家住") || s.StartsWith("我确诊") || s.StartsWith("我的身份证") ||
            s.StartsWith("我的银行卡") || s.StartsWith("我的手机号"),
        _ => false
    };

    private static bool TokenChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-';

    private static bool Contact(ReadOnlySpan<char> domain)
    {
        for (int i = 0; i < domain.Length; i++)
        {
            char c = domain[i];
            if (c == '.' && i > 0 && i + 2 < domain.Length &&
                char.IsAsciiLetter(domain[i + 1]) && char.IsAsciiLetter(domain[i + 2])) return true;
            if (c is not ('.' or '-') && !char.IsAsciiLetterOrDigit(c)) break;
        }
        return false;
    }

    private static bool Digits(ReadOnlySpan<char> s, int count)
    {
        if (s.Length < count) return false;
        for (int i = 0; i < count; i++) if (!char.IsAsciiDigit(s[i])) return false;
        return true;
    }

    private static ReadOnlySpan<char> SkipSeparator(ReadOnlySpan<char> s) =>
        !s.IsEmpty && s[0] is '-' or ' ' ? s[1..] : s;

    private static bool Number(ReadOnlySpan<char> s)
    {
        int length = 1;
        while (length < s.Length && char.IsAsciiDigit(s[length])) length++;
        // One-time codes and identifiers, then grouped cards and phone numbers.
        if (length is 6 or 8 or >= 12 and <= 19) return true;
        if (length == 4 && s.Length >= 19 && s[4] is '-' or ' ' && s[9] is '-' or ' ' && s[14] is '-' or ' ' &&
            Digits(s[5..], 4) && Digits(s[10..], 4) && Digits(s[15..], 4) &&
            (s.Length == 19 || !char.IsAsciiDigit(s[19]))) return true;
        // A '+' before the country code is already a non-digit boundary.
        if (s.StartsWith("86")) s = SkipSeparator(s[2..]);
        if (s.Length < 11 || s[0] != '1' || s[1] is < '3' or > '9' || !char.IsAsciiDigit(s[2])) return false;
        s = SkipSeparator(s[3..]);
        if (!Digits(s, 4)) return false;
        s = SkipSeparator(s[4..]);
        return Digits(s, 4) && (s.Length == 4 || !char.IsAsciiDigit(s[4]));
    }

    private static bool CompoundField(ReadOnlySpan<char> s, string first, string second)
    {
        if (!s.StartsWith(first, StringComparison.OrdinalIgnoreCase)) return false;
        int i = first.Length;
        while (i < s.Length && (s[i] is '_' or '-' || char.IsWhiteSpace(s[i]))) i++;
        return Field(s[i..], second);
    }

    private static bool Credential(ReadOnlySpan<char> s, char previous)
    {
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        char first = char.ToLowerInvariant(s[0]);
        // Field labels allow a preceding digit. Token prefixes require a non-alphanumeric boundary.
        if (first switch
        {
            'p' => Field(s, "pass") || Field(s, "password") || Field(s, "passcode") ||
                Field(s, "passwd") || Field(s, "pwd") || Field(s, "pin"),
            's' => Field(s, "secret"),
            'o' => Field(s, "otp"),
            'a' => Field(s, "authorization") || CompoundField(s, "api", "key") || CompoundField(s, "access", "token"),
            _ => false
        }) return true;
        if (char.IsAsciiDigit(previous)) return false;
        if (first == 'b' && s.Length > 7 && s.StartsWith("bearer", ignoreCase))
            return char.IsWhiteSpace(s[6]) && !s[7..].TrimStart().IsEmpty;
        if (first == '-' && s.StartsWith("-----BEGIN ", ignoreCase))
        {
            int end = s.IndexOfAny('\r', '\n');
            return (end < 0 ? s : s[..end]).Contains("PRIVATE KEY", ignoreCase);
        }
        int prefix = first switch
        {
            's' when s.StartsWith("sk-", ignoreCase) => 3,
            'g' when s.StartsWith("github_pat_", ignoreCase) => 11,
            'g' when s.Length >= 4 && s.StartsWith("gh", ignoreCase) &&
                "pousr".Contains(char.ToLowerInvariant(s[2])) && s[3] == '_' => 4,
            'a' when s.StartsWith("AKIA", ignoreCase) => 4,
            _ => 0
        };
        if (prefix == 0 || s.Length < prefix + 8) return false;
        for (int i = prefix; i < prefix + 8; i++) if (!TokenChar(s[i])) return false;
        return true;
    }

    // Warm the common branches when opting in, before the first commit.
    internal ApplicationInputPrivacy() => _ = Suspect("密码管理器 1 a@b");

    internal bool Suspect(string text) => SuspectSpan(text.AsSpan());

    private bool SuspectSpan(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return false;
        foreach (char value in text)
        {
            if (char.IsAscii(value) || value is >= '\u4e00' and <= '\u9fff' or '，' or '。' or '！' or '？' or '、') continue;
            // Normalize full-width and compatibility characters before matching.
            try { text = text.ToString().Normalize(NormalizationForm.FormKC).AsSpan(); }
            catch (ArgumentException) { return true; }
            break;
        }
        int run = 0, segments = 0;
        char previous = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c >= '\u4e00' && ChineseField(text[i..]) ||
                c == '@' && i != 0 && previous != '@' && !char.IsWhiteSpace(previous) && Contact(text[(i + 1)..]) ||
                char.IsAsciiDigit(c) && !char.IsAsciiDigit(previous) && Number(text[i..]) ||
                (char.IsAsciiLetter(c) || c == '-') && !char.IsAsciiLetter(previous) && Credential(text[i..], previous))
                return true;
            if (TokenChar(c))
            {
                if (++run >= 24 || segments >= 2 && run >= 8) return true;
            }
            else
            {
                // Three token pieces of length 10+, 10+, 8+ separated by dots.
                segments = c == '.' && run >= 10 ? segments + 1 : 0;
                run = 0;
            }
            previous = c;
        }
        // A stand-alone mixed token in a normal edit field may be a password
        // even without an explicit label. No values are logged.
        bool upper = false, lower = false, number = false, symbol = false;
        var token = text.Trim();
        foreach (char c in token)
        {
            if (c is '，' or '！' or '？') { symbol = true; continue; }
            if (!char.IsAscii(c) || char.IsWhiteSpace(c)) return false;
            if (char.IsAsciiLetterUpper(c)) upper = true;
            else if (char.IsAsciiLetterLower(c)) lower = true;
            else if (char.IsAsciiDigit(c)) number = true;
            else symbol = true;
        }
        return number && !(upper || lower || symbol) && token.Length is >= 4 and <= 8 ||
            token.Length >= 8 && (lower || upper) && (number && (symbol || lower && upper) || symbol && lower && upper);
    }

    // A sequence of plain Han characters without any possible label cannot
    // match a code or contact pattern. Unknown scripts still use normalization.
    private static bool NeedsScan(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (c is '，' or '。' or '！' or '？' or '、') continue;
            if (c is < '\u4e00' or > '\u9fff' or '密' or '口' or '验' or '动' or '校' or '私' or '安' or '助'
                or '访' or '恢' or '取' or '门' or '身' or '手' or '银' or '家' or '收' or '病' or '寄' or '我') return true;
        }
        return false;
    }

    internal bool Omit(ReadOnlySpan<char> previous, int runStart, int at, string text, bool raw)
    {
        if (raw) return true;
        int from = Math.Max(runStart, at - 96);
        if (from < at && char.IsLowSurrogate(previous[from])) from++;
        var before = previous[from..at];
        if (!NeedsScan(text) && !NeedsScan(before)) return false;
        if (Suspect(text)) return true;
        if (before.IsEmpty) return false;
        int size = before.Length + text.Length;
        if (size > 256) return Suspect(string.Concat(before, text.AsSpan()));
        Span<char> joined = stackalloc char[size];
        before.CopyTo(joined);
        text.AsSpan().CopyTo(joined[before.Length..]);
        return SuspectSpan(joined);
    }
}
