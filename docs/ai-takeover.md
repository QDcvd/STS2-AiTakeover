# AI 托管

模组只保留一种玩法：**AI 托管**——“让 AI 接管玩家本人的座位”。

## 开关

设置 → 模组设置 → **AI 托管** 页面 → `AI 托管`（配置项 `EnableAiTakeover`，默认关闭）。

- 开启后：**单人局**走 `SoloRunController` 的完整自动化；**多人局**（房主/客户端）走
  `LocalTakeoverAutopilot`。不需要、也不会再新增任何额外座位。
- 关闭立即释放控制权（看门狗每秒检查一次，1 秒内停止）。
- 单人局固定使用 `SoloRunController`，多人局固定使用自动接管循环；两者都要求
  `AiTakeoverManager.ControlledPlayer == null` 或已绑定到本地玩家。
- 设置页「暂停 / 继续 AI」按钮（`AiFlowControl`）在两种模式下都可用，用于人工临时收回控制权。
- 全局快捷键（`TakeoverHotkeyNode`，默认 `F1`，设置页「切换快捷键」可改为 `F2` / `H` / `Ctrl+F1` 等，留空禁用）直接切换 `EnableAiTakeover` 并保存。
- 外部 dsh Agent 正在驱动时（`AgentDecisionBroker.Enabled`），内置自动接管自动让位给 dsh。

## 多人托管的工作方式（`Solo/LocalTakeoverAutopilot.cs`）

后台每 250ms 轮询一次：

1. 用 `AgentSnapshotBuilder.Capture()` 取局面快照（`controlled.kind=local`，即“本地玩家此刻要做什么”）。
2. 只处理这些阶段：`combat / map / rewards / card_reward / card_select / card_choice /
   relic_select / rune_select / target_select / rest / shop / event / bundle_select /
   crystal_sphere / treasure / treasure_relic / room_proceed / ai_decision`。
   菜单、暂停、结算一律不碰。
3. **决策层与单人完全统一走 `DecisionService`**（同一套提示词、`ContextBuilder` 上下文、
   只读工具 / 截图工具、`ConversationContext` 记忆、超时与重试语义）：
   - `combat` → `DecideCombatAsync`（返回整回合计划，逐条翻译成 `sts2_play_card` /
     `sts2_use_potion` / `sts2_end_turn` 后按序经 `AgentActions` 执行）；
   - `map` → `DecideMapNavigationAsync`；`card_reward` → `DecideCardRewardAsync`；
     `card_select` / `card_choice` → `DecideCardSelectionAsync`（战斗内与升级屏幕同单人走
     `PickCardsByHeuristic` 启发式，休息站 SMITH 的 LLM 选牌索引会延续到升级屏幕）；
     `relic_select` / `treasure_relic` → `DecideTreasureRelicAsync`；`rune_select` →
     `DecideHextechRuneAsync`；`rest` → `DecideRestSiteAsync`；`shop` → `DecideShopAsync`；
     `event` → `DecideEventAsync`（单选项 / 自动选项不调模型）；
   - 单人本来就不经 LLM 的阶段保持同样确定性：`rewards` 依次领取已启用奖励，
     `treasure` / `room_proceed` 直接 `sts2_proceed`，其他未覆盖阶段走规则兜底；
   - 决策同时写入 `session.log`（`AILogger`）。
4. 动作经 `AgentActions` 执行：出牌走卡牌自己的 `TryManualPlay`，结束回合走同步动作请求，
   选路走 `OnMapPointSelectedLocally`，所以多人局里这些动作会像真人点击一样广播、由游戏自己同步。
5. 模型失败（超时 / 报错 / 返回不可执行的动作）时走规则兜底：
   - `combat`：走 `CombatRulePlanner` 规则规划（读 `combat.threat` 的来袭伤害/格挡缺口 → 斩杀 → 格挡/虚弱补缺口 → 铺垫 → 攻击，优先打来袭伤害最高的敌人），返回规划出的下一步动作，没有可做的动作时 `sts2_end_turn`；
   - `card_select`：从选 1 张开始依次加张，直到数量落入游戏要求的区间；
   - 其余阶段：选 `options[0]`，没有选项就 `sts2_proceed`。
6. 同一个快照 `token` 只执行一次动作；局面变化（token 变）才再次决策。动作失败不记 token，
   退避 3 秒后对同一局面重试；战斗计划部分执行失败时短退避（1.5 秒）按新局面重新决策。

### 地图阶段：先等队友，再跟票

`phase=map` 时先进入 `MapVoteFollowSeconds`（默认 30 秒）窗口：窗口内任一真人队友把票投给了
可达节点，就直接选那个节点（日志 `跟随队友投票`），不再问模型；窗口结束无人投票才走模型决策。
同一张地图只等一次。窗口内地图已经推进则本轮直接结束。

### 选牌/选张类挂起决策

本地玩家在战斗中被要求“从手牌/牌堆选牌”时，`RoomPatches.DshHandSelect.AppliesTo` 也对该模式生效：
模组收掉原版选牌界面，把决策挂到 `AgentDecisionBroker`（`phase=ai_decision`，带 `min_select /
max_select` 与候选牌表），由本模块调用同一个后端作答，再用 `sts2_decide` 交回。模型超时或答不出时
按 `min_select` 取前几张兜底；`AgentDecisionBroker` 外层超时（`NonCombatDecisionTimeoutMs`）到期后
也会回退到原有的选牌启发式，不会卡住动作队列。

## 超时参数（设置 → 决策）

| 配置项 | 默认 | 用途 |
|---|---|---|
| `DecisionTimeoutMs` | 30000 | 战斗阶段单次模型请求上限（也用于挂起决策的模型预算） |
| `NonCombatDecisionTimeoutMs` | 45000 | 非战斗阶段单次模型请求上限；挂起决策的外层上限 |
| `MapVoteFollowSeconds` | 30 | 地图阶段等队友投票的窗口，0 = 不等 |

## 验证方式

1. 编译并部署（`dotnet build -c Release` 会自动拷到 `mods/AiTakeover`），重启游戏。
2. 设置里打开“AI 托管”，开一局游戏（单人或多人都可）：轮到自己时应该自动出牌、结束回合；
   日志（`[Takeover]` / `[Solo]` 前缀）能看到每次决策与兜底。
3. 关闭开关或在设置页点「暂停 / 继续 AI」，1 秒内应停止动作。
4. 关掉本地推理服务后再开一局，应看到 `模型请求异常` 并走兜底出牌，不会卡住。
