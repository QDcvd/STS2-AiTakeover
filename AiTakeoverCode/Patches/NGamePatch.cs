using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using AiTakeover.AiTakeoverCode.Agent;
using AiTakeover.AiTakeoverCode.Compat;
using AiTakeover.AiTakeoverCode.Solo;

namespace AiTakeover.AiTakeoverCode.Patches;

[HarmonyPatch(typeof(NGame), "_Ready")]
public static class NGamePatch
{
    [HarmonyPostfix]
    public static void AfterGameReady(NGame __instance)
    {
        MainThread.Capture();

        var manager = AiTakeoverManager.Instance;
        if (!manager.TryInitialize())
            return;

        // The content cache needs ModelDb, which only exists once the game is ready (an early
        // Initialize from the settings page cannot build it). A failure here must not stop the
        // supervisors below: without them a loaded save never gets the AI back.
        try
        {
            manager.CacheService?.EnsureLoaded();
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"内容缓存构建失败（稍后重试）: {ex.Message}");
        }

        // Solo climb watchdog: rebinds the AI if a loaded save comes up before the bind hooks ran.
        try
        {
            SoloSupervisor.EnsureAttached(__instance);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"创建单人托管看门狗失败: {ex.Message}");
        }

        // External agent bridge (dsh): applies the enable/port/token settings once per second.
        try
        {
            AgentBridgeService.EnsureAttached(__instance);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"创建外部 Agent 桥接失败: {ex.Message}");
        }

        // Global hotkey: F1 toggles the AI takeover switch.
        try
        {
            TakeoverHotkeyNode.EnsureAttached(__instance);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"创建快捷键节点失败: {ex.Message}");
        }
    }
}
