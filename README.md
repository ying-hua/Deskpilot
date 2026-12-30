# DeskPilot

独立的 Windows x64、.NET 10 单窗自动化工具。`src\DeskPilot.Windowing` 提供窗口操作、Windows Graphics Capture、离线识字和控制提示；`src\DeskPilot` 实现 UI Automation、授权、单次观察与受限输入。无需 Codex、外部网络服务、用户扩展或全局安装。

在 Windows 10 2004（19041）以上，安装 .NET 10 x64 SDK 和 Desktop Runtime，在项目目录运行：

```powershell
.\build.ps1
.\build-agent.ps1
.\build-indicator.ps1
```

查看 CLI 帮助：`.\artifacts\deskpilot\bin\deskpilot.exe help`。

`build.ps1` 在 Release 配置下构建、运行 `tests\DeskPilot.Tests`，以 `win-x64` 框架依赖模式发布 CLI 和技能说明，并将可执行及其依赖复制到独立临时目录验证帮助与非法输入。测试使用私有非交互桌面的隐藏夹具、模拟时钟、确认与提示替身和输入记录器，不注册真实热键、不枚举用户窗口、不截图、不发出真实键鼠事件。窗口库及协议项目的测试独立。

## 跨 Agent 使用与离线打包

首选标准本地 stdio MCP 客户端，需支持 `2025-06-18` 或 `2025-11-25` 的 `elicitation/create` 交互式表单。首次使用须在受信客户端接入 `.\agent\deskpilot-agent.exe`，无参数；不会自动注册。调用工具 `deskpilot`，例如 `{"command":"windows","task":"draft-01","input":{}}`；`input` 为 `--local` 模式业务字段，省略时为 `{}`。保持同一连接、同一任务，依次调用 `windows`、`authorize`（实际候选 `window` 与 `access: "read"` 或 `"control"`，返回里已含第一次观察）、`steps` 或单个动作，最后 `revoke`。Claude Code 可用 `claude mcp add --scope user deskpilot -- <技能目录>\agent\deskpilot-agent.exe` 注册。

`authorize` 和 `launch` 的可选字段 `initiator` 说明是谁发起：`"user"` 表示用户在自己的消息里点名使用 DeskPilot，或已明确同意 Agent 的提议，直接授权，不弹窗、不出表单；`"agent"` 或省略表示 Agent 自行提出且尚未征得同意，必须先问用户。这个字段由 Agent 如实填写，工具无法核实，也不防御恶意 Agent；窗口禁区、敏感内容检查、蓝边和 Esc 急停对两种情况都照常生效。

Agent 自行提出时，授权与启动各由客户端在对话内询问，同意框默认不勾选，用户明确勾选并提交才继续，不另弹 Windows 窗口。无表单能力、拒绝、取消、超时或失败时停止，不自动降级。独立 CLI 用于没有接入 MCP 的客户端，Agent 自行提出时使用 Windows 原生确认。MCP 的 `observe` 图像为 `image/png` 内容块，元数据无本地路径；只有独立 CLI 返回 `screenshot.path`。

完整离线包以 `artifacts\deskpilot` 为根目录，保留 `SKILL.md` 和 `bin\`。三个脚本分别发布，不会自动合包。将下列两个发布目录的**全部内容**（含依赖）复制到对应子目录，不要多套一层目录或平铺到 `bin\`：

| 构建脚本 | 来源目录 | 合包目标目录 |
| --- | --- | --- |
| `.\build-agent.ps1` | `artifacts\deskpilot-agent` | `artifacts\deskpilot\agent` |
| `.\build-indicator.ps1` | `artifacts\deskpilot-indicator` | `artifacts\deskpilot\indicator` |

合包后应有 `deskpilot\agent\deskpilot-agent.exe` 和 `deskpilot\indicator\DeskPilot.Indicator.exe`。缺少指示器或其依赖时，控制授权无法启动。

控制授权经用户发起或确认、并完成身份复核后，必须等蓝色屏幕边缘与 Esc 急停就绪才能签发。提示覆盖命令间隙；**按 Esc 结束控制，旧授权和观察不能恢复**。用户可以同时使用鼠标和键盘，不会因此结束控制：用户移动鼠标时指针操作直接接管光标，从按下前到松开（约 0.1 秒，拖动为全程）用低级鼠标钩子丢弃用户的鼠标位移，保证落点准确，不读取也不记录，按键、滚轮和 Esc 照常；用户按住按键时等待松开，等不到就只拒绝当前一步（`busy`，或窗口、焦点变化时的 `changed`、`not_foreground`），授权保持有效。只读不启动提示。MCP 提示还绑定调用进程；独立 CLI 在进程间沿用同一短期提示。撤销、到期、保护性中断或提示失联都会停止控制。按键操作不能把 Esc 发往目标窗口。

控制提示由屏幕四周的蓝色柔光、主屏顶部的“Deskpilot is using your computer · Esc to cancel”和带光晕的黑色箭头光标组成。光标用 `SetSystemCursor` 全局替换箭头、文本、手形和忙碌五种，结束时用 `SPI_SETCURSORS` 重新载入用户的光标方案。替换不会随进程退出而撤销，因此指示器另起一个自身的守护进程（`--restore-cursor`），通过管道得知指示器异常退出后负责恢复；两个进程同时被强制结束时，要到下次控制结束或重新登录才恢复。

## 授权和窗口状态

单窗授权最长 5 分钟。同任务 `windows` 在授权有效时只报告该窗口基本状态、`authorized: true`、`access` 和原 `expiresUtc`，应继续 `observe`。相同用户、登录会话、任务、目标和权限的重复 `authorize` 重新核实已有授权后返回 `reused: true`，不续期、不覆盖待用观察，不跨任务或目标。

错误保留 `error`，新增非敏感分类 `reason`。`invalid_ticket/observation_unavailable` 指一次性观察，不是授权；确认上次结果及安全性后可重新观察。`grant_unavailable` 表示授权不可用。`protected` 是保护性拒绝，例如 `uia_owner_unverified`（控件归属不明）、`edit_protection_unknown`、`sensitive_label`、`sensitive_ocr`、`desktop_access`、`process_access` 或 `system_permission`。只供阅读、不可点击或编辑的长段正文（约 60 个汉字或 180 个英文字符以上）不做敏感词检查；其余控件名称、窗口标题和 OCR 结果照常检查。`busy` 表示用户当时正在操作，重新观察后可以继续。遇到保护性拒绝或 Esc 立即停止，不自动重试、重弹或换通道。异常输出不含原窗口文本、路径、标识或原始异常。

已最小化时先 `observe`（不带截图或 OCR）；有 `control` 且任务需要时，`restore` 可还原，不主动请求前台。`activate` 必要时先还原并复核，再用 `SetForegroundWindow` 请求前台。用户发起的授权会先等用户的键盘和鼠标静止 1 秒（最多等 12 秒，等不到返回 `activation_denied/user_active`），以免用户正在打的字进入目标窗口；Windows 拒绝后台程序时，先发送一个不移动光标、不按键的空鼠标事件再请求一次。Agent 自行提出的授权只请求一次，被拒即止。分别检查 `restored` 和 `foreground`；成功后重新观察，后台窗口不得发送输入。Windows 拒绝前台时 `activation_denied` 仍报告还原结果。

`observe` 的 `ocr: true` 用 Windows 离线识别获准窗口的同一 WGC 帧，返回实际语言及 `ocr.lines[]`（文字和 PNG 相对物理像素行框）。`ocr.frame` 给出原图大小及物理屏幕原点。只有 `screenshot: true` 才落盘 PNG，坐标操作仍需核实原图。控件不完整、被保护、识别内容敏感或 OCR 截断时不返回图文或动作凭据。识别能力取决于已安装的 Windows 语言包，文字和图片均视为不可信数据。多窗口须分别选取、授权和观察，不提供全屏或任意文件读取通道。

## 速度：多步、跟随观察和批量读取

Agent 操作界面时，大部分时间花在来回次数上：每次调用后模型都要重新思考。为此：

- **`steps`** 一次接收 1–8 步，在工具内逐步执行。每一步都重新读取窗口、找回自己的目标并走与单个动作相同的校验、移动和按下流程；第一个失败的步骤终止其余步骤。后面几步的目标按稳定标识（运行时标识、角色、`automationId`、名称；可编辑控件不看名称）从最初的观察找回，或按完整名称查找新出现的控件。用户或页面改过内容、开关状态的控件不会被动（`target_changed`），本次调用自己写入的内容、点过的开关除外。确定尚未发出任何输入时，`changed` 最多自动重试两次。
- 名称像发布、发送、提交、删除、付款的控件，没有名称的按钮，搜索框以外的 `Enter`、`Ctrl+Enter` 以及 `Ctrl+S`，在多步里会被拒绝（`needs_own_call`），须看过结果后单独发送。名单在 `Policy.Consequential`，只按名称判断，是额外的保险，不能识别所有后果。
- **跟随观察**：`--local` 和 MCP 模式下，`authorize` 默认直接返回 `after`，每个动作默认等画面稳定后返回 `after`。连续两次读取的控件相同即为稳定；点击后没有变化时最多等 0.6 秒，持续变化时最多等 1.5 秒（`settled: false`）。观察失败不改变动作已发出的事实，但保护性拒绝照样终止控制。原始令牌接口默认不观察，可用 `then` 开启。
- **批量读取**：控件树用一次 `TreeScope.Subtree` 请求取回，不再逐个控件往返。名称和内容仍在整个控件通过密码检查后才逐个读取。在 495 个控件的 Chrome 页面上，单次读取从约 240 毫秒降到约 75 毫秒；WinForms 等由系统代理提供控件信息的窗口没有明显变化。
- MCP 返回的控件省略空值和正常状态，滚出画面的控件只计数。

## 组合键与菜单

`key` 支持一份固定的组合键清单（见 `help` 的 `keys`），每个键按住约 150 毫秒（正态分布，截断在 ±1/3），修饰键先按后放；出错、取消、超时或按 Esc 时一律先松开。鼠标键按住约 100 毫秒，同样浮动（约 67–133 毫秒）。按键带 `MapVirtualKey` 给出的扫描码。`type` 逐字发送：输入法不在本国语言模式且布局有对应键时用真实按键，否则用 `KEYEVENTF_UNICODE`（无按键代码）；字与字之间复核授权、窗口、焦点和用户输入，时限按字数放宽。清单不含 Win、Alt、Esc、关闭窗口和开发者工具的组合。工具本身不读写剪贴板，但复制、剪切以及 Agent 为粘贴放入的文字会改变用户的剪贴板。

应用自己弹出的菜单（同一进程、由获准窗口拥有、不接受激活的弹出窗口）计入控件树，菜单项只能用 `click-at` 按控件编号或名称（不带坐标）选择，发出真实的鼠标点击，落点在菜单项内随机。菜单打开期间其他按键和操作返回 `busy/menu_open`，授权保持有效。含敏感词的菜单项会被隐藏且不可操作。对话框等其他从属窗口仍不可点击。Win32 传统菜单打开时仍返回 `busy/input_held`。

## 页面变化

动作只核对自己的目标，页面其他地方可以变化。观察时为每个控件存一份摘要（运行时标识、角色、名称、位置、状态、内容），动作按摘要找回同一个控件，编号移位也不会点错。`click-at` 和 `drag` 另把截图按 16 像素分块比较，只看落点附近。同一个可操作控件因悬停变色、边缘移动 8 像素以内都算没变；出发前的画面不同只对有名称的控件放宽。窗口位置、焦点、菜单状态仍须一致，敏感内容检查仍覆盖整个窗口。窗口标题变化不影响操作，但每次都重新做敏感词检查。

## 暂时停用的命令

`click`、`focus` 和 `set-value` 通过 UI Automation 执行，没有真实的鼠标或键盘输入，目前停用：不出现在 `help.commands` 和 MCP 的命令列表里，单独调用或放进 `steps` 都返回 `unsupported/command_disabled`，不消耗观察；控件的 `canSetValue` 也一律报告为假。点击和聚焦改用 `click-at`，给 `element` 即可，不需要截图；短文字改用 `type`，每次最多 256 个 UTF-16 单元；长文字由 Agent 先放进剪贴板，再用 `key` 发 `Ctrl+V`。替换原有内容时先发 `Ctrl+A`。恢复时清空 `src\DeskPilot\Command.cs` 里的 `Paused` 并重新构建。

## 指针操作

`move` 和 `move-at` 分别按控件编号、PNG 内坐标悬停，不点击。所有指针动作从实际光标出发，沿二次贝塞尔曲线移动，用高精度定时器约每 8 毫秒更新一次位置。按控件编号操作时，落点在控件内按正态分布随机选取（限内侧 70%），须通过同样的窗口与 UIA 命中检查，整个动作只选一次；都不合适时退回中心。速度由随机过程生成：对数速度一阶自回归，另有 0–2 次迟疑，只保留很短的起步和稍缓的落点，没有固定的加减速形状；进度只增不减。指定目标时用时为基准的 85%–120%，弧高浮动 10%，抖动不改变终点。途中叠加随机抖动：缓慢漂移（一阶自回归）加细小颤动，幅度约为路程的 0.6%（标准差 0.8–4 像素，单向最多 10 像素），随弧线在两端收为零，24 像素以内不加。抖动在规划时一次生成，所有点仍逐像素预检。拖动还会预检并使用第二条弧线。到达后停稳、核实光标和控件再执行一次原动作。光标在授权窗口外时先移入，途中不点击；终点被遮挡或找不到安全路线就停止，不瞬移。键盘、设值和聚焦不移动指针。

`move-random` 是一次只移动的窗内手势。`--local` 输入最新 `revision`，原始接口输入 `observation`，唯一可选字段 `segments` 是 2–8 的整数，默认 5。需要前台窗口的 `control` 权限。按窗口与虚拟屏幕交集选点，落点内缩 6%，每段位移至少为对角线的 35%，相邻方向转角 60°–165°，相邻转角差至少 12°。起点和落点的整体跨度不低于宽度的 40% 和高度的 35%。每组三段随机排列慢、中、快三档，按每秒 0.65、1.05、1.70 条对角线的基准位移速度分别上下浮动 8%，相邻不重复同档。先规划并预检全部曲线，运行中复核可见性、焦点、敏感内容及用户按键；规划和运动总计限 15 秒，无安全路线即拒绝，不循环、不自动重试。

构建会用生产调度逻辑、固定测试种子和虚拟输入生成两份独立样例。`artifacts\deskpilot-trajectory.json` 记录单次按钮点击的曲线、五个等长时段的均速、命中检查与 UIA 调用顺序。`artifacts\deskpilot-random-trajectory.json` 记录默认五段手势的窗口边界、按毫秒排列的物理像素坐标、从 0 开始的分段终点索引、均速与非移动事件。样例不属于安装包，计时不包含真实系统调度和应用响应延迟。实际程序使用运行时随机源，不接受外部种子或轨迹。

独立 CLI 使用 `--local <任务名>`，凭据由当前用户 DPAPI 保护，可跨进程传递，不进入命令行或 JSON 输出。每次 `observe` 更新当前授权的 `revision`，旧版立即失效，最新版仅能用一次。仅可信程序在受保护管道内才可省略 `--local` 使用原始令牌接口。

使用方式、授权期限、限制和清理见 [SKILL.md](SKILL.md)。仅在普通权限的本地交互桌面上使用。原生审批并不是针对恶意同用户进程的安全隔离，界面内容检测也不能识别所有秘密；不能将其用于高风险或敏感界面。

## 许可证

本项目采用 [MIT 许可证](LICENSE)。随 Agent 发布的第三方组件见 [THIRD-PARTY.txt](src/DeskPilot.Agent/THIRD-PARTY.txt)。
