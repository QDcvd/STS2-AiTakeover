using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using AiTakeover.AiTakeoverCode.Agent;
using AiTakeover.AiTakeoverCode.Backend;
using AiTakeover.AiTakeoverCode.Cache;
using AiTakeover.AiTakeoverCode.Compat;
using AiTakeover.AiTakeoverCode.Context;
using AiTakeover.AiTakeoverCode.Decision;
using AiTakeover.AiTakeoverCode.Settings;
using AiTakeover.AiTakeoverCode.Solo;
using AiTakeover.AiTakeoverCode.Teamwork;
using AiTakeover.AiTakeoverCode.Patches;
using AiTakeover.AiTakeoverCode.Localization;
using MegaCrit.Sts2.Core.Runs;

namespace AiTakeover.AiTakeoverCode;

public class AiTakeoverManager
{
    private const int MaxCombatDecisionPassesPerTurn = 5;

    private static readonly Lazy<AiTakeoverManager> _instance = new(() => new());
    public static AiTakeoverManager Instance => _instance.Value;

    public BackendManager BackendManager { get; private set; } = null!;
    public ContentCacheService CacheService { get; private set; } = null!;
    public ContentQueryService QueryService { get; private set; } = null!;
    public DecisionService DecisionService { get; private set; } = null!;
    public ConversationContextManager ConversationContext { get; private set; } = null!;
    public PlayerDirectiveManager DirectiveManager { get; private set; } = null!;
    public CombatDecisionExecutor CombatExecutor { get; private set; } = null!;
    public DecisionValidator Validator { get; private set; } = null!;

    public AiLogger AiLog { get; private set; } = null!;
    public Player? ControlledPlayer { get; private set; }
    public bool IsInitialized { get; private set; }

    /// <summary>True when the AI drives the local player in a solo climb. 单人爬塔接管中。</summary>
    public bool IsTakeoverControlled { get; private set; }

    private readonly Lock _turnLock = new();
    private readonly Lock _restSiteUpgradeLock = new();
    private CancellationTokenSource? _turnCts;
    private ulong _staleBindingNotifiedNetId;
    private List<int>? _pendingRestSiteUpgradeIndices;
    private bool _hasTriggeredExtraPlayerTurnCombatDecision;
    private bool _pendingExtraPlayerTurnCombatDecision;

    private AiTakeoverManager() { }

    public void Initialize()
    {
        // Idempotent: the bootstrap, NGame._Ready (other game versions) and the settings page can all
        // reach this during startup; re-running it would throw away chat history and the AI binding.
        if (IsInitialized)
            return;

        // Backend instances are rebuilt on demand from the live RitsuLib settings.
        BackendManager = new BackendManager();
        BackendManager.SyncFromSettings();

        // Cache
        CacheService = new ContentCacheService();
        CacheService.Initialize();
        QueryService = new ContentQueryService(CacheService);

        // Logger
        AiLog = new AiLogger();
        AiLog.Initialize();

        ConversationContext = new ConversationContextManager();
        DirectiveManager = new PlayerDirectiveManager();

        // Services
        DecisionService = new DecisionService(BackendManager, QueryService, ConversationContext);
        CombatExecutor = new CombatDecisionExecutor(AiLog);
        Validator = new DecisionValidator();

        IsInitialized = true;
        SoloRunController.InstallRunHook();

        MainFile.Logger.Info("AI 托管管理器初始化完成");
        AiLog.Log("SYSTEM", "AI 托管管理器初始化完成");
    }

    /// <summary>
    /// Initializes once and never throws, so a caller can retry later instead of leaving the mod dead.
    /// 安全初始化：失败时不抛异常，允许之后重试。
    /// </summary>
    public bool TryInitialize()
    {
        if (IsInitialized)
            return true;

        try
        {
            Initialize();
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Init] AI 托管运行时初始化失败，稍后重试: {ex.Message}");
        }

        return IsInitialized;
    }

    /// <summary>
    /// 绑定“当前由 AI 托管”的本地玩家（单人爬塔或多人托管）。读档会重建 Player 实例，同一个
    /// NetId 的新实例需要重新绑定，否则 per-player 查找（事件、战斗回合判断）会失效。
    /// </summary>
    public bool BindControlledPlayer(Player player, string reason)
    {
        if (ReferenceEquals(player, ControlledPlayer))
            return false;

        var hadPrevious = ControlledPlayer != null;
        ApplyControlledPlayerBinding(player, announce: !hadPrevious);
        MainFile.Logger.Info(hadPrevious
            ? $"[{reason}] 托管玩家已重新绑定到新的 Player 实例（读档重建运行状态）: NetId={player.NetId}"
            : $"[{reason}] 托管玩家已绑定: NetId={player.NetId}");
        return true;
    }

    /// <summary>
    /// True when the controlled player really takes part in the given combat. A binding left over from
    /// an earlier run keeps a Player whose Creature died with that run, and a fresh run reuses net ids,
    /// so identity is judged by instance membership first, then by NetId only while takeover is live.
    /// </summary>
    private bool IsControlledPlayerInCurrentCombat(CombatState state)
    {
        var controlled = ControlledPlayer;
        if (controlled == null)
            return false;

        lock (_turnLock)
        {
            if (state.Players.Contains(controlled))
                return true;
        }

        if (!IsTakeoverControlled)
            return false;

        return state.Players.Any(p => p.NetId == controlled.NetId && p.Creature?.IsAlive == true);
    }

    private void ApplyControlledPlayerBinding(Player player, bool announce)
    {
        ControlledPlayer = player;
        ConversationContext.ResetAll();
        DirectiveManager.ResetAll();
        ResetExtraPlayerTurnCombatDecisionState();

        if (!announce)
            return;

        MainFile.Logger.Info($"AI 托管已绑定本地玩家: {player.Character?.Id.Entry}");
        AiLog.Log("SYSTEM", $"AI 托管已绑定本地玩家: {player.Character?.Id.Entry} (NetId={player.NetId})");
    }

    /// <summary>Binds the local player to AI control (solo climb or multiplayer takeover).</summary>
    public void BindTakeoverPlayer(Player player)
    {
        IsTakeoverControlled = true;
        ApplyControlledPlayerBinding(player, announce: true);
    }

    /// <summary>Stops AI control of the local player (mode disabled, run ended).</summary>
    public void ReleaseTakeoverControl()
    {
        if (!IsTakeoverControlled)
            return;

        IsTakeoverControlled = false;
        ControlledPlayer = null;
        MainFile.Logger.Info("AI 已停止控制本地玩家");
        AiLog.Log("SYSTEM", "AI 已释放本地玩家控制权");
    }

    public void ResetExtraPlayerTurnCombatDecisionState()
    {
        lock (_turnLock)
        {
            _hasTriggeredExtraPlayerTurnCombatDecision = false;
            _pendingExtraPlayerTurnCombatDecision = false;
        }
    }

    public bool HasExtraPlayerTurnCombatDecisionOpportunity()
    {
        var aiPlayer = ControlledPlayer;
        var combat = aiPlayer?.PlayerCombatState;
        if (!IsInitialized || aiPlayer?.Creature == null || combat == null)
            return false;

        if (!aiPlayer.Creature.IsAlive || combat.Hand.Cards.Count == 0)
            return false;

        // The built-in executor only asks again when there is energy left.
        if (combat.Energy <= 0)
            return false;

        var state = CombatManager.Instance.DebugOnlyGetState();
        if (CombatManager.Instance.IsOverOrEnding || state?.CurrentSide != CombatSide.Player)
            return false;

        return combat.Hand.Cards.Any(card =>
            !card.Keywords.Contains(CardKeyword.Unplayable)
            && combat.HasEnoughResourcesFor(card, out _));
    }

    public bool TryPrepareExtraPlayerTurnCombatDecision()
    {
        lock (_turnLock)
        {
            if (_hasTriggeredExtraPlayerTurnCombatDecision || _pendingExtraPlayerTurnCombatDecision)
                return false;

            _hasTriggeredExtraPlayerTurnCombatDecision = true;
            _pendingExtraPlayerTurnCombatDecision = true;
            return true;
        }
    }

    public void CancelPendingExtraPlayerTurnCombatDecision()
    {
        lock (_turnLock)
        {
            _hasTriggeredExtraPlayerTurnCombatDecision = false;
            _pendingExtraPlayerTurnCombatDecision = false;
        }
    }

    public bool ConsumePendingExtraPlayerTurnCombatDecision()
    {
        lock (_turnLock)
        {
            if (!_pendingExtraPlayerTurnCombatDecision)
                return false;

            _pendingExtraPlayerTurnCombatDecision = false;
            return true;
        }
    }

    /// <summary>
    /// Add AI-controlled LobbyPlayer to the multiplayer lobby's Players list.
    /// </summary>
    public List<CharacterModel> GetAiCharacterOptions()
    {
        try
        {
            // Random and the Dread "rotating" character are the two models a lobby cannot always
            // begin with: Dread's StartRunLobby.BeginRunLocally throws outright ("Random or rotating
            // character selected in Dread!") when a player holds either one. The AI teammate therefore
            // only ever offers concrete characters, in every mode. RotatingCharacter exists only from
            // 0.113.1 on, so it is matched by name instead of a type test.
            // 随机/轮换角色在 Dread 里会让开局直接抛异常，AI 队友只提供固定角色。
            return ModelDb.AllCharacters
                .Where(c => !IsPlaceholderCharacter(c))
                .ToList();
        }
        catch (KeyNotFoundException)
        {
            // The settings page is registered while the game is still starting up, before
            // ModelDb.Initialize() fills its model dictionary, so Character<T>() throws here.
            // Report "no characters yet" instead of a warning; the settings UI and the dsh bridge
            // call this provider again once the models exist.
            return new List<CharacterModel>();
        }
    }

    /// <summary>
    /// True for the character models that only resolve at run start (random) or belong to a rotation
    /// (Dread). Neither may be handed to a lobby player: Dread refuses to begin a run that holds one.
    /// 随机/轮换角色不能作为大厅里的固定角色。
    /// </summary>
    private static bool IsPlaceholderCharacter(CharacterModel character)
    {
        var typeName = character.GetType().Name;
        return typeName is "RandomCharacter" or "RotatingCharacter"
               || character.Id.Entry.Contains("Random", StringComparison.OrdinalIgnoreCase)
               || character.Id.Entry.Contains("Rotating", StringComparison.OrdinalIgnoreCase);
    }

    public async Task ProcessCombatTurnAsync()
    {
        if (ControlledPlayer == null || !IsInitialized) return;

        // Don't process turns if combat is already over or ending.
        // TurnStarted can fire during reward processing when combat
        // state hasn't been fully cleaned up yet.
        if (CombatManager.Instance.IsOverOrEnding) return;

        // Cancel any in-flight turn processing from previous invocations
        _turnCts?.Cancel();
        _turnCts = new CancellationTokenSource();
        var ct = _turnCts.Token;

        var state = CombatManager.Instance.DebugOnlyGetState();
        if (state == null) return;

        // A binding left over from an earlier run keeps a Player whose Creature died with that run.
        // Never let it drive turn handling: in singleplayer AllPlayersReadyToEndTurn() returns true
        // without looking at the ready set, so ANY SetReadyToEndTurn call below ends the human's
        // turn on the spot — the run then looks like it skips every single turn.
        if (!IsControlledPlayerInCurrentCombat(state))
        {
            var staleNetId = ControlledPlayer?.NetId ?? 0;
            if (_staleBindingNotifiedNetId != staleNetId)
            {
                _staleBindingNotifiedNetId = staleNetId;
                AiLog.Log("SYSTEM", $"AI 玩家不属于当前战斗(NetId={staleNetId})，忽略本次回合处理");
            }
            return;
        }
        _staleBindingNotifiedNetId = 0;

        if (state.CurrentSide != CombatSide.Player || CombatManager.Instance.IsPlayerReadyToEndTurn(ControlledPlayer))
            return;

        // === CRITICAL: AI death detection ===
        // If the AI died during the enemy turn, immediately end turn
        // so we don't deadlock the game waiting for a dead player.
        if (!ControlledPlayer.Creature.IsAlive)
        {
            AiLog.Log("SYSTEM", "AI已阵亡，跳过回合处理");
            try
            {
                // The player→enemy transition is signalled after end-of-turn phase one
                // (CombatTurnTransitionPatch); an extra signal here would start a second one.
                CombatExecutor.TryEndTurn(ControlledPlayer);
            }
            catch { }
            return;
        }

        // Additional guard: don't process if the AI has neither cards nor potions.
        // Potion-only turns are still meaningful, especially when a human explicitly
        // asked the AI to buff or heal them.
        var combat = ControlledPlayer.PlayerCombatState;
        var hasPotions = ControlledPlayer.Potions?.Any() == true;
        if (combat == null || (combat.Hand.Cards.Count == 0 && !hasPotions))
        {
            // End the turn immediately so we don't stall. The player→enemy transition is signalled
            // once after end-of-turn phase one (CombatTurnTransitionPatch).
            try
            {
                CombatExecutor.TryEndTurn(ControlledPlayer);
            }
            catch { }
            return;
        }

        // Solo climb: the human may have interrupted the AI to chat. Hold the turn (without
        // ending it) until they let the AI continue; SoloRunController restarts processing then.
        if (IsTakeoverControlled && AiFlowControl.IsPaused)
        {
            AiLog.Log("SYSTEM", "AI 已被玩家暂停，等待继续");
            return;
        }

        bool isAiTurn;
        lock (_turnLock)
        {
            isAiTurn = state.Players.Contains(ControlledPlayer) && state.CurrentSide == CombatSide.Player;
        }

        if (!isAiTurn) return;

        // Track whether we should force-end the turn in the finally block.
        // Set to true once we've confirmed this is the AI's turn to process.
        bool turnInProgress = true;
        bool shouldAdvanceDirectives = true;
        bool pausedHold = false;
        try
        {
            ct.ThrowIfCancellationRequested();

            // === Hard safety timeout for the entire turn processing ===
            // Last-resort deadlock net: the LLM call has its own timeout and card execution takes <5s.
            var maxDecisionPasses = MaxCombatDecisionPassesPerTurn;
            var turnBudgetSeconds = Math.Clamp(AiSettingsStore.Current.CombatTurnBudgetSeconds, 15, 180);
            using var hardTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(turnBudgetSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, hardTimeoutCts.Token);
            var effectiveCt = linkedCts.Token;

            for (var decisionPass = 1; decisionPass <= maxDecisionPasses; decisionPass++)
            {
                effectiveCt.ThrowIfCancellationRequested();

                if (IsTakeoverControlled && AiFlowControl.IsPaused)
                {
                    pausedHold = true;
                    AiLog.Log("COMBAT", "玩家打断：暂停出牌，保留本回合");
                    break;
                }

                if (decisionPass > 1)
                {
                    if (!HasExtraPlayerTurnCombatDecisionOpportunity())
                        break;

                    AiLog.Log("COMBAT", $"检测到AI仍有能量和可打牌，继续发起第{decisionPass}次战斗决策");
                }

                var player = ControlledPlayer;
                var result = await Task.Run(() => DecisionService.DecideCombatAsync(player, effectiveCt), effectiveCt);
                effectiveCt.ThrowIfCancellationRequested();
                // Log the AI's decision
                if (result.IsFallback)
                {
                    AiLog.LogDecisionFailure("AI 后端返回无效响应或超时");
                }
                AiLog.LogDecision(result.Thinking, result.Actions);
                if (result.DeferredActions.Count > 0)
                    AiLog.LogDecision("", result.DeferredActions);

                effectiveCt.ThrowIfCancellationRequested();

                if (IsTakeoverControlled && AiFlowControl.IsPaused)
                {
                    pausedHold = true;
                    AiLog.Log("COMBAT", "玩家打断：暂停出牌，保留本回合");
                    break;
                }

                // Back on main thread — validate and execute card actions
                var dropped = new List<string>();
                var validActions = result.IsFallback
                    ? Validator.ApplyFallback(ControlledPlayer)
                    : Validator.Validate(result.Actions, ControlledPlayer, dropped);
                var validDeferred = result.IsFallback
                    ? new List<DecisionAction>()
                    : Validator.ValidateDeferred(result.DeferredActions, ControlledPlayer, dropped);
                await CombatExecutor.Execute(validActions, validDeferred, ControlledPlayer, effectiveCt, endTurn: false);

                if (IsTakeoverControlled && (AiFlowControl.IsPaused || CombatExecutor.PausedMidTurn))
                {
                    pausedHold = true;
                    AiLog.Log("COMBAT", "玩家打断：暂停出牌，保留本回合");
                    break;
                }

                // 药水/抽牌改变了手牌：旧计划剩余动作作废，用最新手牌重新发起一次决策。
                if (CombatExecutor.NeedsReplan)
                {
                    if (decisionPass < maxDecisionPasses)
                    {
                        AiLog.Log("COMBAT", $"药水/抽牌后重新评估手牌，发起第{decisionPass + 1}次战斗决策");
                        continue;
                    }
                    AiLog.Log("COMBAT", $"药水/抽牌后达到单回合最多 {maxDecisionPasses} 次战斗决策上限");
                    break;
                }

                // The plan said "end turn": that is the brain's answer for this turn, don't spend
                // another decision just because resources are left. (The built-in executor's Phase 3
                // already auto-played its leftovers before we get here.) Read the raw plan, not
                // validActions — the validator injects an end_turn of its own when nothing was usable,
                // and that case still deserves another pass.
                if (!result.IsFallback && result.Actions.Any(action => action.Type == "end_turn"))
                {
                    AiLog.Log("COMBAT", "决策包含 end_turn，本回合不再发起新的战斗决策");
                    break;
                }
            }

            if (pausedHold)
            {
                // Keep the turn open: the human is talking to the AI. Resume restarts processing.
                turnInProgress = false;
                shouldAdvanceDirectives = false;
                return;
            }

            if (HasExtraPlayerTurnCombatDecisionOpportunity())
            {
                AiLog.Log("COMBAT", $"达到单回合最多 {maxDecisionPasses} 次战斗决策上限，结束本次AI行动");
            }

            if (CombatManager.Instance.IsInProgress
                && CombatManager.Instance.DebugOnlyGetState()?.CurrentSide == CombatSide.Player)
            {
                CombatExecutor.TryEndTurn(ControlledPlayer);
            }

            // Turn completed normally — finally block doesn't need to force-end.
            turnInProgress = false;
        }
        catch (OperationCanceledException)
        {
            turnInProgress = !ct.IsCancellationRequested; // Only a timeout of this turn needs the safety net.
            AiLog.Log("SYSTEM", turnInProgress ? "战斗决策超时，结束AI回合" : "回合处理被新回合中断");
            shouldAdvanceDirectives = false;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"AI turn error: {ex.Message}");
            AiLog.LogError("回合处理", ex.Message);
        }
        finally
        {
            if (shouldAdvanceDirectives)
            {
                try
                {
                    DirectiveManager.AdvanceAfterAiTurn();
                }
                catch (Exception directiveEx)
                {
                    MainFile.Logger.Warn($"Directive advance error: {directiveEx.Message}");
                }
            }

            // Safety net: if combat is still active and it's still the player's turn,
            // force-end the AI's turn so we never deadlock the game.
            // This handles cases where card execution throws mid-turn (e.g., mod conflicts).
            if (turnInProgress)
            {
                try
                {
                    // Use IsInProgress instead of !IsOverOrEnding: when all enemies are dead,
                    // IsEnding is true but IsInProgress is still true until EndCombatInternal.
                    // We must still signal end-turn so AllPlayersReadyToEndTurn can trigger
                    // the final CheckWinCondition → EndCombatInternal transition.
                    if (CombatManager.Instance.IsInProgress)
                    {
                        var curState = CombatManager.Instance.DebugOnlyGetState();
                        if (ReferenceEquals(curState, state) && state.CurrentSide == CombatSide.Player
                            && state.Players.Contains(ControlledPlayer) && !ct.IsCancellationRequested)
                        {
                            AiLog.Log("SYSTEM", "安全网：强制结束AI回合");
                            CombatExecutor.TryEndTurn(ControlledPlayer);
                        }
                    }
                }
                catch (Exception finalEx)
                {
                    MainFile.Logger.Warn($"AI force-end-turn error: {finalEx.Message}");
                }
            }
        }
    }

    private static string DescribeAgentAction(DecisionAction action) => action.Type switch
    {
        "play_card" => string.IsNullOrWhiteSpace(action.Target)
            ? action.CardName
            : $"{action.CardName}->{action.Target}",
        "use_potion" => $"药水:{action.PotionName}",
        _ => action.Type
    };

    public void SetPendingRestSiteUpgradeIndices(List<int>? indices)
    {
        lock (_restSiteUpgradeLock)
        {
            _pendingRestSiteUpgradeIndices = indices is { Count: > 0 } ? new List<int>(indices) : null;
        }
    }

    public List<int>? ConsumePendingRestSiteUpgradeIndices()
    {
        lock (_restSiteUpgradeLock)
        {
            var result = _pendingRestSiteUpgradeIndices;
            _pendingRestSiteUpgradeIndices = null;
            return result is { Count: > 0 } ? new List<int>(result) : null;
        }
    }
}
