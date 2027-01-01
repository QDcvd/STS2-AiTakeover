using Godot;
using AiTakeover.AiTakeoverCode.Localization;
using AiTakeover.AiTakeoverCode.Settings;

namespace AiTakeover.AiTakeoverCode.Solo;

/// <summary>
/// 全局快捷键：切换「AI 托管」开关（`EnableAiTakeover`）。
/// 键位来自设置项 <see cref="AiSettings.TakeoverHotkey"/>（默认 F1，可写成 F2 / H / Ctrl+F1 / Alt+Shift+F1；
/// 留空禁用）。挂在游戏根节点上，只在没有其它控件消费按键时生效（`_UnhandledKeyInput`），打字时不会误触。
/// 切换后写回设置；单人托管与多人自动接管循环每秒检查一次设置，1 秒内生效/释放。
/// </summary>
public sealed partial class TakeoverHotkeyNode : Node
{
    public const string DefaultHotkey = "F1";

    private Label? _banner;
    private ulong _bannerHideAtMs;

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

    public override void _Ready()
    {
        // 屏幕上方居中的提示条：按快捷键切换时告诉玩家当前是开还是关。
        var layer = new CanvasLayer { Name = "AiTakeoverHotkeyBanner", Layer = 100 };
        AddChild(layer);

        var label = new Label
        {
            Name = "BannerLabel",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.AnchorLeft = 0f;
        label.AnchorRight = 1f;
        label.AnchorTop = 0f;
        label.AnchorBottom = 0f;
        label.OffsetLeft = 0f;
        label.OffsetRight = 0f;
        label.OffsetTop = 88f;
        label.OffsetBottom = 150f;
        label.AddThemeFontSizeOverride("font_size", 30);
        label.AddThemeColorOverride("font_color", Colors.White);
        label.AddThemeColorOverride("font_outline_color", Colors.Black);
        label.AddThemeConstantOverride("outline_size", 8);
        layer.AddChild(label);
        _banner = label;
    }

    public override void _Process(double delta)
    {
        if (_banner == null || !GodotObject.IsInstanceValid(_banner) || !_banner.Visible)
            return;
        if (Time.GetTicksMsec() >= _bannerHideAtMs)
            _banner.Visible = false;
    }

    private void ShowBanner(string text, Color color)
    {
        if (_banner == null || !GodotObject.IsInstanceValid(_banner))
            return;
        _banner.Text = text;
        _banner.AddThemeColorOverride("font_color", color);
        _banner.Visible = true;
        _bannerHideAtMs = Time.GetTicksMsec() + 2400;
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is not InputEventKey key || !key.Pressed || key.Echo)
            return;

        string spec;
        try { spec = AiSettingsStore.Current.TakeoverHotkey ?? ""; }
        catch { spec = DefaultHotkey; }

        if (!TryMatch(spec, key))
            return;

        Toggle();
        GetViewport()?.SetInputAsHandled();
    }

    private void Toggle()
    {
        try
        {
            var settings = AiSettingsStore.Current;
            settings.EnableAiTakeover = !settings.EnableAiTakeover;
            if (settings.EnableAiTakeover)
                AiFlowControl.SetManualPaused(false); // 重新开启时清掉之前的暂停
            AiSettingsStore.Save();

            var state = settings.EnableAiTakeover ? "开" : "关";
            MainFile.Logger.Info($"[Hotkey] 切换 AI 托管 → {state}（键位 {settings.TakeoverHotkey}）");
            AiTakeoverManager.Instance?.AiLog?.Log("SYSTEM",
                $"快捷键 {settings.TakeoverHotkey}：AI 托管已{(settings.EnableAiTakeover ? "开启" : "关闭")}");

            if (settings.EnableAiTakeover)
                ShowBanner(AiLoc.T("toast.hotkey_takeover_on", "AI takeover enabled"), new Color(0.55f, 1f, 0.6f));
            else
                ShowBanner(AiLoc.T("toast.hotkey_takeover_off", "AI takeover disabled"), new Color(1f, 0.68f, 0.42f));
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Hotkey] 切换 AI 托管失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 判断按键是否匹配设置里的快捷键描述（如 "F1"、"Ctrl+F1"）。
    /// 修饰键必须完全一致（未写的修饰键按下时不算匹配），避免 Ctrl+F1 和 F1 互相误触。
    /// </summary>
    internal static bool TryMatch(string? spec, InputEventKey key)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return false;

        var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        var needCtrl = false;
        var needShift = false;
        var needAlt = false;
        var needMeta = false;
        var main = Key.None;

        foreach (var raw in parts)
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    needCtrl = true;
                    break;
                case "shift":
                    needShift = true;
                    break;
                case "alt":
                case "option":
                    needAlt = true;
                    break;
                case "meta":
                case "cmd":
                case "win":
                case "super":
                    needMeta = true;
                    break;
                default:
                    if (!TryParseKey(raw, out var parsed))
                        return false;
                    main = parsed;
                    break;
            }
        }

        if (main == Key.None)
            return false;
        if (key.CtrlPressed != needCtrl || key.ShiftPressed != needShift
            || key.AltPressed != needAlt || key.MetaPressed != needMeta)
            return false;

        return key.Keycode == main || key.PhysicalKeycode == main;
    }

    private static bool TryParseKey(string name, out Key key)
    {
        key = Key.None;
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            return false;

        // 单个字符：数字映射到 Key0..Key9，字母直接用。
        if (trimmed.Length == 1)
        {
            var ch = char.ToUpperInvariant(trimmed[0]);
            if (ch >= '0' && ch <= '9')
                trimmed = "Key" + ch;
            else if (ch >= 'A' && ch <= 'Z')
                trimmed = ch.ToString();
        }
        else
        {
            switch (trimmed.ToLowerInvariant())
            {
                case "esc": trimmed = "Escape"; break;
                case "return": trimmed = "Enter"; break;
                case "del": trimmed = "Delete"; break;
            }
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out key) && key != Key.None;
    }
}
