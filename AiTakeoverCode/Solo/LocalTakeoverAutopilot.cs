using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GodotObject = Godot.GodotObject;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using AiTakeover.AiTakeoverCode.Agent;
using AiTakeover.AiTakeoverCode.Backend;
using AiTakeover.AiTakeoverCode.Compat;
using AiTakeover.AiTakeoverCode.Decision;
using AiTakeover.AiTakeoverCode.Patches;
using AiTakeover.AiTakeoverCode.Settings;

namespace AiTakeover.AiTakeoverCode.Solo;

/// <summary>
/// 内置 LLM 顶号：多人局里由模组自带后端接管**本地真人玩家**的座位（不新增 AI 座位）。
///
/// 设计要点：
/// - 复用 Agent 快照（<see cref="AgentSnapshotBuilder"/>）：它把“游戏现在要求什么输入”编成 JSON，
///   在 kind=local 时对应本地真人玩家的界面操作。
/// - 复用 Agent 动作层（<see cref="AgentActions"/>）：sts2_play_card / end_turn / choose / select_cards /
///   proceed 走的都是本地玩家自己的 API（卡牌 TryManualPlay、同步的结束回合请求等），所以多人局里
///   这些动作会像真人点击一样广播给其他端，不需要额外同步代码。
/// - 决策由内置后端（BackendManager，配置为 local-qwen4 等 OpenAI 兼容端点）给出；模型超时、
///   报错或返回无法执行时用规则兜底（战斗走 CombatRulePlanner 规则规划 / 结束回合 / 选第一个选项），保证不卡队友。
/// - 只在多人局（Host/Client）且本局没有绑定 AI 玩家时生效；dsh 外部 Agent 正在驱动时让位给 dsh。
/// </summary>
internal static class LocalTakeoverAutopilot
{
    private const int PollMs = 250;

    /// <summary>本模式负责驱动的快照阶段（局内决策点）。</summary>
    private static readonly HashSet<string> DrivenPhases = new(StringComparer.Ordinal)
    {
        "combat", "map", "rewards", "card_reward", "card_select", "card_choice",
        "relic_select", "rune_select", "target_select", "rest", "shop", "event",
        "bundle_select", "crystal_sphere", "treasure", "treasure_relic", "room_proceed",
        "ai_decision"
    };

    /// <summary>AI 托管模式允许模型调用的工具（绝不允许开局/放弃/退出类控制工具）。</summary>
    private static readonly HashSet<string> AllowedCalls = new(StringComparer.Ordinal)
    {
        "sts2_play_card", "sts2_play_cards", "sts2_use_potion", "sts2_end_turn",
        "sts2_choose", "sts2_select_cards", "sts2_proceed", "sts2_decide"
    };

    private readonly record struct AgentCall(string Call, JsonObject Args);

    private static readonly Lock Sync = new();
    private static CancellationTokenSource? _loopCts;
    private static volatile bool _enabledMirror;

    private static string _lastToken = "";
    private static string _mapWaitedToken = "";
    private static string _lastDecisionId = "";
    private static long _retryAfterTicks;
    private static bool _shopLeaveRequested;

    /// <summary>设置开关：AI 托管（AI 接管我本人）。</summary>
    public static bool IsEnabled
    {
        get
        {
            try { return AiSettingsStore.Current.EnableAiTakeover; }
            catch { return false; }
        }
    }

    /// <summary>True while the autopilot loop is running for the current multiplayer run.</summary>
    public static bool IsActive
    {
        get
        {
            lock (Sync)
                return _loopCts is { IsCancellationRequested: false } && _enabledMirror;
        }
    }

    // ---- 看门狗 / 生命周期 ---------------------------------------------------------------

    /// <summary>每秒由 <see cref="SoloSupervisor"/> 调用：根据设置与对局状态启停自动接管循环。</summary>
    public static void SuperviseTick()
    {
        try
        {
            var manager = AiTakeoverManager.Instance;
            var run = RunManager.Instance;
            var state = run?.DebugOnlyGetState();
            var netType = run?.NetService?.Type;
            bool multiplayer = netType is NetGameType.Host or NetGameType.Client;

            bool apply = IsEnabled && manager.IsInitialized && state != null && multiplayer
                         && manager.ControlledPlayer == null && !SoloRunController.IsActive
                         && !AiFlowControl.IsPaused;

            lock (Sync)
            {
                _enabledMirror = apply;

                if (!apply)
                {
                    if (_loopCts != null)
                    {
                        try { _loopCts.Cancel(); } catch { }
                        try { _loopCts.Dispose(); } catch { }
                        _loopCts = null;
                        _lastToken = "";
                        _mapWaitedToken = "";
                        _lastDecisionId = "";
                        MainFile.Logger.Info("[Takeover] AI 托管自动接管已停止");
                    }
                    return;
                }

                if (_loopCts != null)
                    return;

                var cts = new CancellationTokenSource();
                _loopCts = cts;
                _lastToken = "";
                _mapWaitedToken = "";
                _lastDecisionId = "";
                _ = Task.Run(() => LoopAsync(cts.Token));
                MainFile.Logger.Info($"[Takeover] AI 托管自动接管已启动（{netType}）");
                manager.AiLog.Log("SYSTEM", "AI 托管模式已启动：内置 LLM 接管本地玩家");
            }
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Takeover] supervise failed: {ex.Message}");
        }
    }

    // ---- 主循环 -------------------------------------------------------------------------

    private static async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(PollMs, ct);

                if (Environment.TickCount64 < Volatile.Read(ref _retryAfterTicks))
                    continue;

                // dsh 外部 Agent 优先；人类手动暂停时不出牌。
                if (AgentDecisionBroker.Enabled)
                    continue;
                if (AiFlowControl.IsPaused)
                    continue;

                AgentSnapshot snap;
                try
                {
                    snap = MainThread.Invoke(() => AgentSnapshotBuilder.Capture());
                }
                catch (Exception ex)
                {
                    MainFile.Logger.Warn($"[Takeover] 快照失败: {ex.Message}");
                    continue;
                }

                if (snap.Phase != "shop")
                    _shopLeaveRequested = false;

                if (!snap.Actionable || snap.AiControlled)
                    continue;
                if (!DrivenPhases.Contains(snap.Phase))
                    continue;
                if (snap.Token == _lastToken)
                    continue;

                if (snap.Phase == "ai_decision")
                {
                    await AnswerDecisionAsync(snap, ct);
                    continue;
                }

                if (snap.Phase == "map" && await TryFollowTeammateVoteAsync(snap, ct))
                    continue;

                await ActAsync(snap, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Takeover] loop failed: {ex.Message}");
        }
    }

    /// <summary>对一个快照局面做决策并执行；模型失败时走规则兜底。</summary>
    private static async Task ActAsync(AgentSnapshot snap, CancellationToken ct)
    {
        var manager = AiTakeoverManager.Instance;
        if (manager == null)
            return;

        var calls = await AskDecisionServiceAsync(snap, ct);
        bool executed = false;
        bool allOk = true;
        if (calls is { Count: > 0 })
        {
            foreach (var modelCall in calls)
            {
                var result = Execute(modelCall.Call, modelCall.Args);
                if (result.Ok)
                {
                    executed = true;
                    MainFile.Logger.Info($"[Takeover] {snap.Phase} → {modelCall.Call} {modelCall.Args.ToJsonString()} ({result.Detail})");
                    await Task.Delay(Math.Clamp(result.ObserveMs, 0, 2000), ct);
                }
                else
                {
                    allOk = false;
                    MainFile.Logger.Warn($"[Takeover] 模型动作失败 [{modelCall.Call}]: {result.Detail}");
                    break;
                }
            }
        }

        if (!executed)
        {
            foreach (var fb in BuildFallbacks(snap))
            {
                var result = Execute(fb.Call, fb.Args);
                executed = result.Ok;
                MainFile.Logger.Info($"[Takeover] 兜底({snap.Phase}) → {fb.Call} {fb.Args.ToJsonString()} ok={result.Ok} {result.Detail}");
                if (executed)
                {
                    await Task.Delay(Math.Clamp(result.ObserveMs, 0, 2000), ct);
                    break;
                }
            }
        }

        if (executed)
        {
            if (allOk)
            {
                // 同一个快照 token 只执行一次；局面变了（token 变）才会再决策。
                _lastToken = snap.Token;
                Volatile.Write(ref _retryAfterTicks, 0);
            }
            else
            {
                // 计划只执行了一部分：不锁定 token，短退避后按新局面重新决策。
                Volatile.Write(ref _retryAfterTicks, Environment.TickCount64 + 1500);
            }
        }
        else
        {
            // 没成功就不记 token：退避几秒后同一局面还能重试（不卡死）。
            Volatile.Write(ref _retryAfterTicks, Environment.TickCount64 + 3000);
        }
    }

    /// <summary>记录已对某个快照局面做过动作，等 token 变化再决策。</summary>
    private static void MarkActed(string token)
    {
        _lastToken = token;
        Volatile.Write(ref _retryAfterTicks, 0);
    }

    private static AgentActionResult Execute(string call, JsonObject args)
    {
        if (!AllowedCalls.Contains(call))
            return new AgentActionResult(false, $"call '{call}' is not allowed in takeover mode", 0);

        try
        {
            return MainThread.Invoke(() => AgentActions.Start(call, args));
        }
        catch (Exception ex)
        {
            return new AgentActionResult(false, ex.Message, 0);
        }
    }

    // ---- 决策：复用单人的 DecisionService 提示词与规则 ---------------------------------------

    private sealed class SnapOption
    {
        public int Index;
        public string Kind = "";
        public string Label = "";
        public string Detail = "";
        public bool Enabled = true;
    }

    private static List<SnapOption> ReadOptions(AgentSnapshot snap)
    {
        var list = new List<SnapOption>();
        if (snap.Json["options"] is not JsonArray options)
            return list;

        foreach (var node in options)
        {
            if (node is not JsonObject option)
                continue;
            try
            {
                list.Add(new SnapOption
                {
                    Index = option["index"] is JsonValue idx && idx.TryGetValue<int>(out var i)
                        ? i
                        : list.Count,
                    Kind = option["kind"]?.GetValue<string>() ?? "",
                    Label = option["label"]?.GetValue<string>() ?? "",
                    Detail = option["detail"]?.GetValue<string>() ?? "",
                    Enabled = option["enabled"] is not JsonValue en || !en.TryGetValue<bool>(out var b) || b
                });
            }
            catch { /* 忽略异常选项 */ }
        }

        return list;
    }

    private static Player? GetLocalPlayerOnMain()
    {
        var state = RunManager.Instance?.DebugOnlyGetState();
        if (state == null)
            return null;
        return LocalContext.NetId is ulong localId ? state.GetPlayer(localId) : null;
    }

    private static Player? GetLocalPlayer() => MainThread.Invoke(GetLocalPlayerOnMain);

    /// <summary>
    /// 按快照阶段走单人同一套 DecisionService 决策（提示词、只读工具、记忆、超时/重试语义一致），
    /// 返回值按顺序经 AgentActions 执行；返回 null 表示交给规则兜底。
    /// </summary>
    private static async Task<List<AgentCall>?> AskDecisionServiceAsync(AgentSnapshot snap, CancellationToken ct)
    {
        var manager = AiTakeoverManager.Instance;
        if (manager == null || !manager.IsInitialized)
            return null;

        try
        {
            return snap.Phase switch
            {
                "combat" => await DecideCombatAsync(manager, ct),
                "map" => await DecideMapAsync(manager, snap, ct),
                "rewards" => DecideRewards(snap),
                "card_reward" => await DecideCardRewardAsync(manager, snap, ct),
                "card_select" => await DecideCardSelectAsync(manager, snap, ct),
                "card_choice" => await DecideCardChoiceAsync(manager, ct),
                "relic_select" => await DecideRelicSelectAsync(manager, snap, ct),
                "rune_select" => await DecideRuneSelectAsync(manager, ct),
                "rest" => await DecideRestAsync(manager, ct),
                "shop" => await DecideShopAsync(manager, ct),
                "event" => await DecideEventAsync(manager, snap, ct),
                "treasure_relic" => await DecideTreasureRelicAsync(manager, snap, ct),
                _ => null
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Takeover] DecisionService 决策失败({snap.Phase}): {ex.Message}");
            return null;
        }
    }

    private static AgentCall Choose(int index) =>
        new("sts2_choose", new JsonObject { ["index"] = index });

    private static AgentCall EndTurn() => new("sts2_end_turn", new JsonObject());

    private static AgentCall Proceed() => new("sts2_proceed", new JsonObject());

    private static void LogThink(AiTakeoverManager manager, string category, string? reason)
    {
        if (!string.IsNullOrWhiteSpace(reason))
            manager.AiLog.Log("AI_THINK", $"[{category}] {reason}");
    }

    // ---- 战斗 ----------------------------------------------------------------------------

    private static async Task<List<AgentCall>?> DecideCombatAsync(AiTakeoverManager manager, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        if (player == null)
            return null;

        var result = await manager.DecisionService.DecideCombatAsync(player, ct);
        if (result.IsFallback)
        {
            manager.AiLog.LogDecisionFailure("AI 后端返回无效响应或超时");
            return null;
        }

        manager.AiLog.LogDecision(result.Thinking, result.Actions);
        if (result.DeferredActions.Count > 0)
            manager.AiLog.LogDecision("", result.DeferredActions);

        var calls = new List<AgentCall>();
        var endTurn = false;

        void AddAction(DecisionAction action)
        {
            switch (action.Type)
            {
                case "play_card":
                case "deferred_attack":
                    if (string.IsNullOrWhiteSpace(action.CardName))
                        return;
                    var playArgs = new JsonObject { ["card"] = action.CardName };
                    if (!string.IsNullOrWhiteSpace(action.Target))
                        playArgs["target"] = action.Target;
                    calls.Add(new AgentCall("sts2_play_card", playArgs));
                    break;
                case "use_potion":
                    if (string.IsNullOrWhiteSpace(action.PotionName))
                        return;
                    var potionArgs = new JsonObject { ["potion"] = action.PotionName };
                    if (!string.IsNullOrWhiteSpace(action.Target))
                        potionArgs["target"] = action.Target;
                    calls.Add(new AgentCall("sts2_use_potion", potionArgs));
                    break;
                case "end_turn":
                    endTurn = true;
                    break;
            }
        }

        foreach (var action in result.Actions)
        {
            if (action.Type == "end_turn")
            {
                endTurn = true;
                continue;
            }
            AddAction(action);
        }
        foreach (var action in result.DeferredActions)
            AddAction(action);

        if (endTurn)
            calls.Add(EndTurn());

        return calls.Count > 0 ? calls : null;
    }

    // ---- 地图 ----------------------------------------------------------------------------

    private static async Task<List<AgentCall>?> DecideMapAsync(AiTakeoverManager manager, AgentSnapshot snap, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        var options = ReadOptions(snap);
        if (player == null || options.Count == 0)
            return null;

        var descriptions = options.Select(o => o.Label).ToList();
        var (choice, reason) = await manager.DecisionService.DecideMapNavigationAsync(player, descriptions, ct);
        if (choice < 0 || choice >= options.Count)
            return null;

        LogThink(manager, "地图", reason);
        manager.AiLog.Log("AI_ACTION", $"选路: {options[choice].Label} | {reason}");
        return new List<AgentCall> { Choose(options[choice].Index) };
    }

    // ---- 奖励 ----------------------------------------------------------------------------

    /// <summary>单人由 RewardsSetOfferPatch 自动领取全部非卡牌奖励；多人快照里等价于依次点开已启用的奖励。</summary>
    private static List<AgentCall>? DecideRewards(AgentSnapshot snap)
    {
        var options = ReadOptions(snap);
        if (options.Count > 0)
        {
            var enabled = options.FirstOrDefault(o => o.Enabled);
            if (enabled != null)
                return new List<AgentCall> { Choose(enabled.Index) };
        }

        return new List<AgentCall> { Proceed() };
    }

    // ---- 卡牌奖励 ------------------------------------------------------------------------

    private static async Task<List<AgentCall>?> DecideCardRewardAsync(AiTakeoverManager manager, AgentSnapshot snap, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        if (player == null)
            return null;

        var cards = MainThread.Invoke(() =>
        {
            var screen = NOverlayStack.Instance?.Peek() as NCardRewardSelectionScreen;
            if (screen == null || !GodotObject.IsInstanceValid(screen))
                return new List<CardModel>();
            return AgentSnapshotBuilder.GetCardRewardHolders(screen)
                .Select(h => h.CardModel)
                .Where(c => c != null)
                .Cast<CardModel>()
                .ToList();
        });

        if (cards.Count == 0)
            return null;

        var options = ReadOptions(snap);
        var (choice, reason) = await manager.DecisionService.DecideCardRewardAsync(player, cards, ct);
        LogThink(manager, "选牌", reason);

        if (choice >= 0 && choice < cards.Count)
        {
            var optionIndex = choice < options.Count ? options[choice].Index : choice;
            manager.AiLog.Log("AI_ACTION", $"选牌: {cards[choice].Id} | {reason}");
            return new List<AgentCall> { Choose(optionIndex) };
        }

        // -1 = 跳过：点第一个 alternative（跳过/其他）选项。
        var alternative = options.FirstOrDefault(o => o.Kind == "alternative");
        if (alternative != null)
            return new List<AgentCall> { Choose(alternative.Index) };

        return new List<AgentCall> { new("sts2_choose", new JsonObject { ["skip"] = true }) };
    }

    // ---- 卡牌网格选择（升级 / 移除 / 变换 / 通用选牌） -------------------------------------

    private static async Task<List<AgentCall>?> DecideCardSelectAsync(AiTakeoverManager manager, AgentSnapshot snap, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        if (player == null)
            return null;

        var live = MainThread.Invoke(() =>
        {
            var screen = NOverlayStack.Instance?.Peek() as NCardGridSelectionScreen;
            if (screen == null || !GodotObject.IsInstanceValid(screen))
                return ((List<CardModel> Cards, int Min, int Max, string ScreenType, bool InCombat, List<int>? Pending)?)null;

            var cards = AgentSnapshotBuilder.GetGridHolders(screen)
                .Select(h => h.CardModel)
                .Where(c => c != null)
                .Cast<CardModel>()
                .ToList();
            var (min, max) = AgentSnapshotBuilder.GetGridSelectRange(screen);
            var screenType = screen.GetType().Name;
            var inCombat = CombatManager.Instance.IsInProgress;
            var pending = screenType.Contains("Upgrade", StringComparison.OrdinalIgnoreCase)
                ? manager.ConsumePendingRestSiteUpgradeIndices()
                : null;

            List<int>? pendingIndices = null;
            if (pending is { Count: > 0 })
            {
                try
                {
                    var upgradable = player.Deck.Cards.Where(c => c.IsUpgradable).ToList();
                    pendingIndices = new List<int>();
                    foreach (var pendingIndex in pending)
                    {
                        if (pendingIndex < 0 || pendingIndex >= upgradable.Count)
                            continue;
                        var card = upgradable[pendingIndex];
                        var holderIndex = cards.FindIndex(c => ReferenceEquals(c, card));
                        if (holderIndex >= 0 && !pendingIndices.Contains(holderIndex))
                            pendingIndices.Add(holderIndex);
                    }
                    if (pendingIndices.Count == 0)
                        pendingIndices = null;
                }
                catch
                {
                    pendingIndices = null;
                }
            }

            return (cards, min, max, screenType, inCombat, pendingIndices);
        });

        if (live == null || live.Value.Cards.Count == 0)
            return null;

        var allCards = live.Value.Cards;
        var minSelect = Math.Clamp(live.Value.Min, 1, allCards.Count);
        var maxSelect = Math.Clamp(live.Value.Max, minSelect, allCards.Count);
        List<int> indices;
        string reason;

        if (live.Value.Pending is { Count: > 0 } pendingIndices)
        {
            indices = pendingIndices;
            reason = "休息站 LLM 选牌";
        }
        else if (live.Value.InCombat || live.Value.ScreenType.Contains("Upgrade", StringComparison.OrdinalIgnoreCase))
        {
            var picked = CardGridSelectionPatch.PickCardsByHeuristic(
                allCards, minSelect, maxSelect, live.Value.ScreenType);
            indices = picked.Select(c => allCards.IndexOf(c)).Where(i => i >= 0).Distinct().ToList();
            reason = "启发式选择";
        }
        else
        {
            var (selected, why) = await manager.DecisionService.DecideCardSelectionAsync(
                player, allCards, minSelect, maxSelect, live.Value.ScreenType, ct);
            indices = selected.Where(i => i >= 0 && i < allCards.Count).Distinct().ToList();
            reason = why;
        }

        if (indices.Count < minSelect)
        {
            var picked = CardGridSelectionPatch.PickCardsByHeuristic(
                allCards, minSelect, maxSelect, live.Value.ScreenType);
            foreach (var card in picked)
            {
                var idx = allCards.IndexOf(card);
                if (idx >= 0 && !indices.Contains(idx))
                    indices.Add(idx);
                if (indices.Count >= minSelect)
                    break;
            }
        }
        if (indices.Count > maxSelect)
            indices = indices.Take(maxSelect).ToList();
        if (indices.Count == 0)
            return null;

        LogThink(manager, live.Value.ScreenType, reason);
        manager.AiLog.Log("AI_ACTION",
            $"选牌: {string.Join(",", indices.Select(i => allCards[i].Title ?? allCards[i].Id.Entry))} | {reason}");

        var indexArray = new JsonArray();
        foreach (var i in indices)
            indexArray.Add(i);
        return new List<AgentCall>
        {
            new("sts2_select_cards", new JsonObject { ["indices"] = indexArray })
        };
    }

    // ---- 选择卡牌（NChooseACardSelectionScreen） -------------------------------------------

    private static async Task<List<AgentCall>?> DecideCardChoiceAsync(AiTakeoverManager manager, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        if (player == null)
            return null;

        var live = MainThread.Invoke(() =>
        {
            var screen = NOverlayStack.Instance?.Peek() as NChooseACardSelectionScreen;
            if (screen == null || !GodotObject.IsInstanceValid(screen))
                return ((List<CardModel> Cards, bool InCombat)?)null;
            var cards = AgentSnapshotBuilder.GetCardChoiceHolders(screen)
                .Select(h => h.CardModel)
                .Where(c => c != null)
                .Cast<CardModel>()
                .ToList();
            return (cards, CombatManager.Instance.IsInProgress);
        });

        if (live == null || live.Value.Cards.Count == 0)
            return null;

        var allCards = live.Value.Cards;
        List<int> indices;
        string reason;
        if (live.Value.InCombat)
        {
            var picked = CardGridSelectionPatch.PickCardsByHeuristic(allCards, 1, 1, "ChooseACard");
            indices = picked.Select(c => allCards.IndexOf(c)).Where(i => i >= 0).Distinct().ToList();
            reason = "启发式选择";
        }
        else
        {
            var (selected, why) = await manager.DecisionService.DecideCardSelectionAsync(
                player, allCards, 1, 1, "ChooseACard", ct);
            indices = selected.Where(i => i >= 0 && i < allCards.Count).Distinct().ToList();
            reason = why;
        }

        if (indices.Count == 0)
            return null;

        LogThink(manager, "选择卡牌", reason);
        var choice = indices[0];
        manager.AiLog.Log("AI_ACTION", $"选择卡牌: {allCards[choice].Title ?? allCards[choice].Id.Entry} | {reason}");
        return new List<AgentCall> { Choose(choice) };
    }

    // ---- 选择遗物 / 宝箱遗物 --------------------------------------------------------------

    private static async Task<List<AgentCall>?> DecideRelicSelectAsync(AiTakeoverManager manager, AgentSnapshot snap, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        if (player == null)
            return null;

        var relics = MainThread.Invoke(() =>
        {
            var screen = NOverlayStack.Instance?.Peek() as NChooseARelicSelection;
            if (screen == null || !GodotObject.IsInstanceValid(screen))
                return new List<RelicModel>();
            return AgentSnapshotBuilder.GetRelicHolders(screen)
                .Select(h => h.Relic?.Model)
                .Where(m => m != null)
                .Cast<RelicModel>()
                .ToList();
        });

        if (relics.Count == 0)
            return null;

        var options = ReadOptions(snap);
        if (relics.Count == 1)
            return new List<AgentCall> { Choose(options.Count > 0 ? options[0].Index : 0) };

        var (choice, reason) = await manager.DecisionService.DecideTreasureRelicAsync(player, relics, null, ct);
        if (choice < 0 || choice >= relics.Count)
            choice = TreasureRelicHeuristic.Pick(player, relics);
        if (choice < 0 || choice >= relics.Count)
            return null;

        LogThink(manager, "选择遗物", reason);
        var label = options.Count > choice ? options[choice].Label : relics[choice].Id.Entry;
        manager.AiLog.Log("AI_ACTION", $"选择遗物: {label} | {reason}");
        return new List<AgentCall> { Choose(options.Count > choice ? options[choice].Index : choice) };
    }

    private static async Task<List<AgentCall>?> DecideTreasureRelicAsync(AiTakeoverManager manager, AgentSnapshot snap, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        if (player == null)
            return null;

        var relics = MainThread.Invoke(() =>
        {
            var holders = AgentSnapshotBuilder.GetTreasureRelicHolders(NRun.Instance);
            return holders
                .Select(h => h.Relic?.Model)
                .Where(m => m != null)
                .Cast<RelicModel>()
                .ToList();
        });

        if (relics.Count == 0)
            return null;

        var options = ReadOptions(snap);
        if (relics.Count == 1)
            return new List<AgentCall> { Choose(options.Count > 0 ? options[0].Index : 0) };

        var (choice, reason) = await manager.DecisionService.DecideTreasureRelicAsync(player, relics, null, ct);
        if (choice < 0 || choice >= relics.Count)
            choice = TreasureRelicHeuristic.Pick(player, relics);
        if (choice < 0 || choice >= relics.Count)
            return null;

        LogThink(manager, "宝箱遗物", reason);
        manager.AiLog.Log("AI_ACTION", $"选择遗物: {relics[choice].Id.Entry} | {reason}");
        return new List<AgentCall> { Choose(options.Count > choice ? options[choice].Index : choice) };
    }

    // ---- 海克斯符文 ----------------------------------------------------------------------

    private static async Task<List<AgentCall>?> DecideRuneSelectAsync(AiTakeoverManager manager, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        if (player == null)
            return null;

        var relics = MainThread.Invoke(() =>
        {
            var screen = NOverlayStack.Instance?.Peek();
            if (screen == null || !HextechRuneSelectSupport.IsScreen(screen))
                return new List<RelicModel>();
            if (HextechRuneSelectSupport.IsLocked(screen) || HextechRuneSelectSupport.IsGuarded(screen))
                return new List<RelicModel>();
            return HextechRuneSelectSupport.Options(screen);
        });

        if (relics.Count == 0)
            return null;

        var options = HextechRunesDecisionHandler.ExtractOptions(relics);
        var (choice, _, reason) = await manager.DecisionService.DecideHextechRuneAsync(
            player, options, null, ct, allowReroll: false);
        if (choice < 0 || choice >= relics.Count)
            choice = HextechRunesDecisionHandler.PickHeuristicFallback(player, options);
        if (choice < 0 || choice >= relics.Count)
            return null;

        LogThink(manager, "海克斯符文", reason);
        manager.AiLog.Log("AI_ACTION", $"选择符文: {options[choice].Name} | {reason}");
        return new List<AgentCall> { Choose(choice) };
    }

    // ---- 休息站 --------------------------------------------------------------------------

    private static async Task<List<AgentCall>?> DecideRestAsync(AiTakeoverManager manager, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        if (player == null)
            return null;

        var options = MainThread.Invoke(() => AgentSnapshotBuilder.GetRestOptions(player));
        if (options.Count == 0)
            return null;

        var hp = player.Creature?.CurrentHp ?? 0;
        var maxHp = player.Creature?.MaxHp ?? 1;
        var decision = await manager.DecisionService.DecideRestSiteAsync(player, hp, maxHp, options, ct);
        var pick = decision.Choice;
        if (pick < 0 || pick >= options.Count)
            return null;

        if (options[pick].OptionId == "SMITH" && decision.UpgradeIndices.Count > 0)
            manager.SetPendingRestSiteUpgradeIndices(decision.UpgradeIndices);
        else
            manager.SetPendingRestSiteUpgradeIndices(null);

        LogThink(manager, "休息站", decision.Reason);
        manager.AiLog.Log("AI_ACTION", $"休息站选择: {options[pick].OptionId} | {decision.Reason}");
        return new List<AgentCall> { Choose(pick) };
    }

    // ---- 商店 ----------------------------------------------------------------------------

    private static async Task<List<AgentCall>?> DecideShopAsync(AiTakeoverManager manager, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        if (player == null)
            return null;

        if (_shopLeaveRequested)
            return new List<AgentCall> { Proceed() };

        var live = MainThread.Invoke(() =>
        {
            var room = NMerchantRoom.Instance;
            if (room == null || !GodotObject.IsInstanceValid(room))
                return ((bool InventoryOpen, List<(int OptionIndex, ShopDecisionEntry Entry)> Entries)?)null;

            var all = AgentSnapshotBuilder.GetShopEntries(room);
            var affordable = new List<(int OptionIndex, ShopDecisionEntry Entry)>();
            for (var i = 0; i < all.Count; i++)
            {
                var entry = all[i];
                if (!entry.IsStocked || !entry.EnoughGold)
                    continue;
                affordable.Add((i, ShopDecisionFormatter.CreateShopDecisionEntry(entry)));
            }
            return (room.Inventory?.IsOpen == true, affordable);
        });

        if (live == null)
            return null;

        if (live.Value.Entries.Count == 0)
        {
            _shopLeaveRequested = true;
            return new List<AgentCall> { Proceed() };
        }

        var decisionEntries = live.Value.Entries.Select(x => x.Entry).ToList();
        var (choices, reason) = await manager.DecisionService.DecideShopAsync(player, decisionEntries, ct);
        LogThink(manager, "商店", reason);

        var valid = choices.Where(i => i >= 0 && i < decisionEntries.Count).Distinct().OrderBy(i => i).ToList();
        if (valid.Count == 0)
        {
            manager.AiLog.Log("AI_ACTION", "离开商店");
            _shopLeaveRequested = true;
            return new List<AgentCall> { Proceed() };
        }

        var pick = valid[0];
        manager.AiLog.Log("AI_ACTION", $"购买: {decisionEntries[pick].DisplayText}");
        return new List<AgentCall> { Choose(live.Value.Entries[pick].OptionIndex) };
    }

    // ---- 事件 ----------------------------------------------------------------------------

    private static AgentCall EventOptionCall(SnapOption option) =>
        option.Kind is "proceed" or "dialogue" ? Proceed() : Choose(option.Index);

    private static async Task<List<AgentCall>?> DecideEventAsync(AiTakeoverManager manager, AgentSnapshot snap, CancellationToken ct)
    {
        var player = GetLocalPlayer();
        var options = ReadOptions(snap);
        if (player == null || options.Count == 0)
            return null;

        var autoSnapshotIndex = MainThread.Invoke(() => FindAutomaticEventOptionIndex(player, options));
        if (autoSnapshotIndex is { } autoIndex)
        {
            var autoOption = options.FirstOrDefault(o => o.Index == autoIndex) ?? options[0];
            return new List<AgentCall> { EventOptionCall(autoOption) };
        }

        if (options.Count == 1)
            return new List<AgentCall> { EventOptionCall(options[0]) };

        var descs = options
            .Select(o => string.IsNullOrWhiteSpace(o.Detail) ? o.Label : $"{o.Label} — {o.Detail}")
            .ToList();
        var (choice, reason) = await manager.DecisionService.DecideEventAsync(player, descs, ct);
        if (choice < 0 || choice >= options.Count)
            return null;

        LogThink(manager, "事件", reason);
        manager.AiLog.Log("AI_ACTION", $"事件: 选择选项 {choice} [{options[choice].Label}] | {reason}");
        return new List<AgentCall> { EventOptionCall(options[choice]) };
    }

    private static int? FindAutomaticEventOptionIndex(Player player, List<SnapOption> options)
    {
        try
        {
            var evt = RunManager.Instance?.EventSynchronizer?.GetEventForPlayer(player);
            if (evt == null)
                return null;
            var autoOption = ThingsCompatibility.GetAutomaticEventOption(evt, SoloRunController.IsActive);
            if (autoOption < 0 || autoOption >= evt.CurrentOptions.Count)
                return null;
            var title = PromptTextHelper.ResolveLocString(evt.CurrentOptions[autoOption].Title, "");
            if (string.IsNullOrWhiteSpace(title))
                return null;
            foreach (var option in options)
            {
                if (string.Equals(option.Label, title, StringComparison.OrdinalIgnoreCase))
                    return option.Index;
            }
        }
        catch { }
        return null;
    }

    // ---- 被挂起的选牌/决策（kind=hand_select 等）-------------------------------------------

    private static async Task AnswerDecisionAsync(AgentSnapshot snap, CancellationToken ct)
    {
        if (snap.Json["decision"] is not JsonObject decision)
            return;

        var id = decision["id"]?.GetValue<string>() ?? "";
        if (id.Length == 0 || id == _lastDecisionId)
            return;
        _lastDecisionId = id;

        var manager = AiTakeoverManager.Instance;
        if (manager == null)
            return;

        var system = decision["system_prompt"]?.GetValue<string>() ?? "";
        var prompt = decision["prompt"]?.GetValue<string>() ?? "";

        var settings = AiSettingsStore.Current;
        // 挂起决策的外层预算取非战斗决策上限，模型再少留 1 秒余量，避免模型答完游戏已经兜底了。
        int timeoutMs = Math.Clamp(
            Math.Min(settings.DecisionTimeoutMs, settings.NonCombatDecisionTimeoutMs) - 1000, 2000, 60000);

        var request = new AiRequest
        {
            SystemPrompt = system,
            UserPrompt = prompt,
            Type = AiRequestType.Decision,
            MaxTokens = 400,
            Temperature = 0.2f,
            EnableJsonMode = true
        };

        string? answer = null;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(timeoutMs);
            try
            {
                var response = await manager.BackendManager.SendAsync(request, timeout.Token);
                if (response.IsSuccess)
                    answer = ResponseParser.ExtractJson(response.Content);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                MainFile.Logger.Info("[Takeover] 选牌决策超时，走默认兜底");
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                MainFile.Logger.Warn($"[Takeover] 选牌决策请求失败: {ex.Message}");
            }
        }

        answer ??= BuildDecisionFallback(decision);

        var args = new JsonObject { ["decision"] = answer };
        var result = Execute("sts2_decide", args);
        if (!result.Ok)
            MainFile.Logger.Warn($"[Takeover] 提交选牌决策失败: {result.Detail}");

        MarkActed(snap.Token);
    }

    /// <summary>选牌决策兜底：按 min_select 选前面几张。</summary>
    private static string BuildDecisionFallback(JsonObject decision)
    {
        int min = 1;
        try
        {
            if (decision["min_select"] is JsonValue minValue && minValue.TryGetValue<int>(out var parsed))
                min = parsed;
        }
        catch { /* 默认 1 张 */ }

        var indices = new JsonArray();
        for (var i = 0; i < Math.Max(0, min); i++)
            indices.Add(i);
        return new JsonObject { ["indices"] = indices, ["reason"] = "兜底" }.ToJsonString();
    }

    // ---- 地图：先等队友投票，有票就跟 ------------------------------------------------------

    /// <summary>
    /// 地图阶段先等队友投票（时长受 MapVoteFollowSeconds 控制）。窗口内有真人队友投了可达节点，
    /// 就直接选那个节点；否则返回 false，交给模型自主决策。同一张地图只等一次。
    /// </summary>
    private static async Task<bool> TryFollowTeammateVoteAsync(AgentSnapshot snap, CancellationToken ct)
    {
        int seconds = Math.Clamp(AiSettingsStore.Current.MapVoteFollowSeconds, 0, 300);
        if (seconds <= 0)
            return false;
        if (_mapWaitedToken == snap.Token)
            return false;

        _mapWaitedToken = snap.Token;
        var deadline = Environment.TickCount64 + seconds * 1000L;
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(400, ct);

            var latest = MainThread.Invoke(() => AgentSnapshotBuilder.Capture());
            if (!latest.Actionable || latest.Phase != "map")
                return true; // 局面已经变化（队友投票推进了地图等），本轮不再处理

            MapCoord? coord;
            try
            {
                coord = MainThread.Invoke(ReadTeammateVoteCoord);
            }
            catch (Exception ex)
            {
                MainFile.Logger.Warn($"[Takeover] 读取队友投票失败: {ex.Message}");
                coord = null;
            }

            if (coord is not { } voted)
                continue;

            var optionIndex = FindMapOptionIndex(snap, voted);
            if (optionIndex is not { } index)
                continue;

            var result = Execute("sts2_choose", new JsonObject { ["index"] = index });
            if (result.Ok)
            {
                MainFile.Logger.Info($"[Takeover] 地图跟随队友投票 → 选项 {index}");
                AiTakeoverManager.Instance.AiLog.Log("地图投票", $"跟随队友投票 → 选项 {index}");
                MarkActed(snap.Token);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 当前是否已有真人队友把票投给了可达节点；是则返回那个坐标（地图阶段轮询用）。
    /// 只跟真人队友：删掉 AI 座位后局里不再有保留 NetId 的假玩家。
    /// </summary>
    private static MapCoord? ReadTeammateVoteCoord()
    {
        var run = RunManager.Instance;
        var state = run?.DebugOnlyGetState();
        var synchronizer = run?.MapSelectionSynchronizer;
        if (state == null || synchronizer == null)
            return null;

        var localId = LocalContext.NetId;
        var self = localId.HasValue ? state.GetPlayer(localId.Value) : null;
        if (self == null)
            return null;

        var points = ContextBuilder.GetTravelableMapPoints(state);
        if (points.Count == 0)
            return null;

        int generation = synchronizer.MapGenerationCount;
        foreach (var other in state.Players)
        {
            if (other.NetId == self.NetId)
                continue;

            var vote = synchronizer.GetVote(other);
            if (vote?.mapGenerationCount != generation)
                continue;
            if (vote?.coord is not { } coord)
                continue;

            foreach (var point in points)
            {
                if (point.coord == coord)
                    return coord;
            }
        }

        return null;
    }

    private static int? FindMapOptionIndex(AgentSnapshot snap, MapCoord coord)
    {
        if (snap.Json["options"] is not JsonArray options)
            return null;

        foreach (var node in options)
        {
            if (node is not JsonObject option)
                continue;
            try
            {
                var row = option["row"]?.GetValue<int>();
                var col = option["col"]?.GetValue<int>();
                if (row == coord.row && col == coord.col && option["index"] is JsonValue indexValue
                    && indexValue.TryGetValue<int>(out var index))
                    return index;
            }
            catch { /* 忽略异常选项 */ }
        }

        return null;
    }

    // ---- 规则兜底 -----------------------------------------------------------------------

    private static IEnumerable<AgentCall> BuildFallbacks(AgentSnapshot snap)
    {
        switch (snap.Phase)
        {
            case "combat":
                yield return BuildCombatFallback(snap);
                yield break;
            case "card_select":
                // 不知道游戏要选几张：从少到多依次试，直到数量落入游戏的 min..max 区间。
                var optionCount = CountOptions(snap);
                for (var take = 1; take <= Math.Max(1, optionCount); take++)
                {
                    var indices = new JsonArray();
                    for (var i = 0; i < take; i++)
                        indices.Add(i);
                    yield return new AgentCall("sts2_select_cards", new JsonObject { ["indices"] = indices });
                }
                yield break;
            case "room_proceed":
                yield return new AgentCall("sts2_proceed", new JsonObject());
                yield break;
            default:
                if (FirstOptionIndex(snap) is { } index)
                    yield return new AgentCall("sts2_choose", new JsonObject { ["index"] = index });
                else
                    yield return new AgentCall("sts2_proceed", new JsonObject());
                yield break;
        }
    }

    private static int CountOptions(AgentSnapshot snap)
        => snap.Json["options"] is JsonArray options ? options.Count : 0;

    /// <summary>
    /// 战斗规则兜底：用 <see cref="CombatRulePlanner"/> 按战斗提示词的优先级（缺口 → 斩杀 → 格挡/虚弱 →
    /// 铺垫 → 攻击）选出当前最优的一步动作；每轮快照都会重新评估。
    /// 药水兜底与单人同规则：仍有伤害缺口且血线危险（致死或 HP≤35%）时先喝防御/治疗药水。
    /// </summary>
    private static AgentCall BuildCombatFallback(AgentSnapshot snap)
    {
        AgentCall? potionCall = null;
        try
        {
            var manager = AiTakeoverManager.Instance;
            var player = GetLocalPlayer();
            var state = CombatManager.Instance?.DebugOnlyGetState();
            if (manager != null && player != null && state != null && player.PlayerCombatState != null)
            {
                var live = CombatRulePlanner.FromLive(player, state, player.PlayerCombatState);
                var liveGap = Math.Max(0, live.Incoming - live.Block);
                var hpPct = live.MaxHp > 0 ? live.Hp * 100 / live.MaxHp : 100;
                if (live.Hp > 0 && (liveGap >= live.Hp || (liveGap > 0 && hpPct <= 35)))
                {
                    var potion = DecisionValidator.TryBuildDefensivePotionFallback(player);
                    if (potion != null && !string.IsNullOrWhiteSpace(potion.PotionName))
                        potionCall = new AgentCall("sts2_use_potion", new JsonObject { ["potion"] = potion.PotionName });
                }
            }
        }
        catch { /* 拿不到实时状态就只用快照兜底 */ }

        if (snap.Json["combat"] is JsonObject combat)
        {
            var input = CombatRulePlanner.FromSnapshot(combat);
            var plan = CombatRulePlanner.Plan(input);
            if (plan.Count > 0)
            {
                if (potionCall != null)
                    return potionCall.Value; // 先喝药，下一轮快照再重新评估出牌
                var args = new JsonObject { ["card"] = plan[0].CardIndex.ToString() };
                if (plan[0].TargetIndex >= 0)
                    args["target"] = "#" + plan[0].TargetIndex;
                return new AgentCall("sts2_play_card", args);
            }
        }

        return potionCall ?? new AgentCall("sts2_end_turn", new JsonObject());
    }

    private static int FirstAliveEnemyIndex(JsonArray? enemies)
    {
        if (enemies == null)
            return -1;

        foreach (var node in enemies)
        {
            if (node is not JsonObject enemy)
                continue;
            if (enemy["alive"]?.GetValue<bool>() != true)
                continue;
            if (enemy["index"] is JsonValue indexValue && indexValue.TryGetValue<int>(out var index))
                return index;
        }

        return -1;
    }

    private static int? FirstOptionIndex(AgentSnapshot snap)
    {
        if (snap.Json["options"] is not JsonArray options)
            return null;

        foreach (var node in options)
        {
            if (node is JsonObject option && option["index"] is JsonValue indexValue
                && indexValue.TryGetValue<int>(out var index))
                return index;
        }

        return null;
    }

    private static string Truncate(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
            return text ?? "";
        return text[..max] + "…";
    }
}
