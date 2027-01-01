<div align="center">
  <h1>AI 托管（AiTakeover）</h1>
  <p><em>让大模型接管你自己的座位 —— 单人、多人通用</em></p>

  <p>
    <b>简体中文</b> | <a href="README_EN.md">English</a>
  </p>
</div>

> [!NOTE]
> 这个模组只做一件事：**AI 托管**——用内置 LLM 接管玩家本人这个座位，单人、多人通用。

## 这是什么

一个《杀戮尖塔 2》的 AI 托管模组：把游戏局面交给你自己配置的大模型（任意 OpenAI 兼容端点，例如本地 llama.cpp / Ollama / LM Studio，或 DeepSeek API），由它替你操作**你自己的角色**：

- 战斗：出牌、喝药水、结束回合
- 选路：地图投票
- 非战斗：卡牌奖励、事件、商店、篝火、宝箱、各种选牌界面

单人局与多人局都可用；**多人局不会新增额外座位**，所有操作都通过本地玩家自己的正常接口提交，在队友看来和一个真人玩家点击没有区别。

多人联机兼容：模组清单声明 `affects_gameplay: false`，**队友没有安装这个模组也能进你的房间**（游戏只会记录一条 non-gameplay 模组不一致的警告）。

## 安装

1. 获取模组文件夹 `AiTakeover/`（Release 包或自行构建），整个放入游戏目录下的 `mods/` 文件夹；
2. 安装依赖 [**RitsuLib**](https://github.com/BAKAOLC/STS2-RitsuLib)（创意工坊，提供设置页与持久化）；
3. 启动游戏，在 **设置 → 模组设置 → AI 托管** 中配置。

日志位于 `%AppData%\SlayTheSpire2\logs\`。

## 快速开始

1. **配置后端**：设置 → AI 引擎 → 选 `OpenAI`（任意 OpenAI 兼容端点，如 `http://127.0.0.1:8080/v1`），填模型 ID、Base URL 与 API Key（本地服务随便填一个非空值），点「连接测试」；
2. **打开开关**：设置 → **AI 托管** → 打开「AI 托管」（游戏内按快捷键切换，默认 **F1**，可在「AI 托管」页的「切换快捷键」里自定义，留空禁用）；
3. **开始游戏**：
   - 单人：正常开一局即可，由单人自动化接管整局；
   - 多人：自动由自动接管循环操作你的回合。

## 行为细节

### 多人托管（本地玩家自动接管）

- 每 250ms 轮询一次局面快照（`controlled.kind=local`），按阶段调用与单人相同的 `DecisionService` 决策（战斗提示词、上下文、只读工具、记忆与兜底完全一致），再把结果翻译成 `AgentActions` 动作执行；
- 允许的工具只有本地玩家操作类：`sts2_play_card / sts2_play_cards / sts2_use_potion / sts2_end_turn / sts2_choose / sts2_select_cards / sts2_proceed / sts2_decide`（不允许开局、放弃、退出类操作）；
- **超时**：战斗单次请求 30s（`DecisionTimeoutMs`），非战斗 45s（`NonCombatDecisionTimeoutMs`），可在设置中调整；
- **规则兜底**（模型超时 / 报错 / 动作不可执行时）：战斗不再乱打，走确定性规则规划器 `CombatRulePlanner`，按与提示词一致的优先级出牌——先看来袭伤害/格挡缺口，能斩杀攻击者先斩杀，其次用格挡/虚弱补足缺口，再出能量/抽牌/易伤/能力等铺垫牌和攻击牌（单体优先打来袭伤害最高的敌人），格挡足够时不白堆格挡；伤害按力量/易伤折算、格挡按自身脆弱折损，易伤/力量铺垫牌先于攻击牌（与成功决策记录的出牌顺序一致）；单多人兜底在「本回合会死」或「HP≤35% 且有缺口」时自动喝防御/治疗药水，单人一次规划整回合，多人每轮快照给下一步动作。选牌界面从选 1 张起递增尝试直到符合数量要求；其余阶段选第一个选项，没有选项就继续/跳过。同一个快照 token 只执行一次动作，动作失败退避 3 秒重试，不会卡住队友；
- **选路先等队友**：`MapVoteFollowSeconds`（默认 30 秒）窗口内，若任一真人队友投出了当前可达节点，直接跟票而不再问模型；窗口结束无人投票才走模型决策；0 表示不等待；
- **选牌挂起决策**：需要从手牌/牌堆选牌时，模组收掉原版选择界面把决策交给同一个后端作答（`sts2_decide`），超时按 `min_select` 取前几张，外层超时后回退选牌启发式；
- **暂停 / 释放**：设置 → AI 托管 →「暂停 / 继续 AI」可随时暂停或继续；关闭「AI 托管」开关 1 秒内释放；外部 dsh Agent 正在驱动时自动让位给 dsh。

### 单人托管

单人局走完整的 `SoloRunController` 自动化：选路、战斗、奖励、商店、篝火、事件、宝箱全程自动；可在设置页用「暂停 / 继续 AI」随时暂停或继续，也可以在主菜单用「开始 AI 独自爬塔」直接开一局（角色、进阶在设置里选）。

## 设置页分区（设置 → 模组设置 → AI 托管）

| 分区 | 内容 |
|---|---|
| **AI 引擎** | 后端（DeepSeek / OpenAI / Ollama / RemoteQwen）、API Key、模型、Base URL、获取模型列表、连接测试、思考模式 |
| **决策** | 战斗决策超时（默认 30s）、非战斗决策上限（默认 45s）、选路跟队友窗口（默认 30s）、战斗回合硬上限、结束回合前检查手牌、非战斗重试次数、是否向 AI 展示牌堆内容、战斗内/战斗外只读工具开关、允许 AI 查看游戏画面（截图，仅视觉模型） |
| **AI 托管** | 总开关「AI 托管」、**切换快捷键**（默认 `F1`，支持 `F2`、`H`、`Ctrl+F1` 等）、新局角色/进阶、「开始 AI 独自爬塔」、「暂停 / 继续」、AI 昵称 |
| **外部 Agent（dsh）** | 启用外部 Agent 桥接、端口（默认 26333）、访问 token、允许操作、静默回退秒数 |
| **维护** | 内容缓存自动刷新 / 重建、决策日志与请求日志开关、日志保留数量、打开日志目录、重置设置 |

## 外部 Agent 接管（dsh，可选）

除了内置后端，也可以通过本机回环 TCP 桥接让外部 Agent 驱动你的本地玩家（`controlled.kind=local`）：

1. 安装 [dsh-sts2](https://github.com/YuWan886/dsh-sts2) 插件（`dsh plugin --profile web add -w dsh-sts2`）并重启 dsh；
2. 设置 → 外部 Agent（dsh）→ 打开「启用外部 Agent 桥接」，核对端口（默认 `26333`），需要时设置 token；
3. 在 dsh 里说：`你来玩这局《杀戮尖塔 2》。先调用 sts2_autoplay 打开自动接管，然后一直玩到本局结束。`

- 桥接只监听 `127.0.0.1`；
- 内置 AI 托管与 dsh 同时可用时，dsh 优先；
- dsh 静默超过设定秒数（默认 30s）时自动回到内置后端；
- 协议细节见 [`docs/dsh-agent-bridge.md`](docs/dsh-agent-bridge.md)。

## 其他功能

- **会算账的战斗规则**：程序直接算出本回合来袭伤害合计 / 当前格挡 / 还差多少要挡 / 各敌人贡献（多段、易伤、虚弱已折算），提示词内置优先级规则——先看缺口、能零伤就零伤（斩杀优先 → 格挡或减伤补足 → 药水辅助）、挡不住才最小化掉血并优先杀高威胁敌人、药水该喝就喝、出牌顺序（铺垫 → 攻击 → 格挡 → X 费最后）、区分易伤与虚弱；
- **看得懂牌桌**：战斗提示包含手牌、抽牌堆/弃牌堆/消耗堆内容（不暴露牌序），可按需调用只读工具查牌堆、遗物、药水、地图与牌组统计；可选截屏工具（视觉模型）；
- **全本地化**：设置页、提示消息随游戏语言（简体中文 / English）切换。

## 数据与隐私

本模组不收集任何统计数据，没有遥测、没有后台上报。

- 设置（含 API Key、B 站 Cookie）以明文保存在本机 RitsuLib 设置文件中：`%AppData%\SlayTheSpire2\steam\<steamid>\mod_data\AiTakeover\settings.json`；
- 决策日志：`user://ai_takeover/logs/session.log`（默认开启）；请求/响应日志：`user://ai_takeover/logs/ai_traffic.log`（默认关闭）；设置页「打开日志目录」可直接定位；
- 只有主动开启外部 Agent 桥接时才在本机 `127.0.0.1` 监听端口。

## 从源码构建

环境要求：**.NET 9 SDK**（`dotnet` 在 PATH 或指定路径）；游戏需已安装（`Sts2PathDiscovery.props` 会自动探测 Steam 安装路径，也可用 `local.props` 或 `-p:Sts2Path=...` 覆盖）。

```sh
dotnet build AiTakeover.csproj -c Release
```

构建会自动把 loader（`AiTakeover.dll`）、当前游戏版本对应的内容变体（`lib/<版本>/AiTakeover.Content.dll`）、本地化包（`AiTakeover.pck`）与清单（`AiTakeover.json`）部署到游戏的 `mods/AiTakeover/`。

- 生成多版本 bundle（一个变体对应一个 `sts2.dll` 快照）：`tools/build-variants.ps1`
- 部署脚本：`tools/deploy-mod.ps1`；变体清单：`tools/generate-variants-manifest.ps1`

### 目录结构

| 路径 | 说明 |
|---|---|
| `AiTakeover.json` | 模组清单（`id=AiTakeover`，`affects_gameplay=false`） |
| `AiTakeover.dll`（构建产物） | 加载器：按游戏版本从 `lib/<版本>/` 选出内容变体并加载 |
| `AiTakeoverCode/` | 内容程序集源码（`AiTakeover.Content`） |
| `AiTakeoverCode/Agent/` | 状态快照、动作层、外部 Agent（dsh）桥接 |
| `AiTakeoverCode/Decision/` | 决策服务、提示词构建、校验、执行器、启发式 |
| `AiTakeoverCode/Solo/` | 单人自动化（`SoloRunController` 等）与多人自动接管（`LocalTakeoverAutopilot`） |
| `AiTakeoverCode/Patches/` | Harmony 补丁 |
| `AiTakeoverCode/Backend/` | LLM 后端（DeepSeek / OpenAI 兼容 / Ollama；RemoteQwen 为独立配置槽的 OpenAI 兼容后端，默认指向局域网/远程 Qwen 服务） |
| `AiTakeoverCode/Settings/` | 设置模型与设置页 |
| `AiTakeover/localization/` | 中英文本地化（打包进 `AiTakeover.pck`） |
| `docs/` | 行为与开发文档 |

## 文档

- [`docs/ai-takeover.md`](docs/ai-takeover.md)：AI 托管的开关、触发时机、兜底与超时
- [`docs/solo-climb.md`](docs/solo-climb.md)：单人自动化的组件与房间流程
- [`docs/decision-engine.md`](docs/decision-engine.md)：决策引擎与提示词构建
- [`docs/dsh-agent-bridge.md`](docs/dsh-agent-bridge.md)：外部 Agent 桥接协议
- `docs/architecture.md`、`docs/patches.md`：部分段落仍描述早期版本已移除的功能，以代码为准

## 兼容性

- **游戏版本**：当前随包变体为 v0.115.0（`min_game_version: 0.111.1`；其他版本可用 `tools/build-variants.ps1` 生成对应变体）；
- **必需依赖**：[RitsuLib](https://github.com/BAKAOLC/STS2-RitsuLib)；
- **联机**：队友不需要安装本模组（`affects_gameplay=false`，仅记一条 non-gameplay 模组不一致警告）；
- 其他创意工坊模组（TheShame、STS2_Things、Multiplayer Limit Break、Show Player Hand Cards、intentgraph2 等）正常使用；AI 通过快照读取运行时状态，模组新增的卡牌/遗物/敌人/事件无需额外适配；
- **海克斯符文（HextechRunes）**：旧版为 AI 座位做的联动补丁已移除，只保留符文选择启发式；多人托管的符文界面由快照 `rune_select` 阶段处理。

## 已知限制

- 托管质量取决于你配置的模型：本地小模型可能做出较差决策，超时/报错时会走规则兜底；
- 多人局里队友在等你出牌时，最坏等待为「模型超时（30s）+ 兜底动作」；选路阶段最多额外等 `MapVoteFollowSeconds`（默认 30s）；
- 游戏本体版本不一致（如 `0.111.1` vs `0.115.0`）仍会被游戏的握手校验直接拒绝，这是游戏行为，与模组无关。

## CREDITS

- 设置页与持久化框架：[RitsuLib](https://github.com/BAKAOLC/STS2-RitsuLib)
- 外部 Agent 插件：[dsh-sts2](https://github.com/YuWan886/dsh-sts2)
- Slay the Spire 2（Mega Crit）
