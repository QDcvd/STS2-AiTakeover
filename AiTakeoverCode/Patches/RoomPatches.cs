using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using AiTakeover.AiTakeoverCode.Decision;
using AiTakeover.AiTakeoverCode.Compat;
using AiTakeover.AiTakeoverCode.Solo;
using AiTakeover.AiTakeoverCode.Agent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiTakeover.AiTakeoverCode.Patches;

// ---- Rewards: OfferForRoomEnd is only called for the local player ---
// Piggyback on the human's call to also trigger AI reward processing.
// ---- Helper: run a Task for AI without logging NRE as ERROR ----
// The AI player's game state (PlayerOdds, UnlockState, etc.) isn't fully
// initialized for server-side reward/rest operations.  NREs thrown inside
// these game methods are expected and harmless — the actual AI reward
// processing is handled by RewardsSetOfferPatch which intercepts Offer().
internal static class AiTaskRunner
{
    public static async void RunAiTaskSafely(Task task, string context)
    {
        try { await task; }
        catch (NullReferenceException)
        {
            // Expected: AI state not fully initialized for this game path
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[AI] {context} error: {ex.Message}");
        }
    }
}

[HarmonyPatch(typeof(RewardsSet), nameof(RewardsSet.Offer))]
public static class RewardsSetOfferPatch
{
    [HarmonyPrefix]
    public static bool Prefix(RewardsSet __instance, ref Task __result)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return true;
        if (__instance.Player.NetId != manager.ControlledPlayer.NetId) return true;

        manager.AiLog.Log("REWARD", "拦截Offer()，跳过原始方法");
        __result = AutoClaimAiRewardsAsync(__instance, manager);
        return false;
    }

    private static async Task AutoClaimAiRewardsAsync(RewardsSet rewardsSet, AiTakeoverManager manager)
    {
        var log = manager.AiLog;
        var aiPlayer = rewardsSet.Player;
        log.Log("REWARD", $"AI rewards Offer() intercepted for {aiPlayer.Character?.Id.Entry}");

        try
        {
            // Solo climb: if the human interrupted the AI, hold the reward flow too.
            if (SoloRunController.IsActive)
                await AiFlowControl.WaitWhilePausedAsync();

            // Step 1: Generate the rewards (cards, gold amounts, etc.)
            await rewardsSet.GenerateWithoutOffering();
            var rewards = rewardsSet.Rewards.ToList();
            log.Log("REWARD", $"Generated {rewards.Count} rewards");

            // Step 2: Auto-claim non-card rewards (gold, relic, potion)
            foreach (var reward in rewards.ToList())
            {
                if (reward is not CardReward)
                {
                    if (SoloRunController.IsActive)
                        await AiFlowControl.WaitWhilePausedAsync();

                    var rewardName = reward.GetType().Name;
                    log.Log("REWARD", $"Auto-claim {rewardName}");
                    log.Log("AI_ACTION", $"领取奖励: {rewardName}");
                    try
                    {
                        await reward.SelectUnsynchronized();
                        log.Log("REWARD", $"Claimed {rewardName}");
                    }
                    catch (Exception ex)
                    {
                        log.LogError("REWARD", $"Failed to claim {rewardName}: {ex.Message}");
                    }
                }
            }

            // Step 3: Handle card rewards with AI decision
            var cardRewards = rewards.OfType<CardReward>().ToList();
            log.Log("REWARD", $"Card rewards: {cardRewards.Count}");

            foreach (var cardReward in cardRewards)
            {
                var cards = cardReward.Cards.ToList();
                if (cards.Count == 0)
                {
                    // Don't call SelectUnsynchronized on an empty CardReward: OnSelect opens the
                    // native card-selection screen, which has nothing to show for the AI.
                    log.Log("REWARD", "Card reward has no cards, skipping");
                    cardReward.MarkContentAsSeen();
                    continue;
                }

                log.Log("REWARD", $"Card reward: {cards.Count} choices");

                if (SoloRunController.IsActive)
                    await AiFlowControl.WaitWhilePausedAsync();

                // Ask AI backend to choose
                int pick;
                string reason;
                try
                {
                    var cardModels = cards.Cast<CardModel>().ToList();
                    var (p, r) = await manager.DecisionService.DecideCardRewardAsync(aiPlayer, cardModels, CancellationToken.None);
                    pick = p;
                    reason = r;
                    if (!string.IsNullOrWhiteSpace(reason))
                        log.Log("AI_THINK", $"[选牌] {reason}");
                    log.Log("REWARD", $"AI picked index={pick}");
                }
                catch (Exception ex)
                {
                    log.LogError("REWARD", $"AI card decision failed: {ex.Message}, defaulting to 0");
                    pick = 0;
                    reason = "决策失败，默认选第一张";
                }

                if (pick >= 0 && pick < cards.Count)
                {
                    var chosenCard = cards[pick];
                    log.Log("AI_ACTION", $"选牌: {chosenCard.Id} | {reason}");
                    log.Log("REWARD", $"AI chose card: {chosenCard.Id}");

                    try
                    {
                        // Add card to deck
                        var result = await CardPileCmd.Add(chosenCard, PileType.Deck);
                        if (result.success)
                        {
                            log.Log("REWARD", $"Card {result.cardAdded.Id} added to deck");

                            // CardPileCmd.Add only raises CardAddFinished when the card has an on-table
                            // node/tween. The vanilla reward screen provides one; our suppressed flow does
                            // not, so the top-bar deck counter (_countLabel) would keep the old number
                            // forever while the deck view (ContentsChanged) already shows the new card.
                            try
                            {
                                PileType.Deck.GetPile(result.cardAdded.Owner).InvokeCardAddFinished();
                            }
                            catch (Exception refreshEx)
                            {
                                log.Log("REWARD", $"Deck counter refresh failed: {refreshEx.Message}");
                            }

                            // Local-only: RewardSynchronizer stamps the sender's own NetId, so
                            // broadcasting the AI's card would add it to the *host human's* deck on
                            // the other peers. The AI state snapshot is the correct carrier.
                        }
                        else
                        {
                            log.Log("REWARD", "Card add failed, skipping card reward");
                        }
                    }
                    catch (Exception ex)
                    {
                        log.LogError("REWARD", $"Card add error: {ex.Message}");
                    }
                }
                else
                {
                    // Skip all cards
                    log.Log("AI_ACTION", $"跳过选牌 | {reason}");
                    log.Log("REWARD", "AI chose to skip card reward");
                }

                // Fire after-reward hook
                try { await Hook.AfterRewardTaken(aiPlayer.RunState, aiPlayer, cardReward); }
                catch (Exception ex) { log.Log("REWARD", $"AfterRewardTaken hook error: {ex.Message}"); }

                cardReward.MarkContentAsSeen();
            }

            log.Log("REWARD", "AI reward processing complete");
            log.Log("AI_ACTION", "战斗奖励处理完成");

            // Room-end rewards normally end with the rewards screen's proceed button.
            // Our interception suppresses that screen, so perform the step ourselves.
            if (rewardsSet.Room != null)
            {
                await AiFlowControl.WaitWhilePausedAsync();
                await SoloRoomAutomation.ProceedAfterRoomRewardsAsync(manager);
            }
        }
        catch (Exception ex)
        {
            log.LogError("REWARD", $"Fatal error: {ex.Message}\n{ex.StackTrace}");
        }
    }
}

// ---- Shop ----
[HarmonyPatch(typeof(NMapScreen), nameof(NMapScreen.Open))]
public static class MapScreenOpenPatch
{
    [HarmonyPostfix]
    public static void AfterOpen(NMapScreen __instance)
    {
        if (!__instance.IsOpen || !__instance.IsTravelEnabled) return;
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized) return;

        SoloRunController.TryBind(manager);
        if (SoloRunController.IsActive)
        {
            SoloMapNavigator.OnMapOpened();
            return;
        }

    }
}

// Solo climb: re-bind the AI as soon as a run scene exists. Both new runs and loaded saves create
// NRun after RunManager.Launch() set the local net id, so this is the most reliable place to
// restore control after "Continue" — a single bind attempt during loading can fire too early.
[HarmonyPatch(typeof(NRun), nameof(NRun._Ready))]
public static class RunReadySoloBindPatch
{
    [HarmonyPostfix]
    public static void AfterReady()
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.TryInitialize()) return;

        if (!SoloRunController.TryBind(manager))
            SoloRunController.RequestBindRetry("NRun._Ready");
    }
}

// ---- Rest Site: BeginRestSite creates options for all players ----
[HarmonyPatch(typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.BeginRestSite))]
public static class RestSiteBeginPatch
{
    [HarmonyPostfix]
    public static void AfterBeginRestSite()
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return;

        var aiPlayer = manager.ControlledPlayer!;
        var sync = RunManager.Instance?.RestSiteSynchronizer;
        if (sync == null) return;

        // 只有单人托管（SoloRunController）走这里；多人托管由 Agent 动作层按快照选择。
        if (!SoloRunController.IsActive)
            return;

        SoloRoomAutomation.HandleRestSite(sync, aiPlayer, manager);
    }
}

internal static class ControlledPlayerChoiceContextHelper
{
    public static async Task EndChoiceAsync(PlayerChoiceContext context, Player player)
    {
        var manager = AiTakeoverManager.Instance;
        if (manager.IsInitialized
            && manager.ControlledPlayer != null
            && player.NetId == manager.ControlledPlayer.NetId
            && context is GameActionPlayerChoiceContext gameActionContext
            && gameActionContext.Action.OwnerId == player.NetId)
        {
            RunManager.Instance.ActionQueueSynchronizer.RequestResumeActionAfterPlayerChoice(gameActionContext.Action);
            await gameActionContext.Action.WaitForActionToResumeExecutingAfterPlayerChoice();
            return;
        }

        await context.SignalPlayerChoiceEnded();
    }
}

/// <summary>
/// Whether beginning a player choice on <paramref name="context"/> can actually complete for the AI.
/// The game builds hook contexts with <c>LocalContext.NetId</c> as their local id, and
/// <c>HookPlayerChoiceContext.SignalPlayerChoiceBegun</c> only enqueues the hook action when the
/// action owner *is* that local id. For an AI-owned hook action it never enqueues and then waits on
/// <c>ExecutionStartedTask</c> forever — so an AI choice must not pause such a context at all. When it
/// doesn't pause, there is nothing to resume either, and the selection resolves inline (all peers run
/// the same deterministic heuristic, so the ordering stays identical).
/// 0.111's <c>BranchingPlayerChoiceContext</c> has the same trap in a different shape: it hands a
/// non-owning chooser a brand-new hook context whose local id is still the *local human's*, so
/// "the human used a potion on the AI" cannot resume either. See the default arm below.
/// </summary>
internal static class AiChoiceContext
{
    public static bool CanSignalForAi(PlayerChoiceContext? context, ulong chooserNetId)
    {
        for (var depth = 0; context != null && depth < 4; depth++)
        {
            switch (context)
            {
                case GameActionPlayerChoiceContext:
                case BlockingPlayerChoiceContext:
                    return true;

                case HookPlayerChoiceContext hook:
                    return LocalIdOf(hook) is ulong localId && localId == chooserNetId;

                default:
                    // 0.111 wraps a potion's / card effect's OnUse in a BranchingPlayerChoiceContext. It
                    // forwards to the wrapped context only while the chooser owns it; otherwise it
                    // *creates* a HookPlayerChoiceContext(chooser, _localPlayerId), and that hook action
                    // is only enqueued when chooser == _localPlayerId (PotionModel.OnUseWrapper passes
                    // LocalContext.NetId). For "the human used a potion on the AI" that is the human, so
                    // the created hook waits on ExecutionStartedTask forever as well — judge what
                    // Branching would actually do, not just what it wraps. Compiled by name because the
                    // type does not exist in the 0.107 variant.
                    if (context.GetType().Name != "BranchingPlayerChoiceContext")
                        return false;

                    var originalOwner = AccessTools.Property(context.GetType(), "OwnerId")?.GetValue(context) as ulong?;
                    if (!originalOwner.HasValue || originalOwner.Value == chooserNetId)
                    {
                        context = AccessTools.Field(context.GetType(), "_originalContext")?.GetValue(context)
                            as PlayerChoiceContext;
                        continue;
                    }

                    var branchLocalId = AccessTools.Field(context.GetType(), "_localPlayerId")?.GetValue(context) as ulong?;
                    return branchLocalId.HasValue && branchLocalId.Value == chooserNetId;
            }
        }

        return false;
    }

    private static ulong? LocalIdOf(HookPlayerChoiceContext hook)
    {
        var value = AccessTools.Field(typeof(HookPlayerChoiceContext), "_localPlayerId")?.GetValue(hook);
        return value is ulong id ? id : null;
    }
}

// ---- Fix (0.111): resume the queue for an AI-owned choice ----
// 0.111 wraps a potion's OnUse in a BranchingPlayerChoiceContext (PotionModel.OnUseWrapper), so the
// context that reaches CardSelectCmd.FromChooseACardScreen / FromHand is no longer the
// GameActionPlayerChoiceContext that ControlledPlayerChoiceContextHelper matches on. Ending the choice then
// falls through to the vanilla SignalPlayerChoiceEnded, which only asks the queue to resume when the
// action owner is the LOCAL player (Action.OwnerId == LocalContext.NetId). An AI-owned action waits on
// WaitForActionToResumeExecutingAfterPlayerChoice forever instead: the potion is already consumed
// (RemoveBeforeUse), the action stays in GatheringPlayerChoice, and its queue never runs again —
// Attack/Skill/Power/Colorless Potion, Ashwater, Gambler's Brew, Touch of Insanity, ... all soft-lock.
// Ask for the resume ourselves whenever the paused action belongs to the AI player; human-owned actions
// keep the vanilla behaviour untouched.
[HarmonyPatch(typeof(GameActionPlayerChoiceContext), nameof(GameActionPlayerChoiceContext.SignalPlayerChoiceEnded))]
public static class AiOwnedActionChoiceEndResumePatch
{
    [HarmonyPrefix]
    public static void Prefix(GameActionPlayerChoiceContext __instance)
    {
        var manager = AiTakeoverManager.Instance;
        if (manager == null || !manager.IsInitialized || manager.ControlledPlayer == null) return;

        var action = __instance.Action;
        if (action == null || action.OwnerId != manager.ControlledPlayer.NetId) return;

        // Vanilla already resumes when the paused action belongs to the local player (solo climb binds
        // the local player as the AI), and asking twice would repeat the resume request.
        if (LocalContext.NetId == action.OwnerId) return;

        MainFile.Logger.Info($"[AI] 选牌结束，为 AI 自己的动作请求恢复: action#{action.Id?.ToString() ?? "?"}");
        RunManager.Instance.ActionQueueSynchronizer.RequestResumeActionAfterPlayerChoice(action);
    }
}

// ---- Intercept FromChooseACardScreen for AI (selection potions, Discovery, Quasar, ...) ----
// Instead of letting the game create a card selection screen and then trying
// to auto-pick it, intercept the call before the screen is ever created.
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromChooseACardScreen")]
public static class FromChooseACardScreenAiPatch
{
    [HarmonyPrefix]
    public static bool Prefix(
        PlayerChoiceContext context,
        IReadOnlyList<CardModel> cards,
        Player player,
        bool canSkip,
        ref Task<CardModel?> __result)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return true;
        if (player.NetId != manager.ControlledPlayer.NetId) return true;

        __result = SelectChooseACardForAiAsync(context, cards, player, canSkip, manager);
        return false;
    }

    private static async Task<CardModel?> SelectChooseACardForAiAsync(
        PlayerChoiceContext context,
        IReadOnlyList<CardModel> cards,
        Player player,
        bool canSkip,
        AiTakeoverManager manager)
    {
        if (cards.Count == 0)
            return null;

        var cardList = cards.ToList();
        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        // Mirror vanilla's begin/end pair only when the context can actually resume for the AI: a paused
        // choice that nobody resumes hangs the action queue (see AiChoiceContext).
        var canPause = AiChoiceContext.CanSignalForAi(context, player.NetId);
        if (canPause)
            await Compat.GameCompat.SignalPlayerChoiceBegun(context, player, PlayerChoiceOptions.None);
        try
        {
            CardModel? selected;
            if (cardList.Count == 1 && !canSkip)
            {
                selected = cardList[0];
            }
            else
            {
                // Selection potions (Attack/Skill/Power/Colorless Potion) and card generators
                // (Discovery, Quasar, Splash, ...) hand the AI a card it keeps or plays. In a solo run
                // dsh is the AI's brain, so it picks; multiplayer and unattached runs keep the
                // deterministic best-card heuristic (every peer must pick the same card, so a
                // per-machine flag may never decide it). 选牌药水/生成牌：单人局交给 dsh。
                var picked = await DshHandSelect.AskAsync(
                    player, cardList, canSkip ? 0 : 1, 1,
                    "选牌药水/效果", CancellationToken.None,
                    header: "这是一次「挑一张牌」的效果（选牌药水或卡牌生成），选中的牌会加入手牌或立刻打出。",
                    parkForDsh: false, candidateNoun: "候选牌", pile: PileType.Hand, kind: "card_selection",
                    heuristic: CardGridSelectionPatch.PickBestForGain);
                selected = picked.FirstOrDefault();
            }

            var selectedName = selected?.Title ?? selected?.Id.Entry ?? "(跳过)";
            MainFile.Logger.Info($"[AI] FromChooseACardScreen pick: [{selectedName}] canSkip={canSkip}");
            manager.AiLog.Log("AI_ACTION", $"选牌: {selectedName} | {(cardList.Count == 1 && !canSkip ? "唯一候选" : "dsh/启发式")}");

            var index = selected == null ? -1 : cardList.IndexOf(selected);
            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(
                player,
                choiceId,
                PlayerChoiceResult.FromIndex(index));

            return selected;
        }
        finally
        {
            if (canPause)
                await ControlledPlayerChoiceContextHelper.EndChoiceAsync(context, player);
        }
    }
}

[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromSimpleGrid")]
public static class FromSimpleGridAiPatch
{
    [HarmonyPrefix]
    public static bool Prefix(PlayerChoiceContext context, IReadOnlyList<CardModel> cardsIn,
        Player player, CardSelectorPrefs prefs, ref Task<IEnumerable<CardModel>> __result)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return true;
        if (player.NetId != manager.ControlledPlayer.NetId) return true;

        __result = SelectSimpleGridForAiAsync(context, cardsIn, player, prefs, manager);
        return false; // skip original
    }

    private static async Task<IEnumerable<CardModel>> SelectSimpleGridForAiAsync(
        PlayerChoiceContext context,
        IReadOnlyList<CardModel> cardsIn,
        Player player,
        CardSelectorPrefs prefs,
        AiTakeoverManager manager)
    {
        if (CombatManager.Instance.IsEnding)
            return Array.Empty<CardModel>();

        var cards = cardsIn.ToList();
        if (cards.Count == 0)
            return cards;
        // Same shortcut the vanilla command takes (no decision needed, no screen).
        if (!prefs.RequireManualConfirmation && cards.Count <= prefs.MinSelect)
            return cards;

        MainFile.Logger.Info(
            $"[AI] Intercepting FromSimpleGrid for AI: {cards.Count} cards, min={prefs.MinSelect} max={prefs.MaxSelect}");

        // Vanilla signals the choice before showing the screen (PlayerChoiceOptions.None). Mirror the
        // begin/end pair only when the context can actually resume for the AI — game-built hook
        // contexts carry the local human's id and would wait forever for a hook action nobody enqueues.
        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        var canPause = AiChoiceContext.CanSignalForAi(context, player.NetId);
        if (canPause)
            await Compat.GameCompat.SignalPlayerChoiceBegun(context, player, PlayerChoiceOptions.None);
        try
        {
            var picked = CardGridSelectionPatch.PickCardsByHeuristic(
                cards, prefs.MinSelect, prefs.MaxSelect, "FromSimpleGrid");
            var names = string.Join(", ", picked.Select(c => c.Title ?? c.Id.Entry));
            MainFile.Logger.Info($"[AI] FromSimpleGrid pick: [{names}]");
            manager.AiLog.Log("AI_ACTION", $"选牌: {names} | 启发式");

            var indexes = picked.Select(c => cards.IndexOf(c)).ToList();
            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(
                player, choiceId, PlayerChoiceResult.FromIndexes(indexes));

            return picked;
        }
        finally
        {
            if (canPause)
                await ControlledPlayerChoiceContextHelper.EndChoiceAsync(context, player);
        }
    }
}

// ---- Intercept FromDeckGeneric for AI (e.g. card removal from deck) ----
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromDeckGeneric")]
public static class FromDeckGenericAiPatch
{
    [HarmonyPrefix]
    public static bool Prefix(Player player, CardSelectorPrefs prefs,
        Func<CardModel, bool>? filter, Func<CardModel, int>? sortingOrder,
        ref Task<IEnumerable<CardModel>> __result)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return true;
        if (player.NetId != manager.ControlledPlayer.NetId) return true;

        // Build the card list the same way as the original method
        var source = PileType.Deck.GetPile(player).Cards.ToList();
        var list = (filter == null) ? source.ToList() : source.Where(filter).ToList();
        if (sortingOrder != null) list = list.OrderBy(sortingOrder).ToList();
        if (list.Count == 0)
        {
            __result = Task.FromResult(Enumerable.Empty<CardModel>());
            return false;
        }

        MainFile.Logger.Info($"[AI] Intercepting FromDeckGeneric for AI: {list.Count} cards, min={prefs.MinSelect} max={prefs.MaxSelect}");
        var picked = CardGridSelectionPatch.PickCardsByHeuristic(list, prefs.MinSelect, prefs.MaxSelect, "FromDeckGeneric");
        var names = string.Join(", ", picked.Select(c => c.Title ?? c.Id.Entry));
        MainFile.Logger.Info($"[AI] FromDeckGeneric pick: [{names}]");
        manager.AiLog.Log("AI_ACTION", $"选牌: {names} | 启发式");

        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(player, choiceId,
            PlayerChoiceResult.FromMutableDeckCards(picked));

        __result = Task.FromResult((IEnumerable<CardModel>)picked);
        return false; // skip original
    }
}

// ---- Intercept FromDeckForUpgrade for AI (rest site SMITH, upgrade events/relics) ----
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromDeckForUpgrade")]
public static class FromDeckForUpgradeAiPatch
{
    [HarmonyPrefix]
    public static bool Prefix(Player player, CardSelectorPrefs prefs, ref Task<IEnumerable<CardModel>> __result)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return true;
        if (player.NetId != manager.ControlledPlayer.NetId) return true;

        var cards = PileType.Deck.GetPile(player).Cards
            .Where(c => c.IsUpgradable)
            .ToList();

        if (cards.Count == 0)
        {
            __result = Task.FromResult(Enumerable.Empty<CardModel>());
            return false;
        }

        var pendingIndices = manager.ConsumePendingRestSiteUpgradeIndices();
        List<CardModel> picked;
        string reason;

        if (pendingIndices is { Count: > 0 })
        {
            picked = pendingIndices
                .Where(i => i >= 0 && i < cards.Count)
                .Distinct()
                .Take(Math.Max(1, prefs.MaxSelect))
                .Select(i => cards[i])
                .ToList();
            reason = "休息站 LLM 选牌";
        }
        else
        {
            picked = CardGridSelectionPatch.PickCardsByHeuristic(cards, prefs.MinSelect, prefs.MaxSelect, "FromDeckForUpgrade");
            reason = "启发式";
        }

        if (picked.Count < prefs.MinSelect)
        {
            var fallback = CardGridSelectionPatch.PickCardsByHeuristic(cards, prefs.MinSelect, prefs.MaxSelect, "FromDeckForUpgradeFallback");
            foreach (var card in fallback)
            {
                if (picked.Contains(card)) continue;
                picked.Add(card);
                if (picked.Count >= prefs.MinSelect) break;
            }
        }

        if (picked.Count > prefs.MaxSelect)
            picked = picked.Take(prefs.MaxSelect).ToList();

        var names = string.Join(", ", picked.Select(c => c.Title ?? c.Id.Entry));
        MainFile.Logger.Info($"[AI] FromDeckForUpgrade pick: [{names}] | {reason}");
        manager.AiLog.Log("AI_ACTION", $"升级选牌: {names} | {reason}");

        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(player, choiceId,
            PlayerChoiceResult.FromMutableDeckCards(picked));

        __result = Task.FromResult((IEnumerable<CardModel>)picked);
        return false;
    }
}

// ---- Intercept FromDeckForEnchantment for AI (events/relics/custom mod enchant flows) ----
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), nameof(MegaCrit.Sts2.Core.Commands.CardSelectCmd.FromDeckForEnchantment),
    new[] { typeof(Player), typeof(EnchantmentModel), typeof(int), typeof(Func<CardModel, bool>), typeof(CardSelectorPrefs) })]
public static class FromDeckForEnchantmentAiPatch
{
    [HarmonyPrefix]
    public static bool Prefix(
        Player player,
        EnchantmentModel enchantment,
        int amount,
        Func<CardModel, bool>? additionalFilter,
        CardSelectorPrefs prefs,
        ref Task<IEnumerable<CardModel>> __result)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return true;
        if (player.NetId != manager.ControlledPlayer.NetId) return true;

        __result = SelectDeckEnchantForAiAsync(player, enchantment, amount, additionalFilter, prefs, manager);
        return false;
    }

    private static async Task<IEnumerable<CardModel>> SelectDeckEnchantForAiAsync(
        Player player,
        EnchantmentModel enchantment,
        int amount,
        Func<CardModel, bool>? additionalFilter,
        CardSelectorPrefs prefs,
        AiTakeoverManager manager)
    {
        var deck = PileType.Deck.GetPile(player).Cards.ToList();
        var candidates = deck
            .Where(card => enchantment.CanEnchant(card) && (additionalFilter?.Invoke(card) ?? true))
            .ToList();

        if (candidates.Count == 0)
        {
            MainFile.Logger.Info($"[AI] FromDeckForEnchantment found no valid candidates for {enchantment.Id.Entry}");
            manager.AiLog.Log("AI_ACTION", $"附魔选牌: 无可选目标 | {enchantment.Id.Entry}");
            return Array.Empty<CardModel>();
        }

        if (candidates.Count <= prefs.MinSelect)
        {
            var forcedNames = string.Join(", ", candidates.Select(c => c.Title ?? c.Id.Entry));
            MainFile.Logger.Info($"[AI] FromDeckForEnchantment forced pick: [{forcedNames}]");
            manager.AiLog.Log("AI_ACTION", $"附魔选牌: {forcedNames} | 强制唯一候选");
            return candidates;
        }

        List<CardModel> picked;
        string reason;
        try
        {
            var (indices, llmReason) = await manager.DecisionService.DecideCardSelectionAsync(
                player,
                candidates,
                prefs.MinSelect,
                prefs.MaxSelect,
                "FromDeckForEnchantment",
                CancellationToken.None);

            picked = indices
                .Where(i => i >= 0 && i < candidates.Count)
                .Distinct()
                .Take(Math.Max(1, prefs.MaxSelect))
                .Select(i => candidates[i])
                .ToList();
            reason = llmReason;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"AI enchant selection failed: {ex.Message}, falling back to heuristic");
            picked = new List<CardModel>();
            reason = "AI调用失败，启发式选择";
        }

        if (picked.Count < prefs.MinSelect)
        {
            var fallback = CardGridSelectionPatch.PickCardsByHeuristic(
                candidates,
                prefs.MinSelect,
                prefs.MaxSelect,
                "FromDeckForEnchantmentFallback");
            foreach (var card in fallback)
            {
                if (picked.Contains(card)) continue;
                picked.Add(card);
                if (picked.Count >= prefs.MinSelect) break;
            }
        }

        if (picked.Count > prefs.MaxSelect)
            picked = picked.Take(prefs.MaxSelect).ToList();

        var names = string.Join(", ", picked.Select(c => c.Title ?? c.Id.Entry));
        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(
            player,
            choiceId,
            PlayerChoiceResult.FromMutableDeckCards(picked));

        MainFile.Logger.Info($"[AI] FromDeckForEnchantment pick: [{names}] | enchant={enchantment.Id.Entry} amount={amount} reason={reason}");
        manager.AiLog.Log("AI_ACTION", $"附魔选牌: {names} | {reason}");
        return picked;
    }
}

// ---- Intercept FromHand for AI (e.g. BurningPact, Survivor, TrueGrit) ----
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromHand")]
public static class FromHandAiPatch
{
    [HarmonyPrefix]
    public static bool Prefix(
        PlayerChoiceContext context,
        Player player,
        CardSelectorPrefs prefs,
        Func<CardModel, bool>? filter,
        AbstractModel source,
        ref Task<IEnumerable<CardModel>> __result)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized) return true;

        // dsh owns the local player: never open the vanilla hand-selection UI (it soft-locks),
        // park a hand_select decision for the external agent instead.
        if (DshHandSelect.AppliesTo(player))
        {
            __result = SelectFromHandForDshAsync(context, player, prefs, filter, source, manager);
            return false;
        }

        if (manager.ControlledPlayer == null) return true;
        if (player.NetId != manager.ControlledPlayer.NetId) return true;

        __result = SelectFromHandForAiAsync(context, player, prefs, filter, source, manager);
        return false;
    }

    private static async Task<IEnumerable<CardModel>> SelectFromHandForDshAsync(
        PlayerChoiceContext context,
        Player player,
        CardSelectorPrefs prefs,
        Func<CardModel, bool>? filter,
        AbstractModel source,
        AiTakeoverManager manager)
    {
        if (CombatManager.Instance.IsOverOrEnding)
            return Array.Empty<CardModel>();

        NPlayerHand.Instance?.CancelAllCardPlay();

        var cards = PileType.Hand.GetPile(player).Cards
            .Where(filter ?? (_ => true))
            .ToList();

        if (cards.Count == 0)
            return cards;

        if (!prefs.RequireManualConfirmation && cards.Count <= prefs.MinSelect)
            return cards;

        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        // A paused choice that nobody can resume hangs the action queue; only mirror
        // vanilla's begin/end pair when this context can resume for the chooser.
        var canPause = AiChoiceContext.CanSignalForAi(context, player.NetId);
        if (canPause)
            await Compat.GameCompat.SignalPlayerChoiceBegun(context, player, PlayerChoiceOptions.CancelPlayCardActions);
        try
        {
            var selectionTag = CardGridSelectionPatch.DescribeHandSelectionSource(source, prefs, "FromHand");
            var picked = await DshHandSelect.AskAsync(
                player, cards, prefs.MinSelect, prefs.MaxSelect, selectionTag,
                CancellationToken.None, parkForDsh: true);

            var names = picked.Count > 0
                ? string.Join(", ", picked.Select(c => c.Title ?? c.Id.Entry))
                : "(空)";

            MainFile.Logger.Info(
                $"[Agent] FromHand hand_select: [{names}] for {selectionTag} (min={prefs.MinSelect} max={prefs.MaxSelect})");
            manager.AiLog.Log("AI_ACTION", $"手牌选牌(dsh): {names} | {selectionTag}");

            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(
                player,
                choiceId,
                PlayerChoiceResult.FromMutableCombatCards(picked));

            return picked;
        }
        finally
        {
            if (canPause)
                await ControlledPlayerChoiceContextHelper.EndChoiceAsync(context, player);
        }
    }

    private static async Task<IEnumerable<CardModel>> SelectFromHandForAiAsync(
        PlayerChoiceContext context,
        Player player,
        CardSelectorPrefs prefs,
        Func<CardModel, bool>? filter,
        AbstractModel source,
        AiTakeoverManager manager)
    {
        if (CombatManager.Instance.IsOverOrEnding)
            return Array.Empty<CardModel>();

        NPlayerHand.Instance?.CancelAllCardPlay();

        var cards = PileType.Hand.GetPile(player).Cards
            .Where(filter ?? (_ => true))
            .ToList();

        if (cards.Count == 0)
            return cards;

        if (!prefs.RequireManualConfirmation && cards.Count <= prefs.MinSelect)
            return cards;

        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        // A paused choice that nobody can resume hangs the action queue; only mirror
        // vanilla's begin/end pair when this context can resume for the chooser.
        var canPause = AiChoiceContext.CanSignalForAi(context, player.NetId);
        if (canPause)
            await Compat.GameCompat.SignalPlayerChoiceBegun(context, player, PlayerChoiceOptions.CancelPlayCardActions);
        try
        {
            var selectionTag = CardGridSelectionPatch.DescribeHandSelectionSource(source, prefs, "FromHand");
            // dsh is the AI's brain in a singleplayer solo climb: let it answer the AI's own hand
            // selections instead of silently resolving them with the heuristic. Multiplayer runs keep
            // the deterministic heuristic on every peer (see DshHandSelect.AskAsync).
            // 单人爬塔时 AI 自己的选牌也交给 dsh；多人局仍走启发式以保证各端一致。
            var picked = await DshHandSelect.AskAsync(
                player, cards, prefs.MinSelect, prefs.MaxSelect, selectionTag,
                CancellationToken.None, parkForDsh: false);

            var names = picked.Count > 0
                ? string.Join(", ", picked.Select(c => c.Title ?? c.Id.Entry))
                : "(空)";

            MainFile.Logger.Info($"[AI] FromHand pick: [{names}] for {selectionTag} (min={prefs.MinSelect} max={prefs.MaxSelect})");
            manager.AiLog.Log("AI_ACTION", $"手牌选牌: {names} | 启发式");

            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(
                player,
                choiceId,
                PlayerChoiceResult.FromMutableCombatCards(picked));

            return picked;
        }
        finally
        {
            if (canPause)
                await ControlledPlayerChoiceContextHelper.EndChoiceAsync(context, player);
        }
    }
}

// ---- Intercept FromCombatPile for AI (draw/discard pile picks) ----
// Droplet of Precognition and Liquid Memories pick a card out of a combat pile. 0.111 opens
// NCombatPileCardSelectScreen for that, a screen the mod does not auto-pick, so an AI-owned potion
// left the pick for the human on *every* peer (and paused solo AI as an "unhandled screen"). Resolve
// it locally with the same one-card heuristic used for hand picks, before any screen exists.
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), nameof(MegaCrit.Sts2.Core.Commands.CardSelectCmd.FromCombatPile),
    new[] { typeof(PlayerChoiceContext), typeof(CardPile), typeof(Player), typeof(CardSelectorPrefs), typeof(Func<CardModel, bool>) })]
public static class FromCombatPileAiPatch
{
    [HarmonyPrefix]
    public static bool Prefix(
        PlayerChoiceContext context,
        CardPile pile,
        Player player,
        CardSelectorPrefs prefs,
        Func<CardModel, bool>? filter,
        ref Task<IEnumerable<CardModel>> __result)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return true;
        if (player.NetId != manager.ControlledPlayer.NetId) return true;

        __result = SelectFromCombatPileForAiAsync(context, pile, player, prefs, filter, manager);
        return false;
    }

    private static async Task<IEnumerable<CardModel>> SelectFromCombatPileForAiAsync(
        PlayerChoiceContext context,
        CardPile pile,
        Player player,
        CardSelectorPrefs prefs,
        Func<CardModel, bool>? filter,
        AiTakeoverManager manager)
    {
        if (CombatManager.Instance.IsOverOrEnding)
            return Array.Empty<CardModel>();

        var cards = pile.Cards.Where(filter ?? (_ => true)).ToList();
        if (cards.Count == 0)
            return cards;

        // Same shortcut the vanilla command takes: nothing to decide.
        if (!prefs.RequireManualConfirmation && cards.Count <= prefs.MinSelect)
            return cards;

        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        // Only pause when the context can resume for the AI (see AiChoiceContext): a paused choice
        // that nobody resumes is worse than an inline resolution.
        var canPause = AiChoiceContext.CanSignalForAi(context, player.NetId);
        if (canPause)
            await Compat.GameCompat.SignalPlayerChoiceBegun(context, player, PlayerChoiceOptions.None);
        try
        {
            var pileLabel = pile.Type switch
            {
                PileType.Draw => "抽牌堆的牌",
                PileType.Discard => "弃牌堆的牌",
                _ => "牌堆里的牌",
            };
            var promptText = "";
            try { promptText = prefs.Prompt.GetFormattedText(); } catch { /* prompt text is optional */ }
            var header = string.IsNullOrWhiteSpace(promptText)
                ? $"从{pileLabel}里挑牌（选中的牌会按效果加入手牌 / 被消耗 / 被变化）。"
                : $"{promptText}（从{pileLabel}里挑牌，选中的牌会按效果加入手牌 / 被消耗 / 被变化）";

            // These effects hand the AI a card it keeps/plays, so pick the *best* one — the generic
            // grid heuristic ranks removal candidates (worst card first) and must not be used here.
            // In a solo run dsh is the AI's brain, so it picks; multiplayer and unattached runs keep
            // the deterministic best-card heuristic. 牌堆选牌：单人局交给 dsh。
            var picked = await DshHandSelect.AskAsync(
                player, cards, prefs.MinSelect, prefs.MaxSelect,
                $"{pile.Type} 牌堆选牌", CancellationToken.None,
                header: header, parkForDsh: false, candidateNoun: pileLabel, pile: pile.Type,
                kind: "card_selection", heuristic: CardGridSelectionPatch.PickBestForGain);

            var names = picked.Count > 0
                ? string.Join(", ", picked.Select(c => c.Title ?? c.Id.Entry))
                : "(空)";
            MainFile.Logger.Info($"[AI] FromCombatPile pick: [{names}] | {pile.Type} min={prefs.MinSelect} max={prefs.MaxSelect}");
            manager.AiLog.Log("AI_ACTION", $"牌堆选牌: {names} | dsh/启发式");

            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(
                player,
                choiceId,
                PlayerChoiceResult.FromMutableCombatCards(picked));

            return picked;
        }
        finally
        {
            if (canPause)
                await ControlledPlayerChoiceContextHelper.EndChoiceAsync(context, player);
        }
    }
}

// ---- Intercept FromHandForUpgrade for AI (e.g. Armaments) ----
[HarmonyPatch(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromHandForUpgrade")]
public static class FromHandForUpgradeAiPatch
{
    [HarmonyPrefix]
    public static bool Prefix(
        PlayerChoiceContext context,
        Player player,
        AbstractModel source,
        ref Task<CardModel?> __result)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized) return true;

        // dsh owns the local player: park a hand_select decision instead of opening the vanilla
        // UpgradeSelect UI, which dsh has no way to complete. 升级选牌改由 dsh 决策。
        if (DshHandSelect.AppliesTo(player))
        {
            __result = SelectUpgradeFromHandForDshAsync(context, player, source, manager);
            return false;
        }

        if (manager.ControlledPlayer == null) return true;
        if (player.NetId != manager.ControlledPlayer.NetId) return true;

        __result = SelectUpgradeFromHandForAiAsync(context, player, source, manager);
        return false;
    }

    private static async Task<CardModel?> SelectUpgradeFromHandForDshAsync(
        PlayerChoiceContext context,
        Player player,
        AbstractModel source,
        AiTakeoverManager manager)
    {
        if (CombatManager.Instance.IsOverOrEnding)
            return null;

        NPlayerHand.Instance?.CancelAllCardPlay();

        var cards = PileType.Hand.GetPile(player).Cards
            .Where(c => c.IsUpgradable)
            .ToList();

        if (cards.Count <= 1)
            return cards.FirstOrDefault();

        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        // A paused choice that nobody can resume hangs the action queue; only mirror
        // vanilla's begin/end pair when this context can resume for the chooser.
        var canPause = AiChoiceContext.CanSignalForAi(context, player.NetId);
        if (canPause)
            await Compat.GameCompat.SignalPlayerChoiceBegun(context, player, PlayerChoiceOptions.CancelPlayCardActions);
        try
        {
            var sourceTag = source is CardModel sourceCard ? sourceCard.Id.Entry : "Upgrade";
            var picked = await DshHandSelect.AskAsync(
                player, cards, 1, 1, sourceTag, CancellationToken.None,
                "从中挑一张手牌升级", parkForDsh: true);
            var selected = picked.FirstOrDefault();
            var selectedName = selected?.Title ?? selected?.Id.Entry ?? "(空)";

            MainFile.Logger.Info($"[Agent] FromHandForUpgrade hand_select: [{selectedName}]");
            manager.AiLog.Log("AI_ACTION", $"手牌升级选择(dsh): {selectedName}");

            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(
                player,
                choiceId,
                PlayerChoiceResult.FromMutableCombatCard(selected));

            return selected;
        }
        finally
        {
            if (canPause)
                await ControlledPlayerChoiceContextHelper.EndChoiceAsync(context, player);
        }
    }

    private static async Task<CardModel?> SelectUpgradeFromHandForAiAsync(
        PlayerChoiceContext context,
        Player player,
        AbstractModel source,
        AiTakeoverManager manager)
    {
        if (CombatManager.Instance.IsOverOrEnding)
            return null;

        NPlayerHand.Instance?.CancelAllCardPlay();

        var cards = PileType.Hand.GetPile(player).Cards
            .Where(c => c.IsUpgradable)
            .ToList();

        if (cards.Count <= 1)
            return cards.FirstOrDefault();

        var choiceId = RunManager.Instance.PlayerChoiceSynchronizer.ReserveChoiceId(player);
        // A paused choice that nobody can resume hangs the action queue; only mirror
        // vanilla's begin/end pair when this context can resume for the chooser.
        var canPause = AiChoiceContext.CanSignalForAi(context, player.NetId);
        if (canPause)
            await Compat.GameCompat.SignalPlayerChoiceBegun(context, player, PlayerChoiceOptions.CancelPlayCardActions);
        try
        {
            var picked = await DshHandSelect.AskAsync(
                player, cards, 1, 1, "Upgrade", CancellationToken.None,
                "从中挑一张手牌升级", parkForDsh: false);
            var selected = picked.FirstOrDefault();
            var selectedName = selected?.Title ?? selected?.Id.Entry ?? "(空)";

            MainFile.Logger.Info($"[AI] FromHandForUpgrade pick: [{selectedName}]");
            manager.AiLog.Log("AI_ACTION", $"手牌升级选择: {selectedName} | 启发式");

            RunManager.Instance.PlayerChoiceSynchronizer.SyncLocalChoice(
                player,
                choiceId,
                PlayerChoiceResult.FromMutableCombatCard(selected));

            return selected;
        }
        finally
        {
            if (canPause)
                await ControlledPlayerChoiceContextHelper.EndChoiceAsync(context, player);
        }
    }
}

// ---- dsh hand selection: replace the vanilla hand UI with a parked hand_select decision ----
/// <summary>
/// When dsh drives the local player, <c>NPlayerHand.SelectCards</c> would open a UI that dsh cannot
/// complete (and that soft-locks combat). Instead we park a <c>kind=hand_select</c> decision in
/// <see cref="AgentDecisionBroker"/> with the candidate cards as <c>options</c>; dsh answers with
/// <c>sts2_decide {"indices":[...]}</c> and the existing SyncLocalChoice path hands it back.
/// </summary>
internal static class DshHandSelect
{
    /// <summary>True when <paramref name="player"/> is the local player driven by dsh (not the mod's AI player).</summary>
    public static bool AppliesTo(Player player)
    {
        // AI 托管自动接管（内置 LLM）也要把选牌界面收掉，否则牌手选牌界面会把战斗卡死。
        var autopilot = LocalTakeoverAutopilot.IsActive;
        if (!AgentDecisionBroker.Enabled && !autopilot)
            return false;

        // Connected is not the same as driving. A bound dsh conversation that only sits in chat keeps
        // the socket open; taking the hand-selection UI away from the human then resolves the card with
        // a silent heuristic pick (or with zero cards) and no UI at all. Only take over while dsh keeps
        // calling the bridge. 连着 ≠ 在驱动：真人自己打牌时不能把选牌界面吞掉。
        if (!autopilot && !AgentDecisionBroker.AgentWatching)
            return false;

        var manager = AiTakeoverManager.Instance;
        if (manager == null || !manager.IsInitialized)
            return false;

        // When the mod drives an AI player in this run, dsh is that AI's brain and the human local
        // player still uses the normal UI; only a plain local-player takeover needs this path.
        var runState = RunManager.Instance?.DebugOnlyGetState();
        if (manager.ControlledPlayer != null && runState != null && runState.Players.Contains(manager.ControlledPlayer))
            return false;

        return LocalContext.NetId is ulong localId && player.NetId == localId;
    }

    /// <summary>
    /// Resolves one card selection with the game's real <c>MinSelect/MaxSelect</c> semantics (any count in
    /// the range may be confirmed, and 0 is legal when the minimum is 0 = "choose nothing and confirm").
    /// When dsh owns the choice — a local takeover, dsh being the AI player's brain in a solo run, or an
    /// AI card choice in that same solo run — this parks a decision carrying that range plus every card's
    /// keyword / hover-tip sidebar text; otherwise, and whenever nobody answers, it falls back to
    /// <paramref name="heuristic"/> (removal-tuned by default, "best card" for potion / pile picks).
    /// 区间语义与词缀侧边栏都交给 dsh；没人应答才启发式兜底。
    /// </summary>
    /// <param name="candidateNoun">What the candidate cards are ("手牌", "抽牌堆的牌", ...) — prompt only.</param>
    /// <param name="pile">Pile the cards were read from, so the description text matches what the player sees.</param>
    /// <param name="kind">Decision kind shown to dsh (<c>hand_select</c> for hands, <c>card_selection</c> otherwise).</param>
    /// <param name="heuristic">Fallback ranking; defaults to the removal heuristic.</param>
    public static async Task<List<CardModel>> AskAsync(
        Player player, List<CardModel> cards, int minSelect, int maxSelect,
        string selectionType, CancellationToken ct, string? header = null, bool parkForDsh = true,
        string candidateNoun = "手牌", PileType pile = PileType.Hand, string kind = "hand_select",
        Func<List<CardModel>, int, int, List<CardModel>>? heuristic = null)
    {
        if (cards.Count == 0)
            return new List<CardModel>();

        // Clamp the game's own range to what the hand actually offers. MaxSelect can be a sentinel
        // (Guards uses 999999999 = "any number"), so it never survives as a literal count.
        var min = Math.Clamp(minSelect, 0, cards.Count);
        var max = Math.Clamp(maxSelect <= 0 ? min : maxSelect, min, cards.Count);
        if (max <= 0)
            return new List<CardModel>();

        // Removal-tuned by default (hand picks); callers whose effect hands the AI a card it keeps or
        // plays (potion picks, draw/discard pile picks) pass the "best card" ranking instead.
        var fallback = heuristic
            ?? ((list, pickMin, pickMax) => CardGridSelectionPatch.PickCardsByHeuristic(list, pickMin, pickMax, selectionType));

        // No dsh behind this call (built-in heuristic path): pass the real range on, so "up to N" picks
        // up to N instead of collapsing to the minimum.
        //
        // Parking the AI player's own selection for dsh is singleplayer-only on purpose: every peer
        // simulates the AI locally, and AgentDecisionBroker.Enabled is a per-machine flag, so letting it
        // decide which cards the AI takes would desync the peers' piles (same rule as the combat-plan
        // externalBrain flag). In multiplayer the heuristic answers on every peer — deterministically.
        // 多人局里 AI 的选牌必须各端一致，因此只有单人局才交给 dsh。
        if (!parkForDsh && !(AgentDecisionBroker.Enabled && SingleplayerRun()))
            return fallback(cards, min, max);

        var options = new JsonArray();
        var prompt = new StringBuilder();
        prompt.AppendLine($"[选牌] 来源: {selectionType}");
        if (!string.IsNullOrWhiteSpace(header))
            prompt.AppendLine(header!);
        prompt.AppendLine(min == max
            ? $"从下面的{candidateNoun}里选择正好 {min} 张（只能选列表里的牌）："
            : $"从下面的{candidateNoun}里选择 {min}~{max} 张（只能选列表里的牌）：");
        prompt.AppendLine(min == 0
            ? "- 最少 0 张：可以一张都不选，返回 {\"indices\":[]} 等于「不选并确认」，效果按没选任何牌结算。"
            : $"- 最少 {min} 张，少于这个数游戏不接受。");
        if (max > min)
            prompt.AppendLine($"- 最多 {max} 张；只选 {min} 张也可以，你给出选择后由游戏确认（选够 {max} 张会自动确认）。");
        prompt.AppendLine("- 本次决策只处理这一次选牌；同一次出牌若连续多次要求选牌，会依次出现新的决策。");

        var query = AiTakeoverManager.Instance?.QueryService;
        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            var current = PromptTextHelper.CleanText(
                PromptTextHelper.GetCardDescriptionText(card, pile));
            // In-combat upgrade picks (Armaments, ...) are only worth making with the upgrade payoff
            // in view, so the prompt carries "current → upgraded" like the rest-site SMITH list. Pile
            // and potion picks never upgrade anything, so they skip it.
            var preview = pile == PileType.Hand ? query?.FormatUpgradePreview(card, 80) ?? "" : "";
            // Keywords + the hover-tip sidebar. Mod mechanics live there and never show up in the card
            // text, so without it dsh cannot judge modded cards. 词缀/新机制在悬停侧边栏里。
            var tips = PromptTextHelper.GetHoverTipText(card, 140, current);

            var line = $"{i}: {card.Title ?? card.Id.Entry} ({ContextBuilder.FormatCostCompact(card)})";
            if (!string.IsNullOrWhiteSpace(current))
                line += $" 当前: {PromptTextHelper.Truncate(current, 60)}";
            if (!string.IsNullOrWhiteSpace(preview))
                line += $" | {preview}";
            if (!string.IsNullOrWhiteSpace(tips))
                line += $" | 词缀: {tips}";
            prompt.AppendLine(line);

            var detail = string.IsNullOrWhiteSpace(preview)
                ? PromptTextHelper.Truncate(current, 80)
                : $"{PromptTextHelper.Truncate(current, 60)} | {preview}".Trim(' ', '|');
            if (!string.IsNullOrWhiteSpace(tips))
                detail = $"{detail} | 词缀: {tips}".Trim(' ', '|');

            options.Add(new JsonObject
            {
                ["index"] = i,
                ["card"] = card.Title ?? card.Id.Entry,
                ["upgradable"] = card.IsUpgradable,
                ["detail"] = PromptTextHelper.Truncate(detail, 240)
            });
        }
        prompt.AppendLine("请以 JSON 返回：{\"indices\":[...], \"reason\":\"理由\"}（indices 用上面的序号，可多选）");

        var systemPrompt = SystemPromptBuilder.BuildExternalAgentSystemPrompt(
            requireJson: true, includeTeamPrinciples: false);

        // The game's action queue is waiting on this choice: cap it with the out-of-combat decision
        // limit instead of holding it for the broker's full 300s budget when dsh is attached but idle.
        using var timeoutCts = new CancellationTokenSource(
            TimeSpan.FromMilliseconds(DecisionService.OutOfCombatTimeoutMs));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        // The range is machine-readable too: a prompt-only statement is easy for a model to miss.
        var extra = new JsonObject
        {
            ["min_select"] = min,
            ["max_select"] = max,
            ["allow_empty"] = min == 0,
            ["answer_shape"] = "{\"indices\":[...], \"reason\":\"...\"}"
        };

        var answer = await AgentDecisionBroker.RequestAsync(
            player, kind, systemPrompt, prompt.ToString(), linkedCts.Token, options, extra);

        if (!TryParseIndices(answer, cards.Count, out var indices))
        {
            MainFile.Logger.Warn($"[Agent] {kind} not answered ({selectionType}); falling back to heuristic");
            return fallback(cards, min, max);
        }

        var picked = indices.Select(index => cards[index]).ToList();
        if (picked.Count > max)
            picked = picked.Take(max).ToList();

        // Fewer than the game's minimum would be rejected by the game: top up to the minimum only.
        if (picked.Count < min)
        {
            foreach (var candidate in fallback(cards, min, min))
            {
                if (picked.Contains(candidate)) continue;
                picked.Add(candidate);
                if (picked.Count >= min) break;
            }
        }

        if (picked.Count == 0 && min == 0)
            MainFile.Logger.Info($"[Agent] {kind}: dsh chose no card for {selectionType}");

        return picked;
    }

    /// <summary>True in a plain singleplayer run (no peers to keep in sync).</summary>
    private static bool SingleplayerRun()
    {
        try { return RunManager.Instance?.NetService?.Type == NetGameType.Singleplayer; }
        catch { return false; }
    }

    /// <summary>
    /// Parses {"indices":[...]} (or a single {"index":n}) into <paramref name="indices"/>. Returns false
    /// when there was no usable answer at all, so the caller can tell "dsh said choose nothing" (a valid
    /// answer when the minimum is 0) apart from "nobody answered".
    /// </summary>
    private static bool TryParseIndices(string? answer, int cardCount, out List<int> indices)
    {
        indices = new List<int>();
        if (string.IsNullOrWhiteSpace(answer))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(ResponseParser.ExtractJson(answer));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (root.TryGetProperty("indices", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in array.EnumerateArray())
                {
                    var index = ReadIndex(element);
                    if (index.HasValue && index.Value >= 0 && index.Value < cardCount
                        && !indices.Contains(index.Value))
                        indices.Add(index.Value);
                }

                return true;
            }

            if (root.TryGetProperty("index", out var single))
            {
                var index = ReadIndex(single);
                if (index.HasValue && index.Value >= 0 && index.Value < cardCount)
                    indices.Add(index.Value);
                return true;
            }

            return false;
        }
        catch
        {
            // Malformed answer: the heuristic fallback takes over.
            return false;
        }
    }

    private static int? ReadIndex(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number))
            return number;
        if (element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), out number))
            return number;
        return null;
    }
}

// ---- Choose-a-Card Selection (discard, Survivor effect, event card picks, etc.) ----
[HarmonyPatch(typeof(NChooseACardSelectionScreen), nameof(NChooseACardSelectionScreen.AfterOverlayShown))]
public static class ChooseACardSelectionPatch
{
    [HarmonyPostfix]
    public static void AfterOverlayShown(NChooseACardSelectionScreen __instance)
    {
        AutoPickForAi(__instance, "ChooseACard");
    }

    private static void AutoPickForAi(NChooseACardSelectionScreen screen, string source)
    {
        if (!GodotObject.IsInstanceValid(screen)) return;

        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return;

        var holders = UiHelper.FindAll<NCardHolder>(screen)
            .Where(h => h.Visible && h.CardModel != null)
            .ToList();

        if (holders.Count == 0) return;

        var aiNetId = manager.ControlledPlayer.NetId;

        var aiHolders = holders
            .Where(h => h.CardModel?.Owner?.NetId == aiNetId)
            .ToList();

        var noOwnerHolders = holders
            .Where(h => h.CardModel?.Owner == null)
            .ToList();

        if (aiHolders.Count == 0 && noOwnerHolders.Count == holders.Count)
            aiHolders = holders;
        else if (aiHolders.Count == 0)
            return;

        // For in-combat (discard/Survivor/etc.) use fast heuristic.
        // Out-of-combat uses async LLM.
        var cards = aiHolders
            .Select(h => h.CardModel)
            .Where(c => c != null)
            .Cast<CardModel>()
            .ToList();

        if (CombatManager.Instance.IsInProgress)
        {
            var picked = CardGridSelectionPatch.PickCardsByHeuristic(cards, 1, 1, source);
            var name = picked[0].Title ?? picked[0].Id.Entry ?? "?";
            MainFile.Logger.Info($"AI heuristic pick: [{name}] for {source}");
            manager.AiLog.Log("AI_ACTION", $"智能选牌: {name} | 启发式选择");

            var tcsField = AccessTools.Field(typeof(NChooseACardSelectionScreen), "_completionSource");
            var tcs = tcsField?.GetValue(screen) as TaskCompletionSource<IEnumerable<CardModel>>;
            if (tcs != null && !tcs.Task.IsCompleted)
                tcs.TrySetResult(picked);

            // Defer removal to avoid re-entrancy during Push()
            Callable.From(() =>
            {
                try
                {
                    if (GodotObject.IsInstanceValid(screen))
                        MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Remove(screen);
                }
                catch { try { if (GodotObject.IsInstanceValid(screen)) screen.Hide(); } catch { } }
            }).CallDeferred();
        }
        else
        {
            _ = DoIntelligentSinglePickAsync(screen, manager, cards, source);
        }
    }

    private static async Task DoIntelligentSinglePickAsync(
        NChooseACardSelectionScreen screen, AiTakeoverManager manager,
        List<CardModel> cards, string source)
    {

        var tcsField = AccessTools.Field(typeof(NChooseACardSelectionScreen), "_completionSource");
        var tcs = tcsField?.GetValue(screen) as TaskCompletionSource<IEnumerable<CardModel>>;

        // Hide screen so the human isn't blocked
        screen.Visible = false;
        try { MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.HideBackstop(); } catch { }

        CardModel picked;
        string reason;
        try
        {
            var (indices, r) = await manager.DecisionService.DecideCardSelectionAsync(
                manager.ControlledPlayer!, cards, 1, 1, source, CancellationToken.None);
            reason = r;
            picked = indices.Count > 0 && indices[0] < cards.Count ? cards[indices[0]] : cards[0];
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"AI intelligent single pick failed: {ex.Message}, falling back to heuristic");
            reason = "AI调用失败，启发式选择";
            picked = CardGridSelectionPatch.PickCardsByHeuristic(cards, 1, 1, source)[0];
        }

        var name = picked.Title ?? picked.Id.Entry ?? "?";
        MainFile.Logger.Info($"AI intelligent pick: [{name}] for {source}: {reason}");
        if (!string.IsNullOrWhiteSpace(reason))
            manager.AiLog.Log("AI_THINK", $"[{source}] {reason}");
        manager.AiLog.Log("AI_ACTION", $"智能选牌: {name} | {reason}");

        tcs?.TrySetResult(new[] { picked });

        if (GodotObject.IsInstanceValid(screen))
        {
            var s = screen;
            Callable.From(() =>
            {
                try { MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Remove(s); }
                catch { try { s.QueueFree(); } catch { } }
            }).CallDeferred();
        }
    }
}

// ---- In-Combat Card Grid Selection ----
[HarmonyPatch(typeof(NCardGridSelectionScreen), nameof(NCardGridSelectionScreen.AfterOverlayShown))]
public static class CardGridSelectionPatch
{
    [HarmonyPostfix]
    public static void AfterOverlayShown(NCardGridSelectionScreen __instance)
    {
        AutoPickGridForAi(__instance);
    }

    internal static void AutoPickGridForAi(NCardGridSelectionScreen screen)
    {
        if (!GodotObject.IsInstanceValid(screen)) return;

        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return;

        var holders = UiHelper.FindAll<NCardHolder>(screen)
            .Where(h => h.Visible && h.CardModel != null)
            .ToList();

        if (holders.Count == 0) return;

        var aiNetId = manager.ControlledPlayer.NetId;
        var aiHolders = holders
            .Where(h => h.CardModel?.Owner?.NetId == aiNetId)
            .ToList();

        if (aiHolders.Count == 0)
        {
            var noOwnerCount = holders.Count(h => h.CardModel?.Owner == null);
            if (noOwnerCount == holders.Count)
                aiHolders = holders;
            else
                return;
        }

        // Read _prefs to determine how many cards to select (MinSelect / MaxSelect)
        int minSelect = 1;
        int maxSelect = 1;
        try
        {
            var prefsField = AccessTools.Field(screen.GetType(), "_prefs");
            if (prefsField != null)
            {
                var prefs = prefsField.GetValue(screen);
                if (prefs != null)
                {
                    minSelect = (int)(AccessTools.Property(prefs.GetType(), "MinSelect")?.GetValue(prefs) ?? 1);
                    maxSelect = (int)(AccessTools.Property(prefs.GetType(), "MaxSelect")?.GetValue(prefs) ?? minSelect);
                }
            }
        }
        catch { /* use defaults */ }

        int toPick = Math.Min(maxSelect, aiHolders.Count);
        if (toPick < minSelect) toPick = Math.Min(minSelect, aiHolders.Count);

        MainFile.Logger.Info($"AI auto-picking {toPick} card(s) in {screen.GetType().Name} (min={minSelect} max={maxSelect}, {aiHolders.Count} eligible)");

        // For in-combat card selections (Cleanse, enchant, transform, discard, etc.)
        // use a fast heuristic — LLM calls take 1-8s and would stall the AI's turn.
        // Out-of-combat selections (event card picks) go through the LLM path.
        var cards = aiHolders
            .Select(h => h.CardModel)
            .Where(c => c != null)
            .Cast<CardModel>()
            .ToList();

        bool isInCombat = CombatManager.Instance.IsInProgress;
        var screenTypeName = screen.GetType().Name;
        bool isUpgradeScreen = screenTypeName.Contains("Upgrade", StringComparison.OrdinalIgnoreCase);

        // For combat OR upgrade screens (rest site SMITH): use fast heuristic.
        // Upgrade screens open for AI during rest sites and must be dismissed
        // immediately — otherwise NOverlayStack blocks human player input.
        if (isInCombat || isUpgradeScreen)
        {
            // Fast local heuristic
            var picked = PickCardsByHeuristic(cards, minSelect, maxSelect, screenTypeName);
            var names = string.Join(", ", picked.Select(c => c.Title ?? c.Id.Entry));
            MainFile.Logger.Info($"AI heuristic pick: [{names}] for {screenTypeName}");
            manager.AiLog.Log("AI_ACTION", $"智能选牌: {names} ({picked.Count}张) | 启发式选择");

            // Complete TCS synchronously so the game's await on CardsSelected() continues
            var tcsField = AccessTools.Field(typeof(NCardGridSelectionScreen), "_completionSource");
            var tcs = tcsField?.GetValue(screen) as TaskCompletionSource<IEnumerable<CardModel>>;
            if (tcs != null && !tcs.Task.IsCompleted)
                tcs.TrySetResult(picked);

            // CRITICAL: Do NOT call NOverlayStack.Remove() synchronously here.
            // AfterOverlayShown is called DURING Push(), and calling Remove()
            // re-entrantly corrupts the overlay stack state, leaving the backstop
            // (black overlay) visible and blocking mouse input.
            // Instead, defer the removal to the next frame after Push() completes.
            Callable.From(() =>
            {
                try
                {
                    if (GodotObject.IsInstanceValid(screen))
                        MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Remove(screen);
                }
                catch
                {
                    try { if (GodotObject.IsInstanceValid(screen)) screen.Hide(); } catch { }
                }
            }).CallDeferred();
        }
        else
        {
            // Out-of-combat: use async LLM for smarter picks
            _ = DoIntelligentGridPickAsync(screen, manager, cards, minSelect, maxSelect);
        }
    }

    /// <summary>
    /// "Pick one card to gain" heuristic (Attack/Skill/Power/Colorless Potion, draw/discard pile
    /// picks, in-combat card generators): choose the strongest card instead of a weak one.
    /// <see cref="PickCardsByHeuristic"/> ranks cards as *removal* candidates, so it returns the worst
    /// card first and must not back effects that hand the AI a card it then keeps or plays.
    /// </summary>
    internal static List<CardModel> PickBestForGain(List<CardModel> cards, int minSelect, int maxSelect)
    {
        // maxSelect == 0 means "select nothing" (min 0), not "all".
        int toPick = maxSelect <= 0 ? 0 : Math.Min(maxSelect, cards.Count);
        if (toPick < minSelect) toPick = Math.Min(minSelect, cards.Count);
        if (toPick <= 0) return new List<CardModel>();

        return cards
            .OrderByDescending(GainScore)
            .Take(toPick)
            .ToList();
    }

    private static int GainScore(CardModel card)
    {
        // Curses/statuses are never worth taking over a real card.
        if (card.Type is CardType.Curse or CardType.Status or CardType.Quest)
            return -1000;

        int score = card.Rarity switch
        {
            CardRarity.Rare or CardRarity.Ancient => 400,
            CardRarity.Event => 300,
            CardRarity.Uncommon => 200,
            CardRarity.Common or CardRarity.Token => 100,
            CardRarity.Basic => 50,
            _ => 0,
        };

        if (card.IsUpgraded) score += 60;
        // Powers are permanent value; attacks/skills are one-shot.
        if (card.Type == CardType.Power) score += 30;
        return score;
    }

    /// <summary>
    /// Fast heuristic for in-combat card selection (Cleanse, enchant, transform, etc.).
    /// Prioritizes removing/selecting weak cards over strong ones.
    /// </summary>
    internal static List<CardModel> PickCardsByHeuristic(
        List<CardModel> cards, int minSelect, int maxSelect, string screenType, bool useModelIds = false)
    {
        int toPick = Math.Min(maxSelect, cards.Count);
        if (toPick < minSelect) toPick = minSelect;

        // Determine selection context from screen class name
        bool isRemoval = screenType.Contains("DeckCardSelect") || screenType.Contains("Remove");
        bool isEnchant = screenType.Contains("Enchant");
        bool isUpgrade = screenType.Contains("Upgrade");
        bool isTransform = screenType.Contains("Transform");

        // Score each card (higher score = more likely to be picked for removal,
        // lower score = more likely to be kept / picked for upgrade/enchant)
        var scored = cards.Select(c =>
        {
            int score = 0;
            var id = c.Id.Entry.ToLowerInvariant();
            var title = useModelIds ? id : (c.Title ?? "").ToLowerInvariant();
            var rarity = c.Rarity.ToString().ToLowerInvariant();

            // Curses and status cards: always best to remove/worst to keep
            if (rarity.Contains("curse") || rarity.Contains("basic"))
                score += 100;
            // Basic Strike/Defend variants
            if (title.Contains("strike") || title.Contains("打击"))
                score += 50;
            if (title.Contains("defend") || title.Contains("防御"))
                score += 40;
            // Common cards: decent removal candidates
            if (rarity.Contains("common"))
                score += 20;
            // Rare cards: bad to remove
            if (rarity.Contains("rare"))
                score -= 50;
            // Upgraded cards: bad to remove
            if (id.Contains("plus") || title.Contains("+") || (useModelIds && c.IsUpgraded))
                score -= 60;
            // High-cost cards in a low-energy deck: might be good to remove
            // (heuristic only, no energy context available here)

            return (card: c, score);
        }).ToList();

        if (isRemoval)
        {
            // For removal: pick highest-score cards (worst cards)
            return scored.OrderByDescending(x => x.score).Take(toPick).Select(x => x.card).ToList();
        }
        else if (isEnchant || isUpgrade)
        {
            // For enchant/upgrade: pick lowest-score cards (best cards to improve)
            // But avoid already-upgraded cards
            var candidates = scored
                .Where(x => !x.card.Id.Entry.ToLowerInvariant().Contains("plus"))
                .ToList();
            if (candidates.Count == 0) candidates = scored;
            return candidates.OrderBy(x => x.score).Take(toPick).Select(x => x.card).ToList();
        }
        else
        {
            // For transform / unknown: pick mid-score cards (basic/mediocre)
            return scored.OrderByDescending(x => x.score).Take(toPick).Select(x => x.card).ToList();
        }
    }

    internal static string DescribeHandSelectionSource(AbstractModel? source, CardSelectorPrefs prefs, string fallback)
    {
        if (source is CardModel card)
            return card.Id.Entry;

        var typeName = source?.GetType().Name;
        if (!string.IsNullOrWhiteSpace(typeName))
            return typeName;

        var promptText = prefs.Prompt.GetFormattedText();
        return string.IsNullOrWhiteSpace(promptText) ? fallback : promptText;
    }

    /// <summary>
    /// Out-of-combat async LLM-based card selection (events, rest sites, etc.).
    /// Not used during combat — PickCardsByHeuristic is used there instead.
    /// </summary>
    private static async Task DoIntelligentGridPickAsync(
        NCardGridSelectionScreen screen, AiTakeoverManager manager,
        List<CardModel> cards, int minSelect, int maxSelect)
    {
        var screenType = screen.GetType().Name;

        var tcsField = AccessTools.Field(typeof(NCardGridSelectionScreen), "_completionSource");
        var tcs = tcsField?.GetValue(screen) as TaskCompletionSource<IEnumerable<CardModel>>;

        // Hide screen so the human isn't blocked while LLM thinks
        screen.Visible = false;
        try { MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.HideBackstop(); } catch { }

        List<CardModel> pickedCards;
        string reason;
        try
        {
            var (indices, r) = await manager.DecisionService.DecideCardSelectionAsync(
                manager.ControlledPlayer!, cards, minSelect, maxSelect, screenType,
                CancellationToken.None);
            reason = r;
            pickedCards = indices.Select(i => cards[i]).ToList();
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"AI intelligent grid pick failed: {ex.Message}, falling back to heuristic");
            reason = "AI调用失败，启发式选择";
            pickedCards = PickCardsByHeuristic(cards, minSelect, maxSelect, screenType);
        }

        var names = string.Join(", ", pickedCards.Select(c => c.Title ?? c.Id.Entry));
        MainFile.Logger.Info($"AI intelligent pick: [{names}] for {screenType}: {reason}");
        if (!string.IsNullOrWhiteSpace(reason))
            manager.AiLog.Log("AI_THINK", $"[{screenType}] {reason}");
        manager.AiLog.Log("AI_ACTION", $"智能选牌: {names} ({pickedCards.Count}张) | {reason}");

        // Complete TCS (thread-safe) and schedule screen cleanup on main thread
        tcs?.TrySetResult(pickedCards);

        if (GodotObject.IsInstanceValid(screen))
        {
            var s = screen;
            Callable.From(() =>
            {
                try { MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Remove(s); }
                catch { try { s.QueueFree(); } catch { } }
            }).CallDeferred();
        }
    }
}

// ---- In-Combat Deck Card Selection (e.g. Cleanse, card removal effects) ----
// NDeckCardSelectScreen overrides AfterOverlayShown(), so the base-class patch
// on NCardGridSelectionScreen doesn't fire for it. We need a separate patch.
[HarmonyPatch(typeof(NDeckCardSelectScreen), nameof(NDeckCardSelectScreen.AfterOverlayShown))]
public static class DeckCardSelectPatch
{
    [HarmonyPostfix]
    public static void AfterOverlayShown(NDeckCardSelectScreen __instance)
    {
        CardGridSelectionPatch.AutoPickGridForAi(__instance);
    }
}

// NOTE: the old PeerInputSynchronizer.ForceGetStateForPlayer patch was removed. That method no
// longer exists in 0.107.1 or 0.111.0; GetScreenType now goes through GetOrCreateStateForPlayer,
// so AI players no longer throw when hand visibility refreshes.

// ---- Re-detect AI player after loading a saved multiplayer run ----
[HarmonyPatch(typeof(NGame), nameof(NGame.LoadRun))]
public static class LoadRunPatch
{
    [HarmonyPostfix]
    public static void AfterLoadRun()
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.TryInitialize()) return;

        // The postfix runs before the async load finishes, so the local net id may not exist yet.
        // Retry in the background; NRun._Ready usually wins the race.
        if (!SoloRunController.IsActive)
            SoloRunController.RequestBindRetry("LoadRun");
    }
}

// ---- Auto-pick relic for AI in treasure rooms ----
// BeginRelicPicking runs when the room is entered — long before the relic collection screen exists.
// Picking there awarded the relic while NTreasureRoomRelicCollection._holdersInUse was still empty,
// so AnimateRelicAwards threw "Sequence contains no matching element" and the chest never finished
// opening. Vote once the local collection has been initialized instead, and route the vote through
// the action queue so multiplayer peers apply it too (an OnPicked call stays local to this machine).
//
// The pick itself is an AI decision now: one relic is taken as-is, several relics go through
// DecisionService.DecideTreasureRelicAsync (LLM backend, or the parked dsh decision when it drives
// the AI) and TreasureRelicHeuristic is the local fallback. It used to be `Random.Shared.Next`.
[HarmonyPatch(typeof(NTreasureRoomRelicCollection), nameof(NTreasureRoomRelicCollection.InitializeRelics))]
public static class TreasureRoomRelicAutoPickPatch
{
    /// <summary>
    /// Cap for the built-in backend so a hung request cannot freeze the opened chest; it follows the
    /// "out-of-combat decision limit" setting. With dsh as the brain there is no extra cap — the broker
    /// owns the wait budget and its agent thinks longer.
    /// </summary>
    private static int DecisionDeadlineMs => DecisionService.OutOfCombatTimeoutMs;

    [HarmonyPostfix]
    public static void AfterInitializeRelics() => TryVote("宝箱打开");

    /// <summary>
    /// 0.114+ — a Blitz chest is picked over two voting rounds. The first vote is cast when the relic
    /// collection is initialized (above); every following round clears all votes and waits for a fresh
    /// one, and the AI has no hand to click with, so the chest would hang forever on its missing vote.
    ///
    /// The round-start hook is NOT safe to vote from directly: with a one-player chest the award
    /// animation reaches its tail without ever suspending, so `AfterNewRelicPickingRoundStarted` fires
    /// *inside* `AwardRelics` — `_currentRound` has not been incremented yet and `OnPicked` is about to
    /// reset every vote, which silently swallows a vote cast here (实测 2026-11-29: 第一票按 round 0
    /// 入队，随后被 round++ / 清票废掉，宝箱卡死后 solo 只能点跳过)。所以调用方已经把它延后一帧。
    /// </summary>
    internal static void TryVoteNextRound()
    {
        try
        {
            var sync = RunManager.Instance?.TreasureRoomRelicSynchronizer;
            // Picking is over (EndRelicVoting nulls the list): nothing left to vote for.
            if (sync?.CurrentRelics is not { Count: > 0 } relics) return;

            TryVote($"第 {GameCompat.CurrentRelicPickRound(sync) + 1} 轮（剩 {relics.Count} 件）");
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[TreasureRelic] 下一轮投票失败: {ex.Message}");
        }
    }

    /// <summary>Casts the AI's vote for whatever round is current — the chest opens on round 0.</summary>
    private static void TryVote(string trigger)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return;

        MainFile.Logger.Info($"[TreasureRelic] {trigger}：开始为 AI 拾取遗物投票");

        // The AI player is simulated by the host; clients must not vote on its behalf.
        var run = RunManager.Instance;
        var netType = run?.NetService?.Type;
        if (netType is not (NetGameType.Singleplayer or NetGameType.Host)) return;

        var sync = run!.TreasureRoomRelicSynchronizer;
        var relics = sync?.CurrentRelics;
        if (relics == null || relics.Count == 0) return;

        var aiPlayer = manager.ControlledPlayer!;

        // Already voted: singleplayer-with-fake-players pre-votes for non-local players, and a
        // second InitializeRelics for the same chest must not vote twice.
        if (HasVoted(sync!, aiPlayer)) return;

        // One relic (singleplayer, solo climb): nothing to decide, vote at once so the chest
        // finishes without a model round trip.
        if (relics.Count == 1)
        {
            Vote(manager, run, sync!, aiPlayer, 0, relics[0], 1, "");
            return;
        }

        // Several relics: let the AI choose. Fire and forget — the chest waits for this vote and the
        // request has to run out-of-band, but the game must not be held on this stack frame.
        var candidates = relics.ToList();
        _ = DecideAndVoteAsync(manager, run, sync!, aiPlayer, candidates);
    }

    private static bool HasVoted(TreasureRoomRelicSynchronizer sync, Player aiPlayer)
    {
        try
        {
            var vote = sync.GetPlayerVote(aiPlayer);
            return vote is { voteReceived: true };
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Teammates that already voted, for the decision prompt (contention/RPS awareness).</summary>
    private static string? BuildTeammateVoteNote(
        RunManager run, TreasureRoomRelicSynchronizer sync, Player aiPlayer)
    {
        try
        {
            var players = run.DebugOnlyGetState()?.Players;
            if (players == null) return null;

            var notes = new List<string>();
            foreach (var player in players)
            {
                if (player == aiPlayer) continue;

                var vote = sync.GetPlayerVote(player);
                if (vote is not { voteReceived: true }) continue;

                var name = player.Character?.Id.Entry ?? "队友";
                notes.Add(vote.index is { } index ? $"{name} 已投 遗物#{index}" : $"{name} 已跳过");
            }

            return notes.Count == 0 ? null : $"队友投票: {string.Join("；", notes)}";
        }
        catch
        {
            return null;
        }
    }

    private static async Task DecideAndVoteAsync(
        AiTakeoverManager manager,
        RunManager run,
        TreasureRoomRelicSynchronizer sync,
        Player aiPlayer,
        List<RelicModel> relics)
    {
        var count = relics.Count;
        int index;
        string reason;

        try
        {
            // Solo climb: the human may have interrupted the AI (⏸ / chat). Hold like every other
            // solo flow does; the chest simply waits for the resumed vote.
            if (SoloRunController.IsActive)
                await AiFlowControl.WaitWhilePausedAsync();

            var note = BuildTeammateVoteNote(run, sync, aiPlayer);
            var (choice, why) = await DecideWithDeadlineAsync(manager, aiPlayer, relics, note);

            if (choice >= 0 && choice < count)
            {
                index = choice;
                reason = why;
            }
            else
            {
                index = TreasureRelicHeuristic.Pick(aiPlayer, relics);
                reason = string.IsNullOrWhiteSpace(why) ? "启发式兜底" : $"启发式兜底（{why}）";
            }
        }
        catch (OperationCanceledException)
        {
            index = TreasureRelicHeuristic.Pick(aiPlayer, relics);
            reason = "单人爬塔已暂停，启发式兜底";
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[TreasureRelic] AI 遗物决策失败: {ex.Message}");
            index = TreasureRelicHeuristic.Pick(aiPlayer, relics);
            reason = "决策失败，启发式兜底";
        }

        if (index < 0 || index >= count)
            index = 0;

        try
        {
            // The chest may have resolved while we were asking (other vote / room left / run ended);
            // a different chest could also have opened in the meantime, so match the candidates too.
            MainThread.Run(() =>
            {
                var current = sync.CurrentRelics;
                if (current == null || current.Count != count) return;
                for (var i = 0; i < count; i++)
                {
                    if (!ReferenceEquals(current[i], relics[i])) return;
                }
                if (HasVoted(sync, aiPlayer)) return;
                Vote(manager, run, sync, aiPlayer, index, relics[index], count, reason);
            });
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[TreasureRelic] 投票失败: {ex.Message}");
        }
    }

    private static async Task<(int choice, string reason)> DecideWithDeadlineAsync(
        AiTakeoverManager manager,
        Player aiPlayer,
        List<RelicModel> relics,
        string? teammateVoteNote)
    {
        var task = manager.DecisionService.DecideTreasureRelicAsync(
            aiPlayer, relics, teammateVoteNote, CancellationToken.None);

        if (AgentDecisionBroker.Enabled)
            return await task;

        var finished = await Task.WhenAny(task, Task.Delay(DecisionDeadlineMs));
        if (finished == task)
            return await task;

        // The backend ignored its cancellation token; keep the fault observed.
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        MainFile.Logger.Warn($"[TreasureRelic] AI 决策超过 {DecisionDeadlineMs}ms，改用启发式");
        return (-1, "决策超时");
    }

    private static void Vote(
        AiTakeoverManager manager,
        RunManager run,
        TreasureRoomRelicSynchronizer sync,
        Player aiPlayer,
        int index,
        RelicModel? relic,
        int count,
        string reason)
    {
        var name = relic?.Id.Entry ?? "?";
        MainFile.Logger.Info($"[TreasureRelic] AI 选择遗物 {index}/{count}: {name} | {reason}");
        manager.AiLog.Log("AI_ACTION", $"选择遗物: {name} ({count}选1, AI)");
        if (!string.IsNullOrWhiteSpace(reason))
            manager.AiLog.Log("AI_THINK", $"[宝箱遗物] {reason}");

        try
        {
            if (LocalContext.NetId.HasValue && LocalContext.NetId.Value == aiPlayer.NetId)
            {
                // Solo climb: the AI owns the local player, so use the local-player path.
                sync.PickRelicLocally(index);
            }
            else
            {
                // Multiplayer teammate: broadcast the AI's vote so every peer counts it.
                run.ActionQueueSynchronizer.RequestEnqueue(GameCompat.CreatePickRelicAction(aiPlayer, index, sync));
            }
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"AI relic pick failed: {ex.Message}");
        }
    }
}
