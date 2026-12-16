using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed record TrialSpellingRepair(
    [property: JsonPropertyName("offset")] int Offset,
    [property: JsonPropertyName("length")] int Length,
    [property: JsonPropertyName("candidates")] string[] Candidates)
{
    [JsonPropertyName("start")] public int Start { get; init; }
    [JsonPropertyName("keys")] public string Keys { get; init; }
    [JsonPropertyName("paths")] public object Paths { get; init; }
    [JsonPropertyName("suffix_hint")] public string SuffixHint { get; init; }
    [JsonPropertyName("inferred_prefix")] public bool? InferredPrefix { get; init; }

    internal static TrialSpellingRepair Create(int offset, string raw, int start, string preceding, bool inferred)
    {
        string keys = preceding + raw;
        var paths = DraftSpellingRepair.Paths(keys);
        if (paths == null) return null;
        return new TrialSpellingRepair(offset, raw.Length, DraftSpellingRepair.Candidates(raw))
        {
            Start = start, Keys = keys, Paths = paths, InferredPrefix = inferred ? true : null
        };
    }

    // Only replace the contiguous part covered by the verified keystrokes.
    internal string Insert(string source, string answer)
    {
        if (string.IsNullOrEmpty(answer) || answer.Length > Keys.Length + 2) return null;
        int count = answer.EnumerateRunes().Count();
        if (Math.Abs(2 * count - Keys.Length) > 2 || !answer.EnumerateRunes().All(r => HanText.IsHan(r.Value))) return null;
        return source[..Start] + answer + source[(Offset + Length)..];
    }

    internal bool Matches(RimeLab lab, string source, string result)
    {
        int length = result.Length - source.Length + Offset + Length - Start;
        if (length <= 0 || length > Keys.Length + 2 ||
            !result.AsSpan(0, Start).SequenceEqual(source.AsSpan(0, Start)) ||
            !result.AsSpan(Start + length).SequenceEqual(source.AsSpan(Offset + Length))) return false;
        Rune[] characters = result.Substring(Start, length).EnumerateRunes().ToArray();
        if (!characters.All(c => HanText.IsHan(c.Value))) return false;
        var readings = lab.ReversePinyin(characters);
        return DraftSpellingRepair.MatchesPath(Keys, readings) ||
            DraftSpellingRepair.MatchesJoin(Keys, Keys.Length - Length, readings);
    }

    // Read only the intact right edge. This uses a separate preview session,
    // never the live composition or the real-time model's pending request.
    internal async Task<TrialSpellingRepair> WithLocalSuffixAsync(RimeLab lab, TrialCloudDecoder local,
        CancellationToken cancellation)
    {
        if (local?.IsLoopback != true) return this;
        string tail = DraftSpellingRepair.ExactSuffix(Keys[^Length..]);
        if (tail.Length < 4) return this;
        if (tail.Length > 24) tail = tail[^24..];
        using var trial = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        trial.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var native = lab.PreviewCandidates(tail, 6, RimeLab.XiaoheSchema)
                .Where(s => HanText.TryHanOffsets(s, tail.Length / 2, out _)).ToArray();
            var readings = DraftSpellingRepair.Candidates(tail);
            string preedit = readings[0];
            var result = await local.RefineCandidateAsync(
                new TrialModelCandidateRequest(RimeLab.XiaoheSchema, tail, preedit, "", native), trial.Token);
            cancellation.ThrowIfCancellationRequested();
            string text = result.Candidate ?? (result.Evaluated == true ? native.FirstOrDefault() : null);
            if (!HanText.TryHanOffsets(text, tail.Length / 2, out _) ||
                !DraftSpellingRepair.Matches(readings, lab.ReversePinyin(text.EnumerateRunes().ToArray()))) return this;
            return this with { SuffixHint = text };
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException)
        {
            return this;
        }
    }
}

public sealed partial class TypingWindow
{
    private TrialSpellingRepair FindDraftSpellingRepair(int start, string body, TrialDraftSession.Code[] codes,
        List<(int Offset, string Pinyin)> readings = null)
    {
        // Prefer actual Rime commits. A pasted or reopened fragment has no
        // scheme history, so require a stronger signal before treating it as keys.
        TrialSpellingRepair fallback = null;
        for (int index = 0; index < body.Length;)
        {
            if (!char.IsAsciiLetterLower(body[index])) { index++; continue; }
            int first = index;
            while (index < body.Length && char.IsAsciiLetterLower(body[index])) index++;
            int length = index - first;
            if (length is < 2 or > 64) continue;
            int position = start + first;
            if (Joined(position - 1) || Joined(start + index)) continue;
            var code = codes.FirstOrDefault(c => c.RawLetters && c.Start == position && c.Length == length);
            string raw = body[first..index];
            bool selected = length == body.Length && DraftEditor.SourceSelectionLength == length;
            if (code != null)
            {
                if (code.Scheme != RimeLab.XiaoheSchema || code.Keys != raw ||
                    !selected && code.ConvertedPrefixLength == 0 && !DraftSpellingRepair.LooksLikeKeys(raw, true)) continue;
            }
            else if (!DraftUsesXiaohe || fallback != null || !selected && !DraftSpellingRepair.LooksLikeKeys(raw, false)) continue;
            if (DraftEditor.ProtectFromSpellingRepair(position)) continue;
            // A wrong key may already have been consumed by Rime. Reopen up to
            // eight immediately preceding plain syllables from this same commit.
            // Without that history, use at most four unambiguous reverse readings.
            string preceding = "";
            int from = first;
            if (code != null)
            {
                while (from > 0 && preceding.Length < 16)
                {
                    var prior = codes.LastOrDefault(c => c.End == start + from);
                    if (prior == null || prior.Locked || prior.RawLetters || prior.Scheme != RimeLab.XiaoheSchema ||
                        prior.Start < position - code.ConvertedPrefixLength || prior.Keys.Length != 2 ||
                        !prior.Keys.All(char.IsAsciiLetterLower)) break;
                    preceding = prior.Keys + preceding;
                    from = prior.Start - start;
                }
            }
            else if (readings != null)
            {
                foreach (var (offset, reading) in readings.AsEnumerable().Reverse())
                {
                    if (offset >= first) continue;
                    if (preceding.Length >= 8 || offset + 1 != from || codes.Any(c => c.Start == start + offset)) break;
                    string pair = DraftSpellingRepair.UnambiguousKeys(reading);
                    if (pair == null) break;
                    preceding = pair + preceding;
                    from = offset;
                }
            }
            var repair = TrialSpellingRepair.Create(first, raw, from, preceding, code == null && from < first);
            if (repair == null) continue;
            if (code != null) return repair;
            fallback = repair;
        }
        return fallback;

        // Check the full source even if the user's selection cuts through a URL,
        // email address, filename or identifier.
        bool Joined(int i)
        {
            if (i < 0 || i >= draft.Text.Length) return false;
            char c = draft.Text[i];
            if (c == '.') return i > 0 && i + 1 < draft.Text.Length &&
                char.IsAsciiLetterOrDigit(draft.Text[i - 1]) && char.IsAsciiLetterOrDigit(draft.Text[i + 1]);
            return char.IsAsciiLetterOrDigit(c) || "_-/\\@:#?&=%+`$".Contains(c);
        }
    }

    private async Task VerifyDraftSpellingRepair(Func<Func<bool>, Task> wait)
    {
        DraftSpellingRepair.Verify(Require);
        const string prefix = "我看见远";
        const string keys = "fdehxyrlikdmjlexmhx";
        const string extra = "fhdexhxyrlikdmjlexmhx";
        const string even = "wzyigegghelidefhui";
        const string answer = "方的花园里开满了鲜花";
        const string sample = prefix + keys + "；";
        var saved = draftDecoder;
        int calls = 0;
        string output = answer;
        using var client = new HttpClient(new DraftCloudTestTransport((message, payload) =>
        {
            calls++;
            var messages = payload.GetProperty("messages");
            using var target = JsonDocument.Parse(messages[messages.GetArrayLength() - 1].GetProperty("content").GetString());
            var data = target.RootElement;
            var repair = data.GetProperty("repair");
            string text = data.GetProperty("text").GetString();
            int offset = repair.GetProperty("offset").GetInt32();
            string raw = text.Substring(offset, repair.GetProperty("length").GetInt32());
            Require((raw is keys or extra or even) && !text.Contains(prefix) && data.GetProperty("pinyin").GetArrayLength() == offset &&
                messages[0].GetProperty("content").GetString().Contains("小鹤双拼") &&
                repair.GetProperty("candidates").EnumerateArray().Any(line => line.GetString().Contains("fang")) &&
                repair.GetProperty("paths").GetProperty("runs").GetArrayLength() > 0,
                "漏键请求缺原码或读音方案，或泄露了未遮盖的目标汉字");
            if (raw == even) Require(repair.GetProperty("keys").GetString() == "mktm" + even &&
                repair.GetProperty("start").GetInt32() == 0 && text == "□□" + even + "。",
                "未保留混合上屏的前缀原键或未遮盖已选汉字");
            string json = JsonSerializer.Serialize(new { replacement = output });
            return JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = json } } } });
        }));
        var decoder = new TrialCloudDecoder(new Uri("https://example.invalid/chat/completions"), "fixture", "", client);
        try
        {
            draftDecoder = decoder.DecodeAsync;
            DraftEditor.DocumentText = prefix;
            DraftEditor.SetSourceSelection(prefix.Length, 0);
            foreach (char key in keys) Require(DispatchEditorCharacter(key), "漏键输入中断");
            Require(TryDraftShortcut(Keys.Enter) && draft.Text == prefix + keys &&
                draft.CodesFor(0, draft.Text.Length).Any(c => c.RawLetters && c.Keys == keys), "未保留 Enter 上屏原码");
            using (var test = new TrialDraftSession())
            {
                test.Update("前句。" + keys);
                test.RecordCommit(3, keys, keys, TrialDraftSession.Selection.None, keys);
                Require(test.CloudTargetAt(test.Text.Length, 0) == (3, keys.Length) &&
                    test.CloudTargetAt(test.Text.Length, 0, completedOnly: true) == (0, 3), "原码上屏与继续组字的目标不正确");
                test.Update("外" + keys, 0, test.Text.Length);
                test.RecordCommit(0, test.Text, "wd" + keys, TrialDraftSession.Selection.None, null);
                test.Update("外新" + keys, 1, 0);
                Require(test.CodesFor(2, keys.Length).Single().ConvertedPrefixLength == 0,
                    "编辑交界后仍关联先前的中文前缀");
            }
            InsertCommit("；");
            Require(TryDraftShortcut(Keys.F8), "小鹤修复未触发");
            await wait(() => draft.Reviews.All(item => item.Request == null));
            var proposal = NextDraftProposal();
            Require(calls == 1 && draft.Text == sample && proposal?.Proposal == prefix + answer &&
                proposal.ProposalChanges.Single() == new TrialDraftSession.ProposalChange(prefix.Length, keys.Length, answer),
                "漏键修复未正确生成单段建议 · " + draft.Text + " · " + calls);
            InsertCommit("再写一句。");
            Require(TryDraftShortcut(Keys.F9) && draft.Text == prefix + answer + "；再写一句。" &&
                DraftEditor.SourceSelectionStart == draft.Text.Length, "漏键确认改动了周边文字或光标");
            Require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == sample + "再写一句。" &&
                draft.CodesFor(0, draft.Text.Length).Any(c => c.RawLetters && c.Keys == keys), "未恢复原码或上屏记录");

            DraftEditor.DocumentText = sample;
            Require(FindDraftSpellingRepair(0, sample, [])?.Offset == prefix.Length, "粘贴的漏键例句未被识别");
            DraftEditor.DocumentText = extra;
            DraftEditor.SetSourceSelection(0, extra.Length);
            TryDraftShortcut(Keys.F8);
            await wait(() => draft.Reviews.All(item => item.Request == null));
            Require(calls == 2 && draft.Text == extra && NextDraftProposal()?.Proposal == answer,
                "多打一键的纯字母选区未生成建议");
            output = "方的花园里开满了天气";
            TryDraftShortcut(Keys.F8);
            await wait(() => draft.Reviews.All(item => item.Request == null));
            Require(calls == 3 && NextDraftProposal() == null && draft.Text == extra, "不符合修复候选的读音通过校验");
            output = null;
            TryDraftShortcut(Keys.F8);
            await wait(() => draft.Reviews.All(item => item.Request == null));
            Require(calls == 4 && draft.Text == extra && NextDraftProposal() == null, "空结果仍触发第二轮");

            DraftEditor.DocumentText = "之前。";
            DraftEditor.SetSourceSelection(3, 0);
            foreach (char key in "wd" + keys) Require(DispatchEditorCharacter(key), "空格上屏键序中断");
            Require(DispatchEditorCharacter(' ') && DispatchEditorCharacter(' ') &&
                draft.Text == "之前。外" + keys && lab.Input().Length == 0, "空格分段上屏失效");
            output = "外" + answer;
            TryDraftShortcut(Keys.F8);
            await wait(() => draft.Reviews.All(item => item.Request == null));
            Require(calls == 5 && NextDraftProposal()?.Proposal == output &&
                TryDraftShortcut(Keys.F9) && draft.Text == "之前。" + output, "空格分段上屏的修复未保留前文");

            DraftEditor.DocumentText = "";
            InsertCommit("明填" + even, "mktm" + even);
            InsertCommit("。");
            output = "明天有一个更合理的方式";
            TryDraftShortcut(Keys.F8);
            await wait(() => draft.Reviews.All(item => item.Request == null));
            Require(calls == 6 && draft.Text == "明填" + even + "。" && NextDraftProposal()?.Proposal == output &&
                TryDraftShortcut(Keys.F9) && draft.Text == output + "。" && TryDraftShortcut(DefaultCloudUndoShortcut) &&
                draft.Text == "明填" + even + "。" && draft.CodesFor(0, draft.Text.Length).Length == 3,
                "偶数错键、已转换中文联合校正或撤回失败");
            Require(FindDraftSpellingRepair(0, draft.Text, [])?.Offset == 2, "重开时没有识别偶数错键");
            var mixed = TrialSpellingRepair.Create(1, "ei", 0, "dy", false);
            Require(mixed.Matches(lab, "蹲ei", "得意") && !mixed.Matches(lab, "蹲ei", "天气很好"),
                "连续按键跨已转换部分和原码边界的换位失效");
            using var fakeLocal = new HttpClient(new DraftCloudTestTransport((message, payload) =>
                """{"choices":[{"message":{"content":"{\"candidate\":\"一个更合理的方式\",\"evaluated\":true}"}}]}"""));
            var local = new TrialCloudDecoder(new Uri("http://127.0.0.1:6207/v1/chat/completions"), "fixture", "", fakeLocal);
            var tail = TrialSpellingRepair.Create(0, even, 0, "", false);
            Require((await tail.WithLocalSuffixAsync(lab, local, CancellationToken.None)).SuffixHint == "一个更合理的方式",
                "本地模型未能独立试读末尾合法音节");

            DraftEditor.DocumentText = "中文data";
            DraftEditor.SetSourceSelection(6, 0);
            draft.RecordCommit(2, "data", "data", TrialDraftSession.Selection.None, "data");
            Require(FindDraftSpellingRepair(0, draft.Text, draft.CodesFor(0, 6)) == null,
                "普通英文原样上屏占用了中文改句");
            foreach (string source in new[] { "hello world application algorithm", "使用microcontroller进行测试。", "https://example.org/" + keys,
                keys + "@example.org", "file_" + keys, "`示例 " + keys + " 代码`", "$x + " + keys + " $",
                "```txt\n" + keys + "\n```", "[示例](https://site.test/" + keys + ")" })
            {
                DraftEditor.DocumentText = source;
                Require(FindDraftSpellingRepair(0, source, []) == null, "普通英文、网址或代码被识别为原码 · " + source);
            }
            DraftEditor.DocumentText = "";
        }
        finally { draftDecoder = saved; }
    }
}
