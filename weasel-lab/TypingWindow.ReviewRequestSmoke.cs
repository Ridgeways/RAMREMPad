using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;

public sealed partial class TypingWindow
{
    private static void VerifyReviewRequests(Action<bool, string> require)
    {
        var instructions = new Dictionary<TrialReviewKind, string>();
        var prefixes = new Dictionary<TrialReviewKind, string>();
        string before = new string('甲', 895) + "🟦紧邻前文";
        const string after = "后文。";
        foreach (var kind in Enum.GetValues<TrialReviewKind>())
        {
            Check(kind, true);
            Check(kind, false);
        }
        require(instructions.Values.Distinct().Count() == instructions.Count, "不同校对请求没有各自的指令");
        VerifySlidingReviewContext(require);

        void Check(TrialReviewKind kind, bool withHints)
        {
            bool selection = kind == TrialReviewKind.ManualSelection;
            bool batch = kind is TrialReviewKind.AutoProofread or TrialReviewKind.ManualProofread;
            bool manual = selection || kind == TrialReviewKind.ManualClause;
            int lookups = 0;
            var sample = new TrialCloudRequest("公事。", ["gong", "shi"], before, after)
            {
                Kind = kind, StableBeforeLength = 800, ProtectedOffsets = [0],
                // Even if accidentally set by a caller, personal words and
                // selection history must never reach an automatic request.
                ReadTermHints = () => (++lookups == 1) == withHints ? [new(0, "公式")] : null,
                SelectionHints = [new(1, 1, "pointer")]
            };
            int calls = 0;
            using var client = new HttpClient(new DraftCloudTestTransport((message, body) =>
            {
                calls++;
                var messages = body.GetProperty("messages");
                int last = messages.GetArrayLength() - 1;
                string prefix = string.Join("\n", messages.EnumerateArray().Take(last).Select(part => part.GetRawText()));
                require(prefixes.TryAdd(kind, prefix) || prefixes[kind] == prefix,
                    "学词、删词或二次重选改变了固定前缀");
                instructions[kind] = messages[0].GetProperty("content").GetString();
                string context = "";
                for (int index = 1; index < last; index++)
                {
                    var part = messages[index].GetProperty("content");
                    bool marked = part.ValueKind == JsonValueKind.Array;
                    if (marked) require(part[0].GetProperty("prompt_cache_breakpoint").GetProperty("mode").GetString() == "explicit",
                        "前文缓存标记异常");
                    using var parsed = JsonDocument.Parse(marked ? part[0].GetProperty("text").GetString() : part.GetString());
                    var field = parsed.RootElement.EnumerateObject().Single();
                    require(field.Name is "before" or "recent" or "after", "动态数据混入了上下文");
                    context += field.Value.GetString();
                }
                require(context == before + after && !prefix.Contains("公式") && !prefix.Contains("公事") &&
                    messages[1].GetProperty("content").ValueKind == JsonValueKind.Array,
                    "前后文缺失、截断了补充字符或在缓存中混入目标或个人词");
                using var target = JsonDocument.Parse(messages[last].GetProperty("content").GetString());
                var data = target.RootElement;
                require(data.GetProperty("text").GetString() == (batch || manual && !selection && calls == 2 ? "公事。" : "□□。") &&
                    data.TryGetProperty("rejected", out var rejected) == selection && (!selection || rejected.GetString() == "公事。") &&
                    data.TryGetProperty("protected_offsets", out _) == batch &&
                    data.TryGetProperty("selection_hints", out _) == manual &&
                    data.TryGetProperty("retry", out _) == (calls == 2), "手动、选区、逐句或分批请求混用字段");
                bool hasTerms = data.TryGetProperty("term_hints", out var terms);
                require(hasTerms == (manual && (calls == 1) == withHints) && (!hasTerms ||
                    terms.GetArrayLength() == 1 && terms[0].GetProperty("offset").GetInt32() == 0 &&
                    terms[0].GetProperty("text").GetString() == "公式"), "手动词条缺失、删除后复用或误发给自动任务");
                string reply = kind == TrialReviewKind.ManualProofread && withHints
                    ? """{"edits":[{"offset":0,"from":"公","to":"工"},{"offset":1,"from":"事","to":"式"}]}"""
                    : batch ? """{"edits":[]}""" :
                    calls == 1 ? """{"replacement":null}""" : """{"replacement":"公式。"}""";
                return JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = reply } } } });
            }));
            var decoder = new TrialCloudDecoder(new Uri("https://api.openai.com/v1/chat/completions"), "gpt-6.2-sol", "test", client);
            string result = decoder.DecodeAsync(sample, CancellationToken.None).GetAwaiter().GetResult();
            string expected = kind == TrialReviewKind.ManualProofread && withHints ? "公式。" : null;
            require(manual ? calls == 2 && lookups == 2 && result == "公式。" : calls == 1 && lookups == 0 && result == expected,
                "请求次数、词库查询或校对受保护位置有误");
        }
    }

    private static void VerifySlidingReviewContext(Action<bool, string> require)
    {
        // Both proposed cuts fall inside surrogate pairs. Moving the target
        // must preserve the reusable part and every character within budget.
        string document = new string('甲', 63) + "🙂" + new string('乙', 927) + "𠀀" + new string('丙', 120);
        foreach (var kind in new[] { TrialReviewKind.ManualClause, TrialReviewKind.ManualSelection, TrialReviewKind.AutoSentence })
        {
            string savedPrefix = null;
            foreach (int start in new[] { 40, 44, 61 })
            {
                var sample = new TrialCloudRequest("公事。", ["gong", "shi"], document.Substring(start, 993), "")
                {
                    BeforeStart = start, Kind = kind
                };
                using var client = new HttpClient(new DraftCloudTestTransport((message, body) =>
                {
                    var messages = body.GetProperty("messages");
                    var middle = messages[1].GetProperty("content")[0];
                    var tail = messages[2].GetProperty("content");
                    using var core = JsonDocument.Parse(middle.GetProperty("text").GetString());
                    using var rest = JsonDocument.Parse(tail.ValueKind == JsonValueKind.Array
                        ? tail[0].GetProperty("text").GetString() : tail.GetString());
                    string full = rest.RootElement.GetProperty("earlier").GetString() +
                        core.RootElement.GetProperty("before").GetString() + rest.RootElement.GetProperty("recent").GetString();
                    savedPrefix ??= middle.GetRawText();
                    require(full == sample.Before && savedPrefix == middle.GetRawText() &&
                        middle.TryGetProperty("prompt_cache_breakpoint", out _) &&
                        (tail.ValueKind == JsonValueKind.Array) == !sample.Automatic,
                        "长文移动选区后前文缓存失效、字符丢失或超出上下文范围");
                }, """{"choices":[{"message":{"content":"{\"replacement\":\"公式。\"}"}}]}"""));
                var decoder = new TrialCloudDecoder(new Uri("https://api.openai.com/v1/chat/completions"), "gpt-6.2-sol", "test", client);
                require(decoder.DecodeAsync(sample, CancellationToken.None).GetAwaiter().GetResult() == "公式。",
                    "长文前文分段影响改句结果");
            }
        }
    }
}
