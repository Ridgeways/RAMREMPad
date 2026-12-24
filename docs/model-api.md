# 模型接口

[项目首页](../README.md) · [连接设置](guide.md#模型设置) · [异步处理原理](architecture.md) · [数据与隐私](privacy.md)

本文面向为 RAMREMPad 编写模型服务的开发者，描述 v0.6.1 客户端的请求与响应。只想接入现成模型时，按[使用手册](guide.md#上屏并改句)设置即可。

## 接口约定

- 在模型设置中填完整的推理 URL 和模型名。云端用 HTTPS，回环地址可用 HTTP。上屏前的本地预测只接受本机回环地址。
- 自定义服务可实现兼容 Chat Completions 的接口。客户端以 `POST` 发送 UTF-8 JSON，包含 `model`、`stream: false` 和 `messages`。有密钥时使用 Bearer 认证。Claude Messages 使用独立的请求封装、`system` 和 `x-api-key`。
- Chat Completions 的最后一条用户消息里，`content` 是**序列化后的任务 JSON 字符串**。之前的消息包含指令，也可能包含上下文。只有候选请求使用 `task: "candidate"`。改句、校对和错键修复按指令及目标字段区分。
- 将结果对象序列化成字符串，放进 `choices[0].message.content`。只返回所需字段。候选结果可另带布尔值 `evaluated`。客户端会拒绝多余的结果字段、错误的类型或重复字段。可在外层提供 `usage` 统计。

以下示例使用虚构文本，省略了服务商特有的推理参数。只有第一组展示完整的外层封装。

## 本地候选

实时输入服务收到的请求形如下面的例子。示例压缩了系统指令，实际客户端会按当前输入方案、声调和形码约束生成指令。

```json
{
  "model": "example-model",
  "stream": false,
  "messages": [
    {"role": "system", "content": "只返回待选部分的完整候选。"},
    {"role": "user", "content": "{\"task\":\"candidate\",\"scheme\":\"double_pinyin_flypy\",\"keys\":\"yzxl\",\"preedit\":\"you xiang\",\"context\":\"加满汽油后，盖好\",\"candidates\":[\"邮箱\",\"油箱\"],\"wholeSyllables\":16}"}
  ]
}
```

```json
{
  "choices": [
    {"message": {"role": "assistant", "content": "{\"candidate\":\"油箱\",\"evaluated\":true}"}}
  ]
}
```

| 字段 | 含义 |
| --- | --- |
| `scheme`、`keys`、`preedit` | 输入方案、原始键序和预编辑文本。分段选词后只提交待选部分 |
| `context` | 光标前文，分段选词时还包括已选前缀 |
| `candidates` | 原生候选。返回整段待选结果，不要重复已上屏的文字 |
| `fixedCharacters` | 可选的逐音节约束。汉字为已锁定的字，点号表示仍可推断的位置 |
| `wholeSyllables` | 可选的整句生成上限，默认 16，范围 8–48 |
| `compositionId` | 可选的连续输入标识，退格、重输或切换组字范围后更新 |

配套的 VimeML 小鹤双拼服务把每个完整的待选音节计为一个字，声调和形码不另占字数。超过上限或模型容量时，服务随输入长度调整末段生成范围，再把前段的多种选词与新结果拼成完整候选，结合后文重新评分。手选部分保持不变。调大上限可能使推理赶不上上屏，建议先用默认值。第三方服务可忽略这两个字段。

自动校对和补键试读不使用 `wholeSyllables`、`compositionId`。模型拒绝推断时可返回 `{"candidate":null,"evaluated":false}`，只返回 `{"candidate":null}` 也可表示没有更好的候选。服务超时或不可用时，编辑器仍可用 Rime 上屏。

`evaluated: true` 表示模型实际推理过，`false` 表示跳过。底栏区分换词、推理后保留首选、跳过、服务已响应和连接失败。改句或校对失败时，点击右下角错误提示可查看记录。

## 上屏并改句与分句重选

下列 JSON 示例展示解析 `content` 后的数据。在目标消息之前，可能有包含 `before` 和 `after` 的上下文消息。上下文仅供判断，不应重复写入答案。

```json
{"before":"加满汽油后，盖好"}
```

```json
{"text":"□□。","pinyin":["you","xiang"],"pinyin_offsets":[0,1]}
```

服务返回目标范围的完整写法，保留原来的标点、空白和未标注字符。

```json
{"replacement":"油箱。"}
```

- `pinyin_offsets` 是相对目标字符串的 **UTF-16 零基偏移量**，与 `pinyin` 逐项对应。`v` 表示 ü，`/` 分隔可能的读音，数字 1–4 表示指定声调。普通汉字模板位使用 `□`，占两个 UTF-16 单元的汉字用 `🟥` 保持偏移。
- 左 `Alt` 确认的本次输入和普通分句重选都走分句请求。首轮遮盖待选汉字。手动重选短语时，`rejected` 从首轮起就给出需要排除的原写法。自动改句只发一轮。
- `selection_hints` 的每项含 `offset`、`length`、`kind`。类型 `number`、`pointer`、`shape` 分别表示数字选字、鼠标选择和形码。
- `term_hints` 的每项含 `offset` 和 `text`。只在普通手动分句、上屏并改句或手动短语重选中可能出现。详见[个人短词提示](privacy.md#哪些词会随请求发送)。
- `english_spans` 标记目标内有输入记录的英文。每项的 `offset` 从目标开头按 UTF-16 单元从零计数，`length` 也按 UTF-16 单元计。目标为 `□API□` 时，`[{"offset":1,"length":3}]` 要求保留 `API` 的拼写和大小写。多个词的顺序也须保持不变。分批校对也可能包含此字段。
- 允许无结果时返回 `{"replacement":null}`。手动改句可能重试一次，第二轮的 `retry` 会标明原因。空答案为 `empty`，未填完模板为 `unfilled`，正文未变为 `unchanged`，改动了受保护的英文为 `english_changed`。普通分句重试会提供原文。只换句末标点视为正文未变。两次请求都会计入用量。

## 分批校对

手动选区校对和自动批量校对发送原文。下面是一个批次的目标与对应修改。

```json
{"text":"给邮箱加满汽油。","pinyin":["gei","you","xiang","jia","man","qi","you"],"pinyin_offsets":[0,1,2,3,4,5,6],"protected_offsets":[0]}
```

```json
{"edits":[{"offset":1,"from":"邮","to":"油"}]}
```

每个修改只替换一个汉字，`offset` 必须来自 `pinyin_offsets` 且不能重复。`from` 必须匹配原文，`to` 必须是 UTF-16 长度相同的单个汉字。`protected_offsets` 标记受保护位置。有疑问时保留原文，无需修改时返回 `{"edits":[]}`。批量请求不触发强制重选，也不含 `term_hints`。

两项自动功能若选择「沿用本地预测模型」，使用上面的 `candidate` 路径分段复核，服务不必再实现 `replacement` 或 `edits` 才能处理这条路径。

## 小鹤双拼错键

出现 `repair` 时，按 `repair.keys` 和读音线索还原需要修复的片段。`offset` 和 `length` 标出字母串，`start` 可提前到相邻的误切汉字处。`paths` 和 `candidates` 提供可行读音或候选。`suffix_hint` 是可选的本地试读结果，`inferred_prefix` 表示前缀来自反查。

只把修复片段放进 `replacement`，不返回整句。即使 `pinyin` 为空也可能存在可解码的 `repair.keys`。编辑器在本机核对读音和按键改动，候选需由用户确认。此路径不发送个人短词提示，不进行第二轮重选。

## 缓存与调试

自动校对、自动改句、手动分句和手动选区分别使用各自的指令和请求格式。同一次手动改句的两轮共用固定指令和上下文，把本轮的词条、目标和重选原因放在最后。支持显式缓存的接口可以复用相同的前缀。实际命中和写入以「文件 → 云端用量」中服务返回的统计为准。

支持显式缓存的连接可能把长前文拆分为稳定片段和移动边缘。除 `before` 外，服务还可能收到 `earlier`、`recent`。按原文顺序理解三者，`earlier` 在 `before` 之前，`recent` 在它之后。客户端不会为缓存额外发送文档标识。

「测试连接」不会生成文本。联调时还要用通用例句检查生成、格式解析和无结果回退。请勿在公开的日志或问题报告中附上真实请求、授权标头和个人词条。

[请求和解析源码](../weasel-lab/TrialCloudDecoder.cs) · [目标模板](../weasel-lab/TrialCloudTarget.cs) · [错键处理](../weasel-lab/TypingWindow.SpellingRepair.cs)
