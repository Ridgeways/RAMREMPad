using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using DraftSelection = TrialDraftSession.Selection;

// One queue per document. An edit can retire a whole review's undo UI while
// leaving some of its corrected words intact, so track their ranges separately.
internal sealed class DraftReviewLearning(RimeLab lab) : IDisposable
{
    internal const int DelayMs = 8000;
    private sealed record Tracked(TrialDraftSession.Review Owner, RimeLab.ReviewWord Word, int Start,
        long Due, long Sequence);
    private readonly List<Tracked> words = new();
    private readonly List<Tracked> retained = new();
    private long sequence;
    internal bool HasPending => words.Count > 0;
    internal bool HasMarkers => HasPending || retained.Count > 0;
    internal bool Ready => HasPending && words[0].Sequence < sequence && Environment.TickCount64 >= words[0].Due;

    // A tab can outlive the input session of its original window.
    internal void AttachInputSession(RimeLab session) => lab = session;

    internal void Track(TrialDraftSession.Review owner, RimeLab.ReviewWord word, int start, bool defer)
    {
        var item = new Tracked(owner, word, start, Environment.TickCount64 + DelayMs, sequence);
        if (!defer) { Retain(item); return; }
        if (words.Count >= 128) Cancel(words, 0);
        words.Add(item);
    }

    private void Retain(Tracked item)
    {
        if (retained.Count >= 128) retained.RemoveAt(0);
        retained.Add(item);
    }

    internal void ContinueWriting(string text)
    {
        if (HasPending && text.EnumerateRunes().Any(Rune.IsLetterOrDigit)) sequence++;
    }

    internal void Edit(string previous, string next, int start, int removed, int inserted,
        TrialDraftSession.Review applying)
    {
        if (!HasMarkers) return;
        if (applying != null && removed > 0 && inserted > 0 &&
            words.Concat(retained).Any(w => w.Start < start + removed && w.Start + w.Word.Text.Length > start))
        {
            // F9 and undo may replace a whole clause including unchanged words.
            var edits = new List<TrialDraftSession.ProposalChange>();
            TrialDraftSession.AppliedProposalDiff(previous.Substring(start, removed), next.Substring(start, inserted),
                [], edits);
            for (int i = edits.Count - 1; i >= 0; i--)
                Move(start + edits[i].Offset, edits[i].Length, edits[i].Replacement.Length);
        }
        else Move(start, removed, inserted);
    }

    internal void Relocate(TrialDraftSession.ParagraphMove move)
    {
        Shift(words);
        Shift(retained);
        void Shift(List<Tracked> items)
        {
            for (int i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                int start = move.Map(item.Start, item.Word.Text.Length);
                if (start < 0) Cancel(items, i);
                else if (start != item.Start) items[i] = item with { Start = start };
            }
        }
    }

    private void Move(int start, int removed, int inserted)
    {
        Adjust(words);
        Adjust(retained);

        void Adjust(List<Tracked> entries)
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var w = entries[i];
                if (w.Start + w.Word.Text.Length <= start) continue;
                if (w.Start < start + removed) Cancel(entries, i);
                else if (removed != inserted) entries[i] = w with { Start = w.Start + inserted - removed };
            }
        }
    }

    internal void Settle(TrialDraftSession session, long now)
    {
        if (!HasPending) return;
        var w = words[0];
        if (now < w.Due || w.Sequence == sequence) return;
        int length = w.Word.Text.Length;
        bool intact = w.Start >= 0 && w.Start <= session.Text.Length - length &&
            session.Text.AsSpan(w.Start, length).SequenceEqual(w.Word.Text) &&
            !session.CodeBlocks.Any(block => block.Start < w.Start + length && block.End > w.Start) &&
            !DraftImageText.Intersects(session.Text, w.Start, w.Start + length);
        if (!intact) { Cancel(words, 0); return; }
        words.RemoveAt(0);
        if (!retained.Any(other => other.Word.Ticket == w.Word.Ticket && other.Owner == w.Owner))
            lab.ResolveReviewWord(w.Owner, w.Word.Ticket, true);
        Retain(w);
    }

    private void Cancel(List<Tracked> entries, int index)
    {
        var w = entries[index];
        entries.RemoveAt(index);
        if (!words.Concat(retained).Any(other => other.Word.Ticket == w.Word.Ticket && other.Owner == w.Owner))
            lab.ResolveReviewWord(w.Owner, w.Word.Ticket, false);
    }

    public void Dispose()
    {
        // Closing a document is not a rejection of words already learned.
        while (HasPending) Cancel(words, words.Count - 1);
        retained.Clear();
    }
}

public sealed partial class TypingWindow
{
    // Use evidence from the exact input the user reviewed. Pasted text, inferred
    // readings, spelling repairs and unmatched positions must not create entries.
    private void LearnDraftReplacement(TrialDraftSession.Review item, string original, string replacement,
        TrialDraftSession.Code[] codes, bool complete, bool defer)
    {
        if (item.Automatic || item.Stale || codes is not { Length: > 0 } || original == replacement) return;
        var old = original.EnumerateRunes().ToArray();
        var next = replacement.EnumerateRunes().ToArray();
        if (old.Length != next.Length) return;

        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 75 / 1000;
        var keys = new List<string>();
        var before = new List<string>();
        var after = new List<string>();
        string scheme = null;
        var wholeSelection = complete && item.RequestedSelectionLength == original.Length &&
            old.Length is >= 2 and <= 4 && !item.UndoRebased;
        TrialDraftSession.AssistedInput group = null;
        int offset = 0, index = 0, output = 0, runStart = 0;
        for (int i = 0; i < old.Length; i++)
        {
            while (index < codes.Length && codes[index].Start < offset) index++;
            var code = index < codes.Length && codes[index].Start == offset ? codes[index] : null;
            offset += old[i].Utf16SequenceLength;
            int position = output;
            output += next[i].Utf16SequenceLength;
            string spelling = code != null && !code.RawLetters && code.Length == old[i].Utf16SequenceLength &&
                HanText.IsHan(old[i].Value) && HanText.IsHan(next[i].Value)
                ? ReviewSpellingForLearning(code, old[i], next[i]) : null;
            var assisted = wholeSelection ? null : code?.Assisted;
            if (spelling == null || code.Scheme != scheme || !ReferenceEquals(group, assisted))
            {
                FlushRun();
                if (spelling == null) continue;
                scheme = code.Scheme;
                group = assisted;
            }
            if (keys.Count == 0) runStart = position;
            keys.Add(spelling);
            before.Add(old[i].ToString());
            after.Add(next[i].ToString());
        }
        FlushRun();

        void FlushRun()
        {
            if (keys.Count == 0) return;
            if (!before.SequenceEqual(after))
            {
                var reviewed = lab.LearnReviewRun(item, scheme, keys.ToArray(), before.ToArray(), after.ToArray(), deadline,
                    selectedWord: wholeSelection && keys.Count == old.Length || group?.Count == keys.Count, defer: defer);
                foreach (var word in reviewed)
                {
                    int start = item.Start + runStart;
                    for (int j = 0; j < word.Index; j++) start += after[j].Length;
                    (draft.Learning ??= new(lab)).Track(item, word, start, defer);
                }
            }
            keys.Clear();
            before.Clear();
            after.Clear();
        }
    }

    private string ReviewSpellingForLearning(TrialDraftSession.Code code, Rune before, Rune after)
    {
        if (string.IsNullOrEmpty(code.Keys)) return null;
        // A shape or tone narrows the original choice. Keep the underlying
        // syllable so the learned word is available again without that filter.
        string keys = code.Keys;
        int rear = RimeLab.AuxiliaryShapeStart(keys, code.Scheme);
        if (rear >= 0) keys = keys[..rear];
        if (RimeLab.UsesInlineAuxiliary(keys, code.Scheme))
        {
            if (before != after && (code.Scheme != lab.CurrentInputScheme ||
                !lab.MatchesInlineAuxiliary(keys, after.ToString()))) return null;
            keys = keys[..keys.IndexOf('/')];
        }
        if (keys.Length > 0 && keys[^1] is '7' or '8' or '9' or '0')
        {
            if (before != after && !MatchesDraftNativeReading(code, after)) return null;
            keys = keys[..^1];
        }
        return keys.Length > 0 && keys.All(c => char.IsAsciiLetterLower(c) ||
            c == ';' && RimeLab.UsesSemicolonFinal(code.Scheme)) ? keys : null;
    }

    // Also protect subsequent occurrences in automatic reviews. A matching
    // spelling alone is not enough: the committed text must be the learned word.
    private int[] ProtectedAutoOffsets(TrialDraftSession.Code[] codes, int start, bool protectSelections, string source = null)
    {
        var locked = new HashSet<int>();
        for (int i = 0; i < codes.Length; i++)
        {
            var first = codes[i];
            if (protectSelections && (first.Locked || first.AutoProtected)) locked.Add(first.Start - start);
            if (!lab.HasReviewPreferredWords || first.RawLetters || first.LiteralEnglish) continue;
            string keys = first.Keys;
            for (int j = i + 1; j < codes.Length && j < i + 4; j++)
            {
                var next = codes[j];
                if (next.RawLetters || next.LiteralEnglish || next.Start != codes[j - 1].End || first.Scheme != next.Scheme) break;
                keys += first.Scheme == RimeLab.FullPinyinSchema ? "'" + next.Keys : next.Keys;
                string term = lab.ReviewPreferredWord(keys, first.Scheme);
                if (term == null || !(source ?? draft.Text).AsSpan(first.Start, next.End - first.Start).SequenceEqual(term)) continue;
                for (int k = i; k <= j; k++) locked.Add(codes[k].Start - start);
            }
        }
        return locked.OrderBy(offset => offset).ToArray();
    }

    private async Task VerifyReviewLearning(Action<bool, string> require, Func<Func<bool>, Task> waitUntil)
    {
        const string keys = "gdju";
        const string word = "改句";
        var saved = draftDecoder;
        try
        {
            CancelComposition();
            var beforeNative = lab.PreviewCandidates(keys, 6);
            DraftEditor.DocumentText = "";
            InsertCommit("前句。");
            InsertCommit("手动改距快捷键。", "uzdsgdjukkjpjm", DraftSelection.None,
                "shou dong gai ju kuai jie jian");
            DraftEditor.SetSourceSelection(5, 2);
            TrialCloudRequest sent = default;
            draftDecoder = (_, _) => Task.FromResult<string>(null);
            require(TryDraftShortcut(Keys.F8) && draftStatus.Text == "选区未改" &&
                activeDraftTab.CloudNotices.Count(item => item.NoChange) == 1 &&
                !draft.Reviews.Any(item => item.Start == 5 && item.Length == 2),
                "选区无结果未显示在改句区，或空建议仍留在列表中");
            draftDecoder = (request, _) => { sent = request; return Task.FromResult(word); };
            require(TryDraftShortcut(Keys.F8) && sent.Kind == TrialReviewKind.ManualSelection && sent.Text == "改距" &&
                sent.Pinyin.SequenceEqual(new[] { "gai", "ju" }) && !activeDraftTab.CloudNotices.Any(item => item.NoChange),
                "选区 F8 没有只对所选词发起重选或未清除上次无结果提示");
            await waitUntil(() => draft.Text == "前句。手动改句快捷键。");
            require(draft.Learning?.HasPending == true && lab.PreviewCandidates(keys, 6).SequenceEqual(beforeNative) &&
                lab.ReviewPreferredWord(keys, RimeLab.XiaoheSchema) == word &&
                lab.ReviewPreferredWord("gdjv", RimeLab.XiaoheSchema) == word, "F8 未临时优先整个纠正词或提前改动词库");
            draft.Learning.Settle(draft, long.MaxValue);
            require(draft.Learning.HasPending && lab.PreviewCandidates(keys, 6).SequenceEqual(beforeNative),
                "只经过时间、没有继续输入也将改词写入了词库");
            require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == "前句。手动改距快捷键。" &&
                !draft.Learning.HasPending && lab.ReviewPreferredWord(keys, RimeLab.XiaoheSchema) == null &&
                lab.PreviewCandidates(keys, 6).SequenceEqual(beforeNative), "撤回没有取消待学习的词或已改动原有排序");

            DraftEditor.DocumentText = "";
            InsertCommit("手动该剧和自动校对。", "uzdsgdjuhezidsjndv", DraftSelection.None,
                "shou dong gai ju he zi dong jiao dui");
            draftDecoder = (request, _) => { sent = request; return Task.FromResult("手动改句和自动校对。"); };
            require(TryDraftShortcut(Keys.F8) && sent.Kind == TrialReviewKind.ManualClause, "整句 F8 未触发");
            await waitUntil(() => draft.Text == "手动改句和自动校对。");
            require(lab.ReviewPreferredWord(keys, RimeLab.XiaoheSchema) == word &&
                lab.ReviewPreferredWord("uzdsgdjuhezidsjndv", RimeLab.XiaoheSchema) == null,
                "分词学习未保留纠正词或记入了整句");
            InsertCommit("文", "wf", DraftSelection.None, "wen");
            draft.Learning.Settle(draft, Environment.TickCount64);
            require(draft.Learning.HasPending && lab.PreviewCandidates(keys, 6).SequenceEqual(beforeNative),
                "继续输入时跳过了回改等待时间");
            draft.Learning.Settle(draft, long.MaxValue);
            require(!draft.Learning.HasPending && lab.PreviewCandidates(keys, 1).FirstOrDefault() == word,
                "保留改词并继续输入后未写入原生词库");
            if (lab.HasInputScheme(RimeLab.FullPinyinSchema))
            {
                var terms = DraftReviewTerms.Find(lab, "🙂该剧和", [(2, "gai"), (3, "ju"), (4, "he")]);
                require(terms?.Contains(new TrialTermHint(2, word)) == true &&
                    DraftReviewTerms.Find(lab, "该，剧", [(0, "gai"), (2, "ju")]) == null &&
                    DraftReviewTerms.Find(lab, word, [(0, "gai"), (1, "ju")])?.Any(h => h.Text == word) != true,
                    "本次采纳的词没有实时用于下次改句、跨标点匹配或泄露了被遮盖的词");
            }
            string input = "uzdsgdju";
            foreach (char ch in input) require(lab.Press(ch), "学习后无法继续输入");
            RefreshComposition();
            var request = new TrialModelCandidateRequest(lab.CurrentInputScheme, input, preeditText, "", nativeCandidates);
            require(ProtectLocalWords(request, nativeCandidates[0], "手动改距") == "手动改句",
                "本机模型再次改错了已采纳的词");
            CancelComposition();
            require(ProtectedAutoOffsets(draft.CodesFor(0, draft.Text.Length), 0, false).SequenceEqual(new[] { 2, 3 }),
                "关闭手选保护也应保留已采纳的改词，且不能锁定两侧正文");

            DraftEditor.DocumentText = "";
            InsertCommit("公事", "gsui", DraftSelection.None, "gong shi");
            var proposal = new TrialDraftSession.Review
            {
                Start = 0, Length = 2, Proposal = "公式", ProposalSource = "公事"
            };
            draft.Reviews.Add(proposal);
            require(lab.ReviewPreferredWord("gsui", RimeLab.XiaoheSchema) == null &&
                TryDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == "公式" &&
                lab.ReviewPreferredWord("gsui", RimeLab.XiaoheSchema) == "公式", "F9 确认前后未正确区分学习时机");
            require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == "公事" &&
                lab.ReviewPreferredWord("gsui", RimeLab.XiaoheSchema) == null, "F9 撤回仍强制使用旧建议");

            if (lab.HasInputScheme(RimeLab.FullPinyinSchema))
            {
                // A short assisted input can itself be the word boundary inside
                // a longer F8 clause. The unmodified first glyph belongs to it.
                DraftEditor.DocumentText = "";
                InsertCommit("我们用", "womfys", DraftSelection.None, "wo men yong");
                InsertCommit("网星密。", "wh9/qbxkmi", DraftSelection.None, "wang3/qb xing mi");
                draftDecoder = (_, _) => Task.FromResult("我们用网星米。");
                require(TryDraftShortcut(Keys.F8), "带声调与间接辅的整句改词未启动");
                await waitUntil(() => draft.Text == "我们用网星米。");
                bool Stored() => lab.LookupReviewTerms([(0, "wang'xing'mi")]).Any(t => t.Text == "网星米");
                require(lab.ReviewPreferredWord("whxkmi", RimeLab.XiaoheSchema) == "网星米" && !Stored(),
                    "形码短词改句后未保留原始上屏的整词边界");
                string Preferred(string typed, string shown, string native) => ProtectLocalWords(
                    new TrialModelCandidateRequest(RimeLab.XiaoheSchema, typed, shown, "", [native]), native, null);
                require(Preferred("wh9/qbxkmi", "wang3/qb xing mi", "网星密") == "网星米" &&
                    Preferred("wh0xkmi", "wang4 xing mi", "望星密") == null &&
                    Preferred("wh/zzxkmi", "wang/zz xing mi", "望星密") == null,
                    "暂存偏好未匹配普通音节，或覆盖了新输入的声调和形码约束");
                InsertCommit("文", "wf", DraftSelection.None, "wen");
                draft.Learning.Settle(draft, long.MaxValue);
                require(Stored() && lab.PreviewCandidates("whxkmi", 1).FirstOrDefault() == "网星米" &&
                    TryDraftShortcut(DefaultCloudUndoShortcut) && !Stored(), "形码短词未进入普通拼音词库或撤回未清理");

                // Use the real document key path, including when an earlier
                // edit has already removed the review's clause-level undo UI.
                void Press(Keys key) => SendDraftSmokeMessage(DraftEditor.Handle, 0x0100, (IntPtr)key, IntPtr.Zero);
                DraftEditor.DocumentText = "";
                InsertCommit("网星密。", "wh9xkmi", DraftSelection.None, "wang3 xing mi");
                draftDecoder = (_, _) => Task.FromResult("网星米。");
                require(TryDraftShortcut(Keys.F8), "待学词删除验收未启动");
                await waitUntil(() => draft.Text == "网星米。");
                DraftEditor.SetSourceSelection(2, 1);
                Press(Keys.Delete);
                require(draft.Text == "网星。" && !draft.Learning.HasPending && !Stored() &&
                    lab.ReviewPreferredWord("whxkmi", RimeLab.XiaoheSchema) == null, "删除改句标记后未取消待学词");

                DraftEditor.DocumentText = "";
                InsertCommit("网星密和", "whxkmihe", DraftSelection.None, "wang xing mi he");
                InsertCommit("网星密。", "wh9xkmi", DraftSelection.None, "wang3 xing mi");
                draftDecoder = (_, _) => Task.FromResult("网星密和网星米。");
                require(TryDraftShortcut(Keys.F8), "入库后删除标记验收未启动");
                await waitUntil(() => draft.Text == "网星密和网星米。");
                InsertCommit("文", "wf", DraftSelection.None, "wen");
                draft.Learning.Settle(draft, long.MaxValue);
                require(Stored(), "删除标记前未完成学习");
                DraftEditor.SetSourceSelection(2, 1);
                Press(Keys.Delete);
                require(Stored(), "删除别处误伤了已学词");
                DraftEditor.SetSourceSelection(5, 0);
                Press(Keys.Delete);
                require(draft.Text == "网星和网星。文" && !Stored() &&
                    lab.ReviewPreferredWord("whxkmi", RimeLab.XiaoheSchema) == null, "删除原高亮位置没有回退刚学的新词");

                DraftEditor.DocumentText = "";
                for (int occurrence = 0; occurrence < 2; occurrence++)
                    InsertCommit("网星密。", "wh9xkmi", DraftSelection.None, "wang3 xing mi");
                DraftEditor.SetSourceSelection(0, draft.Text.Length);
                draftDecoder = (request, _) => Task.FromResult(request.Text.Replace('密', '米'));
                require(TryDraftShortcut(Keys.F8), "多句选区的改句学习未启动");
                await waitUntil(() => draft.Text == "网星米。网星米。");
                DraftEditor.SetSourceSelection(7, 0);
                Press(Keys.Back);
                require(draft.Text == "网星米。网星。" && draft.Learning.HasPending && !Stored() &&
                    lab.ReviewPreferredWord("whxkmi", RimeLab.XiaoheSchema) == "网星米",
                    "退格删除重复的第二处标记误伤了第一处");
                DraftEditor.SetSourceSelection(draft.Text.Length, 0);
                InsertCommit("文", "wf", DraftSelection.None, "wen");
                draft.Learning.Settle(draft, long.MaxValue);
                require(!draft.Learning.HasPending && Stored(), "多句选区仍保留的改词没有入库");
                foreach (char c in "whxkmi") require(lab.Press(c), "无法重新输入改句新词");
                require(lab.SelectCandidate(0) && lab.TakeCommit() == "网星米", "再次主动选择改词失败");
                DraftEditor.SetSourceSelection(2, 1);
                Press(Keys.Delete);
                require(Stored() && lab.ReviewPreferredWord("whxkmi", RimeLab.XiaoheSchema) == null,
                    "删除原标记不应清掉后来再次选择的用户词");
                int PersonalCount()
                {
                    foreach (char c in "whxkmi") require(lab.Press(c), "无法检查原用户词的学习次数");
                    int count = lab.UserCommitCount(Array.IndexOf(lab.Candidates(), "网星米"));
                    lab.Clear();
                    return count;
                }
                int priorCount = PersonalCount();
                DraftEditor.DocumentText = "";
                InsertCommit("网星密。", "wh9xkmi", DraftSelection.None, "wang3 xing mi");
                require(TryDraftShortcut(Keys.F8), "已有用户词的改句未启动");
                await waitUntil(() => draft.Text == "网星米。");
                InsertCommit("文", "wf", DraftSelection.None, "wen");
                draft.Learning.Settle(draft, long.MaxValue);
                DraftEditor.SetSourceSelection(2, 1);
                Press(Keys.Delete);
                require(priorCount > 0 && PersonalCount() == priorCount &&
                    lab.ReviewPreferredWord("whxkmi", RimeLab.XiaoheSchema) == null,
                    "删除已有用户词的改句标记改变了原有个人词频");

                // A shared first character or an existing two-character word
                // must not shrink the boundaries of a three-character selection.
                foreach (var (wrong, right, inputKeys, pinyin) in new[]
                {
                    ("后附晒", "后辅筛", "hzfuud", "hou fu shai"),
                    ("简介附", "间接辅", "jmjpfu", "jian jie fu")
                })
                {
                    DraftEditor.DocumentText = "";
                    InsertCommit(wrong, inputKeys, DraftSelection.None, pinyin);
                    DraftEditor.SetSourceSelection(0, wrong.Length);
                    var sounds = DraftReviewReadings(draft.CodesFor(0, wrong.Length), 0, wrong);
                    bool HasTerm() => DraftReviewTerms.Find(lab, wrong, sounds)?.Contains(new TrialTermHint(0, right)) == true;
                    require(!HasTerm(), "选区整词学习验收前已有该词");
                    draftDecoder = (request, _) => Task.FromResult(right);
                    require(TryDraftShortcut(Keys.F8), "无法启动选区整词改句");
                    await waitUntil(() => draft.Text == right);
                    require(lab.ReviewPreferredWord(inputKeys, RimeLab.XiaoheSchema) == right && !HasTerm(),
                        "短选区未临时优先整个词或提前将该词用作改句提示");
                    DraftEditor.SetSourceSelection(right.Length, 0);
                    InsertCommit("文", "wf", DraftSelection.None, "wen");
                    draft.Learning.Settle(draft, long.MaxValue);
                    require(HasTerm(), "短选区只学到了改动的部分或已有子词");
                    require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == wrong + "文" && !HasTerm(),
                        "撤回已应用的短选区后仍向下一次改句提供新建的词");
                }
            }

            DraftEditor.DocumentText = "";
            InsertCommit("公事和游向。", "gsuiheyzxl", DraftSelection.None, "gong shi he you xiang");
            draftDecoder = (_, _) => Task.FromResult("公式和邮箱。");
            require(TryDraftShortcut(Keys.F8), "未触发多处改词");
            await waitUntil(() => draft.Text == "公式和邮箱。");
            require(lab.ReviewPreferredWord("gsui", RimeLab.XiaoheSchema) == "公式" &&
                lab.ReviewPreferredWord("yzxl", RimeLab.XiaoheSchema) == "邮箱", "多处改词未分别临时生效");
            DraftEditor.SetSourceSelection(0, 0);
            InsertCommit("🙂");
            DraftEditor.SetSourceSelection(2, 2);
            InsertCommit("公事", "gsui", DraftSelection.Number, "gong shi");
            draft.Learning.Settle(draft, long.MaxValue);
            require(!draft.Learning.HasPending && lab.ReviewPreferredWord("gsui", RimeLab.XiaoheSchema) == null &&
                lab.ReviewPreferredWord("yzxl", RimeLab.XiaoheSchema) == "邮箱" &&
                lab.PreviewCandidates("yzxl", 1).FirstOrDefault() == "邮箱", "移动位置后手改一处误伤了其余词或未撤销错误偏好");
        }
        finally { draftDecoder = saved; }
    }
}
