using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;

namespace AiTakeover.AiTakeoverCode.Decision;

/// <summary>
/// 把商店条目格式化为给模型看的紧凑文本。原实现位于 OutOfCombatExecutor（AI 座位专用执行器），
/// 删除 AI 座位后只保留这一份纯格式化逻辑，供单人/多人托管的商店决策复用。
/// </summary>
internal static class ShopDecisionFormatter
{
    /// <summary>Format a shop entry into a compact human-readable string for the AI prompt.</summary>
    internal static ShopDecisionEntry CreateShopDecisionEntry(MerchantEntry e)
    {
        var price = $"[{e.Cost}金]";
        if (e is MerchantCardEntry cardEntry)
        {
            var card = cardEntry.CreationResult?.Card;
            var cardName = card?.Title ?? "?";
            // Include energy cost (and starlight cost if applicable)
            var costInfo = "";
            try
            {
                if (card != null)
                {
                    var energyCost = PromptTextHelper.ResolveEnergyCost(card);
                    var starCost = Math.Max(0, card.GetStarCostWithModifiers());
                    costInfo = starCost > 0 ? $"({energyCost}费/{starCost}辉星)" : $"({energyCost}费)";
                }
            }
            catch { }
            // Include card description for informed decisions
            string? cardDesc = null;
            try
            {
                if (card != null)
                {
                    cardDesc = PromptTextHelper.GetCardDescriptionText(card, MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand);
                    cardDesc = CleanDescription(cardDesc);
                    if (cardDesc != null && cardDesc.Length > 80) cardDesc = cardDesc[..80] + "...";
                }
            }
            catch { }
            var descPart = cardDesc != null ? $" — {cardDesc}" : "";
            return new ShopDecisionEntry
            {
                DisplayText = $"{price} 卡牌:{cardName}{costInfo}{descPart}",
                Card = card,
                ModifyingRelics = cardEntry.CreationResult != null
                    ? cardEntry.CreationResult.ModifyingRelics.ToList()
                    : new List<RelicModel>()
            };
        }
        if (e is MerchantRelicEntry relicEntry)
        {
            var model = relicEntry.Model;
            var relicName = SafeLocText(model?.Title);
            var relicId = model?.Id.Entry ?? "?";
            if (relicName == "?" || relicName == relicId) relicName = relicId;
            string relicDesc = "?";
            try { relicDesc = SafeLocText(model?.DynamicDescription); }
            catch { /* DynamicVars may fail for AI, fall back to name only */ }
            relicDesc = CleanDescription(relicDesc);
            var descPart = relicDesc.Length > 0 ? $" — {relicDesc}" : "";
            if (descPart.Length > 80) descPart = descPart[..80] + "...";
            return new ShopDecisionEntry
            {
                DisplayText = $"{price} 遗物:{relicName}{descPart}",
                Relic = model
            };
        }
        if (e is MerchantPotionEntry potionEntry)
        {
            var model = potionEntry.Model;
            var potionName = SafeLocText(model?.Title);
            var potionId = model?.Id.Entry ?? "?";
            if (potionName == "?" || potionName == potionId) potionName = potionId;
            string potionDesc = "?";
            try { potionDesc = SafeLocText(model?.DynamicDescription); }
            catch { /* DynamicVars may fail for AI */ }
            potionDesc = CleanDescription(potionDesc);
            var descPart = potionDesc.Length > 0 ? $" — {potionDesc}" : "";
            if (descPart.Length > 80) descPart = descPart[..80] + "...";
            return new ShopDecisionEntry
            {
                DisplayText = $"{price} 药水:{potionName}{descPart}",
                Potion = model
            };
        }
        if (e is MerchantCardRemovalEntry)
        {
            return new ShopDecisionEntry
            {
                DisplayText = $"{price} 删牌",
                IsCardRemoval = true
            };
        }

        return new ShopDecisionEntry
        {
            DisplayText = $"{price} {e.GetType().Name}"
        };
    }

    /// <summary>Resolve shop text for prompts, preferring formatted text with concrete values.</summary>
    private static string SafeLocText(LocString? loc)
    {
        return PromptTextHelper.ResolveLocString(loc);
    }

    /// <summary>
    /// Clean a description string for AI prompt use:
    /// strips BBCode tags, Godot resource paths, unresolved placeholders, and collapses whitespace.
    /// </summary>
    private static string CleanDescription(string? raw)
    {
        var s = PromptTextHelper.CleanText(raw);
        if (s.Length == 0) return "";
        // Strip unresolved SmartFormat placeholders (e.g. {Amount:cond:...})
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\{[^}]+\}", "");
        return s.Trim();
    }
}
