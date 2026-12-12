# RAMREMPad

<img src="RAMREMPad.png" width="80" height="80" alt="RAMREMPad 图标">

**拉姆蕾姆记事本**

RAMREMPad 是为连续打中文长句做的输入记事本。端侧模型能快速给出候选，遇到复杂上下文仍会选错。更强的云端模型有机会纠正这些错词，也需要等待。RAMREMPad 把**继续输入**和**等高质量改句**分开，让用户先按自己的节奏把话打出来。

**REM（Real-time Edge Model）** 在上屏前用本地模型校对候选。**RAM（Remote Asynchronous Model）** 在上屏后按需改句。发现旧句有错词，按 `F8` 后接着打下一句。模型用原始拼音和上下文修正旧句，光标留在当前输入位置。

**Pad（Notepad）** 保存正在写的长文本。用段落导航找到所需内容，单独复制一段，或勾选分散在文中的几段，按正文顺序一次复制给另一个对话。

## 长句输入演示

**连续打字，上屏前由 REM 校对。** 这里实际输入一段长句的小鹤双拼键序，并调用本机的 VimeML 200M。

![连续双拼输入长句与端侧校对](docs/demo/rem-local.gif)

**上一句交给 RAM，手上继续写下一句。** 按 `F8` 送出含同音错字的旧句，紧接着输入下一句。结果返回时，旧句在原位置改正，后文留在当前光标处。动图使用固定的本机测试响应演示异步流程。

![后台改正旧句，同时继续输入下一句](docs/demo/ram-rewrite.gif)

**写好长文，只带走需要的段落。** 从通用说明中选两段不相邻的文字，按正文顺序一起复制。

![选择不相邻段落并按正文顺序复制](docs/demo/pad-paragraphs.gif)

## 下载和启动

在 [GitHub Releases](https://github.com/Ridgeways/RAMREMPad/releases/latest) 下载 Windows 安装版或解压版。首次使用可以直接打字，模型和个人形码表都按需配置。

需要 64 位 Windows 和 [.NET 8 Desktop Runtime（x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0)。两个 Windows 版本均已包含公共输入资源。

- 安装版 `RAMREMPad-v0.1.0-windows-x64.msi` 为当前用户安装，创建桌面和开始菜单快捷方式，可从 Windows 搜索打开。在「设置 → 应用 → 已安装的应用」中卸载，个人设置、词频和恢复草稿会保留。
- 解压版 `RAMREMPad-v0.1.0-windows-x64.zip` 完整解压到可写目录后，打开 `RAMREMPad.exe`。

按 `Ctrl+N` 新建窗口，按 `Ctrl+T` 新建标签页。拖入一个或多个 `.md`、`.markdown` 或 `.txt` 文件，或按 `Ctrl+O` 打开。重复打开同一文件会切回原窗口的对应标签页。

按 `Ctrl+E` 切换渲染和源码视图，单按 `Shift` 切换中英文。`Ctrl+Shift+C` 复制当前段落，顶部可多选段落后一次复制。左侧目录和右侧段落导航都能跳转到正文。

如需将 RAMREMPad 添加到 Windows 的 Markdown 打开方式，从完整解压的目录运行 `pwsh -NoProfile -File .\Register-Markdown.ps1`。脚本为当前用户登记 RAMREMPad 及配套文件图标。在 Windows 的「默认应用」中选用 RAMREMPad 后，关联的 Markdown 文件使用这枚图标。源码构建后也可从 `ramrempad` 目录运行同一脚本。

「设置 → 文件」里的自动保存原文件默认开启。已有路径且有改动的文档会写回原文件，未命名文档可从本地草稿恢复。检测到文件被别的程序改动时，RAMREMPad 会停下自动写回，并保留这边的草稿。

## 中文输入

在「文件 → 设置 → 输入」中选择输入方案。支持**小鹤、自然码、微软、搜狗、智能 ABC、紫光、拼音加加、国标**八种双拼，也支持全拼。

- 可按方案启停声调键。开启时，完整音节后按 `7 / 8 / 9 / 0` 指定一、二、三、四声，轻声归入 `0`。候选框用调号显示，例如 `ni9 hao9` 显示为 `nǐ hǎo`。按 `1–6` 选择候选。
- 选中候选后按 `Ctrl+Delete` 可删除自造词，`Ctrl+Shift+Delete` 可恢复内置单字的排序。
- 逗号或句号可确认当前候选并追加标点，`-` 和 `=` 翻页。

### 个人形码表

如果需要按字形筛选候选，在「设置 → 输入 → 个人形码表」导入自己的 UTF-8 文本文件，保存并重启 RAMREMPad。可以在这里更换或移除表。导入时保存一份本机副本，原文件由你自行管理。公开包默认无表，未导入时可直接使用拼音、声调和标点。

每行写一个汉字、等号和两个小写英文字母。同一字有多个编码时分行填写。空行和以 `#` 开头的注释会被忽略。以下为自编的格式示例。

```text
山=ab
水=cd
山=ef
```

导入后，各方案可以共用一份表，按方案设置开关和按键。「后辅筛」在拼音后按 `;` 查看单字编码，再输入辅码筛选。微软、搜狗和紫光双拼默认用反引号，分号留给韵母。小鹤双拼还支持「间接辅」，在音节后按 `/` 输入辅码，再继续打后面的音节。

## 模型设置

从「文件 → 模型设置」选择用途。两种用途共用连接设置，可各自选择接口、模型名和密钥。本地纠词只连接本机回环地址，在上屏前更新拼音候选。手动改句可以连接本机或云端服务。默认按 `F8` 重选选区或光标附近的分句，按 `F9` 依次应用待确认的建议，每次一条，按 `Shift+F8` 撤回已应用的改句。也可以点击句末标记应用对应建议。三个快捷键都可在「设置 → 快捷键」更改。首次启动可直接用 Rime 输入。

可从「连接预设」填入常用接口地址，也可直接编辑地址。

| 接入方式 | 预设 |
| --- | --- |
| 云端服务 | OpenAI、DeepSeek、阿里云百炼、OpenRouter、Anthropic Claude、Google Gemini、Kimi、智谱 GLM、火山方舟、硅基流动、MiniMax、Groq |
| 本机服务 | Ollama、LM Studio |
| 手动接入 | 自定义兼容 Chat Completions 地址，可接第三方中转或本机服务 |

手动改句会向所选服务发送目标分句模板、拼音、选词方式和设置范围内的前后文。使用形码时，选词线索只标明位置、长度和类型。可以调整上下文长度和推理强度。OpenRouter 的「查询档位」读取公开模型目录。连接测试只查询模型信息或探测服务，不发送正文、拼音、候选或上下文，不请求生成文本。

本地纠词通过同一个模型 API 发送输入方案、原始键序、预编辑文本、原生候选和光标前文。分段选词时，已选文字并入前文，键序和拼音只包含待选部分。兼容 Chat Completions 的服务会在最后一条用户消息里收到 `task: "candidate"` 和这些字段，并在消息内容中返回 `{"candidate":"待选部分的完整候选"}`。返回 null 或请求超时时，编辑器使用 Rime 候选。

接入服务可在同一响应中附加 `"evaluated":true` 表示模型已推理，或附加 `"evaluated":false` 表示跳过输入。底栏会显示换词、推理后保留首选、跳过或连接失败。仅返回 `candidate:null` 时，底栏显示服务已响应，并继续使用 Rime 候选。手动改句的失败详情也可从右下角「详情」中的消息记录查看。

### 在新电脑配置本地纠词

发布包内置 Rime。使用本地模型时，先在新电脑安装所选模型、运行环境及支持上述候选请求的本机服务。服务须支持你正在用的输入方案。Ollama、LM Studio 预设负责填写常用接口地址，模型仍由相应服务加载。

1. 打开「文件 → 模型设置 → 本地纠词 → 连接」，填写完整接口地址和服务中的模型名称。服务要求密钥时，在这台电脑重新填写。
2. 若要随应用启停，点「选择程序」选中已安装、可持续运行的模型服务程序。服务需要参数或工作目录时，再打开「启动设置」。
3. 点击「测试连接」，保存后开启底栏「本地纠词」。测试可临时运行所选服务，仅检查接口是否响应，结束时关闭本次测试启动的进程。

底栏的开启状态会记住。关闭本地纠词或退出 RAMREMPad 时，会停止由它启动的服务。已在监听接口的服务会直接复用，由原来的工具管理。旧版的启动配置也会显示在设置中，可直接沿用。

个人形码表、学习词频、应用设置和恢复草稿保存在本副本的 `ramrempad/.local/profile`。选择「记住密钥」后，密钥由当前 Windows 用户的 DPAPI 加密存储。发布包从公开词表初始化，首次运行会生成自己的用户词频库。分享给其他人时请使用 Releases 中的原始安装包或压缩包。

## 从源码构建

需要 PowerShell 7.4+、7-Zip 和 .NET 8 Desktop Runtime（x64）。在源码根目录运行以下命令。初始化会下载并校验固定版本的薄荷配置、小狼毫数据和 librime 引擎，然后用该引擎生成输入索引。

```powershell
pwsh -NoProfile -File .\ramrempad\Prepare-Input.ps1
pwsh -NoProfile -File .\ramrempad\Build.ps1
& .\ramrempad\bin\RAMREMPad.exe
```

`Build.ps1 -Smoke` 可运行自动检查，本地报告保存在 `ramrempad/.local/smoke.log`。

## 项目许可

RAMREMPad 原创代码适用[免费使用与再分发许可 1.0](LICENSE)。欢迎免费使用、修改、集成和分享。原版、改版及其集成功能禁止收费提供。第三方材料沿用各自的许可。

## 公共输入资源

- 中文词库、部分方案和 Lua 来自薄荷输入法固定提交，按其 GPLv3 许可分发。构建脚本移除自定义词表入口和拆字提示，调整声调、标点和 OpenCC 配置，并让辅助码滤镜按需加载个人表。可在同一 Release 下载对应构建脚本和源码。 [薄荷输入法源码](https://github.com/Mintimate/oh-my-rime/tree/402bd08f78e624b592c6eaadf56c7d57e5110f9a) · [上游源码压缩包](https://github.com/Mintimate/oh-my-rime/archive/402bd08f78e624b592c6eaadf56c7d57e5110f9a.zip) · [辅助码滤镜原作许可](licenses/aux-code.LICENSE)
- 引擎采用 librime 1.18.0 的官方 Windows MSVC x64 构建，内含 Lua、Octagram 和 Predict 插件。引擎目录附带许可证和该构建的组件版本记录。 [librime 1.18.0 源码](https://github.com/rime/librime/tree/1.18.0) · [官方发行包](https://github.com/rime/librime/releases/tag/1.18.0)
- 基础输入数据取自小狼毫 0.17.4，沿用其上游许可。 [小狼毫源码及发行包](https://github.com/rime/weasel/releases/tag/0.17.4)
- 双拼键位参考 Rime 双拼、各方案公开键位表和国标。 [Rime 双拼](https://github.com/rime/rime-double-pinyin) · [搜狗帮助](https://shouji.sogou.com/bangzhu.php?cid=99&pid=5) · [双拼方案键位表](https://ulpb.app/schemes/) · [国标信息](https://openstd.samr.gov.cn/bzgk/std/newGbInfo?hcno=C653EF9094722AB37666AEAC31C5BE08)
