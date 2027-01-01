using System.Text;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTakeover.AiTakeoverCode.Decision;

/// <summary>
/// SpireNet v2.2 五职业攻略知识（T1–T5 卡牌分级、选取率/AWR、条件标签）的查询与策略摘要。
/// 用于：选牌提示词与兜底、战斗手牌提示、地图精英风险评估。
/// </summary>
internal static class CardGuideService
{
    private static string NormalizeCharacter(Player? player)
    {
        var raw = player?.Character?.Id.Entry ?? "";
        if (raw.StartsWith("CHARACTER.", StringComparison.OrdinalIgnoreCase))
            raw = raw["CHARACTER.".Length..];
        return raw.ToUpperInvariant();
    }

    private static string NormalizeCardId(CardModel card)
    {
        var id = card.Id?.Entry ?? "";
        if (id.StartsWith("CARD.", StringComparison.OrdinalIgnoreCase))
            id = id["CARD.".Length..];
        return id.ToUpperInvariant();
    }

    private static string NormalizeTitle(string? title)
        => (title ?? "").Trim().TrimEnd('+').Trim();

    public static GuideCard? Get(CardModel? card)
    {
        if (card == null)
            return null;
        try
        {
            if (CardGuideData.ById.TryGetValue(NormalizeCardId(card), out var byId))
                return byId;
            var title = NormalizeTitle(card.Title ?? card.Id.Entry);
            foreach (var list in CardGuideData.ByCharacter.Values)
                foreach (var guide in list)
                    if (string.Equals(NormalizeTitle(guide.Name), title, StringComparison.OrdinalIgnoreCase))
                        return guide;
        }
        catch { }
        return null;
    }

    public static string TierLabel(int tier)
        => tier >= 1 && tier < CardGuideData.TierNames.Length ? CardGuideData.TierNames[tier] : "";

    /// <summary>单张卡的紧凑攻略标签：T级 + 选取率/AWR + 条件标签。</summary>
    public static string DescribeCard(CardModel? card)
    {
        var g = Get(card);
        if (g == null)
            return "";
        var sb = new StringBuilder();
        sb.Append($"T{g.Tier} {TierLabel(g.Tier)}");
        if (g.Pick is { } pick)
            sb.Append($" 选取{pick:0.#}%");
        if (g.Awr is { } awr)
            sb.Append($" AWR{(awr >= 0 ? "+" : "")}{awr:0.##}");
        if (!string.IsNullOrWhiteSpace(g.Tag))
            sb.Append($" 标签:{g.Tag}");
        if (!string.IsNullOrWhiteSpace(g.Note))
            sb.Append($" 备注:{Shorten(g.Note, 70)}");
        return sb.ToString();
    }

    public static string ShortHint(CardModel? card)
    {
        var g = Get(card);
        if (g == null)
            return "";
        var tag = string.IsNullOrWhiteSpace(g.Tag) ? "" : $" {g.Tag}";
        return $"T{g.Tier}{tag}";
    }

    private static string Shorten(string text, int max)
    {
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= max ? clean : clean[..max] + "…";
    }

    private static List<GuideCard> DeckGuides(Player player)
    {
        var list = new List<GuideCard>();
        var cards = player.Deck?.Cards;
        if (cards == null)
            return list;
        foreach (var card in cards)
        {
            var g = Get(card);
            if (g != null)
                list.Add(g);
        }
        return list;
    }

    /// <summary>给所有决策预置的角色攻略摘要：牌组分档统计、核心牌、避坑与升级建议。</summary>
    public static string BuildStrategySummary(Player player)
    {
        try
        {
            var ch = NormalizeCharacter(player);
            if (!CardGuideData.ByCharacter.TryGetValue(ch, out var all))
                return "";

            var charName = CardGuideData.CharacterNames.TryGetValue(ch, out var cn) ? cn : ch;
            var deckGuides = DeckGuides(player);
            var counts = new int[6];
            foreach (var g in deckGuides)
                if (g.Tier >= 1 && g.Tier <= 5) counts[g.Tier]++;

            var sb = new StringBuilder();
            sb.Append($"[SpireNet选牌攻略] {charName}｜牌组分档: T1核心{counts[1]} T2发力{counts[2]} T3打工{counts[3]} T4条件{counts[4]} T5避坑{counts[5]}");
            var key = deckGuides
                .Where(g => g.Tier is 1 or 2)
                .GroupBy(g => g.Name)
                .OrderByDescending(g => g.Max(x => x.Awr ?? 0))
                .Select(g => $"{g.Key}{string.Join("/", g.Select(x => x.Tag).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().Take(1))}")
                .Take(6)
                .ToList();
            if (key.Count > 0)
                sb.AppendLine().Append($"  核心牌: {string.Join("、", key)}");

            var trap = deckGuides.Where(g => g.Tier == 5).GroupBy(g => g.Name).Select(g => g.Key).Take(4).ToList();
            if (trap.Count > 0)
                sb.AppendLine().Append($"  牌组里的避坑牌(尽量少拿/可优先消耗或删): {string.Join("、", trap)}");

            var topT1 = all.Where(g => g.Tier == 1).OrderByDescending(g => g.Awr ?? g.Pick ?? 0).Take(5)
                .Select(g => string.IsNullOrWhiteSpace(g.Tag) ? g.Name : $"{g.Name}({g.Tag})").ToList();
            if (topT1.Count > 0)
                sb.AppendLine().Append($"  本角色T1核心: {string.Join("、", topT1)}");
            var topT5 = all.Where(g => g.Tier == 5).OrderBy(g => g.Awr ?? 0).Take(4).Select(g => g.Name).ToList();
            if (topT5.Count > 0)
                sb.AppendLine().Append($"  本角色T5避坑: {string.Join("、", topT5)}");

            var upgrade = deckGuides
                .Where(g => g.Tier is 1 or 2)
                .GroupBy(g => g.Name)
                .Select(g => g.Key)
                .Take(5)
                .ToList();
            if (upgrade.Count > 0)
                sb.AppendLine().Append($"  升级优先(T1/T2): {string.Join("、", upgrade)}");

            return sb.ToString();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>评估当前状态是否适合主动进入精英房（血量、药水、T1/T2 核心牌浓度）。</summary>
    public static (bool Ready, string Text) EvaluateEliteRisk(Player player)
    {
        try
        {
            var creature = player.Creature;
            var hp = creature?.CurrentHp ?? 0;
            var maxHp = Math.Max(1, creature?.MaxHp ?? 1);
            var hpPct = hp * 100 / maxHp;
            int potions = 0;
            try { potions = player.Potions?.Count() ?? 0; } catch { }
            var deckGuides = DeckGuides(player);
            var t1 = 0;
            var t2 = 0;
            var t5 = 0;
            foreach (var g in deckGuides)
            {
                if (g.Tier == 1) t1++;
                else if (g.Tier == 2) t2++;
                else if (g.Tier == 5) t5++;
            }

            var score = 0;
            score += hpPct >= 70 ? 1 : (hpPct >= 45 ? 0 : -1);
            score += potions >= 1 ? 1 : 0;
            score += (t1 + t2) >= 4 ? 1 : 0;
            score += t1 >= 2 ? 1 : 0;
            score += t5 > 0 ? -1 : 0;

            var ready = score >= 4;
            var reason = new List<string>();
            if (hpPct < 70) reason.Add($"血量{hpPct}%偏低");
            if (potions == 0) reason.Add("没有药水");
            if (t1 + t2 < 4) reason.Add($"核心牌仅{t1 + t2}张");
            if (t5 > 0) reason.Add($"有{t5}张避坑牌");
            var text = ready
                ? $"精英评估: 可打精英（HP{hpPct}% 药水{potions} T1/T2共{t1 + t2}张）"
                : $"精英评估: 风险高（HP{hpPct}% 药水{potions} T1核心{t1} T2发力{t2}；{string.Join("，", reason)}）——除非奖励关键，否则优先绕开精英";
            return (ready, text);
        }
        catch
        {
            return (false, "");
        }
    }

    public static bool IsEliteReady(Player player) => EvaluateEliteRisk(player).Ready;
}
