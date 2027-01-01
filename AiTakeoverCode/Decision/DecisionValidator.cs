using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;

namespace AiTakeover.AiTakeoverCode.Decision;

public class DecisionValidator
{
    public List<DecisionAction> Validate(List<DecisionAction> actions, Player aiPlayer)
        => Validate(actions, aiPlayer, null);

    /// <summary>
    /// Validates one decision. When <paramref name="dropped"/> is supplied, every action this method
    /// refuses is described there (card name + reason), so the broker can show dsh what did not run.
    /// 校验决策；可选地把被丢弃的动作与原因写进 dropped。
    /// </summary>
    public List<DecisionAction> Validate(List<DecisionAction> actions, Player aiPlayer, List<string>? dropped)
    {
        var validActions = new List<DecisionAction>();
        var combat = aiPlayer.PlayerCombatState;
        var state = CombatManager.Instance.DebugOnlyGetState();

        if (combat == null || state == null)
            return validActions;

        // 整轮累计校验：模型一次返回多张牌时，必须按剩余能量/辉星和手牌剩余张数逐张扣减，
        // 否则会放行「3 能量却计划 5 费」或「手牌只有 1 张防御却写两张」的方案。
        var remainingEnergy = (int)combat.Energy;
        var remainingStars = (int)combat.Stars;
        var remainingHand = combat.Hand.Cards.ToList();

        foreach (var action in actions)
        {
            if (action.Type == "end_turn")
            {
                validActions.Add(action);
                continue;
            }

            if (action.Type == "suggest_card")
            {
                validActions.Add(action);
                continue;
            }

            if (action.Type == "play_card" && !string.IsNullOrWhiteSpace(action.CardName))
            {
                var handIndex = FindCardIndexInHand(remainingHand, action.CardName);
                var card = handIndex >= 0 ? remainingHand[handIndex] : null;
                if (card == null)
                {
                    dropped?.Add($"{action.CardName}: 不在手牌");
                    continue;
                }

                if (card.Keywords.Contains(CardKeyword.Unplayable))
                {
                    dropped?.Add($"{action.CardName}: 不可打出");
                    continue;
                }

                if (!combat.HasEnoughResourcesFor(card, out var reason))
                {
                    dropped?.Add($"{action.CardName}: 资源不足（{reason}）");
                    continue;
                }

                var energyCost = card.EnergyCost != null && card.EnergyCost.CostsX
                    ? remainingEnergy
                    : PromptTextHelper.ResolveEnergyCost(card);
                var starCost = Math.Max(0, card.GetStarCostWithModifiers());
                if (energyCost > remainingEnergy)
                {
                    dropped?.Add($"{action.CardName}: 本轮累计能量不足（还需要 {energyCost}，剩余 {remainingEnergy}）");
                    continue;
                }
                if (starCost > remainingStars)
                {
                    dropped?.Add($"{action.CardName}: 本轮累计辉星不足（还需要 {starCost}，剩余 {remainingStars}）");
                    continue;
                }

                var targetCheck = ResolveTargetForCard(state, aiPlayer, card, action);
                if (targetCheck.IsError)
                {
                    dropped?.Add($"{action.CardName}: {targetCheck.Error}");
                    continue;
                }

                remainingEnergy -= energyCost;
                remainingStars -= starCost;
                remainingHand.RemoveAt(handIndex);
                validActions.Add(action);
            }

            if (action.Type == "use_potion" && !string.IsNullOrWhiteSpace(action.PotionName))
            {
                var potion = aiPlayer.Potions?.FirstOrDefault(p =>
                {
                    var title = PromptTextHelper.ResolveLocString(p.Title, p.Id.Entry);
                    return title.Contains(action.PotionName, System.StringComparison.OrdinalIgnoreCase)
                        || p.Id.Entry.Contains(action.PotionName, System.StringComparison.OrdinalIgnoreCase);
                });
                if (potion != null)
                {
                    // PotionUsage.Automatic (Fairy in a Bottle) has no manual Use button in vanilla;
                    // the AI must not drink it as a heal. 自动触发的药水不能手动喝。
                    if (!PromptTextHelper.CanBeUsedManually(potion))
                    {
                        dropped?.Add($"药水{action.PotionName}: 只能自动触发，不能手动使用");
                        continue;
                    }
                    var potionCheck = ResolveTargetForPotion(state, aiPlayer, potion, action);
                    if (potionCheck.IsError)
                    {
                        dropped?.Add($"药水{action.PotionName}: {potionCheck.Error}");
                        continue;
                    }
                    validActions.Add(action);
                }
                else
                {
                    dropped?.Add($"药水{action.PotionName}: 未找到");
                }
            }

            if (action.Type is not ("play_card" or "use_potion" or "suggest_card" or "end_turn"))
                dropped?.Add($"{action.Type}: 未知动作");
        }

        if (validActions.Count == 0)
            validActions.Add(new DecisionAction { Type = "end_turn" });

        return validActions;
    }

    public List<DecisionAction> ValidateDeferred(List<DecisionAction> deferred, Player aiPlayer,
        List<string>? dropped = null)
    {
        // Validate deferred actions just like normal ones (they'll be checked again at play time)
        var combat = aiPlayer.PlayerCombatState;
        var state = CombatManager.Instance.DebugOnlyGetState();
        if (combat == null || state == null) return new();

        var valid = new List<DecisionAction>();
        var remainingHand = combat.Hand.Cards.ToList();
        var remainingEnergy = (int)combat.Energy;
        var remainingStars = (int)combat.Stars;
        foreach (var action in deferred)
        {
            if (string.IsNullOrWhiteSpace(action.CardName)) continue;

            var handIndex = FindCardIndexInHand(remainingHand, action.CardName);
            var card = handIndex >= 0 ? remainingHand[handIndex] : null;
            if (card == null)
            {
                dropped?.Add($"{action.CardName}: 不在手牌（延迟动作）");
                continue;
            }
            if (card.Keywords.Contains(CardKeyword.Unplayable))
            {
                dropped?.Add($"{action.CardName}: 不可打出（延迟动作）");
                continue;
            }

            var energyCost = card.EnergyCost != null && card.EnergyCost.CostsX
                ? remainingEnergy
                : PromptTextHelper.ResolveEnergyCost(card);
            var starCost = Math.Max(0, card.GetStarCostWithModifiers());
            if (energyCost > remainingEnergy)
            {
                dropped?.Add($"{action.CardName}: 本轮累计能量不足（延迟动作，还需要 {energyCost}，剩余 {remainingEnergy}）");
                continue;
            }
            if (starCost > remainingStars)
            {
                dropped?.Add($"{action.CardName}: 本轮累计辉星不足（延迟动作，还需要 {starCost}，剩余 {remainingStars}）");
                continue;
            }

            var targetCheck = ResolveTargetForCard(state, aiPlayer, card, action);
            if (targetCheck.IsError)
            {
                dropped?.Add($"{action.CardName}: {targetCheck.Error}（延迟动作）");
                continue;
            }

            remainingEnergy -= energyCost;
            remainingStars -= starCost;
            remainingHand.RemoveAt(handIndex);
            valid.Add(action);
        }
        return valid;
    }

    private CardModel? FindCardInHand(PlayerCombatState combat, string cardName)
    {
        var index = FindCardIndexInHand(combat.Hand.Cards, cardName);
        return index >= 0 ? combat.Hand.Cards[index] : null;
    }

    private static int FindCardIndexInHand(IReadOnlyList<CardModel> cards, string cardName)
    {
        for (var i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            var title = c.Title ?? c.Id.Entry;
            if (title.Contains(cardName, System.StringComparison.OrdinalIgnoreCase)
                || c.Id.Entry.Contains(cardName, System.StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// 模型超时/报错时的确定性兜底：走 <see cref="CombatRulePlanner"/>，按战斗提示词的同一套优先级
    /// （斩杀 → 格挡/虚弱补足缺口 → 铺垫 → 攻击 → 剩余牌）规划整回合的出牌序列。
    /// </summary>
    public List<DecisionAction> ApplyFallback(Player aiPlayer)
    {
        var combat = aiPlayer.PlayerCombatState;
        if (combat == null) return new() { new() { Type = "end_turn" } };

        var state = CombatManager.Instance.DebugOnlyGetState();
        var actions = new List<DecisionAction>();
        var directiveManager = AiTakeoverManager.Instance.DirectiveManager;
        var directivePotionAction = directiveManager.TryBuildPotionAssistFallback(aiPlayer);
        if (directivePotionAction != null)
            actions.Add(directivePotionAction);

        if (state == null)
        {
            actions.Add(new DecisionAction { Type = "end_turn" });
            return actions;
        }

        var input = CombatRulePlanner.FromLive(aiPlayer, state, combat);

        // 药水：「本回合会死」或「HP 低于 35% 且仍有伤害缺口」时自动喝防御/治疗类药水
        // （正常喝药仍交给模型判断；规则与成功决策记录的「该喝就喝」特征一致）。
        var lethalGap = Math.Max(0, input.Incoming - input.Block);
        var hpPct = input.MaxHp > 0 ? input.Hp * 100 / input.MaxHp : 100;
        if (input.Hp > 0 && (lethalGap >= input.Hp || (lethalGap > 0 && hpPct <= 35)))
        {
            var potionAction = TryBuildDefensivePotionFallback(aiPlayer);
            if (potionAction != null)
                actions.Add(potionAction);
        }

        var handSnapshot = combat.Hand.Cards.ToList();
        foreach (var step in CombatRulePlanner.Plan(input))
        {
            if (step.CardIndex < 0 || step.CardIndex >= handSnapshot.Count)
                continue;
            var card = handSnapshot[step.CardIndex];
            Creature? target = null;
            if (step.TargetIndex >= 0 && step.TargetIndex < state.Enemies.Count)
                target = state.Enemies[step.TargetIndex];
            actions.Add(new DecisionAction
            {
                Type = "play_card",
                CardName = card.Title ?? card.Id.Entry,
                Target = step.TargetIndex >= 0 ? $"#{step.TargetIndex}" : "",
                ResolvedTarget = card.TargetType == TargetType.AnyEnemy ? target : null
            });
        }

        actions.Add(new DecisionAction { Type = "end_turn" });
        return actions;
    }

    /// <summary>致死/低血线兜底：挑一瓶能手动使用、非敌方目标、描述里明确是防御/治疗类的药水给自己喝。单人/多人兜底共用。</summary>
    internal static DecisionAction? TryBuildDefensivePotionFallback(Player aiPlayer)
    {
        var potions = aiPlayer.Potions;
        if (potions == null)
            return null;

        foreach (var potion in potions)
        {
            try
            {
                if (!PromptTextHelper.CanBeUsedManually(potion))
                    continue;
                if (potion.TargetType == TargetType.AnyEnemy)
                    continue;
                var desc = PromptTextHelper.ResolveLocString(potion.DynamicDescription, "");
                var defensive = desc.Contains("格挡", StringComparison.Ordinal)
                                || desc.Contains("Block", StringComparison.OrdinalIgnoreCase)
                                || desc.Contains("回复", StringComparison.Ordinal)
                                || desc.Contains("治疗", StringComparison.Ordinal)
                                || desc.Contains("Heal", StringComparison.OrdinalIgnoreCase)
                                || desc.Contains("无实体", StringComparison.Ordinal)
                                || desc.Contains("Intangible", StringComparison.OrdinalIgnoreCase);
                if (!defensive)
                    continue;

                var title = PromptTextHelper.ResolveLocString(potion.Title, potion.Id.Entry);
                return new DecisionAction { Type = "use_potion", PotionName = title, Target = "" };
            }
            catch
            {
                // 单瓶药水读取失败不影响其它药水
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the target once, at validation time, and stores the creature on the action so the
    /// executor plays exactly that instance (an enemy dying mid-pass shifts the enemy list, so
    /// re-resolving the string later could land on a different creature).
    /// 校验阶段锁定目标实例；解析失败直接丢弃动作（绝不交给 AutoPlay 去随机挑一个）。
    /// </summary>
    private static TargetResolution ResolveTargetForCard(CombatState state, Player aiPlayer, CardModel card,
        DecisionAction action)
    {
        if (card.TargetType == TargetType.AnyPlayer)
        {
            var resolved = CombatTargetResolver.ResolvePlayerCard(state, aiPlayer, card, action.Target);
            action.ResolvedTarget = resolved.Creature;
            return resolved;
        }

        if (card.TargetType == TargetType.AnyEnemy)
        {
            var resolved = CombatTargetResolver.Resolve(state, aiPlayer, action.Target, TargetScope.Enemy);
            if (!resolved.IsError)
                action.ResolvedTarget = resolved.Creature;
            return resolved;
        }

        if (card.TargetType == TargetType.AnyAlly)
        {
            var resolved = CombatTargetResolver.Resolve(state, aiPlayer, action.Target, TargetScope.Ally);
            if (resolved.IsError)
                return resolved;
            if (resolved.Creature == null)
                return TargetResolution.Fail("支援牌必须写队友名或 self");
            action.ResolvedTarget = resolved.Creature;
            return resolved;
        }

        // Self / AllEnemies / ... are played with target: null (the hand UI does the same).
        action.ResolvedTarget = null;
        return TargetResolution.None;
    }

    private static TargetResolution ResolveTargetForPotion(CombatState state, Player aiPlayer, PotionModel potion,
        DecisionAction action)
    {
        if (potion.TargetType == TargetType.AnyEnemy)
        {
            var resolved = CombatTargetResolver.Resolve(state, aiPlayer, action.Target, TargetScope.Enemy);
            if (!resolved.IsError)
                action.ResolvedTarget = resolved.Creature;
            return resolved;
        }

        if (potion.TargetType == TargetType.AnyAlly)
        {
            var resolved = CombatTargetResolver.Resolve(state, aiPlayer, action.Target, TargetScope.Ally);
            if (resolved.IsError)
                return resolved;
            if (resolved.Creature == null)
                return TargetResolution.Fail("这瓶药水要指定队友");
            action.ResolvedTarget = resolved.Creature;
            return resolved;
        }

        if (potion.TargetType == TargetType.AnyPlayer)
        {
            // 0.111 potions are throwable at any player (self or a teammate), so the directive
            // "给队友用药水" arrives here as action.Target. Empty target (or a self alias) means
            // "drink it myself" — UsePotionAction already defaults a null target to the owner.
            // Singleplayer has no teammate to throw at: never fail the potion over that.
            if (string.IsNullOrWhiteSpace(action.Target) || state.Players.Count <= 1)
            {
                action.ResolvedTarget = null;
                return TargetResolution.None;
            }

            var resolved = CombatTargetResolver.Resolve(state, aiPlayer, action.Target, TargetScope.Any);
            if (resolved.IsError)
                return resolved;
            if (resolved.Creature == null || resolved.Creature == aiPlayer.Creature)
            {
                action.ResolvedTarget = null;
                return TargetResolution.None;
            }
            if (!resolved.Creature.IsPlayer)
                return TargetResolution.Fail("这瓶药水只能对玩家使用，不能对敌人使用");
            action.ResolvedTarget = resolved.Creature;
            return resolved;
        }

        // Self / AllEnemies / ... are used with target: null (the executor defaults them to the AI).
        action.ResolvedTarget = null;
        return TargetResolution.None;
    }

}
