using System;
using System.Text;

internal static class TrialCloudTarget
{
    private const char Placeholder = '□';
    private const string WidePlaceholder = "🟥";

    public static string Mask(TrialCloudRequest request, out int[] offsets)
    {
        string text = request.Text;
        int pinyinCount = request.Pinyin.Length;
        offsets = request.CodeOffsets ?? InferOffsets(text, pinyinCount);
        if (offsets.Length != pinyinCount)
            throw new ArgumentException("拼音和标注没有逐字对齐。", nameof(request));

        char[] masked = null;
        int previousEnd = 0;
        for (int i = 0; i < offsets.Length; i++)
        {
            int offset = offsets[i];
            if (offset < previousEnd || offset >= text.Length ||
                !Rune.TryGetRuneAt(text, offset, out Rune rune) || !HanText.IsHan(rune.Value))
                throw new ArgumentException("拼音没有与目标汉字对齐。", nameof(request));

            previousEnd = offset + rune.Utf16SequenceLength;
            masked ??= text.ToCharArray();
            if (rune.Utf16SequenceLength == 1) masked[offset] = Placeholder;
            else WidePlaceholder.AsSpan().CopyTo(masked.AsSpan(offset, rune.Utf16SequenceLength));
        }
        return masked == null ? text : new string(masked);
    }

    public static bool ContainsUnfilledSlots(string original, string replacement)
    {
        if (replacement == null) return false;
        return Count(replacement, Placeholder) > Count(original, Placeholder) ||
            Count(replacement, char.ConvertToUtf32(WidePlaceholder, 0)) > Count(original, char.ConvertToUtf32(WidePlaceholder, 0));

        static int Count(string text, int marker)
        {
            int count = 0;
            foreach (Rune rune in text.EnumerateRunes())
                if (rune.Value == marker) count++;
            return count;
        }
    }

    private static int[] InferOffsets(string text, int pinyinCount)
    {
        var offsets = new int[pinyinCount];
        int index = 0, offset = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (HanText.IsHan(rune.Value))
            {
                if (index == pinyinCount)
                    throw new ArgumentException("拼音不足以定位每个待重选汉字。");
                offsets[index++] = offset;
            }
            offset += rune.Utf16SequenceLength;
        }
        if (index != pinyinCount)
            throw new ArgumentException("拼音和目标汉字没有逐个对齐。");
        return offsets;
    }
}
