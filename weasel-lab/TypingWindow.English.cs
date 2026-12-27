using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DraftSelection = TrialDraftSession.Selection;

public sealed partial class TypingWindow
{
    // Each Chinese span stays in its own live Rime session. A separator never
    // selects its first candidate. Only the focused span receives new keys.
    private sealed class InputSegment(RimeLab session)
    {
        internal readonly RimeLab Session = session;
        internal string Literal = "";
        internal string Candidate = "";
        internal string Spelling = "";
        internal int Syllables;
        internal string Keys = "";
        internal string Preedit;
        internal string Pins;
        internal string Prediction;
        internal bool LeadingEnglish;
    }

    private readonly List<InputSegment> inputSegments = new();
    private int segmentIndex;
    private bool enteringEnglish;
    private int segmentRevision;
    private string segmentCoverage;
    private bool MixedComposition => inputSegments.Count != 0;
    private bool HasComposition => MixedComposition || lab.Input().Length != 0;
    private bool AtSegmentBoundary => MixedComposition && lab.Input().Length == 0;
    private InputSegment ActiveSegment => inputSegments[segmentIndex];

    private int CompositionLength(int activeSyllables)
    {
        int total = activeSyllables;
        for (int i = 0; i < inputSegments.Count; i++)
        {
            if (i != segmentIndex) total += inputSegments[i].Syllables;
            if (inputSegments[i].Literal.Length != 0) total++;
        }
        return total;
    }

    private void ClearInputSegments()
    {
        if (!MixedComposition) return;
        lab = inputSegments[0].Session;
        for (int i = 1; i < inputSegments.Count; i++) inputSegments[i].Session.Dispose();
        inputSegments.Clear();
        enteringEnglish = false;
        segmentIndex = 0;
        segmentRevision++;
        lab.Clear();
    }

    // One query per page, only while joining explicitly separated spans.
    private bool CoversSegment(int index)
    {
        if (index < 0) return correction != null;
        segmentCoverage ??= lab.CandidateCoverage(nativeCandidates.Length, nativePage.Highlight);
        return index < segmentCoverage.Length && segmentCoverage[index] == '1';
    }

    private bool SaveActiveSegment()
    {
        // While the caret is in the middle, Rime's current candidate covers
        // only the left part of the spelling. Never cache that as the whole
        // segment, or drop an unresolved tail on a later confirmation.
        if (!lab.CaretAtEnd() && lab.Input().Length != 0)
        {
            InvalidateRanking();
            lab.PressKey(EndKey);
            RefreshComposition();
        }
        if (lab.Input().Length != 0 && (!lab.CaretAtEnd() || CurrentCandidate() == null ||
            !CoversSegment(correction == null ? nativePage.Highlight : Array.IndexOf(nativeCandidates, correction)))) return false;
        var part = ActiveSegment;
        part.Keys = lab.DelimitInlineShapes(lab.Input());
        part.Spelling = LivePreedit(out _);
        part.Syllables = part.Spelling.Split(DraftSyllableSeparators, StringSplitOptions.RemoveEmptyEntries).Length;
        part.Preedit = preeditText;
        part.Candidate = selectedPreeditPrefix + CurrentCandidate();
        part.Pins = inlineShapes.Fixed;
        part.Prediction = correction;
        return true;
    }

    private void FocusInputSegment(int index)
    {
        InvalidateRanking();
        segmentIndex = index;
        lab = ActiveSegment.Session;
        correction = ActiveSegment.Prediction;
        syllableTab = SyllableTabState.None;
        draftShowAllCandidates = false;
        modelSuspended = false;
        segmentRevision++;
        RefreshComposition();
    }

    private RimeLab NewInputSession()
    {
        var next = lab.CreateSession();
        try
        {
            if (!next.SelectInputScheme(lab.CurrentInputScheme)) throw new InvalidOperationException("输入方案不可用。");
            foreach (string option in new[] { "ascii_mode", "ascii_punct", "full_shape", "emoji_suggestion", "transcription", "private_mode", "ramrempad_mixed_english" })
            {
                bool value = lab.GetOption(option);
                if (next.GetOption(option) != value) next.SetOption(option, value);
            }
            var settings = InputOptionsFor(draftInputOptions, lab.CurrentInputScheme);
            next.SetDraftInputOptions(settings.ToneKeys, settings.ShapeCodes, settings.InlineShapeCodes,
                settings.ToneTriggers, settings.RearShapeTrigger, settings.InlineShapeTrigger);
        }
        catch { next.Dispose(); throw; }
        return next;
    }

    private void AddInputSegment()
    {
        inputSegments.Add(new(NewInputSession()));
        enteringEnglish = false;
        FocusInputSegment(inputSegments.Count - 1);
    }

    private bool TrySeparateEnglish()
    {
        string keys = lab.Input();
        if (keys.Length == 0 && !MixedComposition) return false;
        if (enteringEnglish)
        {
            TrimPendingEnglishSpace();
            if (ActiveSegment.Literal.Length == 0) CancelEnglishEntry();
            // Close the quotes even if an earlier spelling cannot be fully
            // converted. Put the caret back there without losing the literal.
            else if (!SaveActiveSegment()) CancelEnglishEntry();
            else if (segmentIndex == inputSegments.Count - 1) AddInputSegment();
            else
            {
                enteringEnglish = false;
                FocusInputSegment(segmentIndex + 1);
            }
            return true;
        }
        if (!lab.CaretAtEnd() || pickingInlineGlyph) return true;
        if (AtSegmentBoundary) return ReopenEnglish();

        // Keep a real Chinese candidate intact, regardless of length. A
        // dictionary word or an unrecognised word can also start a sentence.
        bool leading = !MixedComposition && selectedPreeditPrefix.Length == 0 && keys.All(char.IsAsciiLetter) &&
            (string.Equals(keys, CurrentCandidate(), StringComparison.OrdinalIgnoreCase) ||
                CurrentCandidate() == null && keys.Length is >= 2 and <= 32);
        if (!MixedComposition) inputSegments.Add(new(lab));
        if (leading)
        {
            lab.Clear();
            InvalidateRanking();
            ActiveSegment.Literal = keys;
            ActiveSegment.LeadingEnglish = true;
            RefreshComposition();
            if (SaveActiveSegment()) AddInputSegment();
            return true;
        }
        enteringEnglish = true;
        segmentRevision++;
        RenderCandidates();
        return true;
    }

    private void CancelEnglishEntry()
    {
        enteringEnglish = false;
        if (inputSegments.Count == 1 && ActiveSegment.Literal.Length == 0) inputSegments.Clear();
        segmentRevision++;
        RenderCandidates();
    }

    private bool ReopenEnglish()
    {
        if (ActiveSegment.Literal.Length != 0)
        {
            enteringEnglish = true;
            segmentRevision++;
            RenderCandidates();
            return true;
        }
        if (segmentIndex == 0) return true;
        int previous = segmentIndex - 1;
        if (segmentIndex == inputSegments.Count - 1)
        {
            lab.Dispose();
            inputSegments.RemoveAt(segmentIndex);
        }
        else if (!SaveActiveSegment()) return true;
        enteringEnglish = true;
        FocusInputSegment(previous);
        if (ActiveSegment.LeadingEnglish)
        {
            string raw = ActiveSegment.Literal;
            if (lab.RestoreSpelling(raw))
            {
                ActiveSegment.Literal = "";
                ActiveSegment.LeadingEnglish = false;
                CancelEnglishEntry();
                RefreshComposition();
            }
        }
        return true;
    }

    private void TrimPendingEnglishSpace()
    {
        if (enteringEnglish && ActiveSegment.Literal.EndsWith(' '))
        {
            ActiveSegment.Literal = ActiveSegment.Literal[..^1];
            segmentRevision++;
        }
    }

    private bool HandleEnglishKey(char key)
    {
        if (key == englishSeparator) return TrySeparateEnglish();
        if (!MixedComposition) return false;
        if (enteringEnglish && key == ' ' && ActiveSegment.Literal.Length == 0) return true;
        if (enteringEnglish && (char.IsAsciiLetter(key) ||
            key == ' ' && !ActiveSegment.Literal.EndsWith(' ')))
        {
            ActiveSegment.Literal += key;
            segmentRevision++;
            RenderCandidates();
            return true;
        }
        // The second space confirms the visible phrase. A separator,
        // punctuation or candidate click must not commit a trailing blank.
        if (key == ' ') TrimPendingEnglishSpace();
        if (AtSegmentBoundary && key is ' ' or '1')
        {
            CommitInputSegments();
            return true;
        }
        // Never pass an unconvertible Chinese spelling through as English
        // on Space. Enter is the explicit command for the raw keystrokes.
        if (key == ' ' && CurrentCandidate() == null) return true;
        return false;
    }

    private bool NavigateInputSegments(int key, int modifiers)
    {
        if (!MixedComposition) return false;
        if (key == EscapeKey)
        {
            CancelComposition();
            return true;
        }
        if (key == ReturnKey)
        {
            TrimPendingEnglishSpace();
            string raw = string.Concat(inputSegments.Select(s => s.Session.Input() + s.Literal));
            ClearInputSegments();
            InvalidateRanking();
            InsertCommit(raw);
            RefreshComposition();
            return true;
        }
        if (enteringEnglish && key == BackSpace)
        {
            if (ActiveSegment.Literal.Length == 0) CancelEnglishEntry();
            else
            {
                ActiveSegment.Literal = ActiveSegment.Literal[..^1];
                segmentRevision++;
                RenderCandidates();
            }
            return true;
        }
        if (AtSegmentBoundary && key == BackSpace) return ReopenEnglish();
        if (key is TabKey or HomeKey or EndKey or LeftKey or RightKey)
        {
            if (enteringEnglish)
            {
                TrySeparateEnglish();
                if (enteringEnglish) return true;
                if (!MixedComposition) return false;
            }
            int current = segmentIndex;
            int last = inputSegments.Count - 1;
            int target = current;
            bool backwards = modifiers == 1 || key is LeftKey or HomeKey;
            // After a pin Rime keeps the caret at the end for whole-sentence
            // prediction. Let its next Tab visit the remaining syllables first.
            if (key == TabKey && !backwards && syllableTab == SyllableTabState.Pinned) return false;
            if (!backwards && current == last && ActiveSegment.Literal.Length != 0 &&
                (key == EndKey || lab.CaretAtEnd()))
            {
                if (SaveActiveSegment()) AddInputSegment();
                return true;
            }
            if (key == HomeKey) target = 0;
            else if (key == EndKey) target = last;
            else if (key == TabKey && !backwards && lab.CaretAtEnd())
                target = current == last ? 0 : current + 1;
            else if (backwards && (AtSegmentBoundary || preeditCaret == 0))
                target = current == 0 && key == TabKey ? last : Math.Max(0, current - 1);
            else if (key == RightKey && lab.CaretAtEnd()) target = Math.Min(current + 1, last);
            if (target != current)
            {
                if (!SaveActiveSegment()) return true;
                FocusInputSegment(target);
                if (AtSegmentBoundary) return true;
                if (key == TabKey && !backwards || key == RightKey)
                    lab.PressKey(HomeKey);
                else if (backwards) lab.PressKey(EndKey);
            }
        }
        return AtSegmentBoundary;
    }

    private void CommitInputSegments()
    {
        InvalidateRanking();
        InsertCommit("", confirmPrefix: true);
        RefreshComposition();
    }

    private string MixedText(string current)
    {
        var result = new StringBuilder();
        for (int i = 0; i < inputSegments.Count; i++)
        {
            var part = inputSegments[i];
            result.Append(i == segmentIndex ? current : part.Candidate);
            result.Append(part.Literal);
        }
        return result.ToString();
    }

    private string MixedContext()
    {
        if (segmentIndex == 0) return "";
        var result = new StringBuilder();
        for (int i = 0; i < segmentIndex; i++)
            result.Append(inputSegments[i].Candidate).Append(inputSegments[i].Literal);
        return result.ToString();
    }

    private string MixedPreedit(out int caret)
    {
        var result = new StringBuilder();
        caret = 0;
        for (int i = 0; i < inputSegments.Count; i++)
        {
            var part = inputSegments[i];
            bool active = i == segmentIndex;
            int at = 0;
            string spelling = active ? LivePreedit(out at) : part.Spelling;
            if (spelling.Length > 0 && result.Length > 0) result.Append(' ');
            if (active) caret = result.Length + at;
            result.Append(spelling);
            if (part.Literal.Length == 0 && !(active && enteringEnglish)) continue;
            if (result.Length > 0) result.Append(' ');
            result.Append('‘').Append(part.Literal);
            if (active && enteringEnglish) caret = result.Length;
            else result.Append('’');
        }
        return result.ToString();
    }

    private void ComposeEntries(List<CandidateEntry> entries)
    {
        if (AtSegmentBoundary)
        {
            string joined = MixedText("");
            if (joined.Length != 0) entries.Add(new(joined, -2));
            return;
        }
        if (!lab.CaretAtEnd()) return;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            // Fragments are still real Rime choices. Selecting one continues
            // the composition, so only label complete choices with both sides.
            if (CoversSegment(entry.NativeIndex))
                entries[i] = entry with { Mixed = MixedText(selectedPreeditPrefix + entry.Phrase) };
        }
    }

    private void ObserveEnglishCommit(string output)
    {
        if (!englishSeparator.HasValue || lab.GetOption("private_mode") ||
            (!MixedComposition && !output.Any(char.IsAsciiLetter))) return;
        string[] explicitWords = inputSegments.SelectMany(s => s.Literal.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(word => word.Length is >= 2 and <= 32).Distinct(StringComparer.Ordinal).ToArray();
        var accepted = new List<string>();
        for (int i = 0; i < output.Length;)
        {
            if (!char.IsAsciiLetter(output[i])) { i++; continue; }
            int start = i++;
            while (i < output.Length && char.IsAsciiLetter(output[i])) i++;
            if (i - start is >= 2 and <= 32) accepted.Add(output[start..i]);
        }
        if ((explicitWords.Length > 0 || accepted.Count > 0) &&
            !lab.ObserveEnglish(explicitWords, accepted.ToArray()) && !IsSystemInput)
            SetDraftStatus("英文词库暂时无法保存，输入内容已保留");
    }

    private string CompleteMixedInput(string current, string keys, DraftSelection choice, string preedit,
        out TrialDraftSession.Code[] codes)
    {
        // Rime appends the punctuation to the focused phrase. Move it to
        // the end of the combined candidate and keep offsets in UTF-16.
        TrimPendingEnglishSpace();
        int end = current.Length;
        while (end > 0 && (char.IsPunctuation(current[end - 1]) || char.IsWhiteSpace(current[end - 1]))) end--;
        var part = ActiveSegment;
        part.Candidate = current[..end];
        part.Keys = lab.DelimitInlineShapes(keys);
        part.Preedit = preedit;
        part.Pins = inlineShapes.Fixed;
        string output = MixedText(part.Candidate) + current[end..];
        using var history = new TrialDraftSession();
        int offset = 0;
        foreach (var span in inputSegments)
        {
            history.RecordCommit(offset, span.Candidate, span.Keys,
                span == part ? choice : DraftSelection.None, span.Preedit, span.Session.CurrentInputScheme, span.Pins);
            offset += span.Candidate.Length;
            if (span.Literal.Length == 0) continue;
            history.RecordEnglish(offset, span.Literal.Length, span.Session.CurrentInputScheme);
            offset += span.Literal.Length;
        }
        codes = history.CodesFor(0, output.Length);
        return output;
    }

    private async Task VerifyEnglishSegments(Action<bool, string> require)
    {
        var original = draftInputOptions;
        var scheme = lab.CurrentInputScheme;
        void Type(string keys)
        {
            foreach (char key in keys)
                require(DispatchEditorCharacter(key) && HasComposition && popup.IsShowing && draft.Text.Length == 0,
                    "英文分隔丢键或提前写入正文");
        }
        void Commit(string keys, string expected, char confirm = ' ')
        {
            DraftEditor.DocumentText = "";
            Type(keys);
            require(DispatchEditorCharacter(confirm) && draft.Text == expected && !HasComposition && !popup.IsShowing,
                "中英混合输入时分隔符、大小写或待选内容错误");
        }
        try
        {
            CancelComposition();
            require(lab.SelectInputScheme(RimeLab.XiaoheSchema), "英文分隔测试不能切换到小鹤");
            ApplyDraftInputOptions(null);
            DraftEditor.DocumentText = "";
            Type("ni' A ");
            require(enteringEnglish && ActiveSegment.Literal == "A " && CandidatePreedit().EndsWith("‘A ") &&
                SendNavigation(BackSpace) && ActiveSegment.Literal == "A", "英文空格提前上屏或不能退格");
            Type(" B C ");
            require(DispatchEditorCharacter(' ') && draft.Text == "你A B C" && !HasComposition &&
                draft.EnglishSpans(0, draft.Text.Length) is [{ Offset: 1, Length: 5 }], "双空格确认英文时位置或间距错误");
            Commit("ni'Open API 'hc", "你Open API好");
            Commit("ni'Open API ", "你Open API。", '.');
            DraftEditor.DocumentText = "";
            Type("nihc'");
            require(CandidatePreedit().StartsWith("ni hao") && CandidateEntries()[0].Text == "你好" &&
                selectedPreeditPrefix.Length == 0, "英文入口吞掉了中文候选或提前锁定了拼音");
            Type("'");
            require(!MixedComposition && lab.Input() == "nihc" && CandidateEntries()[0].Text == "你好",
                "连续两次英文分隔没有恢复原来的拼音");
            Type("qzvux'API'");
            require(!enteringEnglish && segmentIndex == 0 && lab.Input() == "nihcqzvux" &&
                CandidatePreedit().Contains("‘API’") && CandidateEntries().All(c => c.Mixed == null),
                "部分候选吞掉了未转换的按键或英文分隔未闭合");
            for (int i = 0; i < 5; i++) require(SendNavigation(BackSpace), "不能回改英文之前的拼音");
            require(lab.Input() == "nihc" && CandidateEntries()[0].Text == "你好API" &&
                SendNavigation(TabKey) && AtSegmentBoundary, "回改不完整拼音时丢失了英文");
            Type("ui");
            require(DispatchEditorCharacter(' ') && draft.Text == "你好API是", "修复未完成拼音后无法正确提交整句");
            DraftEditor.DocumentText = "";
            Type("nihc");
            Type("'API'ui");
            require(CandidateEntries()[0].Text == "你好API是" && CandidatePreedit().Contains("‘API’") &&
                CandidatePreedit().StartsWith("ni hao") && selectedPreeditPrefix.Length == 0,
                "英文没有出现在完整候选中");
            CancelComposition();
            Type("ni'API'hc");
            Choose(CandidateEntries()[1], DraftSelection.Pointer);
            require(!HasComposition && draft.Text.StartsWith("你API") && draft.Text.Length > 4,
                "点击第二候选丢掉了前面的混输内容");
            DraftEditor.DocumentText = "";
            Type("woenglish");
            foreach (char c in "uuru")
            {
                Type(c.ToString());
                require(CandidateEntries()[0].Text.Contains("English", StringComparison.OrdinalIgnoreCase),
                    "连续输入时英文候选在半个音节处消失");
            }
            string first = CandidateEntries()[0].Text;
            require(DispatchEditorCharacter(' ') && draft.Text == first &&
                draft.EnglishSpans(0, draft.Text.Length) is [{ Offset: 1, Length: 7 }],
                "自动识别的英文没有随整句上屏并保留位置");
            Commit("nihcenglishuuruapi", "你好English输入API");
            require(draft.EnglishSpans(0, draft.Text.Length) is [{ Offset: 2, Length: 7 }, { Offset: 11, Length: 3 }],
                "多个英文词没有分别保留位置");
            DraftEditor.DocumentText = "";
            Type("nihc'English'uuru'API'ui");
            require(DraftCompactCandidates && CandidateEntries().Count == 1 &&
                CandidateEntries()[0].Text == "你好English输入API是", "长句经过英文分隔后错误地展开了短词候选");
            CancelComposition();
            DraftEditor.DocumentText = "";
            Type("nicodehc");
            require(!CandidateEntries()[0].Text.Contains("code") && CandidateEntries().Any(c => c.Text.Contains("code")),
                "歧义拼写未同时保留中文和英文候选");
            CancelComposition();
            Commit("ni'QzVux'hc", "你QzVux好");
            DraftEditor.DocumentText = "";
            Type("qzvux");
            require(!CandidateEntries().Any(c => c.Text == "QzVux"), "只输入一次就学习了英文");
            CancelComposition();
            Type("ni'QzVux'hc");
            CancelComposition();
            Type("qzvux");
            require(!CandidateEntries().Any(c => c.Text == "QzVux"), "未上屏的英文被学习");
            CancelComposition();
            Commit("ni'QzVux'hc", "你QzVux好");
            Commit("niqzvuxhc", "你QzVux好");
            DraftEditor.DocumentText = "";
            Type("qzvux");
            require(CandidateEntries()[0].Text == "QzVux" && TryForgetDraftCandidate(Keys.Control | Keys.Delete) &&
                !CandidateEntries().Any(c => c.Text == "QzVux"), "学习的英文未按完整单词出现或无法删除");
            CancelComposition();
            Commit("test'nihc", "test你好。", '.');
            require(draft.CodesFor(0, draft.Text.Length).Where(c => !c.LiteralEnglish).Select(c => (c.Start, c.Keys)).SequenceEqual(
                new[] { (4, "ni"), (5, "hc") }), "开头的英文被记作拼音或中文位置偏移");
            Commit("ni'API'hc", "你API好");
            require(draft.CodesFor(0, draft.Text.Length).Where(c => !c.LiteralEnglish).Select(c => (c.Start, c.Keys)).SequenceEqual(
                new[] { (0, "ni"), (4, "hc") }), "插入英文后两侧拼音记录错位");
            Commit("ni'test'hc'API'ui", "你test好API是");
            await VerifyEnglishReview(require);
            Commit("test'", "test");
            DraftEditor.DocumentText = "";
            Type("ni'abc'd");
            require(SendNavigation(BackSpace) && AtSegmentBoundary && CandidateEntries()[0].Text == "你abc" &&
                SendNavigation(BackSpace) && lab.Input() == "ni" && enteringEnglish && ActiveSegment.Literal == "abc" &&
                SendNavigation(BackSpace) && ActiveSegment.Literal == "ab" && draft.Text.Length == 0,
                "英文分隔退格没有按相反顺序恢复输入");
            Type("c'nihc");
            require(SendNavigation(TabKey) && segmentIndex == 0 && SendNavigation(TabKey) && segmentIndex == 1 &&
                SendNavigation(EscapeKey) && !HasComposition && draft.Text.Length == 0,
                "英文分段后无法轮询拼音或取消输入");
            Type("yivewhlo'API'hc");
            require(SendNavigation(TabKey) && SendNavigation(TabKey) && segmentIndex == 0, "无法回到英文前的第二个音节");
            Type("/qc");
            require(inlineShapes.Fixed == ".这.." && SendNavigation(TabKey) && segmentIndex == 0,
                "锁字后 Tab 跳过了本段剩余拼音");
            Type("/qb");
            require(inlineShapes.Fixed == ".这网." && CandidatePreedit().Contains("‘API’") && draft.Text.Length == 0,
                "跨英文分段补辅码时丢失了锁定字或提前上屏");
            CancelComposition();
            Type("xkxzxz ");
            string chosen = selectedPreeditPrefix;
            Type("'");
            require(chosen.Length > 0 && SendNavigation(BackSpace) && selectedPreeditPrefix == chosen && lab.Input() == "xkxzxz",
                "撤回英文分隔时丢失了已选的字");
            CancelComposition();

            ApplyDraftInputOptions(new() { [RimeLab.XiaoheSchema] = new(EnglishSegments: true, EnglishTrigger: "=") });
            Commit("ni=demo=hc", "你demo好");
            Commit("ni=demo code ", "你demo code");
            ApplyDraftInputOptions(new() { [RimeLab.XiaoheSchema] = new(EnglishSegments: false) });
            DraftEditor.DocumentText = "";
            Type("ni");
            require(DispatchEditorCharacter('\'') && !HasComposition && draft.Text.StartsWith("你") &&
                draft.Text.Length > 1, "关闭英文分隔后单引号没有恢复标点行为");

            require(lab.SelectInputScheme(RimeLab.FullPinyinSchema), "英文分隔测试不能切换到全拼");
            ApplyDraftInputOptions(null);
            Commit("xi'an", "西安");
            ApplyDraftInputOptions(new() { [RimeLab.FullPinyinSchema] = new(EnglishSegments: true, EnglishTrigger: "=") });
            Commit("xi'an=API=hao", "西安API好");
        }
        finally
        {
            CancelComposition();
            lab.SelectInputScheme(scheme);
            ApplyDraftInputOptions(original);
            DraftEditor.DocumentText = "";
        }
    }

    private async Task VerifyEnglishReview(Action<bool, string> require)
    {
        var saved = draftDecoder;
        var requests = new List<TrialCloudRequest>();
        try
        {
            draftDecoder = (request, token) =>
            {
                requests.Add(request);
                return Task.FromResult("你api好");
            };
            DraftEditor.DocumentText = "";
            foreach (char key in "ni'API'hc") require(DispatchEditorCharacter(key), "混输改句前丢键");
            require(CommitAndReviewDraft() && draft.Text == "你API好" && TryDraftShortcut(draftCloudReviewShortcut) &&
                requests.Count == 2 && requests.All(r => r.EnglishSpans is [{ Offset: 1, Length: 3 }] &&
                    r.CodeOffsets.SequenceEqual(new[] { 0, 4 }) && r.Repair == null) && draft.Text == "你API好",
                "上屏并改句或手动改句未保护英文");
        }
        finally { draftDecoder = saved; }

        bool checkedPayload = false;
        using var client = new HttpClient(new DraftCloudTestTransport((message, payload) =>
        {
            var messages = payload.GetProperty("messages");
            using var json = JsonDocument.Parse(messages[messages.GetArrayLength() - 1].GetProperty("content").GetString());
            var target = json.RootElement;
            var span = target.GetProperty("english_spans")[0];
            checkedPayload = messages[0].GetProperty("content").GetString().Contains("english_spans") &&
                target.GetProperty("text").GetString() == "□API□" && span.GetProperty("offset").GetInt32() == 1 &&
                span.GetProperty("length").GetInt32() == 3;
            return """{"choices":[{"message":{"content":"{\"replacement\":\"你API号\"}"}}]}""";
        }));
        var decoder = new TrialCloudDecoder(new Uri("https://example.invalid/chat/completions"), "fixture", "", client);
        require(await decoder.DecodeAsync(requests[0], CancellationToken.None) == "你API号" && checkedPayload,
            "改句请求未标明英文或拦截了正常的中文修改");
    }
}
