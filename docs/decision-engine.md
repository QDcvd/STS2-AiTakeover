# 决策引擎

> [!NOTE]
> 本文档部分段落描述早期版本已移除的功能（人格/记忆、聊天面板、语音、直播弹幕、AI 座位等），以当前代码为准。

AI 的每一个决定都走 `DecisionService`：战斗内用回合循环 + `CombatDecisionExecutor`，战斗外用每房间一个 `Decide*Async` + `OutOfCombatExecutor`。所有请求都是 HTTP（线程池），所有游戏状态读写都回主线程（见 architecture.md 第 5 节）。

## 1. 战斗回合

- 触发：`CombatManagerPatch` 订阅 `TurnStarted` → 后台线程跑 `ProcessCombatTurnAsync`，带超时与取消；新回合会取消上一回合在飞的请求（`CancellationTokenSource`）。
- 四个阶段：**0 药水 → 1 铺场（非攻击牌）→ 2 协调攻击 → 3 剩余可打牌**。Phase 3 的判据是 `CardModel.CanPlay()`（含关键字/资源/钩子/卡牌逻辑），不再只看 `Unplayable` 关键字，也不再用能量>0 作门槛——0 费手牌同样纳入扫描。协调攻击用 `wait_for` 排队：`CombatDecisionExecutor` 以 `CoordinationPollMs = 120ms` 轮询，窗口 `900ms` / `2000ms`（有显式 defer 时更长）。
- 硬超时：`CombatTurnBudgetSeconds`（默认 45s）；`finally` 里如果战斗仍在跑，强制 `SetReadyToEndTurn` 结束回合，避免任何路径卡死。
- 退路：`DecisionValidator.ApplyFallback` 本地启发式，优先级 攻击 → 技能 → 能力。

### 1.1 战斗提示词与「来袭伤害」算术

- `ContextBuilder.ComputeIncomingDamage` 统一计算本回合来袭伤害：对每个存活敌人的 `AttackIntent` 取 `GetSingleDamage(players, owner)` **并乘以 `Repeats`（多段攻击）**，汇总为总伤害与逐敌人来源（已含敌方虚弱/力量、对己方易伤等修正）。
- 战斗快照的「威胁」行由程序直接给出真值：`本回合来袭伤害合计X（已按多段/易伤/虚弱修正） 当前格挡B 还差G点要挡 HP H 来源:[#n]名字→伤害 ... 危险标签`，模型不需要自己推算缺口。
- 多人托管的快照（`AgentSnapshot`）在 `combat.threat` 里给出同一份算术：`{ incoming, block, gap, sources:[{ enemy, name, damage }] }`。
- 系统提示里的【战斗决策规则】按优先级约束战斗决策：① 读威胁行算缺口；② 普通战斗争取零伤（斩杀优先 → 格挡/减伤补足 → 药水辅助），挡不住才最小化掉血并优先杀高伤害敌人，每出一张牌重算；③ 药水不耗能量、是过期资源，该喝就喝；④ 出牌顺序（能量/抽牌/铺垫 → 攻击 → 格挡 → X 费最后，先易伤后输出）；⑤ 区分易伤（受伤 +50%）与虚弱（伤害 −25%）；⑥ Boss/高成长敌人可接受掉血换击杀速度；⑦ 结束回合前复查可减伤的牌与药水。
- 规则来源：Claude Slays the Spire 的 Full Block Algorithm、sts2-coachless 的 `TurnPlanner`（枚举零伤方案）、以及 ST-S2 规则层的实测经验（把引擎算好的数值直接给模型，不让模型自行做算术）。
- **奥斯提（亡灵契约师的手）知识**：战斗上下文新增 `奥斯提(手): HP当前/上限 存活/已倒下` 行；战斗决策规则新增第 7 条——奥斯提存活时会替本体承受未被格挡的伤害，「召唤X」相当于增加护盾/血池（会复活并恢复生命），该保就保、别无谓送死；兜底规划器也识别「召唤X」并按护盾计入缺口评分与模拟。
- **0 费牌/能力牌/事件估值修正**：`HasExtraPlayerTurnCombatDecisionOpportunity` 不再因能量为 0 提前返回（被减成 0 费的牌仍可继续决策）；`DrawsOrCreatesCards` 只匹配真正抽牌/向手牌生成牌的描述，避免「跃跃欲试」被误判触发重决策后错过 0 费攻击；战斗提示新增 4c 条强调能力牌是长线引擎、非致死/非斩杀时优先打；事件上下文加入「永久升级/牌组质量是硬资产，降级全部升级换金币/最大生命很亏」的评估原则。
- **药水/抽牌后重新决策**：`CombatDecisionExecutor` 在药水结算后、以及打出会抽牌/生成手牌的牌后设置 `NeedsReplan` 并立即停止执行旧计划的剩余动作；`AiTakeoverManager` 的单回合决策上限提高到 5 次，用最新手牌重新调用 `DecideCombatAsync`，避免「用了抽牌药水后抽到的牌不打、继续执行旧顺序」。
- **规则兜底（`CombatRulePlanner`）**：模型超时/报错时不再乱打，改用同一套优先级的确定性规划器——从实时状态或快照构建输入（手牌费用/类型/描述、敌人血量/格挡/来袭贡献/易伤状态、自身脆弱状态、当前格挡/能量/力量），用描述文本正则估算伤害/格挡/抽牌/能量/力量/虚弱/易伤，按「斩杀 → 补缺口（格挡/虚弱）→ 铺垫（能量/抽牌/易伤/力量/能力）→ 攻击（单体优先最高来袭伤害、可斩杀优先）→ 剩余牌」逐张打分模拟。数值折算与成功决策记录的特征一致：伤害 =（基础+力量）×易伤（×1.5 向下取整），格挡按自身脆弱折损（×0.75 向下取整），每出一张牌按新局面重算（先挂易伤/力量再输出、击杀后其伤害从缺口扣除、虚弱削减 25% 来袭）。能斩杀时给最高分；易伤牌按「它能让手里其余攻击牌多打多少伤害」计分，保证先易伤后输出；缺口为 0 时格挡只计极低分（不白堆格挡）。药水兜底（单多人共用 `DecisionValidator.TryBuildDefensivePotionFallback`）：「本回合会死」或「HP≤35% 且仍有伤害缺口」时自动喝防御/治疗药水。单人路径（`DecisionValidator.ApplyFallback`）一次规划整回合；多人路径（`LocalTakeoverAutopilot.BuildCombatFallback`）每轮快照取规划的第一步动作，危险血线时先喝药。

## 2. 非战斗决策

`DecisionService` 按房间提供：`DecideCardRewardAsync`、`DecideRestSiteAsync`、`DecideShopAsync`、`DecideEventAsync`、`DecideMapNavigationAsync`、`DecideTreasureRelicAsync`。

- 非战斗请求走 `SendNonCombatDecisionWithRetryAsync`：**第一次超时即返回失败并立即走兜底**（不再重试，避免叠加等待）；只有网络/HTTP 类错误才按 `NonCombatRetryCount`（默认 2）重试。
- `NonCombatDecisionTimeoutMs`（默认 45s）既是请求超时，也是房间补丁用的外层上限；`DecisionTimeoutMs` 默认 30s。
- 休息处 SMITH 支持 `upgrade_indices` 指定升级哪几张牌（上限取 `GameCompat.SmithCount`）。

## 3. Prompt 组成

- `ContextBuilder` 负责所有 prompt 片段：`BuildCombatEssentials`（战斗）、`BuildSuggestionContext`、`AppendDeckList`（卡牌奖励 / 商店给全牌组）、`BuildMapContext` + `DescribeMap`（当前节点、可达节点、逐行边图）。
- **SpireNet v2.2 五职业攻略表（`CardGuideData` / `CardGuideService`，数据源 `guides/*.json`）**：内置铁甲战士/静默猎手/故障机器人/亡灵契约师/储君各 80 张卡的 T1–T5 分级、选取率、AWR、条件标签与备注。接入点：① 所有决策预置 `[SpireNet选牌攻略]` 牌组分档/核心牌/避坑牌/升级优先摘要；② 卡牌奖励、选牌界面候选牌附 `攻略: T1.. 选取% AWR 标签 备注`，兜底启发式按 T级+AWR 加分；③ 战斗手牌附 `攻略:T级 标签`；④ 地图出现可达精英时输出 `精英评估`（血量/药水/T1+T2 核心牌浓度/避坑牌），兜底选路在未达标时不再优先精英。
- **选牌逻辑（`ContextBuilder.CardPickLogic` / `ShopPickLogic`）**：附在卡牌奖励、选牌界面、商店上下文末尾，来自 61 局真人历史记录的经验总结（真人总选取率仅 18%）：核心问题是「这张牌能否推进当前构筑引擎」——能力/缩放 > 减益与防御 > 抽牌卡差 > 纯攻击；降权不契合的纯伤害牌、跨池/无色牌、不搭曲线的高费牌；小卡组哲学，拿不准就跳过，后期更挑；不怕虚无/消耗等负面关键词。商店版额外规定花钱优先级：删牌 > 遗物/药水 > 卡牌。模型不可用时卡牌奖励兜底走同优先级启发式 `HeuristicCardRewardPick`（能力 +4、减益 +2、格挡/抽牌 +1、稀有度加分、攻击 −1、状态/衍生 −2），不再无脑选第一张。
- `PromptSnapshot` 对战斗 prompt 做差分，只给与上回合不同的部分；`ConversationContextManager` 维护跨回合记忆与 run prelude。
- prompt 只陈述事实，选择由人格驱动：`PersonalityPromptBuilder` 按档案（backstory / 战斗哲学 / 沟通风格 / 决策原则）拼系统提示。

## 4. 牌堆可见性

- `ContextBuilder.BuildPileDetail` 把抽牌堆 / 弃牌堆 / 消耗堆写进战斗 prompt；同名卡合并为 `名称×N(cost+type)`，条目有上限（内联 40 / 工具 80 / 带描述 30），**永远不暴露牌序**——人类玩家也只能看到内容而不是顺序。由 `AiSettings.EnablePileDetail` 控制（关闭 ⇒ 只给数量）。
- 队友段只给手牌细节 + **各弃牌堆数量**（`FormatPileCounts`），内容要用 `read_pile` 按需取。

## 5. 只读工具（read-only tool calls）

任何决策都可以用 `{"tool_calls":[{"name":"read_pile","args":{"pile":"draw"}}]}` 代替决策字段回答。

- 单一循环：`DecisionService.RequestWithToolsAsync`，战斗和所有非战斗决策共用；`ResponseParser` 宽容解析 `tool_calls` / `tool_call` / `args` / `arguments`；`AiToolRunner` 在主线程执行（只读）；快照只进历史一次，角色严格 user/assistant 交替。
- 预算：战斗 `MaxToolRounds = 1`，跟进超时 = min(`DecisionTimeoutMs`, 12s)，仍在回合预算内；非战斗 `MaxOutOfCombatToolRounds = 2`，每个工具轮 15s，受 `EnableOutOfCombatReadTools` 控制。`hasAnswer` 判定（`actions` 非空，或 `choice` / `choices` / `indices`）让真答案优先于工具调用。未执行的工具调用（被关闭、预算用尽、solo 暂停）当作“没有方案”让调用方走退路。
- 工具：`read_pile`（`hand|draw|discard|exhaust|deck`，`detail: brief|full`）、`card_info`、`read_relics`、`read_potions`、`read_player`、`read_run`、`read_map`、`deck_stats`。每个都接受可选 `player`（显示名 / 角色 id / NetId / 1 起序号 / `我` / `自己`）以读取队友。结果上限 4000 字符，以 `AI_TOOL` 连参数记录日志。
- 公平性：任何工具都不暴露抽牌顺序、洗牌顺序或未来 RNG。

## 6. 多人地图投票

`AiMapVoter`（由 `NMapScreen._Ready` 和人类投票触发）在 `ContextBuilder.GetTravelableMapPoints` 里选点，然后以 `MapGenerationCount` / `MapLocation` 守卫投出**自己的** `MapVote`。人类的坐标只是 LLM 失败时的退路（预算取 `DecisionService.OutOfCombatTimeoutMs`，即 `NonCombatDecisionTimeoutMs`，默认 30s）；同一时刻最多一个决策在跑。

多人地图投票会先等队友：`MapVoteFollowSeconds`（默认 30s，0 关闭）窗口内，若有真人队友投出了当前可达节点，AI 直接跟票（记录 `跟随队友投票`）而不再调用模型；窗口结束仍无人投票才走 LLM，此时仍受 `NonCombatDecisionTimeoutMs` 限制。单人局（无真人队友）不等待。等待期间地图代次或位置发生变化则放弃本次投票。

## 7. AI 拥有的选择与药水（0.111+）

0.111 起 `PotionModel.OnUseWrapper` 把药水的 `OnUse` 包进 `BranchingPlayerChoiceContext`（0.107 传的是原始 context）。于是到达 `CardSelectCmd.FromChooseACardScreen` / `FromHand` 的 context 不再是 `AiPlayerChoiceContextHelper` 匹配的 `GameActionPlayerChoiceContext`，而原版 `SignalPlayerChoiceEnded` 只在动作 owner 是**本地**玩家时才请求队列 resume → AI 归属的动作会在药水已消耗（`RemoveBeforeUse`）之后永远等 `WaitForActionToResumeExecutingAfterPlayerChoice`，战斗卡死。`AiOwnedActionChoiceEndResumePatch` 为 AI 归属动作请求 resume，版本中立、对人类动作是 no-op。

选牌药水（`Attack`/`Skill`/`Power`/`Colorless Potion`、Ashwater、Gambler's Brew、Touch of Insanity、Droplet of Precognition、Liquid Memories）必须在**屏幕出现之前**被拦下：`FromChooseACardScreen`、`FromHand`、`FromHandForUpgrade`、`FromSimpleGrid`、`FromDeck*`、`FromCombatPile` 都有 AI prefix。

- **增益**类效果用 `CardGridSelectionPatch.PickBestForGain`（最强卡），不要用 `PickCardsByHeuristic`（那个按“移除候选”排序，最先返回最差卡）。
- `PotionUsage.Automatic`（Fairy in a Bottle）从药水 prompt 里过滤掉，并被 `DecisionValidator` / `CombatDecisionExecutor.UseOnePotion` 拒绝——`UsePotionAction` 没有原版弹窗那个“禁用 Use 按钮”的等价物。
- 药水 prompt 行带真实目标类型（`目标:`）：0.111 几乎每种药水都是 `AnyPlayer`（自己或队友）。

`AnyPlayer` 指向（0.111）：`DecisionValidator.ResolveTargetForPotion` 经 `CombatTargetResolver` 以 `TargetScope.Any` 解析显式 `target` 并拒绝敌人；`CombatDecisionExecutor.UseOnePotion` 在动作来自未校验的 directive 退路时会重新解析同一目标（“给队友用药水”现在真的落在队友身上，以前会静默加在自己身上还把指令标成已完成）。空目标（或自我别名、单人局只有一个玩家）沿用 `UsePotionAction` 的 null-target 默认（即自己）。

## 8. 选择 context：绝不要暂停一个无法 resume 的流程

`AiChoiceContext.CanSignalForAi`（`RoomPatches.cs`）决定一次选牌能否调用 `SignalPlayerChoiceBegun`，所有镜像 prefix 都用它（`FromChooseACardScreen`、`FromHand`、`FromHandForUpgrade`、`FromSimpleGrid`、`FromCombatPile`）。

游戏自建的 hook context 以 `LocalContext.NetId` 作为 `_localPlayerId`（`Hook.cs`），而 `HookPlayerChoiceContext.SignalPlayerChoiceBegun` 只在动作 owner **就是**那个本地 id 时才入队 hook 动作——AI 归属的 hook（遗物/能力驱动的选择，例如 ChoicesParadox、Stratagem）会永远等 `ExecutionStartedTask`。所以只有 context 是 `GameActionPlayerChoiceContext`、`BlockingPlayerChoiceContext`，或 `_localPlayerId` 就是选择者的 `HookPlayerChoiceContext` 时，才镜像原版的 begin/end 成对调用。

0.111 的 `BranchingPlayerChoiceContext`（按类型名判断——0.107 变体里不存在该类型）按“它实际会做什么”解析：选择者拥有被包裹的 context（或无 owner）时转发过去由被包裹者决定；否则它会**创建** `HookPlayerChoiceContext(chooser, _localPlayerId)`，其 `_localPlayerId` 是 `LocalContext.NetId`（`PotionModel`/`CardModel`/`CardPileCmd` 都传这个），因此“人类对 AI 队友用药水”同样无法 resume，也不许暂停。

不安全时就**不暂停**地解析：没有暂停就没有需要 resume 的东西，而且每个 peer 跑同一套确定性启发式。

同一批修复：`AiChoiceBroadcastSkipPatch` 仍拒绝广播 AI 的选择，但会自己在本机抛 `PlayerChoiceReceived`，让 `CombatReplayWriter` 保住 AI 的选择（缺了它回放会永远等待）；等房主复制药水动作的 follower 若 3s 内药水槽没变化现在返回 `false`，而不是把玩家指令标成已完成；`AgentSnapshot.GetGridSelectRange` 沿运行时类型层级找 `_prefs`（0.111 把它放在 `NDeckCardSelectScreen` / `NSimpleCardSelectScreen` 上，否则范围会读成 (1,1)）。

## 9. 截图工具

截图必须在主线程：`AiToolRunner.Execute` 已经 marshal 过去，`ScreenshotTool` 用与 StupidScreenshot 相同的 `Viewport.GetTexture().GetImage()` 路径，缩到 1024px、JPEG 质量 0.72。图片只附在紧接着的那一次跟进请求上，历史保持纯文本，避免每轮重发。`ChatManager.TryRunChatScreenshotAsync` 给交互聊天同样的“一轮”流程（人类消息本来就在主线程，截图安全）。
