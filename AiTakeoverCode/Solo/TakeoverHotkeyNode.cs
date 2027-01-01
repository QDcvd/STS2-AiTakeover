using Godot;
using AiTakeover.AiTakeoverCode.Settings;

namespace AiTakeover.AiTakeoverCode.Solo;

/// <summary>
/// 全局快捷键：F1 切换「AI 托管」开关（`EnableAiTakeover`）。
/// 挂在游戏根节点上，只在没有其它控件消费按键时生效（`_UnhandledKeyInput`），打字时不会误触。
/// 切换后写回设置；单人托管与多人自动接管循环每秒检查一次设置，1 秒内生效/释放。
/// </summary>
public sealed partial class TakeoverHotkeyNode : Node
{
    public const Key ToggleKey = Key.F1;

    /// <summary>Attaches one hotkey node under the game root. 挂载快捷键节点。</summary>
    public static void EnsureAttached(Node gameRoot)
    {
        foreach (var child in gameRoot.GetChildren())
        {
            if (child is TakeoverHotkeyNode && GodotObject.IsInstanceValid(child))
                return;
        }

        gameRoot.AddChild(new TakeoverHotkeyNode { Name = "AiTakeoverHotkey" });
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is not InputEventKey key)
            return;
        if (!key.Pressed || key.Echo)
            return;
        if (key.Keycode != ToggleKey && key.PhysicalKeycode != ToggleKey)
            return;

        try
        {
            var settings = AiSettingsStore.Current;
            settings.EnableAiTakeover = !settings.EnableAiTakeover;
            if (settings.EnableAiTakeover)
                AiFlowControl.SetManualPaused(false); // 重新开启时清掉之前的暂停
            AiSettingsStore.Save();

            var state = settings.EnableAiTakeover ? "开" : "关";
            MainFile.Logger.Info($"[Hotkey] F1 切换 AI 托管 → {state}");
            AiTakeoverManager.Instance?.AiLog?.Log("SYSTEM", $"快捷键 F1：AI 托管已{(settings.EnableAiTakeover ? "开启" : "关闭")}");
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Hotkey] F1 切换 AI 托管失败: {ex.Message}");
        }

        GetViewport()?.SetInputAsHandled();
    }
}
