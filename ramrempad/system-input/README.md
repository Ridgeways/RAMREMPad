# RAMREM 系统输入法

RAMREMPad 内含 RAMREM 系统输入法，默认关闭。启用后可以独立输入，和编辑器共用拼音方案、个人词频、形码表和候选排列。

## 在这台电脑上使用

1. 如果旧版还在运行，先保存文档并退出全部窗口，再按平常的方式启动 RAMREMPad。源码构建的入口为 `ramrempad\bin\RAMREMPad.exe`。
2. 按 `Ctrl + ,` 打开 **设置 → 输入**，打开 **系统输入法**。首次启用时默认勾选 **开机自启**，登录 Windows 后会预先启动输入法后台 `RAMREM.exe`，不会打开编辑器窗口或加载本地预测模型。
3. 点击 **保存**。首次安装需要管理员授权。取消设置不会应用开关改动。
4. 在普通桌面文本框按 **Win + 空格**，选择 **RAMREM**。可先在记事本输入 `whlowfti`，再按句号，检查“网络问题。”是否落在原光标处。系统扩展不会为你指定默认输入法。
5. 右键单击任务栏的 **中／英**，直接调整输入方案、候选排列、个人形码表和各方案按键。点击 **保存** 生效，点 **取消** 或点面板外放弃改动。面板由 RAMREM 显示，不启动或唤起编辑器。这些选项与编辑器共用。系统输入法开关、开机自启和组件管理只在编辑器的 **设置 → 输入** 中显示。改动形码表后，关闭全部编辑器窗口，RAMREM 会重新载入。

### 运行状态

| 状态 | 系统输入 | 本地预测 |
| --- | --- | --- |
| 未启用，或已关闭系统输入 | 编辑器内的输入保持可用 | 由编辑器设置决定 |
| 只使用 RAMREM，编辑器没有打开 | 普通 Rime，继续学习 | 不启动模型 |
| 编辑器已打开，本地预测开启且就绪 | 共享 Rime，实时显示候选 | 借用编辑器已配置的本机解码器 |
| 模型未启用、加载中、失败或已退出 | 继续用 Rime | 不转给云端 |

即使关闭 **开机自启**，在普通桌面应用里选中 RAMREM 也能按需启动输入法。Windows 11 搜索框只能连接已运行的输入法后台。如果登录后要先在搜索框打中文，建议保留自启。

关闭最后一个编辑器窗口时，编辑器退出，系统输入继续可用。任务栏使用 Windows 自带的输入指示区，没有额外的托盘菜单。

### 键位与词库

- 小鹤双拼开启英文分隔后，中文与英文可以出现在同一个整句候选中。用分隔键开启英文段后，按一次空格可接着打下一个英文词。连续按两次空格确认，末尾不留空格。普通拼音仍按一次空格确认。用分隔键明确输入同一拼写并分两次上屏后，本机才会记住这个英文词。详见[中英混输与英文学习](../../docs/guide.md#中英混输与英文学习)。
- 全拼和 8 种双拼共用 Pad 的实现。小鹤双拼可同时使用声调、后辅筛和间接辅。三项都可在 **设置 → 输入** 中按方案修改。声调键从左至右对应一至四声。
- 有个人形码表时，两种辅码能在同一串中使用。间接辅跟在要约束的音节后，可以继续输入后面的拼音。实际字母取决于你的码表。
- 后辅筛保留匹配的整句、词组和单字。两位形码要来自同一个字的同一组编码。已用间接辅锁定的位置会跳过，同字的其他位置仍可匹配。用 `Tab` 回到句中补间接辅时，后辅筛暂时让位，锁字后继续筛余下的拼音。没有匹配时可退格改码。
- 在句尾或用 `Tab` 定位到句中后按间接辅键（默认 `/`）。拼音行显示输入光标，候选区只列当前音节的单字和可用形码。声调可以在形码之前或之后输入。有至少一位形码且只剩一个匹配字时自动锁定，其余情况可按空格、数字或用鼠标选择。
- 还有未选音节时，锁定的字留在拼音串里，光标回到末尾，整句候选重新计算。本地预测只调整未选音节。按一次 `Tab` 跳到刚锁定的字之后的下一个待选音节。在句尾直接按间接辅键就给最后一个字补码。可继续输入，或按空格确认显示的整句。所有字都已选定时自动上屏。锁字后若仍在组词，立即退格会回到单字筛选。自动锁定时，退格会撤销触发锁定的那一位形码或那次声调修改。
- `Tab` 和 `Shift+Tab` 在组词中切换音节。只改拼音或声调后，按一次 `Tab` 回到整串末尾继续输入，`Shift+Tab` 仍反向切换。数字、鼠标可选词。长句收起其他候选时，按方向键展开。空格确认，回车上屏原码，Esc 取消。
- 单按左、右任一 Shift 或点击任务栏的“中／英”切换输入模式。组词时切到英文，当前键入的原始字母会直接上屏。只想上屏原码并继续输入中文时按回车。Shift 组合键不切换模式，Caps Lock 交给应用处理。
- 在候选高亮时，`Ctrl+Delete` 或 `Ctrl+Shift+Delete` 会删除对应的个人学习记录，拼音保留。该操作会同时影响系统端和 Pad 的排序。
- 两端使用 `ramrempad\.local\profile` 下同一份用户词库。RAMREM 持有一个 Rime 引擎，编辑器和其他应用各自组词。不会导入、合并或改写现有小狼毫的用户目录。未确认的拼音会随输入焦点切换而取消。

### 关闭与卸载

在 **设置 → 输入** 关闭 **系统输入法** 并保存，当前账户会停止使用系统输入并移除对应的开机启动项。若要移除本机注册和程序文件，在关闭开关后选择 **卸载组件**，保存并确认。卸载会影响本机其他账户，需要管理员授权。两项操作都保留编辑器、文件、词库和形码表。已打开应用里的旧组件可能保留到该应用退出，必要时重启 Windows 后再检查。

候选、词库和本地模型的改动随 Pad 更新。已在当前副本启用系统输入法时，升级后首次打开编辑器会自动核对随附组件。只有当前 Windows 账户仍启用 RAMREM 且组件版本不匹配或注册不完整时，才请求 Windows 授权。确认后自动更新并复核，开机自启保持原设置。已打开的应用可能需要重新打开才能使用新组件。

在授权框选择 **否** 只取消组件更新，编辑器仍可使用新版。同一组件包不会在下次启动时再次请求授权。如需重试或修复缺失的组件，点击 **设置 → 输入 → 更新组件**，无需再点 **保存**。更新不提交其他设置，取消设置也不会撤回已完成的更新。

## 数据边界和兼容性

- 组件通过 Windows 文本服务框架（TSF）接收当前输入框的按键。只有确认后才写入文本。切换窗口或选区后，之前的请求不能把文字补写到新位置。
- 后台使用当前 Windows 账户的命名管道，核对进程、焦点和请求时效。系统输入组件不读剪贴板，不直接调用云端，也不改写外部应用里已上屏的文字。
- 在「文件 → 关联应用」逐个选择程序和本机 UTF-8 文档。RAMREM 只在应用确认插入后同步自己的输出，不读取关联输入框的正文和剪贴板。默认只在编辑器打开时记录。如需在编辑器关闭或尚未启动时记录，请开启「文件 → 关联文档 → 后台持续记录」。配套 REM 可以沿用本应用的近期输入。RAMREM 不向云端发送候选或关联文档。[使用应用文档](../../docs/guide.md#应用文档) · [记录和发送范围](../../docs/privacy.md#在其他应用中输入)
- Windows 设置使用常规输入通道。Windows 11 搜索的 SearchHost 在应用容器中运行，通过当前登录会话的独立通道组字。这个通道不接收光标前后文，不启动编辑器。旧版升级后若出现 Windows 授权框，确认即可同步更新。
- 在未关联的应用中，使用小鹤双拼且编辑器启动的配套 VimeML 服务已通过进程核验并就绪时，RAMREM 可在普通文本框中读取光标所在段落的一小段文字。每次组词最多取一次，光标前最多 64 个 UTF-16 单元，后面最多 16 个。前文用于预测，后文只参与候选评分。取消、上屏或切换输入框后丢弃这段上下文，不写入日志、文件或个人词库。确认的选词仍可形成个人词频。公开包不附带这套 Python 服务或权重。
- 有选区、输入用途不明、控件拒绝读取或只使用普通 Rime 时，跳过前后文。自定义本机服务仍可收到当前组词的方案、原始键序、预编辑串、候选和本次已选前缀，无法通过此功能获得光标两侧的文字。
- 目标是 x64 Windows 上的 32 位和 64 位桌面文本框。跳过安全模式和能识别出的密码、PIN、私密及只读控件。常见浏览器未提供输入框类型时也不写入关联文档。自绘控件或网站标记为普通文本时，仍可能记下敏感文字。可提前暂停该应用的同步。
- 当前开发构建没有代码签名。受组织策略限制的电脑、商店应用、提权窗口、安全桌面和不提供 TSF 编辑会话的控件可能不可用。请保留现有输入法，遇到问题用 Win + 空格切回。不要为了试用而关闭 Windows 的签名或安全检查。
- 如果列表里看不到 RAMREM，打开 **设置 → 输入**。开关关闭时开启并保存，已开启时可按实际状态点击 **重新启用** 或 **更新组件**，点击后直接执行。仅重新启用当前账户时无需管理员授权。

## 构建和验证

从项目根目录使用 PowerShell 7.4 或更高版本，沿用 Pad 的 .NET 8 Windows 桌面运行时和已准备的输入资源。Windows 组件使用 [LLVM-MinGW](https://github.com/mstorsjo/llvm-mingw/releases/tag/20261215) 编译。本次使用的压缩包是 `llvm-mingw-20261215-ucrt-x86_64.zip`，SHA-256 为 `3A8A99A53BA23F48E8F9C41214E3170A97AEB1B0B7D9DD2EB4E2C514669A2797`。可解压到 `.local\ime-compiler`，也可将环境变量 `RAMREMPAD_LLVM_MINGW` 指向包含两种架构的 clang++ 和 windres 的 bin 目录。

```powershell
# 只构建，不安装、不注册
pwsh -NoProfile -File .\ramrempad\Build.ps1

# 在临时桌面、临时用户词库运行系统输入测试
pwsh -NoProfile -File .\ramrempad\Build.ps1 -InputSmoke

# 同时运行编辑器原有回归测试
pwsh -NoProfile -File .\ramrempad\Build.ps1 -Smoke
```

构建结果在 `ramrempad\bin`。`RAMREM.exe` 和 `RAMREMPad.exe` 分别启动系统输入和编辑器，共用 `RAMREMPad.dll`。Windows 组件、安装工具和系统输入启动程序嵌在这份 DLL 中。临时构建文件和测试程序在 `ramrempad\.local\input-probes`。自检结果保存在 `ramrempad\.local\system-input-smoke.log` 和 `ramrempad\.local\smoke.log`。默认测试使用模拟模型响应，无需下载权重。

### 测试覆盖

- 自检创建独立 Windows 桌面和临时 Rime 配置。形码样例来自七个测试字。测试包含两种辅码同句、声调、九种拼音输入、256 键连续组词、候选位置、跨会话学词、删词、词库交接、编辑器断开重连、独立设置和模型回退。
- 安装检查只读本机状态，模拟注册延迟、启停超时和错误返回。测试进程单独生成标识，已安装的输入法可以保持启用或关闭。
- 候选显示按 [Windows 无界面模式](https://learn.microsoft.com/en-us/windows/win32/tsf/uiless-mode-overview)协商。测试应用接管当前页候选后，检查选中项、Alt+Tab 组合键直通、失去焦点时清空列表和再次输入。真实任务切换界面的输入法可用状态仍需安装后验证。
- Shift 覆盖带预检查和直接分发两条按键路径，检查左右键、组合键、自动重复、焦点切换、原码上屏及后续英文直出。通过 Windows 语言栏接口检查按钮、图标、点击和转换状态。
- [测试客户程序](probe.cpp) 检查正式 DLL 的 COM 导出和对象生命周期，然后由 Windows 在测试进程内激活同源的 TSF 组件，用真实 `ITfContext` 和内存文本存储测试写入。测试组件使用临时管道地址。隔离桌面无法拿到物理键盘焦点时，测试将按键交给 Windows 已激活的按键接收接口，并核对测试进程与窗口的归属。
- 自检不执行机器级安装、当前账户启用或登录自启，不切换真实桌面。仍需要通过实际安装体验 Win + 空格、物理键盘、不同应用、不同显示器和登录后的行为。

### 维护入口

- [SystemComposition.cs](SystemComposition.cs) 复用 [TypingWindow 的按键和候选逻辑](../../weasel-lab/TypingWindow.cs)、[候选窗](../../weasel-lab/CandidatePopup.cs) 和 [本地重排](../../weasel-lab/TypingWindow.LocalBackend.cs)。只有编辑器能启动或持有模型服务。
- [wake.h](wake.h) 在普通桌面按需启动 RAMREM。[ResidentInput.cs](ResidentInput.cs) 管理输入进程和编辑器连接。[EditorEngine.cs](EditorEngine.cs) 和 [EditorSessions.cs](EditorSessions.cs) 为编辑器提供独立的 Rime 会话。系统输入未启用时，编辑器可直接使用本地引擎。
- [SystemInputHost.cs](SystemInputHost.cs) 管理启用状态和模型借用。[SystemInputPipe.cs](SystemInputPipe.cs) 把客户端请求交给拥有引擎的 UI 线程。修改协议时同时核对 [protocol.h](protocol.h)。
- [search.h](search.h) 与 [SearchInputPipe.cs](SearchInputPipe.cs) 对接 Windows 搜索。安装器注册并回读 [Windows 应用兼容类别](https://learn.microsoft.com/en-us/windows/apps/develop/input/input-method-editor-requirements)。
- [SearchFrame.cs](SearchFrame.cs) 复用现有候选布局，按画面版本保留点选目标。[searchview.h](searchview.h) 在搜索进程中显示不抢焦点的候选窗。Windows 11 的开始菜单和任务栏会复用搜索窗口。窗口下沿止于工作区时使用顶部搜索框，延伸至屏幕底边时使用任务栏搜索框。若光标仍指向上一处，按当前窗口位置和缩放校正。其他窗口使用原始光标坐标。
- 更新后验证搜索栏和“查找设置”能显示候选并上屏。隔离测试向自身隐藏窗口发送结束会话消息，检查取消关机后仍能继续组字、确认结束后正常退出。
- [tip.cpp](tip.cpp) 处理 TSF 激活、焦点、按键和编辑会话。应用进程内无需加载 .NET、词库或模型。[setup.cpp](setup.cpp) 只使用自身嵌入的 DLL，将两种架构注册到各自的 COM 视图。组件目录为 `%ProgramFiles%\RAMREMPad Input`。
- 机器注册和账户启用分开处理。只用 [InstallLayoutOrTip](https://learn.microsoft.com/en-us/windows/win32/tsf/installlayoutortip) 增减 RAMREM。Windows 接受请求后，等待当前账户的启用状态与 [TSF 配置的启用标志](https://learn.microsoft.com/en-us/windows/win32/api/msctf/ns-msctf-tf_inputprocessorprofile) 一致。等待期间只查询状态。
- Windows 参考资料包括 [TSF 注册](https://learn.microsoft.com/en-us/windows/win32/tsf/text-service-registration)、[进程内配置](https://learn.microsoft.com/en-us/windows/win32/api/msctf/nf-msctf-itfinputprocessorprofilemgr-registerprofile)、[启用输入配置](https://learn.microsoft.com/en-us/windows/win32/tsf/installlayoutortip)、[WOW64 注册表视图](https://learn.microsoft.com/en-us/windows/win32/winprog64/shared-registry-keys) 和 [第三方输入法要求](https://learn.microsoft.com/en-us/windows/apps/develop/input/input-method-editors)。
