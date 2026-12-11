using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

internal static class TrialCloudReasoning
{
    internal const string Auto = "auto";
    internal const string Compatible = "compatible";
    private const string OpenAi = "openai";
    private const string DeepSeek = "deepseek";
    private const string DashScope = "dashscope";
    private const string OpenRouter = "openrouter";
    internal const string Claude = "claude";
    private const string Gemini = "gemini";
    private const string Kimi = "kimi";
    private const string Zhipu = "zhipu";
    private const string Ark = "ark";
    private const string SiliconFlow = "siliconflow";
    private const string MiniMax = "minimax";
    private const string Groq = "groq";

    internal static IReadOnlyList<(string Id, string Label)> Providers { get; } = Array.AsReadOnly(new[]
    {
        (Auto, "自动识别"), (OpenAi, "OpenAI"), (DeepSeek, "DeepSeek"),
        (DashScope, "阿里云百炼"), (OpenRouter, "OpenRouter"), (Claude, "Claude Messages"),
        (Gemini, "Google Gemini"), (Kimi, "月之暗面 Kimi"), (Zhipu, "智谱 GLM"),
        (Ark, "火山方舟"), (SiliconFlow, "硅基流动"), (MiniMax, "MiniMax"), (Groq, "Groq"),
        (Compatible, "兼容接口（手动）")
    });

    internal static IReadOnlyList<(string Label, string Address)> EndpointPresets { get; } = Array.AsReadOnly(new[]
    {
        ("OpenAI", "https://api.openai.com/v1/chat/completions"),
        ("DeepSeek", "https://api.deepseek.com/v1/chat/completions"),
        ("阿里云百炼（中国内地）", "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions"),
        ("阿里云百炼（国际）", "https://dashscope-intl.aliyuncs.com/compatible-mode/v1/chat/completions"),
        ("OpenRouter", "https://openrouter.ai/api/v1/chat/completions"),
        ("Anthropic Claude", "https://api.anthropic.com/v1/messages"),
        ("Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions"),
        ("月之暗面 Kimi（中国内地）", "https://api.moonshot.cn/v1/chat/completions"),
        ("月之暗面 Kimi（国际）", "https://api.moonshot.ai/v1/chat/completions"),
        ("智谱 GLM", "https://open.bigmodel.cn/api/paas/v4/chat/completions"),
        ("火山方舟", "https://ark.cn-beijing.volces.com/api/v3/chat/completions"),
        ("硅基流动", "https://api.siliconflow.cn/v1/chat/completions"),
        ("MiniMax", "https://api.minimax.io/v1/chat/completions"),
        ("Groq", "https://api.groq.com/openai/v1/chat/completions"),
        ("Ollama（本机）", "http://127.0.0.1:11434/v1/chat/completions"),
        ("LM Studio（本机）", "http://127.0.0.1:1234/v1/chat/completions")
    });

    private static readonly IReadOnlyList<(string Id, string Label)> DefaultOnly = Levels();
    private static readonly IReadOnlyList<(string Id, string Label)> GenericEfforts =
        Levels("none", "minimal", "low", "medium", "high", "xhigh", "max");
    private static readonly IReadOnlyList<(string Id, string Label)> ThreeEfforts = Levels("low", "medium", "high");
    private static readonly IReadOnlyList<(string Id, string Label)> DeepSeekEfforts = Levels("none", "low", "high", "max");
    private static readonly IReadOnlyList<(string Id, string Label)> Qwen4Efforts = Levels("none", "low", "high", "xhigh");
    private static readonly IReadOnlyList<(string Id, string Label)> Qwen38Efforts = Levels("none", "low", "medium", "xhigh");
    private static readonly IReadOnlyList<(string Id, string Label)> QwenToggle = Levels("none", "on");
    private static readonly IReadOnlyList<(string Id, string Label)> KimiEfforts = Levels("low", "high", "max");

    internal static string NormalizeProvider(string provider)
    {
        string id = (provider ?? "").Trim().ToLowerInvariant();
        return Providers.Any(item => item.Id == id) ? id : Auto;
    }

    internal static Profile Resolve(string provider, string address, string model)
    {
        string id = NormalizeProvider(provider);
        if (id == Auto) id = IdentifyHost(address);
        string modelId = (model ?? "").Trim().ToLowerInvariant();
        return id switch
        {
            OpenAi => new Profile(id, OpenAiOptions(modelId)),
            DeepSeek when modelId is "deepseek-flash" or "deepseek-v4-pro" or "deepseek-v4-flash" or "deepseek-v4-flash-vision-exp" =>
                new Profile(id, DeepSeekEfforts, aliases: NormalizeDeepSeek),
            DashScope => DashScopeProfile(modelId),
            OpenRouter when modelId is not ("" or "openrouter/auto" or "openrouter/free") =>
                new Profile(id, GenericEfforts, encoding: Encoding.OpenRouter),
            Kimi when modelId.StartsWith("kimi-k3", StringComparison.Ordinal) => new Profile(id, KimiEfforts),
            Kimi when RemoveDateSuffix(modelId) == "kimi-k2.6" =>
                new Profile(id, QwenToggle, encoding: Encoding.NestedThinkingToggle),
            Groq when modelId is "openai/gpt-oss-20b" or "openai/gpt-oss-120b" => new Profile(id, ThreeEfforts),
            Compatible => new Profile(id, GenericEfforts),
            _ => new Profile(id, DefaultOnly)
        };
    }

    private static string IdentifyHost(string address)
    {
        if (!Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps)
            return Auto;

        string host = endpoint.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host switch
        {
            "api.openai.com" or "us.api.openai.com" or "eu.api.openai.com" or "au.api.openai.com" or
            "in.api.openai.com" or "jp.api.openai.com" or "mtls-us.api.openai.com" or "mtls-eu.api.openai.com" => OpenAi,
            "api.deepseek.com" => DeepSeek,
            "dashscope.aliyuncs.com" or "dashscope-intl.aliyuncs.com" or "dashscope-us.aliyuncs.com" or
            "cn-hongkong.dashscope.aliyuncs.com" or "coding.dashscope.aliyuncs.com" or "coding-intl.dashscope.aliyuncs.com" => DashScope,
            _ when host.EndsWith(".maas.aliyuncs.com", StringComparison.Ordinal) => DashScope,
            "openrouter.ai" => OpenRouter,
            "api.anthropic.com" when endpoint.AbsolutePath.TrimEnd('/').Equals("/v1/messages", StringComparison.Ordinal) => Claude,
            "generativelanguage.googleapis.com" => Gemini,
            "api.moonshot.cn" or "api.moonshot.ai" => Kimi,
            "open.bigmodel.cn" => Zhipu,
            "ark.cn-beijing.volces.com" => Ark,
            "api.siliconflow.cn" or "api.siliconflow.com" => SiliconFlow,
            "api.minimax.io" or "api.minimaxi.com" => MiniMax,
            "api.groq.com" => Groq,
            _ => Auto
        };
    }

    internal static bool SupportsExplicitPromptCache(Uri endpoint, string model)
    {
        if (IdentifyHost(endpoint.AbsoluteUri) != OpenAi ||
            !string.Equals(endpoint.AbsolutePath.TrimEnd('/'), "/v1/chat/completions", StringComparison.Ordinal))
            return false;

        string id = RemoveDateSuffix(model.Trim().ToLowerInvariant());
        return id == "gpt-5.6" || id.StartsWith("gpt-5.6-", StringComparison.Ordinal) ||
            id.StartsWith("gpt-6-", StringComparison.Ordinal) || id.StartsWith("gpt-6.", StringComparison.Ordinal);
    }

    // OpenAI model pages and Chat Completions reference document differing effort sets.
    // https://developers.openai.com/api/docs/models
    private static IReadOnlyList<(string Id, string Label)> OpenAiOptions(string model)
    {
        string id = RemoveDateSuffix(StripProvider(model, "openai/"));
        return id switch
        {
            "gpt-5" or "gpt-5-mini" or "gpt-5-nano" => Levels("minimal", "low", "medium", "high"),
            "gpt-5.1" => Levels("none", "low", "medium", "high"),
            "gpt-5.2" or "gpt-5.4" or "gpt-5.4-mini" or "gpt-5.4-nano" or "gpt-5.5" =>
                Levels("none", "low", "medium", "high", "xhigh"),
            "gpt-5.6" or "gpt-5.6-astra" or "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna" or
            "gpt-6-sol" or "gpt-6-luna" or "gpt-6.1-terra" =>
                Levels("none", "low", "medium", "high", "xhigh", "max"),
            "gpt-6-astra" or "gpt-6.1-sol" or "gpt-6.2-astra" or "gpt-6.2-sol" =>
                Levels("low", "medium", "high", "xhigh", "max"),
            "o1" or "o3" or "o3-mini" or "o4-mini" => ThreeEfforts,
            _ => DefaultOnly
        };
    }

    // The dashscope-compatible API supports discrete levels on newer Qwen models
    // and an explicit thinking switch on older hybrid models.
    // https://www.alibabacloud.com/help/en/model-studio/qwen-api-via-openai-chat-completions
    private static Profile DashScopeProfile(string model)
    {
        return model switch
        {
            "qwen4-max" => new Profile(DashScope, Qwen4Efforts, aliases: NormalizeQwen4),
            "qwen3.8-max" or "qwen3.8-max-0902" or "qwen3.8-flash" or "qwen3.6-flash" or "qwen3.6-flash-2026-04-16" =>
                new Profile(DashScope, Qwen38Efforts, aliases: NormalizeQwen38),
            "qwen3.7-max" or "qwen3.7-max-2026-05-20" or "qwen3.7-max-2026-06-08" or "qwen3.7-plus" or
            "qwen3.7-plus-2026-05-26" or "qwen3.7-flash" or "qwen3.7-flash-2026-07-15" or "qwen3.6-plus" or
            "qwen3.6-plus-2026-04-02" or "qwen3.5-plus" or "qwen3.5-flash" =>
                new Profile(DashScope, QwenToggle, encoding: Encoding.ThinkingToggle),
            "deepseek-v4.1-flash" or "deepseek-v4-flash-0731" or "deepseek-v4-pro-0813" =>
                new Profile(DashScope, Levels("low", "high", "max"), aliases: NormalizeDeepSeek),
            "deepseek-v4-pro" or "glm-5" or "glm-5.1" or "glm-5.2" => new Profile(DashScope, Levels("high", "max")),
            _ => new Profile(DashScope, DefaultOnly)
        };
    }

    private static string StripProvider(string model, string prefix) =>
        model.StartsWith(prefix, StringComparison.Ordinal) ? model[prefix.Length..] : model;

    private static string RemoveDateSuffix(string name)
    {
        const int suffixLength = 11;
        return name.Length > suffixLength && name[^suffixLength] == '-' &&
            DateOnly.TryParseExact(name.AsSpan(name.Length - suffixLength + 1), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _) ? name[..^suffixLength] : name;
    }

    private static string NormalizeDeepSeek(string effort) => effort switch
    {
        "minimal" => "low",
        "medium" or "xhigh" => "high",
        "ultra" => "max",
        _ => effort
    };

    private static string NormalizeQwen4(string effort) => effort switch
    {
        "minimal" => "low",
        "medium" => "high",
        "max" => "xhigh",
        _ => effort
    };

    private static string NormalizeQwen38(string effort) => effort switch
    {
        "minimal" => "low",
        "high" or "max" => "xhigh",
        _ => effort
    };

    private static IReadOnlyList<(string Id, string Label)> Levels(params string[] values) => Array.AsReadOnly(values
        .Select(id => (id, id switch
        {
            "none" => "关闭思考", "on" => "开启思考", "minimal" => "极低", "low" => "低", "medium" => "中",
            "high" => "高", "xhigh" => "极高", "max" => "最高", _ => id
        })).Prepend(((string)null, "厂商默认")).ToArray());

    internal enum Encoding { Effort, ThinkingToggle, NestedThinkingToggle, OpenRouter }

    internal sealed class Profile
    {
        private readonly Encoding encoding;
        private readonly Func<string, string> aliases;

        internal Profile(string id, IReadOnlyList<(string Id, string Label)> options,
            Encoding encoding = Encoding.Effort, Func<string, string> aliases = null)
        {
            ProviderId = id;
            Options = options;
            this.encoding = encoding;
            this.aliases = aliases;
        }

        internal string ProviderId { get; }
        internal IReadOnlyList<(string Id, string Label)> Options { get; }

        internal string NormalizeSavedEffort(string effort)
        {
            if (string.IsNullOrWhiteSpace(effort)) return null;
            string id = effort.Trim().ToLowerInvariant();
            if (aliases != null) id = aliases(id);
            return Options.Any(option => option.Id == id) ? id : null;
        }

        internal Dictionary<string, object> RequestParameters(string effort)
        {
            var parameters = new Dictionary<string, object>();
            if (string.IsNullOrWhiteSpace(effort)) return parameters;

            string id = NormalizeSavedEffort(effort)
                ?? throw new InvalidOperationException("当前接口或模型不支持所选推理强度。");
            switch (encoding)
            {
                case Encoding.ThinkingToggle:
                    parameters.Add("enable_thinking", id == "on");
                    break;
                case Encoding.NestedThinkingToggle:
                    parameters.Add("thinking", new { type = id == "on" ? "enabled" : "disabled" });
                    break;
                case Encoding.OpenRouter:
                    parameters.Add("reasoning", new { effort = id });
                    break;
                default:
                    parameters.Add("reasoning_effort", id);
                    break;
            }
            return parameters;
        }
    }
}
