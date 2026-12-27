using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// The draft stores character offsets in the source, independently of the active view.
internal sealed partial class TrialDraftSession : IDisposable
{
    internal sealed record Paragraph(long Id, int Start, int Length)
    {
        public int End => Start + Length;
    }

    [Flags]
    internal enum Selection { None = 0, Number = 1, Pointer = 2, Shape = 4, Review = 8 }

    // Shared only by syllables from the same short, assisted composition.
    internal sealed record AssistedInput(int Count);

    internal sealed record Code(int Start, int Length, string Keys, Selection Choice, string Pinyin, string Scheme)
    {
        public int End => Start + Length;
        public bool RawLetters { get; init; }
        internal bool LiteralEnglish { get; init; }
        public int ConvertedPrefixLength { get; init; }
        public bool Locked => Choice != Selection.None;
        internal bool AutoProtected { get; init; }
        internal AssistedInput Assisted { get; init; }
    }

    internal readonly record struct ProposalChange(int Offset, int Length, string Replacement);

    internal sealed class Review
    {
        public bool Automatic;
        public bool SentenceMode;
        public bool SelectionProofread;
        public bool LocalReview;
        public bool UsesPredictionModel;
        public bool RequestedWhileComposing;
        public int RequestedSelectionLength;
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
        public bool PartlyApplied;
        public bool UndoRebased;

        // Keep the original alignment for neighbouring bubbles, including repeated words.
        public bool ResolveChange(ProposalChange selected, bool apply, out string source)
        {
            source = proposalSource;
            if (proposal == null || proposalSource == null) return false;
            var remaining = ProposalChanges.ToList();
            if (!remaining.Remove(selected)) return false;
            if (apply)
            {
                source = source.Remove(selected.Offset, selected.Length).Insert(selected.Offset, selected.Replacement);
                int delta = selected.Replacement.Length - selected.Length;
                for (int i = 0; i < remaining.Count; i++)
                    if (remaining[i].Offset > selected.Offset)
                        remaining[i] = remaining[i] with { Offset = remaining[i].Offset + delta };
            }
            else proposal = WithChanges(source, remaining);
            if (source == proposal) Proposal = ProposalSource = null;
            else { proposalSource = source; changes = remaining; }
            return true;
        }

        private static string WithChanges(string source, List<ProposalChange> edits)
        {
            if (edits.Count == 0) return source;
            var text = new StringBuilder(source);
            for (int i = edits.Count - 1; i >= 0; i--)
            {
                var edit = edits[i];
                text.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Replacement);
            }
            return text.ToString();
        }

        // A pending insertion has no source characters. Typing at that exact
        // point resolves it, even if it sits at the edge of the tracked clause.
        public bool HasInsertionAt(int position) => proposal != null &&
            ProposalChanges.Any(edit => edit.Length == 0 && Start + edit.Offset == position);

        public bool KeepUntouchedChanges(string previous, string text, int at, int oldEnd, int inserted)
        {
            if (Automatic || Stale || Request != null || proposal == null || proposalSource == null ||
                Start < 0 || Length <= 0 || Start > previous.Length - Length ||
                at <= Start && oldEnd >= End || !previous.AsSpan(Start, Length).SequenceEqual(proposalSource))
                return false;

            int delta = at + inserted - oldEnd;
            int start = at < Start || oldEnd == Start ? at + inserted : Start;
            int end = oldEnd > End || at == End ? at : End + delta;
            if (end <= start) return false;
            string source = text.Substring(start, end - start);
            var kept = MoveUntouched(ProposalChanges);
            string target = WithChanges(source, kept);

            // A partly accepted reply also has a reverse edit. Rebase that
            // separately so undo cannot put the user's older wording back.
            if (BeforeEdit != null)
            {
                var reverse = new List<ProposalChange>();
                AppliedProposalDiff(proposalSource, BeforeEdit, Array.Empty<Code>(), reverse);
                string undo = WithChanges(source, MoveUntouched(reverse));
                if (undo == source)
                {
                    BeforeEdit = null;
                    BeforeEditCodes = null;
                    PartlyApplied = false;
                    UndoRebased = false;
                    Highlights.Clear();
                }
                else
                {
                    BeforeEditCodes = AppliedProposalDiff(BeforeEdit, undo, BeforeEditCodes ?? Array.Empty<Code>()).Codes;
                    BeforeEdit = undo;
                    UndoRebased = true;
                    Highlights = AppliedProposalDiff(undo, source, Array.Empty<Code>()).Highlights;
                }
            }
            if (target == source && BeforeEdit == null) return false;
            Start = start;
            Length = end - start;
            if (target == source) Proposal = ProposalSource = null;
            else { proposalSource = source; proposal = target; changes = kept; }
            return true;

            List<ProposalChange> MoveUntouched(IReadOnlyList<ProposalChange> edits)
            {
                var result = new List<ProposalChange>(edits.Count);
                foreach (var edit in edits)
                {
                    int position = Start + edit.Offset;
                    if (edit.Length == 0 && position == at && at == oldEnd) continue;
                    if (position >= oldEnd) position += delta;
                    else if (position + edit.Length > at) continue;
                    if (position >= start && position + edit.Length <= end)
                        result.Add(edit with { Offset = position - start });
                }
                return result;
            }
        }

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
    internal DraftReviewLearning Learning { get; set; }
    internal DraftAutoQueue AutoQueue { get; } = new();
    internal DraftAutoQueue SentenceQueue { get; } = new();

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

        if (applying == null && paragraphPositions == null && removed == inserted &&
            RestoreParagraphMove(text, editStart, removed)) return;
        if (applying == null && paragraphPositions == null && RestoreStyleEdits(text, editStart, removed, inserted)) return;
        AdjustDraftRanges(text, editStart, removed, inserted, applying);
        Text = text;
        UpdateParagraphs(editStart, editStart + removed, inserted - removed, paragraphPositions);
    }

    private void AdjustDraftRanges(string text, int editStart, int removed, int inserted, Review applying,
        bool markersOnly = false)
    {
        int oldEnd = editStart + removed;
        int delta = inserted - removed;
        Learning?.Edit(Text, text, editStart, removed, inserted, applying);
        AutoQueue.Edit(editStart, removed, inserted);
        SentenceQueue.Edit(editStart, removed, inserted);
        for (int i = codes.Count - 1; i >= 0; i--)
        {
            Code code = codes[i];
            if (code.End <= editStart) continue;
            if (code.Start >= oldEnd)
            {
                // Text inserted between the two parts of a Space commit (or
                // edited inside its prefix) breaks their original association.
                int prefix = code.ConvertedPrefixLength;
                if (oldEnd > code.Start - prefix) prefix = 0;
                codes[i] = code with { Start = code.Start + delta, ConvertedPrefixLength = prefix };
            }
            else codes.RemoveAt(i);
        }

        for (int i = Reviews.Count - 1; i >= 0; i--)
        {
            Review review = Reviews[i];
            if (review == applying)
            {
                review.Length += delta;
                continue;
            }
            bool atInsertion = removed == 0 && (editStart == review.Start || editStart == review.End) &&
                review.HasInsertionAt(editStart);
            if (!atInsertion && review.End <= editStart) continue;
            if (!atInsertion && review.Start >= oldEnd)
            {
                review.Start += delta;
                continue;
            }
            if (!markersOnly && review.KeepUntouchedChanges(Text, text, editStart, oldEnd, inserted)) continue;
            // An outstanding request has no anchored bubbles to preserve.
            Reviews.RemoveAt(i);
            review.Stale = true;
            var request = review.Request;
            review.Request = null;
            review.Proposal = null;
            review.ProposalSource = null;
            review.Highlights.Clear();
            review.BeforeEdit = null;
            review.BeforeEditCodes = null;
            request?.Cancel();
        }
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

    // WinForms dispatches the first click immediately, before a double-click is known.
    internal Action CaptureParagraphSelection(long id)
    {
        long? anchor = selectionAnchor;
        bool alreadySelected = Selected.Contains(id);
        var paragraphs = Paragraphs;
        return () =>
        {
            if (!ReferenceEquals(Paragraphs, paragraphs)) return;
            selectionAnchor = anchor;
            if (!alreadySelected) Selected.Remove(id);
        };
    }

    public void SelectParagraphs(long id, bool extend, long? activeId)
    {
        int target = Paragraphs.FindIndex(paragraph => paragraph.Id == id);
        if (target < 0) return;

        if (!extend)
        {
            selectionAnchor = id;
            Selected.Add(id);
            return;
        }

        int anchor = Paragraphs.FindIndex(paragraph => paragraph.Id == (selectionAnchor ?? activeId ?? id));
        if (anchor < 0) anchor = target;
        selectionAnchor = Paragraphs[anchor].Id;
        for (int index = Math.Min(anchor, target); index <= Math.Max(anchor, target); index++)
            Selected.Add(Paragraphs[index].Id);
    }

    internal void UncheckOrClearParagraphs(long id)
    {
        if (Selected.Remove(id) || !Paragraphs.Exists(p => p.Id == id)) return;
        Selected.Clear();
        selectionAnchor = null;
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
        if (select) selectionAnchor = Paragraphs[to].Id;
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

        Select(4);
        Select(4);
        require(sample.Selected.SetEquals(new[] { ids[0], ids[1], ids[4] }), "单击未追加或重复点击取消了勾选");
        Select(3, extend: true);
        require(sample.Selected.SetEquals(new[] { ids[0], ids[1], ids[3], ids[4] }), "Shift 连选未保留范围外的勾选");
        sample.UncheckOrClearParagraphs(ids[1]);
        require(sample.Selected.SetEquals(new[] { ids[0], ids[3], ids[4] }), "右击已选段未单独取消");
        sample.UncheckOrClearParagraphs(ids[2]);
        require(sample.Selected.Count == 0, "右击未选段未清空勾选");
        Select(2, extend: true);
        require(sample.Selected.SetEquals(ids[2..4]), "清空后连选未从正在编辑的段落开始");
        sample.UncheckOrClearParagraphs(ids[3]);
        Select(2);

        sample.Update("新增\n\n" + sample.Text, 0, 0);
        Select(0, extend: true);
        require(sample.Selected.SetEquals(ids[..3]), "前方插入段落后范围锚点失效");
        Paragraph removed = sample.Paragraphs.Single(paragraph => paragraph.Id == ids[2]);
        int removedLength = removed.Length + 2;
        sample.Update(sample.Text.Remove(removed.Start, removedLength), removed.Start, removedLength);
        Select(4, extend: true);
        require(sample.Selected.SetEquals(new[] { ids[0], ids[1], ids[3], ids[4] }), "锚点段删除后未保留勾选或未回退到正在编辑的段落");

        void Select(int index, bool extend = false) =>
            sample.SelectParagraphs(ids[index], extend, ids[3]);
    }

    internal void RecordEnglish(int start, int length, string scheme)
    {
        codes.Add(new Code(start, length, "", Selection.None, null, scheme) { LiteralEnglish = true });
    }

    // Align the actual mixed candidate, not an old highlighted row. A Han
    // glyph consumes one pair, a literal consumes its exact letters.
    internal static List<(int First, int Last, int Key)> MixedWords(string text, string keys)
    {
        var words = new List<(int First, int Last, int Key)>();
        int position = 0, key = 0;
        while (position < text.Length)
        {
            if (char.IsAsciiLetter(text[position]))
            {
                int first = position++;
                while (position < text.Length && char.IsAsciiLetter(text[position])) position++;
                int width = position - first;
                if (width < 2 || key + width > keys.Length ||
                    !keys.AsSpan(key, width).Equals(text.AsSpan(first, width), StringComparison.OrdinalIgnoreCase))
                    return null;
                words.Add((first, position, key));
                key += width;
            }
            else
            {
                if (!Rune.TryGetRuneAt(text, position, out var glyph) || !HanText.IsHan(glyph.Value)) return null;
                position += glyph.Utf16SequenceLength;
                key += 2;
            }
        }
        if (words.Count == 0 || !keys.All(char.IsAsciiLetter)) return null;
        // The final initial can already have a candidate, but no complete
        // pronunciation. Do not attribute its guessed vowel to the user.
        return key == keys.Length || key == keys.Length + 1 && words[^1].Last < text.Length ? words : null;
    }

    private bool RecordMixedWord(int start, string text, string keys, Selection choice)
    {
        var words = MixedWords(text, keys);
        if (words == null) return false;
        int position = 0, key = 0;
        foreach (var word in words)
        {
            if (position < word.First)
                RecordCommit(start + position, text[position..word.First], keys[key..word.Key], choice, null);
            RecordEnglish(start + word.First, word.Last - word.First, RimeLab.XiaoheSchema);
            position = word.Last;
            key = word.Key + word.Last - word.First;
        }
        int end = text.Length;
        int remaining = keys.Length - key;
        if (remaining % 2 != 0) end -= char.IsLowSurrogate(text[^1]) ? 2 : 1;
        if (position < end) RecordCommit(start + position, text[position..end], keys[key..(keys.Length - remaining % 2)], choice, null);
        return true;
    }
    public void RecordCommit(int start, string text, string keys, Selection choice, string preedit,
        string scheme = RimeLab.XiaoheSchema, string fixedCharacters = null)
    {
        if (string.IsNullOrEmpty(keys)) return;
        // Rime can commit the whole input verbatim or leave a raw suffix after
        // a converted prefix. Keep the source scheme with this range across edits.
        int end = text.Length;
        while (end > 0 && (char.IsPunctuation(text[end - 1]) || char.IsWhiteSpace(text[end - 1]))) end--;
        if (scheme == RimeLab.XiaoheSchema && (preedit?.Contains('‘') == true ||
            (choice is Selection.Number or Selection.Pointer && text[..end].Any(c => !char.IsAsciiLetter(c)))) &&
            text.Any(char.IsAsciiLetter) &&
            RecordMixedWord(start, text[..end], keys, choice)) return;
        int raw = end;
        while (raw > 0 && char.IsAsciiLetterLower(text[raw - 1])) raw--;
        if (end - raw is >= 2 and <= 64 &&
            keys.AsSpan().EndsWith(text.AsSpan(raw, end - raw), StringComparison.Ordinal))
        {
            codes.RemoveAll(code => code.Start < start + end && code.End > start);
            // Space may confirm a Chinese prefix before committing the entire
            // input. Preserve its syllables as well as the unconverted tail.
            if (raw > 0 && scheme == RimeLab.XiaoheSchema && keys.Length > end - raw &&
                text[..raw].EnumerateRunes().All(r => HanText.IsHan(r.Value)))
                RecordCommit(start, text[..raw], keys[..^(end - raw)], choice, null, scheme);
            codes.Add(new Code(start + raw, end - raw, text[raw..end], choice, null, scheme)
                { RawLetters = true, ConvertedPrefixLength = raw });
            return;
        }
        // The leading Latin letter stays literal. Only the following Han
        // characters have syllables, including when the last key was punctuation.
        if (scheme == RimeLab.XiaoheSchema && end > 1 && char.IsAsciiLetterUpper(text[0]) &&
            keys[0] == text[0] && keys.Length > 1 && text[1..end].EnumerateRunes().All(r => HanText.IsHan(r.Value)))
        {
            RecordCommit(start + 1, text[1..end], keys[1..], choice, null, scheme);
            return;
        }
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
        if (!HanText.TryHanOffsets(text[..end], syllables.Count, out int[] offsets)) return;
        bool aligned = pinyin.Length >= syllables.Count && pinyin.Take(syllables.Count).All(PinyinSyllable.IsMatch);
        var assisted = syllables.Count is >= 2 and <= 4 && (shape >= 0 && shape + 1 < keys.Length ||
            inlineAuxiliary && syllables.Any(s => s.Keys.Contains('/') && !s.Keys.EndsWith('/')) ||
            keys.Any(char.IsAsciiDigit)) ? new AssistedInput(syllables.Count) : null;
        codes.RemoveAll(code => code.Start >= start && code.End <= start + end);
        // The pin mask covers only the pending suffix. Preserve the individual
        // selection for automatic proofreading even with a bare or short /.
        var pinned = inlineAuxiliary && fixedCharacters != null ? fixedCharacters.EnumerateRunes().ToArray() : Array.Empty<Rune>();
        for (int i = 0; i + 1 < offsets.Length; i++)
        {
            var (syllable, hasInlineShape) = syllables[i];
            int pin = i + pinned.Length - syllables.Count;
            bool selected = pin >= 0 && syllable.Contains('/') && pinned[pin].Value != '.' &&
                Rune.TryGetRuneAt(text, offsets[i], out var glyph) && glyph == pinned[pin];
            codes.Add(new Code(start + offsets[i], offsets[i + 1] - offsets[i], syllable,
                hasInlineShape ? choice | Selection.Shape : choice, aligned ? pinyin[i] : null, scheme)
                { Assisted = assisted, AutoProtected = selected });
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

    // A partial selection can lose its number/pointer marker on final commit.
    // Keep the original code and reading for F8 without labelling the remaining syllables as selected.
    internal void ProtectAutoPrefix(int start, int length)
    {
        for (int i = codes.Count - 1; i >= 0; i--)
        {
            var code = codes[i];
            if (code.Start >= start && code.End <= start + length)
                codes[i] = code with { AutoProtected = true };
        }
    }

    public Code[] CodesFor(int start, int length) => codes
        .Where(item => item.Start >= start && item.End <= start + length).OrderBy(item => item.Start).ToArray();

    internal TrialEnglishSpan[] EnglishSpans(int start, int length)
    {
        var ranges = codes.Where(c => c.LiteralEnglish && c.Start < start + length && c.End > start)
            .Select(c => new TrialEnglishSpan(Math.Max(0, c.Start - start),
                Math.Min(start + length, c.End) - Math.Max(start, c.Start)))
            .OrderBy(span => span.Offset).ToArray();
        return ranges.Length == 0 ? null : ranges;
    }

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

    public (int Start, int Length) CloudTargetAt(int caret, int selectionLength, bool completedOnly = false,
        bool xiaohe = false)
    {
        if (!completedOnly && selectionLength > 0) return (caret, selectionLength);
        var paragraph = AtCaret(caret);
        // An empty paragraph has no span. Only a pending composition there
        // may request the last clause of the immediately preceding paragraph.
        if (paragraph == null && completedOnly)
            paragraph = Paragraphs.FindLast(p => p.End < caret);
        if (paragraph == null) return default;

        int limit = Math.Min(caret, paragraph.End);
        int boundary = LastCloudBoundary(paragraph.Start, limit);
        if (limit < caret)
        {
            // The paragraph break also finishes an unpunctuated tail.
            int tail = boundary;
            while (tail < limit && IsClosingMark(Text[tail])) tail++;
            if (!Text.AsSpan(tail, limit - tail).IsWhiteSpace()) return ClauseSpan(tail, limit, limit);
        }
        // Space or Enter can commit an incomplete sequence without a delimiter.
        if (!completedOnly && boundary < limit && char.IsAsciiLetterLower(Text[limit - 1]))
        {
            if (codes.Any(code => code.RawLetters && code.Scheme == RimeLab.XiaoheSchema && code.End == limit &&
                (code.ConvertedPrefixLength > 0 || DraftSpellingRepair.LooksLikeKeys(code.Keys, true))))
                return ClauseSpan(boundary, limit, limit);
            // A reopened standalone key string can lose its commit record.
            if (xiaohe && limit - boundary <= 65)
            {
                string raw = Text[boundary..limit].TrimStart();
                if (char.IsAsciiLetterUpper(raw[0])) raw = raw[1..];
                if (DraftSpellingRepair.IsCompactInput(raw)) return ClauseSpan(boundary, limit, limit);
            }
        }
        if (boundary > paragraph.Start) return ClosedCloudClause(paragraph.Start, boundary, limit);
        if (completedOnly) return default;
        // No delimiter to the left in this paragraph. Use its first clause,
        // even if a different paragraph has a more recent punctuation mark.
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

    internal (int Start, int Length) ClosedCloudClause(int paragraphStart, int last, int limit)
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

    internal bool IsCloudBoundary(int index) => IsClausePunctuation(Text, index) || IsExplicitLineBreak(index) ||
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

    internal static bool IsClosingMark(char mark) => mark is '”' or '’' or '」' or '』' or '）' or '】';

    public static string Around(string source, int start, int length, int limit, bool before)
    {
        int from = before ? Math.Max(0, start - limit) : start + length;
        int to = before ? start : Math.Min(source.Length, from + limit);
        DraftImageText.Clip(source, ref from, ref to, before);
        if (from < to && char.IsLowSurrogate(source[from])) from++;
        if (to > from && char.IsHighSurrogate(source[to - 1])) to--;
        return source[from..to];
    }

    public void Dispose()
    {
        Learning?.Dispose();
        foreach (Review review in Reviews) review.Request?.Cancel();
    }
}
