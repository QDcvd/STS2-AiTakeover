using AiTakeover.AiTakeoverCode.Compat;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using AiTakeover.AiTakeoverCode.Decision;
using AiTakeover.AiTakeoverCode.Solo;

namespace AiTakeover.AiTakeoverCode.Patches;

[HarmonyPatch(typeof(CombatManager))]
public static class CombatManagerPatch
{
    private static bool _eventsSubscribed;

    [HarmonyPatch(nameof(CombatManager.SetUpCombat))]
    [HarmonyPostfix]
    public static void AfterSetUpCombat(CombatState state)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized) return;

        // 新战斗开始，重置多轮对话历史
        manager.DecisionService.ResetCombatHistory();
        manager.DirectiveManager.ResetCombat();
        manager.ResetExtraPlayerTurnCombatDecisionState();

        // Subscribe to combat events once per session
        if (!_eventsSubscribed)
        {
            CombatManager.Instance.TurnStarted += OnTurnStarted;
            _eventsSubscribed = true;
        }

        // Solo climb: bind (or release) the local player before combat starts.
        SoloRunController.TryBind(manager);
    }

    private static async void OnTurnStarted(CombatState state)
    {
        var manager = AiTakeoverManager.Instance;
        if (!manager.IsInitialized || manager.ControlledPlayer == null) return;

        // Don't process turns if combat is already over or ending.
        // TurnStarted can fire during reward processing when combat
        // state hasn't been fully cleaned up yet.
        if (CombatManager.Instance.IsOverOrEnding) return;

        if (state.CurrentSide == CombatSide.Player)
        {
            manager.ResetExtraPlayerTurnCombatDecisionState();
        }

        try
        {
            await manager.ProcessCombatTurnAsync();
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"AI turn error: {ex.Message}");
        }
    }

    private static async void TriggerExtraCombatDecision(AiTakeoverManager manager)
    {
        try
        {
            await manager.ProcessCombatTurnAsync();
        }
        catch (Exception ex)
        {
            MainFile.Logger.Error($"Extra AI combat decision error: {ex.Message}");
        }
    }
}
