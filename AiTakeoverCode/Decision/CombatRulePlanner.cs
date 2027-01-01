using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;

namespace AiTakeover.AiTakeoverCode.Decision;

/// <summary>
/// 确定性战斗兜底规划器：模型超时/报错时的「规则大脑」，按战斗提示词的同一套优先级出牌。
///
/// 规则（与系统提示里的【战斗决策规则】一致）：
/// 1. 先用程序算好的来袭伤害 / 当前格挡 / 缺口；
/// 2. 普通战斗争取零伤：能击杀攻击者（斩杀线）→ 用格挡/虚弱补足缺口 → 药水（由调用方处理）；
/// 3. 缺口补不上时最小化掉血，优先杀来袭伤害最高的敌人；
/// 4. 铺垫牌（能量/抽牌/易伤/力量能力）先出，攻击牌其次（先易伤后输出），格挡补足后再出，X 费/低收益牌最后；
/// 5. 每出一张牌都按剩余能量与剩余敌人重新评估；
/// 6. 伤害按「基础+力量」再乘易伤（×1.5 向下取整）折算；格挡按自身脆弱（×0.75 向下取整）折算；
/// 7. 易伤牌的评分按「它能让手里其余攻击牌多打多少伤害」计算，保证先挂易伤再输出；
/// 8. 药水由调用方处理（单人/多人兜底在致死或低血线时自动喝防御/治疗药水）。
/// 输入既可以从实时游戏状态构建（单人兜底），也可以从 Agent 快照构建（多人托管兜底）。
/// </summary>
internal static class CombatRulePlanner
{
    // ---- 输入模型 -----------------------------------------------------------------------

    internal sealed class CardInfo
    {
        public int Index;
        public string Name = "";
        public int Cost;
        public int StarCost;
        public string Type = "";
        public string TargetType = "";
        public bool Playable = true;
        public bool NeedsTarget;
        public string Description = "";
    }

    internal sealed class EnemyInfo
    {
        public int Index;
        public string Name = "";
        public int Hp;
        public int MaxHp;
        public int Block;
        public bool Alive = true;
        public int Incoming;
        /// <summary>目标当前是否处于易伤（受到的伤害 +50%）。</summary>
        public bool Vulnerable;
    }

    internal sealed class CombatInfo
    {
        public int Hp;
        public int MaxHp;
        public int Block;
        public int Energy;
        public int Stars;
        public int Incoming;
        /// <summary>自身是否处于脆弱（获得的格挡 -25%）。</summary>
        public bool SelfFrail;
        public List<CardInfo> Hand = new();
        public List<EnemyInfo> Enemies = new();
    }

    /// <summary>规划出的一步：打出手牌中 <see cref="CardIndex"/>，目标为敌人列表中的 <see cref="TargetIndex"/>（-1 表示无目标）。</summary>
    internal readonly record struct PlannedPlay(int CardIndex, int TargetIndex);

    // ---- 输入构建 -----------------------------------------------------------------------

    /// <summary>从实时游戏状态构建输入（单人托管的规则兜底）。</summary>
    public static CombatInfo FromLive(Player aiPlayer, CombatState state, PlayerCombatState combat)
    {
        var info = new CombatInfo
        {
            Hp = aiPlayer.Creature?.CurrentHp ?? 0,
            MaxHp = aiPlayer.Creature?.MaxHp ?? 0,
            Block = aiPlayer.Creature?.Block ?? 0,
            Energy = combat.Energy,
            Stars = combat.Stars,
            SelfFrail = HasPower(aiPlayer.Creature, "FRAIL_POWER")
        };

        var hand = combat.Hand?.Cards;
        if (hand != null)
        {
            for (var i = 0; i < hand.Count; i++)
            {
                var card = hand[i];
                var desc = PromptTextHelper.ResolveCardDescription(card, PileType.Hand, "");
                info.Hand.Add(new CardInfo
                {
                    Index = i,
                    Name = card.Title ?? card.Id.Entry,
                    Cost = PromptTextHelper.ResolveEnergyCost(card),
                    StarCost = Math.Max(0, card.GetStarCostWithModifiers()),
                    Type = card.Type.ToString(),
                    TargetType = card.TargetType.ToString(),
                    Playable = !card.Keywords.Contains(CardKeyword.Unplayable),
                    NeedsTarget = card.TargetType is TargetType.AnyEnemy or TargetType.AnyPlayer
                        or TargetType.AnyAlly or TargetType.Osty,
                    Description = PromptTextHelper.CleanText(desc)
                });
            }
        }

        var (incoming, sources) = ContextBuilder.ComputeIncomingDamage(state);
        info.Incoming = incoming;
        var byIndex = sources.ToDictionary(s => s.Index, s => s.Damage);

        var enemies = state.Enemies ?? Array.Empty<Creature>();
        for (var i = 0; i < enemies.Count; i++)
        {
            // 与敌人行的 [#n] 索引保持一致：索引即 CombatState.Enemies 的下标。
            var enemy = enemies[i];
            info.Enemies.Add(new EnemyInfo
            {
                Index = i,
                Name = enemy.Name,
                Hp = enemy.CurrentHp,
                MaxHp = enemy.MaxHp,
                Block = enemy.Block,
                Alive = enemy.IsAlive,
                Incoming = byIndex.TryGetValue(i, out var dmg) ? dmg : 0,
                Vulnerable = HasPower(enemy, "VULNERABLE_POWER")
            });
        }

        return info;
    }

    /// <summary> creatures 身上是否有指定 id 的可用状态（如 FRAIL_POWER / VULNERABLE_POWER）。</summary>
    private static bool HasPower(Creature? creature, string powerId)
    {
        try
        {
            var powers = creature?.Powers;
            if (powers == null)
                return false;
            foreach (var power in powers)
            {
                if (power.Amount > 0 && power.Id.Entry.Equals(powerId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>从多人托管的快照 combat 段构建输入（字段名与 AgentSnapshotBuilder 一致）。</summary>
    public static CombatInfo FromSnapshot(JsonObject combat)
    {
        var info = new CombatInfo();

        if (combat["player"] is JsonObject player)
        {
            info.Hp = ReadInt(player, "hp");
            info.MaxHp = ReadInt(player, "max_hp");
            info.Block = ReadInt(player, "block");
            info.Energy = ReadInt(player, "energy");
            info.Stars = ReadInt(player, "stars");
            info.SelfFrail = HasFrailInPowers(player["powers"]);
        }

        if (combat["threat"] is JsonObject threat)
        {
            info.Incoming = ReadInt(threat, "incoming");
        }

        if (combat["hand"] is JsonArray hand)
        {
            foreach (var node in hand)
            {
                if (node is not JsonObject card)
                    continue;
                info.Hand.Add(new CardInfo
                {
                    Index = ReadInt(card, "index"),
                    Name = card["name"]?.GetValue<string>() ?? "",
                    Cost = ReadInt(card, "cost"),
                    StarCost = ReadInt(card, "star_cost"),
                    Type = card["type"]?.GetValue<string>() ?? "",
                    TargetType = card["target_type"]?.GetValue<string>() ?? "",
                    Playable = card["playable"]?.GetValue<bool>() == true,
                    NeedsTarget = card["needs_target"]?.GetValue<bool>() == true,
                    Description = card["description"]?.GetValue<string>() ?? ""
                });
            }
        }

        var enemyList = new List<EnemyInfo>();
        if (combat["enemies"] is JsonArray enemies)
        {
            foreach (var node in enemies)
            {
                if (node is not JsonObject enemy)
                    continue;
                enemyList.Add(new EnemyInfo
                {
                    Index = ReadInt(enemy, "index"),
                    Name = enemy["name"]?.GetValue<string>() ?? "",
                    Hp = ReadInt(enemy, "hp"),
                    MaxHp = ReadInt(enemy, "max_hp"),
                    Block = ReadInt(enemy, "block"),
                    Alive = enemy["alive"]?.GetValue<bool>() == true,
                    Incoming = 0,
                    Vulnerable = HasVulnerableInPowers(enemy["powers"])
                });
            }
        }

        // 每个敌人的贡献来自 threat.sources（形如 "#0"）。
        if (combat["threat"] is JsonObject threatObj && threatObj["sources"] is JsonArray sources)
        {
            foreach (var node in sources)
            {
                if (node is not JsonObject src)
                    continue;
                var key = src["enemy"]?.GetValue<string>() ?? "";
                var indexText = key.TrimStart('#');
                if (!int.TryParse(indexText, out var idx))
                    continue;
                var target = enemyList.FirstOrDefault(e => e.Index == idx);
                if (target != null)
                    target.Incoming += ReadInt(src, "damage");
            }
        }

        info.Enemies = enemyList;
        return info;
    }

    private static int ReadInt(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue value && value.TryGetValue<int>(out var result))
            return result;
        return 0;
    }

    /// <summary>快照 powers 数组（[{name,id,amount}]）里是否有易伤。</summary>
    private static bool HasVulnerableInPowers(JsonNode? powersNode) =>
        HasPowerEntryById(powersNode, "VULNERABLE_POWER");

    /// <summary>快照 powers 数组里是否有脆弱。</summary>
    private static bool HasFrailInPowers(JsonNode? powersNode) =>
        HasPowerEntryById(powersNode, "FRAIL_POWER");

    private static bool HasPowerEntryById(JsonNode? powersNode, string powerId)
    {
        if (powersNode is not JsonArray array)
            return false;
        foreach (var node in array)
        {
            if (node is not JsonObject entry)
                continue;
            var id = entry["id"]?.GetValue<string>();
            var amount = entry["amount"] is JsonValue v && v.TryGetValue<int>(out var a) ? a : 0;
            if (amount > 0 && id != null && id.Equals(powerId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // ---- 卡牌数值估算 -------------------------------------------------------------------

    private static readonly Regex DamageZh = new(@"造成\s*(\d+)\s*点伤害(?:\s*(\d+)\s*次)?", RegexOptions.Compiled);
    private static readonly Regex DamageEn = new(@"[Dd]eal\s+(\d+)\s+damage(?:\s+(\d+)\s+times)?", RegexOptions.Compiled);
    private static readonly Regex BlockZh = new(@"获得\s*(\d+)\s*点格挡", RegexOptions.Compiled);
    private static readonly Regex BlockEn = new(@"[Gg]ain\s+(\d+)\s+[Bb]lock", RegexOptions.Compiled);
    private static readonly Regex EnergyZh = new(@"获得\s*(\d+)\s*点能量", RegexOptions.Compiled);
    private static readonly Regex EnergyEn = new(@"[Gg]ain\s+(\d+)\s+[Ee]nergy", RegexOptions.Compiled);
    private static readonly Regex DrawZh = new(@"抽\s*(\d+)\s*张牌", RegexOptions.Compiled);
    private static readonly Regex DrawEn = new(@"[Dd]raw\s+(\d+)\s+card", RegexOptions.Compiled);
    private static readonly Regex StrengthZh = new(@"获得\s*(\d+)\s*点力量", RegexOptions.Compiled);
    private static readonly Regex StrengthEn = new(@"[Gg]ain\s+(\d+)\s+Strength", RegexOptions.Compiled);
    private static readonly Regex SummonZh = new(@"召唤\s*(\d+)", RegexOptions.Compiled);
    private static readonly Regex SummonEn = new(@"Summon\s+(\d+)", RegexOptions.Compiled);

    private sealed class CardFeatures
    {
        public int Damage;
        public int Block;
        public int EnergyGain;
        public int Draw;
        public int StrengthGain;
        /// <summary>「召唤X」给奥斯提（手）增加的生命池：存活时等于额外承伤护盾。</summary>
        public int Summon;
        public bool AppliesWeak;
        public bool AppliesVulnerable;
        public bool Aoe;
    }

    private static CardFeatures Analyze(CardInfo card)
    {
        var desc = card.Description ?? "";
        var f = new CardFeatures();

        foreach (Match m in DamageZh.Matches(desc))
            f.Damage += ParseTimes(m);
        foreach (Match m in DamageEn.Matches(desc))
            f.Damage += ParseTimes(m);
        foreach (Match m in BlockZh.Matches(desc))
            f.Block += ParseInt(m, 1);
        foreach (Match m in BlockEn.Matches(desc))
            f.Block += ParseInt(m, 1);
        foreach (Match m in EnergyZh.Matches(desc))
            f.EnergyGain += ParseInt(m, 1);
        foreach (Match m in EnergyEn.Matches(desc))
            f.EnergyGain += ParseInt(m, 1);
        foreach (Match m in DrawZh.Matches(desc))
            f.Draw += ParseInt(m, 1);
        foreach (Match m in DrawEn.Matches(desc))
            f.Draw += ParseInt(m, 1);
        foreach (Match m in StrengthZh.Matches(desc))
            f.StrengthGain += ParseInt(m, 1);
        foreach (Match m in StrengthEn.Matches(desc))
            f.StrengthGain += ParseInt(m, 1);
        foreach (Match m in SummonZh.Matches(desc))
            f.Summon += ParseInt(m, 1);
        foreach (Match m in SummonEn.Matches(desc))
            f.Summon += ParseInt(m, 1);

        f.AppliesWeak = desc.Contains("虚弱", StringComparison.Ordinal)
                        || desc.Contains("Weak", StringComparison.OrdinalIgnoreCase);
        f.AppliesVulnerable = desc.Contains("易伤", StringComparison.Ordinal)
                              || desc.Contains("Vulnerable", StringComparison.OrdinalIgnoreCase);
        f.Aoe = (desc.Contains("所有敌人", StringComparison.Ordinal)
                 || desc.Contains("ALL enemies", StringComparison.OrdinalIgnoreCase))
                && f.Damage > 0;
        return f;
    }

    private static int ParseInt(Match m, int group)
        => m.Groups[group].Success && int.TryParse(m.Groups[group].Value, out var value) ? value : 0;

    private static int ParseTimes(Match m)
    {
        var single = ParseInt(m, 1);
        if (single <= 0)
            return 0;
        var times = m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var t) ? Math.Max(1, t) : 1;
        return single * times;
    }

    private static bool IsEnemyTargetCard(CardInfo card)
        => card.TargetType.Equals("AnyEnemy", StringComparison.OrdinalIgnoreCase)
           || card.TargetType.Equals("Osty", StringComparison.OrdinalIgnoreCase)
           || (string.IsNullOrEmpty(card.TargetType)
               && card.Type.Equals("Attack", StringComparison.OrdinalIgnoreCase)
               && card.NeedsTarget);

    private static bool IsAllyTargetCard(CardInfo card)
        => card.TargetType.Equals("AnyPlayer", StringComparison.OrdinalIgnoreCase)
           || card.TargetType.Equals("AnyAlly", StringComparison.OrdinalIgnoreCase);

    // ---- 规划 ---------------------------------------------------------------------------

    private sealed class EnemyState
    {
        public EnemyInfo Info;
        public bool Alive;
        public int Hp;
        public int Block;
        public int Incoming;
        public bool Weakened;
        public bool Vulnerable;

        public EnemyState(EnemyInfo info)
        {
            Info = info;
            Alive = info.Alive;
            Hp = info.Hp;
            Block = info.Block;
            Incoming = info.Alive ? info.Incoming : 0;
            Vulnerable = info.Vulnerable;
        }

        public int EffectiveHp => Hp + Block;
    }

    /// <summary>实际伤害 =（基础伤害 + 力量）× 易伤（+50% 向下取整）。</summary>
    private static int EffectiveDamage(int baseDamage, int strength, bool vulnerable)
    {
        var damage = baseDamage + strength;
        if (damage <= 0)
            return 0;
        return vulnerable ? damage * 3 / 2 : damage;
    }

    /// <summary>实际格挡 = 格挡 × 脆弱（-25% 向下取整）。</summary>
    private static int EffectiveBlock(int block, bool selfFrail)
        => block <= 0 ? 0 : (selfFrail ? block * 3 / 4 : block);

    /// <summary>按提示词的优先级，规划本回合剩余能量的出牌顺序（不修改游戏状态）。</summary>
    public static List<PlannedPlay> Plan(CombatInfo input)
    {
        var plans = new List<PlannedPlay>();
        if (input == null || input.Hand.Count == 0)
            return plans;

        var energy = input.Energy;
        var stars = input.Stars;
        var block = input.Block;
        var strength = 0;
        var enemies = input.Enemies.Select(e => new EnemyState(e)).ToList();
        var hand = input.Hand.ToList();

        int Gap() => Math.Max(0, enemies.Where(e => e.Alive).Sum(e => e.Incoming) - block);

        for (var guard = 0; guard < 25; guard++)
        {
            var affordable = hand
                .Where(c => c.Playable && c.Cost <= energy && c.StarCost <= stars)
                .ToList();
            if (affordable.Count == 0)
                break;

            var gap = Gap();
            CardInfo? bestCard = null;
            CardFeatures? bestFeatures = null;
            var bestTarget = -1;
            var bestScore = double.NegativeInfinity;

            foreach (var card in affordable)
            {
                var f = Analyze(card);
                if (!TryPickTarget(card, f, enemies, gap, strength, out var targetIdx))
                    continue;

                var score = ScoreCard(card, f, targetIdx, enemies, gap, strength, input.SelfFrail, hand);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestCard = card;
                    bestFeatures = f;
                    bestTarget = targetIdx;
                }
            }

            // 没有任何正收益的动作就停手（例如只剩需要目标但敌人已全灭的牌）。
            if (bestCard == null || bestFeatures == null || bestScore <= 0)
                break;

            plans.Add(new PlannedPlay(bestCard.Index, bestTarget));

            // 模拟出牌后的局面，用于下一次评估。
            energy -= bestCard.Cost;
            stars -= bestCard.StarCost;
            hand.Remove(bestCard);

            // 力量/易伤等增益先结算，后续攻击牌按新数值评估（先铺垫后输出的依据）。
            if (bestFeatures.StrengthGain > 0)
                strength += bestFeatures.StrengthGain;

            if (bestFeatures.Block > 0)
                block += EffectiveBlock(bestFeatures.Block, input.SelfFrail);
            // 召唤X给奥斯提加的生命池，同样能顶住本回合未格挡伤害（近似按格挡计入）。
            if (bestFeatures.Summon > 0)
                block += bestFeatures.Summon;

            if (bestFeatures.Damage > 0)
            {
                if (bestFeatures.Aoe)
                {
                    foreach (var enemy in enemies.Where(e => e.Alive))
                        ApplyDamage(enemy, EffectiveDamage(bestFeatures.Damage, strength, enemy.Vulnerable));
                }
                else if (bestTarget >= 0 && bestTarget < enemies.Count)
                {
                    ApplyDamage(enemies[bestTarget], EffectiveDamage(bestFeatures.Damage, strength, enemies[bestTarget].Vulnerable));
                }
            }

            if (bestTarget >= 0 && bestTarget < enemies.Count)
            {
                var target = enemies[bestTarget];
                // 虚弱：来袭伤害按 25% 削减（重复施加同一敌人只算一次）。
                if (bestFeatures.AppliesWeak && target.Alive && target.Incoming > 0 && !target.Weakened)
                {
                    target.Incoming = target.Incoming * 3 / 4;
                    target.Weakened = true;
                }
                // 易伤：目标受到的伤害 +50%，后续攻击牌按新状态评估。
                if (bestFeatures.AppliesVulnerable && target.Alive)
                    target.Vulnerable = true;
            }
        }

        return plans;
    }

    private static void ApplyDamage(EnemyState enemy, int damage)
    {
        if (!enemy.Alive || damage <= 0)
            return;
        var absorbed = Math.Min(enemy.Block, damage);
        enemy.Block -= absorbed;
        damage -= absorbed;
        enemy.Hp -= damage;
        if (enemy.Hp <= 0)
        {
            enemy.Alive = false;
            enemy.Incoming = 0;
        }
    }

    /// <summary>
    /// 给一张牌选目标：单体攻击优先能斩杀的目标（存活且血量+格挡 ≤ 实际伤害，含力量/易伤折算），
    /// 其次来袭伤害最高（并列取血量最低）；减益/虚弱牌优先选来袭伤害最高、其次血量最高。
    /// </summary>
    private static bool TryPickTarget(CardInfo card, CardFeatures f, List<EnemyState> enemies, int gap, int strength, out int targetIdx)
    {
        targetIdx = -1;

        var needsEnemyTarget = IsEnemyTargetCard(card) && (card.NeedsTarget || card.Type.Equals("Attack", StringComparison.OrdinalIgnoreCase));
        if (IsAllyTargetCard(card))
            return true; // 支援牌目标留空，执行器按原逻辑选择（通常是自己/血量最低队友）

        if (!needsEnemyTarget)
            return true;

        var alive = enemies.Where(e => e.Alive).ToList();
        if (alive.Count == 0)
            return false;

        if (f.Damage > 0)
        {
            var killable = alive
                .Where(e => EffectiveDamage(f.Damage, strength, e.Vulnerable) >= e.EffectiveHp)
                .OrderByDescending(e => e.Incoming)
                .ThenBy(e => e.EffectiveHp)
                .FirstOrDefault();
            if (killable != null)
            {
                targetIdx = killable.Info.Index;
                return true;
            }
        }

        EnemyState? pick;
        if (f.AppliesWeak && gap > 0)
        {
            pick = alive.OrderByDescending(e => e.Incoming).ThenBy(e => e.EffectiveHp).First();
        }
        else if (f.Damage <= 0 && f.AppliesVulnerable)
        {
            pick = alive.OrderByDescending(e => e.Incoming).ThenByDescending(e => e.EffectiveHp).First();
        }
        else
        {
            pick = alive.OrderByDescending(e => e.Incoming).ThenBy(e => e.EffectiveHp).First();
        }

        targetIdx = pick.Info.Index;
        return true;
    }

    private static double ScoreCard(
        CardInfo card, CardFeatures f, int targetIdx, List<EnemyState> enemies, int gap,
        int strength, bool selfFrail, List<CardInfo> hand)
    {
        double score = 2; // 任意能打出的牌至少有基础收益，避免明明能出牌却直接结束回合

        var isAttack = card.Type.Equals("Attack", StringComparison.OrdinalIgnoreCase);
        var isPower = card.Type.Equals("Power", StringComparison.OrdinalIgnoreCase);

        // 1. 斩杀优先：击杀攻击者会把它本回合的伤害从缺口里扣掉（按力量/易伤折算后的实际伤害判断）。
        if (f.Damage > 0 && targetIdx >= 0 && targetIdx < enemies.Count)
        {
            var target = enemies[targetIdx];
            if (target.Alive && EffectiveDamage(f.Damage, strength, target.Vulnerable) >= target.EffectiveHp)
                score += 500 + 50 * target.Incoming;
        }
        else if (f.Aoe)
        {
            foreach (var enemy in enemies.Where(e => e.Alive
                     && EffectiveDamage(f.Damage, strength, e.Vulnerable) >= e.EffectiveHp))
                score += 400 + 50 * enemy.Incoming;
        }

        // 2. 有掉血缺口时：格挡/虚弱按「实际能补上的缺口」计分（自身脆弱会折损格挡），补满优先。
        var effectiveBlock = EffectiveBlock(f.Block, selfFrail);
        if (gap > 0)
        {
            if (effectiveBlock > 0)
                score += Math.Min(effectiveBlock, gap) * 40.0;
            if (f.Summon > 0)
                score += Math.Min(f.Summon, gap) * 32.0; // 奥斯提能当盾：召唤X≈护盾/血池
            if (f.AppliesWeak && targetIdx >= 0 && targetIdx < enemies.Count)
            {
                var target = enemies[targetIdx];
                if (target.Alive && target.Incoming > 0 && !target.Weakened)
                    score += Math.Min(Math.Max(1, target.Incoming / 4), gap) * 30.0;
            }
        }
        else if (effectiveBlock > 0 || f.Summon > 0)
        {
            // 缺口已经是 0 时格挡价值很低（提示词：不要白堆格挡）；奥斯提血量储备略高于格挡。
            score += effectiveBlock * 1.0 + f.Summon * 2.0;
        }

        // 3. 铺垫牌：能量/抽牌/易伤/力量/能力。
        if (f.EnergyGain > 0)
            score += 80 + f.EnergyGain * 10;
        if (f.Draw > 0)
            score += 50 + f.Draw * 5;
        // 易伤：按「它能让手里其余攻击牌多打多少伤害」计分，保证先挂易伤再输出（与成功决策的顺序一致）。
        if (f.AppliesVulnerable && targetIdx >= 0 && targetIdx < enemies.Count && enemies[targetIdx].Alive
            && !enemies[targetIdx].Vulnerable)
        {
            var extraDamage = 0;
            foreach (var other in hand)
            {
                if (other.Index == card.Index)
                    continue;
                var otherF = Analyze(other);
                if (otherF.Damage > 0)
                    extraDamage += Math.Min(30, otherF.Damage / 2);
            }
            score += 60 + Math.Min(150, extraDamage);
        }
        if (f.StrengthGain > 0)
            score += f.StrengthGain * 30.0;
        if (f.AppliesWeak && gap == 0)
            score += 20;
        if (isPower)
            score += 55 + f.Block * 15;

        // 4. 攻击：按力量/易伤折算后的实际伤害计分。
        if (isAttack)
        {
            var dealt = targetIdx >= 0 && targetIdx < enemies.Count && enemies[targetIdx].Alive
                ? EffectiveDamage(f.Damage, strength, enemies[targetIdx].Vulnerable)
                : EffectiveDamage(f.Damage, strength, false);
            score += dealt * 10.0 + (dealt == 0 ? 3 : 0);
        }

        // 5. 同分时更便宜的牌优先（省能量给后续牌）。
        score += Math.Max(0, 6 - card.Cost);

        return score;
    }
}
