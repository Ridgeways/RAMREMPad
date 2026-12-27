# RAMREMPad

<img src="RAMREMPad.png" alt="RAMREMPad 图标" align="right" width="84" height="84">

**让思维连续，让文字处理并行。**

RAMREMPad 是一款面向长文写作和大模型交互的 Windows Markdown 编辑器。写中文时，可以整句连打，把选词留给模型。整理材料时，勾选几段就能拼出一份提示词，复制到任意聊天框。

[**下载 Windows 版**](https://github.com/Ridgeways/RAMREMPad/releases/latest) · [使用手册](docs/guide.md) · [数据与隐私](docs/privacy.md) · [更新记录](CHANGELOG.md)

## RAM + REM · 长句连打，少停下来选词

### 在编辑器里云端上屏，你继续写，模型回头改

[接入云端模型](docs/guide.md#上屏并改句)后，打完一串拼音，**按一下左 `Alt` 让当前候选先上屏，接着打下一句**。编辑器保留原始拼音，模型可以结合发出请求时已有的前后文，在后台给刚上屏的文字重新选词。

下图中，首选把“油箱”写成了“邮箱”，把“汽油”写成了“期有”。云端回复时，“然后再决定要不要去加油”还在候选框里。前面两处同时改好，手头的拼音和候选都保留着。

![按左 Alt 上屏后继续输入。云端把“邮箱”和“期有”改成“油箱”和“汽油”时，“然后再决定要不要去加油”仍在候选框中](docs/demo/ram-rewrite.gif)

可核验的同音替换能直接应用，需要你判断的改动会留在字旁。关闭「手动改句」时，左 `Alt` 只上屏。

有时写到下一句才看得出上句该用哪个词。选中原词按 `F8`，模型就能结合**后来写出的下文**和原始拼音再选一次。想少按几次键，还可以让它[遇到标点就改句，或等下文更充分再分批校对](docs/guide.md#自动改句与自动校对)。

### 连打 42 个音节，最后只按一次句号

用小鹤双拼写活动通知，中途一次也没停下来选字。整句里有“图书馆”，后面还写到“每个人都能带两本自己喜欢的书”。上屏前，本地预测已经把候选里的“救赎交换会”改成了“旧书交换会”。

![连续输入旧书交换会的活动安排，本地模型在候选框内调整同音词，再用句号上屏](docs/demo/rem-local.gif)

**正在写的文档就像一本临时词库。** 附近刚出现过的人名和术语，预测时就能参考，无需事先录入。需要指定某个字时，仍可用声调、形码或手选。

[配置本地预测](docs/guide.md#在新电脑配置本地预测)时勾选「随 RAMREMPad 启停」，编辑器会按需启动本机服务。退出编辑器或关掉最后一个使用它的功能，就能释放这部分模型资源。

> 第一段使用云端模型，第二段使用本机 VimeML 200M。两者可以单独配置。动图在关键步骤放慢播放。[查看录制方式](docs/architecture.md#首页演示如何录制)

## Pad · 一份材料，按段组合成不同的提示词

请一个模型想海报标题，请另一个模型写报名通知。活动的时间地点相同，任务要求不同。把它们分段写在同一份文档里，每次只勾选需要的几段。

![旧书交换会的文案中先选第 4 段报名要求，再选第 2 段活动背景，复制后按正文顺序得到两段内容](docs/demo/pad-paragraphs.gif)

- **复制一段**　点左侧图标，或按 `Ctrl+Shift+C`。选多段时在顶部勾段号，按原文顺序一次复制。
- **管理提示词**　把任务标为待办，做完一项勾一项。复制单条待办时可自动去掉方框，保留正文。
- **插入图片**　把截图或图片文件粘贴进笔记，渲染视图直接显示图片。复制段落会带上本机绝对路径，接收方需要能访问该文件。[图片存放与清理](docs/guide.md#笔记图片)
- **整理长文**　拖动整段调整顺序，双击段号跳到对应位置。按 `Ctrl+E` 切换 Markdown 渲染和源码视图。把标签页拖出窗口并排对照，读完后再拖回原窗口。
- **恢复现场**　意外退出后，重新打开编辑器可按窗口恢复标签、选区和阅读位置。未保存的内容以最近写入的本地草稿为准。[文件与恢复](docs/guide.md#文件与恢复)

这些操作无需接入模型。复制只写入剪贴板，粘贴到哪里、何时发送都由你决定。[查看段落操作](docs/guide.md#段落复制)

## RAMREM · 在其他应用中接着写

用 Windows 输入法 RAMREM 在其他应用里打字，即使输入框已经清空，下次选词也可以参考自己刚写过的内容。在「文件 → [关联应用](docs/guide.md#应用文档)」为程序选一份本地文档，编辑器运行并启用配套本机预测后，就能用同一应用的近期记录辅助选词。

关联文档只同步 RAMREM 成功上屏的文字和能定位的删改，跳过粘贴内容。同一程序里的不同会话共用一份明文文件。**后台持续记录默认关闭**，关掉最后一个编辑器窗口就停止记录，仍可正常输入。RAMREM 只在本机预测候选，不会在其他应用里调用云端改句。[记录范围与隐私](docs/privacy.md#在其他应用中输入)

## 下载与设置

需要 64 位 Windows 和 [.NET 8 Desktop Runtime（x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0)。在[最新正式版](https://github.com/Ridgeways/RAMREMPad/releases/latest)选择文件名以 `windows-x64.msi` 结尾的安装包，或完整解压以 `windows-x64.zip` 结尾的便携包，打开 `RAMREMPad.exe`。

- **直接使用**　内置 Rime，支持全拼和八种双拼。小鹤双拼还支持[中英混输和英文学习](docs/guide.md#中英混输与英文学习)。个人形码表按需导入。打字、写 Markdown 和按段复制都无需配置模型或安装系统输入法。
- **接入模型**　[手动改句](docs/guide.md#上屏并改句)与[本地预测](docs/guide.md#在新电脑配置本地预测)可以单独配置。云端请求可能含正文、拼音、上下文和最多 12 条匹配的个人短词。开启云端自动校对可能发送整篇可校对正文。[查看发送范围](docs/privacy.md#按操作查看发送范围)
- **在其他应用中打字**　[Windows 系统输入法 RAMREM](docs/guide.md#windows-系统输入法)默认关闭，安装或更新组件需管理员授权。启用后可独立输入，应用关联按需设置。

## 项目资料

[从源码构建](docs/guide.md#从源码构建) · [输入架构](docs/architecture.md) · [模型接入协议](docs/model-api.md) · [系统输入组件](ramrempad/system-input/README.md)

**Remote Asynchronous Model and Real-time Edge Model Notepad**<br>
**远端异步模型与实时端侧模型记事本**

RAMREMPad 原创代码适用[免费使用与再分发许可 1.0](LICENSE)。欢迎免费使用、修改、集成和分享。原版、改版及其集成功能禁止收费提供。第三方材料沿用各自的许可。

<details>
<summary>公共输入资源与第三方许可</summary>

- 中文词库、部分方案和 Lua 来自薄荷输入法固定提交，按其 GPLv3 许可分发。构建脚本移除自定义词表入口和拆字提示，调整声调、标点和 OpenCC 配置，并让辅助码滤镜按需加载个人表。可在同一 Release 下载对应构建脚本和源码。[薄荷输入法源码](https://github.com/Mintimate/oh-my-rime/tree/402bd08f78e624b592c6eaadf56c7d57e5110f9a) · [上游源码压缩包](https://github.com/Mintimate/oh-my-rime/archive/402bd08f78e624b592c6eaadf56c7d57e5110f9a.zip) · [辅助码滤镜原作许可](licenses/aux-code.LICENSE)
- 引擎采用 librime 1.18.0 的官方 Windows MSVC x64 构建，内含 Lua、Octagram 和 Predict 插件。引擎目录附带许可证和该构建的组件版本记录。[librime 1.18.0 源码](https://github.com/rime/librime/tree/1.18.0) · [官方发行包](https://github.com/rime/librime/releases/tag/1.18.0)
- 基础输入数据取自小狼毫 0.17.4，沿用其上游许可。[小狼毫源码及发行包](https://github.com/rime/weasel/releases/tag/0.17.4)
- 双拼键位参考 Rime 双拼、各方案公开键位表和国标。[Rime 双拼](https://github.com/rime/rime-double-pinyin) · [搜狗帮助](https://shouji.sogou.com/bangzhu.php?cid=99&pid=5) · [双拼方案键位表](https://ulpb.app/schemes/) · [国标信息](https://openstd.samr.gov.cn/bzgk/std/newGbInfo?hcno=C653EF9094722AB37666AEAC31C5BE08)

</details>
