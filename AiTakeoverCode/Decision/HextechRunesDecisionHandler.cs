using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTakeover.AiTakeoverCode.Decision;

/// <summary>
/// 海克斯符文（HextechRunes / ARAM: Mayhem）集成里与决策相关的纯逻辑：
/// 把候选符文转成提示词选项，以及模型不可用时的确定性启发式兜底。
///
/// 原实现还包含“替 AI 座位应答 Hextech 的多人选择等待”的反射补丁（HextechRunesPatch）——
/// 删掉 AI 座位后不再需要：托管模式下用的是本地玩家自己的选择界面（快照 phase=rune_select）。
/// </summary>
public static class HextechRunesDecisionHandler
{
    /// <summary>Converts rune models into prompt options (localized title + cleaned description).</summary>
    public static List<RuneOptionInfo> ExtractOptions(IReadOnlyList<RelicModel> relics)
    {
        var options = new List<RuneOptionInfo>(relics.Count);
        for (int i = 0; i < relics.Count; i++)
        {
            var relic = relics[i];
            options.Add(new RuneOptionInfo
            {
                Index = i,
                Name = PromptTextHelper.ResolveLocString(relic.Title),
                Description = CleanDescription(PromptTextHelper.ResolveLocString(relic.DynamicDescription)),
                RelicId = (relic.CanonicalInstance?.Id ?? relic.Id).Entry
            });
        }

        return options;
    }

    /// <summary>
    /// Heuristic fallback (deterministic): character-pool match and rarity keywords first, then the
    /// lexicographically smallest relic id so repeated calls agree.
    /// </summary>
    public static int PickHeuristicFallback(Player aiPlayer, List<RuneOptionInfo> options)
    {
        if (options == null || options.Count == 0) return -1;

        int best = 0;
        int bestScore = int.MinValue;
        string bestId = "";

        for (int i = 0; i < options.Count; i++)
        {
            int score = ScoreOption(aiPlayer, options[i]);
            string id = options[i].RelicId ?? "";
            if (score > bestScore
                || (score == bestScore && string.CompareOrdinal(id, bestId) < 0))
            {
                bestScore = score;
                best = i;
                bestId = id;
            }
        }

        MainFile.Logger.Info($"[HextechRunes] 启发式选择 index={best} name={options[best].Name} score={bestScore}");
        return best;
    }

    private static int ScoreOption(Player aiPlayer, RuneOptionInfo option)
    {
        int score = 0;
        var name = (option.Name ?? "").ToLowerInvariant();
        var id = (option.RelicId ?? "").ToLowerInvariant();
        var desc = (option.Description ?? "").ToLowerInvariant();

        var charName = (aiPlayer.Character?.Id.Entry ?? "").ToLowerInvariant();
        if (!string.IsNullOrEmpty(charName) && (name.Contains(charName) || id.Contains(charName)))
            score += 10;

        if (desc.Contains("rare") || desc.Contains("gold") || desc.Contains("legendary")
            || desc.Contains("稀有") || desc.Contains("棱彩") || desc.Contains("黄金"))
            score += 5;

        return score;
    }

    private static string CleanDescription(string desc)
    {
        if (string.IsNullOrEmpty(desc)) return "";
        desc = Regex.Replace(desc, @"\[.*?\]", "");
        desc = Regex.Replace(desc, @"res://\S+", "");
        return desc.Trim();
    }
}

public class RuneOptionInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string RelicId { get; set; } = "";
}

public class MonsterHexInfo
{
    public string KindName { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsRemoved { get; set; }
}
