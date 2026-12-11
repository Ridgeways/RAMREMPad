using System.Text;

internal static class HanText
{
    internal static bool TryHanOffsets(string text, int count, out int[] offsets)
    {
        offsets = null;
        if (string.IsNullOrEmpty(text) || text.Length < count || text.Length > count * 2)
            return false;

        var positions = new int[count + 1];
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            if (!Rune.TryGetRuneAt(text, offset, out Rune rune) || !IsHan(rune.Value))
                return false;
            offset += rune.Utf16SequenceLength;
            positions[i + 1] = offset;
        }
        if (offset != text.Length)
            return false;
        offsets = positions;
        return true;
    }

    internal static bool IsHan(int value) => value is 0x3007
        or (>= 0x3400 and <= 0x4DBF) or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF)
        or (>= 0x20000 and <= 0x2FA1F) or (>= 0x30000 and <= 0x323AF);
}
