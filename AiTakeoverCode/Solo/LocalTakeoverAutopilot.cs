using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using AiTakeover.AiTakeoverCode.Agent;
using AiTakeover.AiTakeoverCode.Backend;
using AiTakeover.AiTakeoverCode.Compat;
using AiTakeover.AiTakeoverCode.Decision;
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
///   报错或返回无法执行时用规则兜底（第一张能打的牌 / 结束回合 / 选第一个选项），保证不卡队友。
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

        var call = await AskModelAsync(snap, ct);
        bool executed = false;
        if (call is { } modelCall)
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
                MainFile.Logger.Warn($"[Takeover] 模型动作失败 [{modelCall.Call}]: {result.Detail}");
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
            // 同一个快照 token 只执行一次；局面变了（token 变）才会再决策。
            _lastToken = snap.Token;
            Volatile.Write(ref _retryAfterTicks, 0);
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

    // ---- 模型决策 -----------------------------------------------------------------------

    private static async Task<AgentCall?> AskModelAsync(AgentSnapshot snap, CancellationToken ct)
    {
        var manager = AiTakeoverManager.Instance;
        if (manager == null)
            return null;

        var settings = AiSettingsStore.Current;
        int timeoutMs = snap.Phase == "combat"
            ? Math.Clamp(settings.DecisionTimeoutMs, 3000, 60000)
            : Math.Clamp(settings.NonCombatDecisionTimeoutMs, 3000, 60000);

        var request = new AiRequest
        {
            SystemPrompt = BuildSystemPrompt(),
            UserPrompt = BuildUserPrompt(snap),
            Type = AiRequestType.Decision,
            MaxTokens = 500,
            Temperature = 0.2f,
            EnableJsonMode = true
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);

        try
        {
            var response = await manager.BackendManager.SendAsync(request, timeout.Token);
            if (!response.IsSuccess)
            {
                MainFile.Logger.Warn($"[Takeover] 模型返回失败: {response.ErrorMessage}");
                return null;
            }

            var call = ParseModelCall(response.Content);
            if (call == null)
                MainFile.Logger.Warn($"[Takeover] 无法解析模型动作: {Truncate(response.Content, 200)}");
            return call;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            MainFile.Logger.Info($"[Takeover] 模型超时（{timeoutMs}ms），走兜底");
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Takeover] 模型请求异常: {ex.Message}");
            return null;
        }
    }

    private static string BuildSystemPrompt() =>
        "你在代替玩家操作《杀戮尖塔 2》(Slay the Spire 2) 的多人对局。每回合你会收到一份游戏状态 JSON。\n"
        + "你必须只输出一个 JSON 对象，格式：{\"call\": \"<工具名>\", \"args\": {...}}\n"
        + "可用工具：\n"
        + "- sts2_play_card {\"card\": \"<options 里的手牌 index 或卡名>\", \"target\": \"<敌人 #索引 或名称>\"}（需要目标时才给 target）\n"
        + "- sts2_play_cards {\"cards\": [{\"card\": \"...\", \"target\": \"...\"}]}（按顺序一次打多张）\n"
        + "- sts2_use_potion {\"potion\": \"<药水索引或名称>\", \"target\": \"...\"}（可选）\n"
        + "- sts2_end_turn {}\n"
        + "- sts2_choose {\"index\": <options 里的 index>}（地图/奖励/选牌/遗物/篝火/商店/事件/选目标 单选）\n"
        + "- sts2_select_cards {\"indices\": [<options 里的 index>...]}（phase=card_select 时用，数量满足范围）\n"
        + "- sts2_proceed {}\n"
        + "规则：\n"
        + "- options[].index 是唯一可用的索引；combat 阶段用 combat.hand / combat.enemies 的信息。\n"
        + "- 非战斗阶段（phase != combat）：按 options 选最合理的一项（奖励/事件/商店/篝火/地图等），没有选项才 sts2_proceed。\n"
        + "- 战斗规则（phase=combat 时按下述优先级；数字用 combat.threat 与 combat.enemies[].intent 里的值，不要自己重算）：\n"
        + "  1) combat.threat 给出本回合来袭伤害合计 incoming、当前格挡 block、还差多少要挡 gap、以及每个敌人的贡献 sources；gap=0 表示可以零伤。\n"
        + "  2) 普通战斗默认争取零伤：先看能否本回合击杀攻击者（可造成总伤害 ≥ 其 hp+block，击杀后它的伤害从缺口扣除，优先杀伤害最高/会成长的），"
        + "挡不住的部分用格挡牌补足缺口，或用虚弱等减伤牌，或药水补上；实在挡不住才让掉血最小化，不要白堆格挡。\n"
        + "  3) 药水不耗能量且是过期资源：有掉血缺口且药水能补、伤害药水能斩杀或解决高威胁敌人、HP 低或药水槽快满——直接用 sts2_use_potion。\n"
        + "  4) 出牌顺序：加能量/抽牌/增益/挂易伤等铺垫 → 攻击（先易伤后输出）→ 格挡 → X 费牌最后；易伤=目标受伤+50%（进攻），虚弱=目标伤害-25%（防御）。\n"
        + "  5) 每打出一张牌局面会变（敌人死亡、能量与格挡变化）：一次只给一步动作，下一轮用新快照重新计算；确认无法再减伤或输出才 sts2_end_turn。\n"
        + "- 不要解释、不要代码块，只输出那个 JSON。";

    private static string BuildUserPrompt(AgentSnapshot snap)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"当前阶段: {snap.Phase}");
        sb.AppendLine("当前状态 JSON:");
        sb.AppendLine(Truncate(snap.Text, 14000));
        sb.AppendLine("请输出一个 JSON 对象（{\"call\": ..., \"args\": ...}）。");
        return sb.ToString();
    }

    /// <summary>解析模型返回的 {"call": ...}；解析失败返回 null。</summary>
    private static AgentCall? ParseModelCall(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        string json;
        try
        {
            json = ResponseParser.ExtractJson(content);
        }
        catch
        {
            json = content;
        }

        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            string? name = null;
            if (root.TryGetProperty("call", out var callProp) && callProp.ValueKind == JsonValueKind.String)
                name = callProp.GetString();
            else if (root.TryGetProperty("tool", out var toolProp) && toolProp.ValueKind == JsonValueKind.String)
                name = toolProp.GetString();
            else if (root.TryGetProperty("action", out var actionProp) && actionProp.ValueKind == JsonValueKind.String)
                name = actionProp.GetString();

            if (string.IsNullOrWhiteSpace(name))
                return null;

            var args = new JsonObject();
            if (root.TryGetProperty("args", out var argsProp))
            {
                if (argsProp.ValueKind == JsonValueKind.Object)
                    args = JsonNode.Parse(argsProp.GetRawText()) as JsonObject ?? new JsonObject();
            }
            else if (root.TryGetProperty("arguments", out var argumentsProp)
                     && argumentsProp.ValueKind == JsonValueKind.Object)
            {
                args = JsonNode.Parse(argumentsProp.GetRawText()) as JsonObject ?? new JsonObject();
            }

            return new AgentCall(name!.Trim(), args);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Takeover] 解析动作 JSON 失败: {ex.Message}");
            return null;
        }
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

    private static AgentCall BuildCombatFallback(AgentSnapshot snap)
    {
        if (snap.Json["combat"] is JsonObject combat)
        {
            var hand = combat["hand"] as JsonArray;
            var enemies = combat["enemies"] as JsonArray;

            if (hand != null)
            {
                foreach (var node in hand)
                {
                    if (node is not JsonObject card)
                        continue;
                    if (card["playable"]?.GetValue<bool>() != true)
                        continue;

                    var index = card["index"]?.GetValue<int>() ?? -1;
                    if (index < 0)
                        continue;

                    var args = new JsonObject { ["card"] = index.ToString() };
                    if (card["needs_target"]?.GetValue<bool>() == true)
                    {
                        var enemyIndex = FirstAliveEnemyIndex(enemies);
                        if (enemyIndex < 0)
                            continue;
                        args["target"] = "#" + enemyIndex;
                    }

                    return new AgentCall("sts2_play_card", args);
                }
            }
        }

        return new AgentCall("sts2_end_turn", new JsonObject());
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
