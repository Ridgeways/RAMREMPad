using System;
using System.Collections.Generic;
using System.Linq;

internal static class DraftSpellingRepair
{
    // Rows and columns are the two Xiaohe keys, a..z. No live Rime session is needed.
    // To regenerate, normalize the second column of rime_mint.chars.dict.yaml with
    // vimeml_worker.rime_tone_reading, apply xiaohe_spellings with double_pinyin_flypy's
    // speller/algebra, then group by key pair and join sorted readings (ü -> v) with '/'.
    private static readonly string[] Syllables = """
        a - ao ai - - - ang ai an - - - an ao - - - - - - - - - - -
        ba bin bao bai - ben beng bang bi ban bing biang bian biao bo bie - - - - bu - bei - - -
        ca - cao cai ce cen ceng cang ci can - - - - cuo - - cuan cong - cu cui cei - cun cou
        da - dao dai de den deng dang di dan ding - dian diao duo die diu duan dong - du dui dei dia dun dou
        - - - - e en eng/ng - ei - - - - en - - - er - - - - ei - - -
        fa - - - - fen feng fang - fan - - - fiao fo - - - - - fu - fei - - fou
        ga - gao gai ge gen geng gang - gan guai guang - - guo - - guan gong - gu gui gei gua gun gou
        ha - hao hai he hen heng hang - han huai huang - - huo - - huan hong - hu hui hei hua hun hou
        cha - chao chai che chen cheng chang chi chan chuai chuang - - chuo - - chuan chong - chu chui - chua chun chou
        - jin - - - - - - ji - jing jiang jian jiao - jie jiu juan jiong jue ju ju - jia jun -
        ka - kao kai ke ken keng kang - kan kuai kuang - - kuo - - kuan kong - ku kui kei kua kun kou
        la lin lao lai le - leng lang li lan ling liang lian liao lo/luo lie liu luan long lve lu lv lei lia lun lou
        ma min mao mai me men meng mang mi man ming - mian miao mo mie miu - - - mu - mei - - mou
        na nin nao nai ne nen neng nang ni nan ning niang nian niao nuo nie niu nuan nong nve nu nv nei - nun nou
        - - - - - - - - - - - - - - o - - - - - ou - - - - ou
        pa pin pao pai - pen peng pang pi pan ping - pian piao po pie - - - - pu - pei - - pou
        - qin - - - - - - qi - qing qiang qian qiao - qie qiu quan qiong que qu qu - qia qun -
        - - rao - re ren reng rang ri ran - - - - ruo - - ruan rong - ru rui - rua run rou
        sa - sao sai se sen seng sang si san - - - - suo - - suan song - su sui - - sun sou
        ta - tao tai te - teng tang ti tan ting - tian tiao tuo tie - tuan tong - tu tui tei - tun tou
        sha - shao shai she shen sheng shang shi shan shuai shuang - - shuo - - shuan - - shu shui shei shua shun shou
        zha - zhao zhai zhe zhen zheng zhang zhi zhan zhuai zhuang - - zhuo - - zhuan zhong - zhu zhui zhei zhua zhun zhou
        wa - - wai - wen weng wang - wan - - - - wo - - - - - wu - wei - - -
        - xin - - - - - - xi - xing xiang xian xiao - xie xiu xuan xiong xue xu xu - xia xun -
        ya yin yao - ye - - yang yi yan ying - - - yo - - yuan yong yue yu yu - - yun you
        za - zao zai ze zen zeng zang zi zan - - - - zuo - - zuan zong - zu zui zei - zun zou
        """.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

    private static string Read(char first, char last) => Syllables[(first - 'a') * 26 + last - 'a'];

    // Change one of the two keys. For an unpaired letter, passing it on both
    // sides covers inserting either before it or after it.
    private static string Alternatives(char first, char last) => string.Join('/', Enumerable.Range('a', 26)
        .SelectMany(other => new[] { Read(first, (char)other), Read((char)other, last) })
        .Where(pair => pair != "-").SelectMany(pair => pair.Split('/')).Distinct());

    private static readonly string[] Missing = Enumerable.Range('a', 26)
        .Select(key => Alternatives((char)key, (char)key)).ToArray();

    private static bool ValidKeys(string raw) => raw is { Length: >= 2 and <= 64 } && raw.All(char.IsAsciiLetterLower);

    // Short, fully paired consonant runs can be entirely valid double pinyin
    // even when there is no converted character or saved keystroke to anchor it.
    internal static bool IsCompactInput(string raw) => raw.Length is >= 4 and <= 64 &&
        raw.Length % 2 == 0 && !raw.Any(c => "aeiou".Contains(c)) && ExactSuffix(raw) == raw;

    // A literal commit on its own can also be plain English. An explicit
    // selection or a single mixed Rime commit provides stronger evidence.
    internal static bool LooksLikeKeys(string raw, bool recorded)
    {
        if (!ValidKeys(raw)) return false;
        if (IsCompactInput(raw)) return true;
        int run = 0, longest = 0;
        foreach (char key in raw)
        {
            run = "aeiou".Contains(key) ? 0 : run + 1;
            longest = Math.Max(longest, run);
        }
        if (recorded) return raw.Length >= 5 && (longest >= 3 || raw.Length >= 10 && ExactSuffix(raw).Length >= 8);
        return raw.Length >= 9 && longest >= 4 && raw.Length % 2 != 0 ||
            raw.Length >= 12 && raw.Length % 2 == 0 && longest >= 3 && ExactSuffix(raw).Length >= 8;
    }

    internal static string[] Candidates(string raw)
    {
        if (!ValidKeys(raw)) return Array.Empty<string>();
        if (raw.Length % 2 != 0) return OddCandidates(raw, 2000);

        // Keep clean input compact. For one malformed pair, the location of the
        // substitution is known; only that slot needs alternatives in the prompt.
        var slots = new string[raw.Length / 2];
        int invalid = -1;
        for (int i = 0; i < slots.Length; i++)
        {
            slots[i] = Read(raw[2 * i], raw[2 * i + 1]);
            if (slots[i] != "-") continue;
            if (invalid >= 0) return Array.Empty<string>();
            invalid = i;
        }
        if (invalid >= 0) slots[invalid] = Alternatives(raw[2 * invalid], raw[2 * invalid + 1]);
        return new[] { string.Join(' ', slots) };
    }

    private static string[] OddCandidates(string raw, int budget)
    {
        // Before the edit, pairs start at even offsets. After it they start at odd
        // offsets. A split must leave both intact parts free of invalid syllables.
        int count = raw.Length / 2, end = count, lastInvalid = -1;
        var left = new string[count];
        var right = new string[count];
        for (int i = 0; i < count; i++)
        {
            left[i] = Read(raw[2 * i], raw[2 * i + 1]);
            right[i] = Read(raw[2 * i + 1], raw[2 * i + 2]);
            if (left[i] == "-") end = Math.Min(end, i);
            if (right[i] == "-") lastInvalid = i;
        }

        // Keep both ends and the short single-key deletions represented if a long
        // run admits more repairs than we can include in the model request.
        int first = Math.Max(0, lastInvalid);
        var results = new List<string>();
        var deferred = new List<string>();
        for (int step = 0; step <= end - first; step++)
        {
            int split = step % 2 == 0 ? first + step / 2 : end - step / 2;
            int index = 2 * split;
            if (split > lastInvalid)
            {
                string inserted = string.Join(' ', left.Take(split).Append(Missing[raw[index] - 'a']).Concat(right.Skip(split)));
                if (step < 2) Add(inserted);
                else deferred.Add(inserted);
                Add(string.Join(' ', left.Take(split).Concat(right.Skip(split))));
            }
            if (split == count) continue;
            // Deleting the intervening odd key joins its neighbors into a new syllable.
            string bridge = Read(raw[index], raw[index + 2]);
            if (bridge != "-") Add(string.Join(' ', left.Take(split).Append(bridge).Concat(right.Skip(split + 1))));
        }
        foreach (string line in deferred) Add(line);
        return results.ToArray();

        void Add(string line)
        {
            if (line.Length > budget || results.Contains(line)) return;
            budget -= line.Length;
            results.Add(line);
        }
    }

    // Validate against the original keystrokes, not just the prompt's shortlist.
    // A mistyped letter can itself produce a perfectly legal Xiaohe syllable.
    internal static bool Matches(string raw, string[] readings)
    {
        if (!ValidKeys(raw) || readings == null || Math.Abs(2 * readings.Length - raw.Length) > 1 ||
            readings.Any(string.IsNullOrWhiteSpace)) return false;
        if (raw.Length % 2 != 0) return Matches(OddCandidates(raw, int.MaxValue), readings);

        bool changed = false;
        for (int i = 0; i < readings.Length; i++)
        {
            char first = raw[2 * i], last = raw[2 * i + 1];
            string[] actual = readings[i].Split('/', StringSplitOptions.RemoveEmptyEntries);
            string original = Read(first, last);
            if (original != "-" && Compatible(original, actual)) continue;
            if (changed || !Compatible(Alternatives(first, last), actual)) return false;
            changed = true;
        }
        return true;
    }

    private static bool Compatible(string expected, string[] actual) =>
        expected.Split('/').Intersect(actual, StringComparer.Ordinal).Any();

    // A key-level edit can move every following syllable boundary, even across
    // the start of the literal Latin fragment. Find unchanged spans from both ends.
    internal static object Paths(string raw)
    {
        if (!PathKeys(raw)) return null;
        int[] left = Costs(raw);
        int min = left[^1];
        if (min > MaxEdits) return null;
        int[] right = Costs(raw, backward: true);
        var runs = new List<string>();
        for (int parity = 0; parity <= 1; parity++)
        {
            var span = new List<string>();
            for (int i = parity; i <= raw.Length; i += 2)
            {
                if (i + 1 < raw.Length && left[i] + right[raw.Length - i - 2] == min)
                {
                    string reading = Read(raw[i], raw[i + 1]);
                    if (reading != "-")
                    {
                        span.Add(reading);
                        continue;
                    }
                }
                if (span.Count == 0) continue;
                runs.Add($"{i - 2 * span.Count}:{string.Join(' ', span)}");
                span.Clear();
            }
        }
        return new { min_edits = min, runs, keymap = KeyMap };
    }

    private const int MaxEdits = 2;
    private static bool PathKeys(string raw) => raw is { Length: >= 2 and <= 80 } && raw.All(char.IsAsciiLetterLower);

    internal static string ExactSuffix(string raw)
    {
        if (!PathKeys(raw)) return "";
        int start = raw.Length;
        while (start >= 2 && Read(raw[start - 2], raw[start - 1]) != "-") start -= 2;
        return raw[start..];
    }

    private static readonly string KeyMap = string.Join(' ', Enumerable.Range(0, Syllables.Length)
        .Where(i => Syllables[i] != "-").Select(i => $"{(char)('a' + i / 26)}{(char)('a' + i % 26)}={Syllables[i]}"));

    // One reading may correspond to multiple keys and vice versa. Keep all of
    // them during validation, without enumerating whole-sentence combinations.
    private static readonly Dictionary<string, int[]> PairsByReading = Enumerable.Range(0, Syllables.Length)
        .Where(i => Syllables[i] != "-")
        .SelectMany(i => Syllables[i].Split('/').Select(reading => (reading, i)))
        .GroupBy(item => item.reading).ToDictionary(group => group.Key, group => group.Select(item => item.i).ToArray());

    internal static string UnambiguousKeys(string reading)
    {
        if (reading == null || !PairsByReading.TryGetValue(reading, out var codes) || codes.Length != 1) return null;
        return $"{(char)('a' + codes[0] / 26)}{(char)('a' + codes[0] % 26)}";
    }

    internal static bool MatchesPath(string raw, string[] readings) => Fits(raw, readings, MaxEdits);

    // A mistyped stretch may be split between two parts of a single commit.
    // Only relax that small join if both outer readings match without edits.
    internal static bool MatchesJoin(string keys, int boundary, string[] readings)
    {
        int left = Math.Max(0, boundary - 6);
        int right = boundary + 2 + keys.Length % 2;
        if (boundary < 2 || boundary % 2 != 0 || right + 6 > keys.Length ||
            Math.Abs(2 * readings.Length - keys.Length) > 2) return false;
        int first = left / 2, last = readings.Length - (keys.Length - right) / 2;
        if (last <= first) return false;
        for (int i = 0; i < readings.Length; i++)
        {
            if (i >= first && i < last) continue;
            int at = i < first ? 2 * i : right + 2 * (i - last);
            if (readings[i] == null || !Compatible(Read(keys[at], keys[at + 1]), readings[i].Split('/'))) return false;
        }
        return Fits(keys[left..right], readings[first..last], 4);
    }

    private static bool Fits(string raw, string[] readings, int budget)
    {
        if (!PathKeys(raw) || readings == null || readings.Length == 0 ||
            Math.Abs(2 * readings.Length - raw.Length) > MaxEdits) return false;
        var allowed = new bool[readings.Length, Syllables.Length];
        for (int i = 0; i < readings.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(readings[i])) return false;
            foreach (string reading in readings[i].Split('/'))
                if (PairsByReading.TryGetValue(reading, out var pairs))
                    foreach (int pair in pairs) allowed[i, pair] = true;
        }
        return Costs(raw, allowed: allowed, budget: budget)[^1] <= budget;
    }

    // State = consumed raw keys, produced corrected keys and the first half of
    // the pending pair (0 = at a syllable boundary). With two edits the two
    // lengths differ by at most two, so five diagonals suffice. Each transition
    // advances at least one cursor. A more costly path to the same state is
    // interchangeable with the cheaper one for every possible continuation.
    private static int[] Costs(string raw, bool backward = false, bool[,] allowed = null, int budget = MaxEdits)
    {
        int width = 2 * budget + 1, infinity = budget + 1;
        int n = raw.Length, limit = allowed == null ? n + budget : 2 * allowed.GetLength(0);
        var distance = Enumerable.Repeat(infinity, (n + 1) * width * 27).ToArray();
        var complete = Enumerable.Repeat(infinity, n + 1).ToArray();
        distance[At(0, 0, 0)] = 0;
        for (int i = 0; i <= n; i++)
        for (int j = Math.Max(0, i - budget); j <= Math.Min(limit, i + budget); j++)
        for (int state = 0; state < 27; state++)
        {
            int cost = distance[At(i, j, state)];
            if (cost > budget) continue;
            if (state == 0 && (allowed == null || j == limit)) complete[i] = Math.Min(complete[i], cost);
            if (i < n) Put(i + 1, j + 1, Next(state, Key(i), j), cost);
            if (cost == budget) continue;

            if (i < n) Put(i + 1, j, state, cost + 1);
            for (int key = 0; key < 26; key++)
            {
                int next = Next(state, key, j);
                Put(i, j + 1, next, cost + 1);
                if (i < n) Put(i + 1, j + 1, next, cost + 1);
            }
            if (i + 1 >= n) continue;
            int swapped = Next(state, Key(i + 1), j);
            Put(i + 2, j + 2, Next(swapped, Key(i), j + 1), cost + 1);

            // The two overlapping transposition cases not already expressible
            // as two ordinary edits are axb -> ba and ab -> bxa.
            if (cost + 2 > budget) continue;
            if (i + 2 < n)
                Put(i + 3, j + 2, Next(Next(state, Key(i + 2), j), Key(i), j + 1), cost + 2);
            for (int key = 0; key < 26; key++)
                Put(i + 2, j + 3, Next(Next(swapped, key, j + 1), Key(i), j + 2), cost + 2);
        }
        return complete;

        int Key(int index) => raw[backward ? n - index - 1 : index] - 'a';
        int At(int i, int j, int state) => (i * width + j - i + budget) * 27 + state;
        void Put(int i, int j, int state, int cost)
        {
            if (state < 0) return;
            int index = At(i, j, state);
            if (cost < distance[index]) distance[index] = cost;
        }
        int Next(int pending, int key, int index)
        {
            if (pending < 0 || index >= limit) return -1;
            if (pending == 0) return key + 1;
            int pair = backward ? key * 26 + pending - 1 : (pending - 1) * 26 + key;
            bool valid = allowed == null ? Syllables[pair] != "-" : allowed[index / 2, pair];
            return valid ? 0 : -1;
        }
    }

    internal static bool Matches(string[] candidates, string[] readings)
    {
        if (candidates == null || readings == null || readings.Length == 0 ||
            readings.Any(string.IsNullOrWhiteSpace)) return false;
        var actual = readings.Select(reading => reading.Split('/', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        foreach (string candidate in candidates)
        {
            string[] expected = candidate.Split(' ');
            if (expected.Length != actual.Length) continue;
            int i = 0;
            while (i < actual.Length && Compatible(expected[i], actual[i])) i++;
            if (i == actual.Length) return true;
        }
        return false;
    }

    internal static void Verify(Action<bool, string> require)
    {
        require(Syllables.Length == 26 * 26 && Syllables.Count(value => value != "-") == 424, "小鹤音节表不完整");
        require(UnambiguousKeys("dian") == "dm" && UnambiguousKeys("ju") == null &&
            UnambiguousKeys("le/yue") == null && UnambiguousKeys(null) == null && UnambiguousKeys("") == null,
            "双拼回推未排除多音、多码或空读音");
        const string keys = "fhdehxyrlikdmjlexmhx";
        string[] readings = "fang de hua yuan li kai man le xian hua".Split(' ');
        var missing = Candidates(keys.Remove(1, 1));
        require(missing.Length == 2 && Matches(missing, readings) &&
            Matches(missing, "fang de/di hua yuan li kai man le/yue xian hua".Split(' ')), "小鹤漏键未还原花园例句");
        require(!Matches(missing, "fang de hua yuan li kai man le xian shu".Split(' ')) &&
            !Matches(missing, new[] { "fang", null }) &&
            !Matches(new[] { "ni hao", "ta men" }, new[] { "ni", "men" }), "读音验证接受了不完整或跨方案拼接的结果");
        for (int i = 0; i < keys.Length; i++)
            require(Matches(Candidates(keys.Remove(i, 1)), readings) &&
                Matches(Candidates(keys.Insert(i, "x")), readings) && Matches(keys.Remove(i, 1), readings) &&
                Matches(keys.Insert(i, "x"), readings), "音节中间或边界多键、漏键无法恢复");

        const string raw = "wzyigegghelidefhui", clean = "yzyigegghelidefhui";
        const string full = "you yi ge geng he li de fang shi";
        const string joined = "tdyzmhdm" + raw;
        var possible = ("tai you mei " + full).Split(' ');
        require(!MatchesPath(joined, possible) && MatchesJoin(joined, 8, possible) &&
            !MatchesJoin(joined, 8, ("tai you mei " + full.Replace("fang", "feng")).Split(' ')) &&
            !MatchesJoin(joined, 8, ("da you mei " + full).Split(' ')), "交界处组合纠错越过完整的前后音节");
        string[] expected = full.Split(' ');
        require(Candidates(clean).Single() == full && Matches(clean, expected) &&
            Matches(Candidates(raw), expected) && Matches(raw, expected) &&
            Matches(raw, "wei yi ge geng he li de fang shi".Split(' ')), "合法双拼或错一键的双拼未保留可用读音");
        require(Matches(clean, "you yi ge ge he li de fang shi".Split(' ')) &&
            !Matches(clean, "you yi ge hao he li de fang shi".Split(' ')) &&
            !Matches(raw, "you yi ge ge he li de fang shi".Split(' ')) && Candidates("wzwz").Length == 0,
            "合法音节间替换没有限制为一个按键");
        require(Matches("lo", new[] { "luo" }) && Matches("fhe", new[] { "fang", "de" }) &&
            Matches("fhde", new[] { "fang", "de/di" }) && Candidates("a3abc").Length == 0 &&
            Candidates("ABCde").Length == 0 && Candidates("a").Length == 0 &&
            Candidates(new string('a', 65)).Length == 0 && Candidates(new string('a', 63)).Sum(s => s.Length) <= 2000,
            "双拼键序的修复范围或预算错误");
        require(ExactSuffix(raw) == raw[2..] && ExactSuffix(clean) == clean && ExactSuffix("wz") == "" &&
            ExactSuffix(keys.Remove(1, 1)) == keys[2..] && Costs(raw)[^1] == 1 && Costs(clean)[^1] == 0 &&
            Paths("wqwqwqwqwq") == null && Paths(new string('a', 80)) != null, "双拼后缀或双向路径边界错误");
        string[] pair = { "fang", "de/di" };
        require(MatchesPath("fdhe", pair) && MatchesPath("fdxhe", pair) && MatchesPath("dfe", pair) &&
            MatchesPath("fe", pair) && MatchesPath("fhhdee", pair) && MatchesPath("fjde", pair) &&
            MatchesPath("fjda", pair) && !MatchesPath("qjda", pair) &&
            MatchesPath(raw, expected) && MatchesPath(clean, "you yi ge hao he li de fang shi".Split(' ')) &&
            !MatchesPath(raw, "you yi ge hao he li de fang shi".Split(' ')), "双拼跨音节换位、补删键或两键预算错误");
    }
}
