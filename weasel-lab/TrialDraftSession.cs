using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// The draft stores character offsets in the source, independently of the active view.
internal sealed class TrialDraftSession : IDisposable
{
    internal sealed record Paragraph(long Id, int Start, int Length)
    {
        public int End => Start + Length;
    }

    [Flags]
    internal enum Selection { None = 0, Number = 1, Pointer = 2, Shape = 4, Review = 8 }

    internal sealed record Code(int Start, int Length, string Keys, Selection Choice, string Pinyin, string Scheme)
    {
        public int End => Start + Length;
        public bool Locked => Choice != Selection.None;
    }

    internal readonly record struct ProposalChange(int Offset, int Length, string Replacement);

    internal sealed class Review
    {
        public bool Automatic;
        public bool RequestedWhileComposing;
        public int Start;
        public int Length;
        public bool Stale;
        private string proposal, proposalSource;
        private List<ProposalChange> changes;
        public bool PreviewHidden;
        public string Proposal { get => proposal; set { proposal = value; changes = null; PreviewHidden = false; } }
        public string ProposalSource { get => proposalSource; set { proposalSource = value; changes = null; } }

        // Reuse the grapheme alignment used when accepting the suggestion.
        // Offsets stay relative as surrounding edits move the sentence.
        internal IReadOnlyList<ProposalChange> ProposalChanges
        {
            get
            {
                if (changes == null)
                {
                    changes = new();
                    if (proposal != null && proposalSource != null)
                        AppliedProposalDiff(proposalSource, proposal, Array.Empty<Code>(), changes);
                }
                return changes;
            }
        }
        public long ProposalSequence;
        public string BeforeEdit;
        public Code[] BeforeEditCodes;
        public List<(int Start, int Length)> Highlights = new();
        public CancellationTokenSource Request;
        public int End => Start + Length;
    }

    private static readonly Regex BlankLines = new(@"\n(?:[ \t]*\n)+");
    private static readonly Regex PinyinSeparator = new(@"[\s'·]+");
    private static readonly Regex PinyinSyllable = new(@"^[a-züêāáǎàēéěèīíǐìōóǒòūúǔùǖǘǚǜńňǹḿ]+[0-57-9]?$");
    private static readonly Regex InlineAuxiliaryPreview = new(@"[ \t]*/[ \t]*[a-z]{0,2}(?=$|[\s'·])");
    private readonly List<Code> codes = new();
    private long nextParagraphId;
    private long? selectionAnchor;

    public string Text { get; private set; } = "";
    public List<Paragraph> Paragraphs { get; private set; } = new();
    internal IReadOnlyList<DraftCodeBlock> CodeBlocks { get; private set; } = Array.Empty<DraftCodeBlock>();
    public HashSet<long> Selected { get; } = new();
    public List<Review> Reviews { get; } = new();
    internal DraftAutoQueue AutoQueue { get; } = new();

    public void Update(string text, int editStart = -1, int removed = -1, Review applying = null,
        IReadOnlyDictionary<long, int> paragraphPositions = null)
    {
        if (text == Text) return;
        int inserted = text.Length - Text.Length + removed;
        if (!FitsEdit(text, editStart, removed, inserted))
        {
            editStart = 0;
            while (editStart < Text.Length && editStart < text.Length && Text[editStart] == text[editStart])
                editStart++;
            int suffix = 0;
            while (suffix < Text.Length - editStart && suffix < text.Length - editStart &&
                   Text[Text.Length - 1 - suffix] == text[text.Length - 1 - suffix]) suffix++;
            removed = Text.Length - editStart - suffix;
            inserted = text.Length - editStart - suffix;
        }

        int oldEnd = editStart + removed;
        int delta = inserted - removed;
        AutoQueue.Edit(editStart, removed, inserted);
        for (int i = codes.Count - 1; i >= 0; i--)
        {
            Code code = codes[i];
            if (code.End <= editStart) continue;
            if (code.Start >= oldEnd) codes[i] = code with { Start = code.Start + delta };
            else codes.RemoveAt(i);
        }

        foreach (Review review in Reviews)
        {
            if (review == applying)
            {
                review.Length += delta;
                continue;
            }
            if (review.End <= editStart) continue;
            if (review.Start >= oldEnd)
            {
                review.Start += delta;
                continue;
            }
            int from = Math.Min(review.Start, editStart);
            int to = review.End > oldEnd ? review.End + delta : editStart + inserted;
            review.Start = from;
            review.Length = to - from;
            review.Stale = true;
            if (review.Automatic) review.Request?.Cancel();
            review.Highlights.Clear();
            review.BeforeEdit = null;
            review.BeforeEditCodes = null;
        }

        Text = text;
        UpdateParagraphs(editStart, oldEnd, delta, paragraphPositions);
    }

    private bool FitsEdit(string text, int start, int removed, int inserted) =>
        start >= 0 && removed >= 0 && inserted >= 0 && start <= Text.Length - removed &&
        start <= text.Length - inserted && Text.AsSpan(0, start).SequenceEqual(text.AsSpan(0, start)) &&
        Text.AsSpan(start + removed).SequenceEqual(text.AsSpan(start + inserted));

    private void UpdateParagraphs(int editStart, int oldEnd, int delta, IReadOnlyDictionary<long, int> paragraphPositions)
    {
        var spans = new List<Paragraph>();
        CodeBlocks = DraftCodeBlock.Parse(Text);
        int start = 0;
        foreach (var block in CodeBlocks)
        {
            AddProse(start, block.Start);
            spans.Add(new Paragraph(0, block.Start, block.End - block.Start));
            start = block.End;
        }
        AddProse(start, Text.Length);

        foreach (Paragraph previous in Paragraphs)
        {
            int point = previous.Start;
            if (paragraphPositions != null && paragraphPositions.TryGetValue(previous.Id, out int copied)) point = copied;
            else if (point >= oldEnd) point += delta;
            else if (point >= editStart && previous.End > oldEnd) point = oldEnd + delta;
            else if (point >= editStart)
            {
                // A replacement at a paragraph's own location keeps its identity.
                if (oldEnd + delta == editStart) continue;
                point = editStart;
            }
            int index = spans.FindIndex(paragraph => point >= paragraph.Start && point < paragraph.End);
            if (index >= 0 && spans[index].Id == 0) spans[index] = spans[index] with { Id = previous.Id };
        }
        for (int i = 0; i < spans.Count; i++)
            if (spans[i].Id == 0) spans[i] = spans[i] with { Id = ++nextParagraphId };
        Paragraphs = spans;
        var liveIds = spans.Select(paragraph => paragraph.Id).ToHashSet();
        Selected.IntersectWith(liveIds);
        if (selectionAnchor is long anchor && !liveIds.Contains(anchor)) selectionAnchor = null;

        void AddProse(int first, int last)
        {
            int afterGap = first;
            foreach (var gap in BlankLines.EnumerateMatches(Text.AsSpan(first, last - first)))
            {
                AddSpan(afterGap, first + gap.Index);
                afterGap = first + gap.Index + gap.Length;
            }
            AddSpan(afterGap, last);
        }

        void AddSpan(int first, int last)
        {
            while (first < last && Text[first] == '\n') first++;
            while (last > first && Text[last - 1] == '\n') last--;
            if (!Text.AsSpan(first, last - first).IsWhiteSpace())
                spans.Add(new Paragraph(0, first, last - first));
        }
    }

    public Paragraph AtCaret(int caret) => Paragraphs.FirstOrDefault(paragraph =>
        caret >= paragraph.Start && caret <= paragraph.End);

    public void SelectParagraphs(long id, bool extend, bool additive, long? activeId)
    {
        int target = Paragraphs.FindIndex(paragraph => paragraph.Id == id);
        if (target < 0) return;

        if (!extend)
        {
            selectionAnchor = id;
            if (!additive) Selected.Clear();
            if (!additive || !Selected.Remove(id)) Selected.Add(id);
            return;
        }

        int anchor = Paragraphs.FindIndex(paragraph => paragraph.Id == (selectionAnchor ?? activeId ?? id));
        if (anchor < 0) anchor = target;
        selectionAnchor = Paragraphs[anchor].Id;
        if (!additive) Selected.Clear();
        for (int index = Math.Min(anchor, target); index <= Math.Max(anchor, target); index++)
            Selected.Add(Paragraphs[index].Id);
    }

    internal void SweepParagraphs(int from, int to, bool select)
    {
        if ((uint)from >= (uint)Paragraphs.Count || (uint)to >= (uint)Paragraphs.Count) return;
        for (int i = Math.Min(from, to); i <= Math.Max(from, to); i++)
        {
            long id = Paragraphs[i].Id;
            if (select) Selected.Add(id);
            else Selected.Remove(id);
        }
        selectionAnchor = Paragraphs[to].Id;
    }

    internal static void VerifyParagraphSelection(Action<bool, string> require)
    {
        using var sample = new TrialDraftSession();
        sample.Update("甲\n\n乙\n\n丙\n\n丁\n\n戊");
        long[] ids = sample.Paragraphs.Select(paragraph => paragraph.Id).ToArray();

        sample.SweepParagraphs(0, 0, true);
        sample.SweepParagraphs(4, 1, true);
        sample.SweepParagraphs(1, 3, true);
        require(sample.Selected.SetEquals(ids), "连续划选跳过了段落或重复翻转");
        sample.SweepParagraphs(2, 4, false);
        sample.SweepParagraphs(4, 3, false);
        require(sample.Selected.SetEquals(ids[..2]), "划过已选段时没有按区间取消");

        Select(0, extend: false, additive: false);
        Select(4, extend: false, additive: true);
        require(sample.Selected.SetEquals(new[] { ids[0], ids[4] }), "Ctrl 点击未保留其他已选段");
        Select(4, extend: false, additive: true);
        require(sample.Selected.SetEquals(new[] { ids[0] }), "Ctrl 点击未取消已选段");
        Select(2, extend: true, additive: false);
        require(sample.Selected.SetEquals(ids[2..]), "Shift 点击未替换为从锚点开始的范围");
        Select(0, extend: false, additive: true);
        Select(1, extend: true, additive: true);
        require(sample.Selected.SetEquals(ids), "Ctrl+Shift 未把区间加入已有选择");
        Select(2, extend: false, additive: false);
        require(sample.Selected.SetEquals(new[] { ids[2] }), "普通点击未改为单选");

        sample.Update("新增\n\n" + sample.Text, 0, 0);
        Select(0, extend: true, additive: false);
        require(sample.Selected.SetEquals(ids[..3]), "前方插入段落后范围锚点失效");
        Paragraph removed = sample.Paragraphs.Single(paragraph => paragraph.Id == ids[2]);
        int removedLength = removed.Length + 2;
        sample.Update(sample.Text.Remove(removed.Start, removedLength), removed.Start, removedLength);
        Select(4, extend: true, additive: false);
        require(sample.Selected.SetEquals(new[] { ids[3], ids[4] }), "锚点段删除后未回退到正在编辑的段落");

        void Select(int index, bool extend, bool additive) =>
            sample.SelectParagraphs(ids[index], extend, additive, ids[3]);
    }

    public void RecordCommit(int start, string text, string keys, Selection choice, string preedit, string scheme = RimeLab.XiaoheSchema)
    {
        if (string.IsNullOrEmpty(keys)) return;
        int shape = RimeLab.AuxiliaryShapeStart(keys, scheme);
        int preeditShape = shape >= 0 ? RimeLab.AuxiliaryShapeStart(preedit, scheme) : -1;
        if (preeditShape >= 0) preedit = preedit[..preeditShape];
        bool inlineAuxiliary = RimeLab.UsesInlineAuxiliary(keys, scheme);
        if (inlineAuxiliary && preedit != null) preedit = InlineAuxiliaryPreview.Replace(preedit, "");
        string[] pinyin = string.IsNullOrWhiteSpace(preedit) ? Array.Empty<string>() : PinyinSeparator.Split(preedit.Trim());
        bool fullPinyin = scheme == RimeLab.FullPinyinSchema;
        int phoneticEnd = shape < 0 ? keys.Length : shape;
        var syllables = new List<(string Keys, bool HasInlineShape)>();
        for (int index = 0; index < phoneticEnd;)
        {
            if (keys[index] == '\'' || (inlineAuxiliary && keys[index] is (' ' or '`'))) { index++; continue; }
            int length;
            if (fullPinyin)
            {
                if (syllables.Count >= pinyin.Length) return;
                length = PinyinKeyLength(keys.AsSpan(index), pinyin[syllables.Count]);
                if (length == 0) return;
            }
            else
            {
                if (index + 1 >= phoneticEnd || !RimeLab.IsDoublePinyinSyllable(keys.AsSpan(index, 2), scheme)) return;
                length = 2;
            }
            if (index + length < phoneticEnd && keys[index + length] is ('0' or '7' or '8' or '9')) length++;
            int inlineLength = inlineAuxiliary
                ? RimeLab.XiaoheInlineAuxiliaryLength(keys.AsSpan(index + length, phoneticEnd - index - length)) : 0;
            length += inlineLength;
            syllables.Add((keys.Substring(index, length), inlineLength == 3));
            index += length;
        }
        if (syllables.Count == 0) return;
        if (shape >= 0)
        {
            var last = syllables[^1];
            syllables[^1] = (last.Keys + keys[shape..], last.HasInlineShape);
            if (shape + 1 < keys.Length && char.IsAsciiLetterLower(keys[shape + 1])) choice |= Selection.Shape;
        }
        int end = text.Length;
        while (end > 0 && (char.IsPunctuation(text[end - 1]) || char.IsWhiteSpace(text[end - 1]))) end--;
        if (!HanText.TryHanOffsets(text[..end], syllables.Count, out int[] offsets)) return;
        bool aligned = pinyin.Length >= syllables.Count && pinyin.Take(syllables.Count).All(PinyinSyllable.IsMatch);
        codes.RemoveAll(code => code.Start >= start && code.End <= start + end);
        for (int i = 0; i + 1 < offsets.Length; i++)
        {
            var (syllable, hasInlineShape) = syllables[i];
            codes.Add(new Code(start + offsets[i], offsets[i + 1] - offsets[i], syllable,
                hasInlineShape ? choice | Selection.Shape : choice, aligned ? pinyin[i] : null, scheme));
        }
    }

    internal static void VerifyInlineAuxiliaryMetadata(RimeLab lab, Action<bool, string> require)
    {
        using var sample = new TrialDraftSession();
        const string text = "上网课。";
        const string keys = "uhwh9/qbke";
        require(RimeLab.UsesInlineAuxiliary(keys, RimeLab.XiaoheSchema) &&
            !RimeLab.UsesInlineAuxiliary("/symbols", RimeLab.XiaoheSchema) &&
            !RimeLab.UsesInlineAuxiliary("https://example.org", RimeLab.XiaoheSchema) &&
            !RimeLab.UsesInlineAuxiliary("ve;qc/qb", RimeLab.XiaoheSchema) &&
            !RimeLab.UsesInlineAuxiliary(keys, RimeLab.FullPinyinSchema), "斜杠标点、网址或后辅筛误识别为间接辅码");
        sample.Update(text);
        sample.RecordCommit(0, text, keys, Selection.None, "shang wang9/qb ke");
        Code[] recorded = sample.CodesFor(0, text.Length);
        require(recorded.Select(code => (code.Keys, code.Choice)).SequenceEqual(new[]
        {
            ("uh", Selection.None), ("wh9/qb", Selection.Shape), ("ke", Selection.None)
        }), "间接辅码未与单字上屏键序对齐");
        require(recorded.Select(code => lab.CloudPinyin(code.Keys, code.Scheme, code.Pinyin))
            .SequenceEqual(new[] { "shang", "wang3", "ke" }), "间接辅码干扰了改句拼音");
        require(lab.CurrentInputScheme == RimeLab.XiaoheSchema && lab.MatchesInlineAuxiliary(keys, "上网课") &&
            !lab.MatchesInlineAuxiliary(keys, "上往课") && !lab.MatchesInlineAuxiliary(keys, "网上课") &&
            !lab.MatchesInlineAuxiliary(keys, "上网"), "本地候选越过了间接辅码或字符边界");
    }

    private static int PinyinKeyLength(ReadOnlySpan<char> keys, string syllable)
    {
        if (!PinyinSyllable.IsMatch(syllable)) return 0;
        var spelling = new StringBuilder(syllable.Length);
        foreach (char character in syllable.Normalize(NormalizationForm.FormD))
        {
            if (character is >= 'a' and <= 'z') spelling.Append(character);
            else if (character == '\u0308' && spelling.Length > 0 && spelling[^1] == 'u') spelling[^1] = 'v';
        }
        if (spelling.Length > keys.Length) return 0;
        for (int i = 0; i < spelling.Length; i++)
            if (keys[i] != spelling[i] && !(spelling[i] == 'v' && keys[i] == 'u')) return 0;
        return spelling.Length;
    }

    public Code[] CodesFor(int start, int length) => codes
        .Where(item => item.Start >= start && item.End <= start + length).OrderBy(item => item.Start).ToArray();

    public void RestoreCodes(int start, IEnumerable<Code> relative) =>
        codes.AddRange(relative.Select(code => code with { Start = start + code.Start }));

    internal static (Code[] Codes, List<(int Start, int Length)> Highlights) AppliedProposalDiff(
        string original, string replacement, Code[] relativeCodes, List<ProposalChange> preview = null)
    {
        int[] before = [.. StringInfo.ParseCombiningCharacters(original), original.Length];
        int[] after = [.. StringInfo.ParseCombiningCharacters(replacement), replacement.Length];
        int beforeCount = before.Length - 1;
        int afterCount = after.Length - 1;
        int prefix = 0;
        while (prefix < Math.Min(beforeCount, afterCount) && Same(prefix, prefix)) prefix++;
        int suffix = 0;
        while (prefix + suffix < Math.Min(beforeCount, afterCount) &&
            Same(beforeCount - suffix - 1, afterCount - suffix - 1)) suffix++;

        var unchanged = new List<(int Before, int After, int Length)>();
        if (prefix > 0) unchanged.Add((0, 0, prefix));
        MatchInterior(beforeCount - prefix - suffix, afterCount - prefix - suffix);
        if (suffix > 0) unchanged.Add((beforeCount - suffix, afterCount - suffix, suffix));

        var kept = new List<Code>();
        var changes = new List<(int Start, int Length)>();
        int beforePosition = 0;
        int afterPosition = 0;
        int codeIndex = 0;
        foreach (var span in unchanged)
        {
            MarkGap(span.Before, span.After);
            beforePosition = span.Before + span.Length;
            afterPosition = span.After + span.Length;
            int delta = after[span.After] - before[span.Before];
            while (codeIndex < relativeCodes.Length && relativeCodes[codeIndex].Start < before[beforePosition])
            {
                Code code = relativeCodes[codeIndex++];
                if (code.Start >= before[span.Before] && code.End <= before[beforePosition])
                    kept.Add(code with { Start = code.Start + delta });
            }
        }
        MarkGap(beforeCount, afterCount);

        var highlights = new List<(int Start, int Length)>();
        foreach (var change in changes.OrderBy(change => change.Start))
        {
            if (highlights.Count > 0 && highlights[^1].Start + highlights[^1].Length >= change.Start)
            {
                var previous = highlights[^1];
                highlights[^1] = (previous.Start, Math.Max(previous.Length, change.Start + change.Length - previous.Start));
            }
            else highlights.Add(change);
        }
        return (kept.ToArray(), highlights);

        bool Same(int i, int j) => original.AsSpan(before[i], before[i + 1] - before[i])
            .SequenceEqual(replacement.AsSpan(after[j], after[j + 1] - after[j]));

        void MatchInterior(int oldLength, int newLength)
        {
            // A large selected passage can be rewritten completely. Bound work on the UI thread.
            if (oldLength == 0 || newLength == 0 || (long)(oldLength + 1) * (newLength + 1) > 1_000_000) return;
            var lengths = new int[oldLength + 1, newLength + 1];
            for (int i = oldLength - 1; i >= 0; i--)
            for (int j = newLength - 1; j >= 0; j--)
                lengths[i, j] = Same(prefix + i, prefix + j)
                    ? 1 + lengths[i + 1, j + 1] : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

            int oldIndex = 0;
            int newIndex = 0;
            while (oldIndex < oldLength && newIndex < newLength)
            {
                if (!Same(prefix + oldIndex, prefix + newIndex))
                {
                    if (lengths[oldIndex + 1, newIndex] >= lengths[oldIndex, newIndex + 1]) oldIndex++;
                    else newIndex++;
                    continue;
                }
                int oldStart = oldIndex++;
                int newStart = newIndex++;
                while (oldIndex < oldLength && newIndex < newLength && Same(prefix + oldIndex, prefix + newIndex))
                {
                    oldIndex++;
                    newIndex++;
                }
                unchanged.Add((prefix + oldStart, prefix + newStart, oldIndex - oldStart));
            }
        }

        void MarkGap(int nextBefore, int nextAfter)
        {
            if (beforePosition != nextBefore || afterPosition != nextAfter)
                preview?.Add(new ProposalChange(before[beforePosition], before[nextBefore] - before[beforePosition],
                    replacement[after[afterPosition]..after[nextAfter]]));
            if (afterPosition < nextAfter)
            {
                changes.Add((after[afterPosition], after[nextAfter] - after[afterPosition]));
                return;
            }
            if (beforePosition == nextBefore || afterCount == 0) return;
            // A deletion has no new text to color. Mark the closest surviving visible grapheme.
            int right = nextAfter;
            while (right < afterCount && IsSpace(right)) right++;
            int left = nextAfter - 1;
            while (left >= 0 && IsSpace(left)) left--;
            int anchor = right < afterCount && (left < 0 || right - nextAfter <= nextAfter - 1 - left) ? right : left;
            if (anchor >= 0) changes.Add((after[anchor], after[anchor + 1] - after[anchor]));
        }

        bool IsSpace(int index) => replacement.AsSpan(after[index], after[index + 1] - after[index]).IsWhiteSpace();
    }

    internal static void VerifyAppliedProposalDiff(Action<bool, string> require)
    {
        Code[] sourceCodes =
        [
            new(0, 1, "jx", Selection.None, "jia", RimeLab.XiaoheSchema),
            new(1, 1, "lu", Selection.Pointer, "lu", RimeLab.XiaoheSchema),
            new(2, 2, "he", Selection.Shape, "he", RimeLab.XiaoheSchema),
            new(4, 1, "yi", Selection.None, "yi", RimeLab.XiaoheSchema),
            new(7, 1, "bk", Selection.None, "bing", RimeLab.XiaoheSchema),
            new(8, 1, "dk", Selection.None, "ding", RimeLab.XiaoheSchema)
        ];
        var diff = AppliedProposalDiff("甲录𠀀乙🙂丙丁", "甲添录𠀀上🙃丙结丁", sourceCodes);
        require(diff.Highlights.SequenceEqual(new[] { (1, 1), (5, 3), (9, 1) }) &&
            diff.Codes.SequenceEqual(new[] { sourceCodes[0], sourceCodes[1] with { Start = 2 }, sourceCodes[2] with { Start = 3 },
                sourceCodes[4] with { Start = 8 }, sourceCodes[5] with { Start = 10 } }),
            "应用建议时多处高亮或未改汉字的原始键序对齐错误");
        var preview = new Review { ProposalSource = "甲乙丙丁戊己", Proposal = "甲壹丙贰丁己" };
        require(preview.ProposalChanges.SequenceEqual(new ProposalChange[] {
            new(1, 1, "壹"), new(3, 0, "贰"), new(4, 1, "") }), "替换、插入与删除的原文位置未分开");
        preview.Proposal = "甲乙丙丁戊庚";
        require(preview.ProposalChanges.Single() == new ProposalChange(5, 1, "庚"), "重选仍显示上次的建议位置");
        RequireMarks("甲👨‍💻乙", "甲👨‍🔬乙", (1, "👨‍🔬".Length));
        RequireMarks("甲乙丙", "甲丙", (1, 1));
        RequireMarks("甲乙 丙", "甲 丙", (0, 1));
        RequireMarks("甲𠀀丙", "甲𠀀", (1, 2));

        void RequireMarks(string oldText, string newText, params (int Start, int Length)[] expected) =>
            require(AppliedProposalDiff(oldText, newText, Array.Empty<Code>()).Highlights.SequenceEqual(expected),
                "应用建议时删除点或 Unicode 字符高亮位置错误");
    }

    public (int Start, int Length) CloudTargetAt(int caret, int selectionLength, bool completedOnly = false)
    {
        if (!completedOnly && selectionLength > 0) return (caret, selectionLength);
        var paragraph = AtCaret(caret);
        if (paragraph == null && !completedOnly) return default;

        // A new, still-empty paragraph has no entry yet. During composition
        // the insertion point (or selection start) is a hard upper bound.
        int index = paragraph == null ? Paragraphs.Count - 1 : Paragraphs.IndexOf(paragraph);
        for (; index >= 0; index--)
        {
            var candidate = Paragraphs[index];
            int limit = Math.Min(caret, candidate.End);
            if (limit <= candidate.Start) continue;
            int boundary = LastCloudBoundary(candidate.Start, limit);
            if (boundary > candidate.Start) return ClosedCloudClause(candidate.Start, boundary, limit);
            if (completedOnly && candidate.End < caret)
                return ClauseSpan(candidate.Start, candidate.End, candidate.End);
        }
        if (completedOnly) return default;
        int last = caret;
        while (last < paragraph.End && !IsCloudBoundary(last)) last++;
        while (last < paragraph.End && IsCloudBoundary(last)) last++;
        return ClauseSpan(paragraph.Start, last, paragraph.End);
    }

    private int LastCloudBoundary(int start, int last)
    {
        while (last > start && !IsCloudBoundary(last - 1)) last--;
        return last;
    }

    private (int Start, int Length) ClosedCloudClause(int paragraphStart, int last, int limit)
    {
        int first = last - 1;
        while (first > paragraphStart && IsCloudBoundary(first - 1)) first--;
        while (first > paragraphStart && !IsCloudBoundary(first - 1)) first--;
        if (first > paragraphStart)
            while (first < last && IsClosingMark(Text[first])) first++;
        return ClauseSpan(first, last, limit);
    }

    private (int Start, int Length) ClauseSpan(int first, int last, int closingLimit)
    {
        if (last > first && Text[last - 1] == '\n' && IsExplicitLineBreak(last - 2)) last -= 2;
        else if (last > first && IsExplicitLineBreak(last - 1)) last--;
        while (last < closingLimit && IsClosingMark(Text[last])) last++;
        while (first < last && char.IsWhiteSpace(Text[first])) first++;
        return (first, last - first);
    }

    internal static int CloudReviewBodyLength(string source)
    {
        int end = source.Length;
        while (end > 0)
        {
            char tail = source[end - 1];
            if (!char.IsWhiteSpace(tail) && !IsClosingMark(tail) && !IsClausePunctuation(source, end - 1)) break;
            end--;
        }
        return end;
    }

    private bool IsCloudBoundary(int index) => IsClausePunctuation(Text, index) || IsExplicitLineBreak(index) ||
        Text[index] == '\n' && IsExplicitLineBreak(index - 1);

    private bool IsExplicitLineBreak(int index)
    {
        if (index < 0 || index + 1 >= Text.Length || Text[index] != '\\' || Text[index + 1] != '\n') return false;
        int first = index;
        while (first > 0 && Text[first - 1] == '\\') first--;
        return (index - first) % 2 == 0;
    }

    private static bool IsClausePunctuation(string source, int index)
    {
        char mark = source[index];
        if (index > 0 && index + 1 < source.Length)
        {
            char before = source[index - 1], after = source[index + 1];
            if (mark == '.' && char.IsAsciiLetterOrDigit(before) && char.IsAsciiLetterOrDigit(after)) return false;
            if (mark == ',' && char.IsAsciiDigit(before) && char.IsAsciiDigit(after)) return false;
        }
        return mark is '，' or ',' or '。' or '.' or '！' or '!' or '？' or '?' or '；' or ';' or '…';
    }

    private static bool IsClosingMark(char mark) => mark is '”' or '’' or '」' or '』' or '）' or '】';

    public static string Around(string source, int start, int length, int limit, bool before)
    {
        int from = before ? Math.Max(0, start - limit) : start + length;
        int to = before ? start : Math.Min(source.Length, from + limit);
        if (from < to && char.IsLowSurrogate(source[from])) from++;
        if (to > from && char.IsHighSurrogate(source[to - 1])) to--;
        return source[from..to];
    }

    public void Dispose()
    {
        foreach (Review review in Reviews) review.Request?.Cancel();
    }
}
