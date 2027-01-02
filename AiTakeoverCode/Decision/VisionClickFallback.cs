using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using AiTakeover.AiTakeoverCode.Backend;
using AiTakeover.AiTakeoverCode.Compat;
using AiTakeover.AiTakeoverCode.Settings;

namespace AiTakeover.AiTakeoverCode.Decision;

/// <summary>
/// 视觉兜底点击：正常事件/AutoSlay/标准按钮路径都处理不了的界面（模组自定义事件、特殊房间页面等），
/// 截取当前画面交给支持视觉的模型，让模型找出该点的选项/按钮；优先按文字匹配 Godot 控件点击，
/// 匹配不到再用归一化坐标合成鼠标点击。只在其它路径都失败后使用。
/// </summary>
internal static class VisionClickFallback
{
    private static int _inFlight;

    private static readonly string[] DangerousWords =
    {
        "放弃", "退出", "返回主菜单", "离开游戏", "结束游戏", "保存并退出", "abandon", "quit", "exit", "main menu"
    };

    /// <summary>
    /// 尝试用截图 + 视觉模型处理当前卡住的界面。返回 true 表示已发起一次点击（不保证界面一定推进）。
    /// </summary>
    public static async Task<bool> TryHandleAsync(string reason, CancellationToken ct = default)
    {
        if (!AiSettingsStore.Current.EnableScreenshotTool)
            return false;
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            return false;

        try
        {
            var manager = AiTakeoverManager.Instance;
            if (manager == null || !manager.IsInitialized)
                return false;

            // 截图/读取场景树必须在主线程
            var shot = MainThread.Invoke(ScreenshotTool.Capture);
            if (!shot.IsSuccess)
            {
                MainFile.Logger.Warn($"[VisionFallback] 截图失败: {shot.Error}");
                return false;
            }

            var labels = MainThread.Invoke(CollectVisibleButtonLabels);
            var settings = AiSettingsStore.Current;
            var systemPrompt =
                "你是《杀戮尖塔2》界面的视觉助手。你会看到当前游戏画面截图和可见按钮文字列表。"
                + "请找出为了继续游戏现在应该点击的那个选项或按钮（例如事件选项、确认、继续、领取等）。"
                + "只输出严格 JSON：{\"target\":\"按钮上的文字或简短描述\",\"x\":0.123,\"y\":0.456,\"reason\":\"为什么点它\"}；"
                + "x/y 是该按钮中心在当前画面中的归一化坐标（左上角 0,0，右下角 1,1，0 到 1 之间的小数）。"
                + "不要点退出/放弃/返回主菜单/放弃本局之类的危险按钮；如果画面没有可点的安全按钮，返回 {\"target\":\"\",\"x\":-1,\"y\":-1,\"reason\":\"没有可点按钮\"}。";
            var userPrompt = new StringBuilder();
            userPrompt.AppendLine($"当前界面卡住的原因: {reason}");
            userPrompt.AppendLine("请阅读截图并给出应该点击的选项。");
            if (labels.Count > 0)
            {
                userPrompt.AppendLine("界面中检测到的可见按钮文字:");
                foreach (var label in labels.Take(24))
                    userPrompt.AppendLine("- " + label);
            }
            userPrompt.AppendLine("只返回 JSON。");

            var request = new AiRequest
            {
                SystemPrompt = systemPrompt,
                UserPrompt = userPrompt.ToString(),
                Type = AiRequestType.Decision,
                MaxTokens = 2048,
                Temperature = 0.2f,
                EnableJsonMode = true,
                UserImageDataUrl = shot.DataUrl
            };

            AiResponse response;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var timeoutMs = Math.Clamp(settings.DecisionTimeoutMs, 5000, 120000);
                timeout.CancelAfter(timeoutMs);
                response = await manager.BackendManager.SendAsync(request, timeout.Token);
            }

            if (!response.IsSuccess)
            {
                MainFile.Logger.Warn($"[VisionFallback] 视觉请求失败: {response.ErrorMessage}");
                return false;
            }

            var parsed = ParsePlan(response.Content);
            if (parsed == null)
            {
                MainFile.Logger.Warn($"[VisionFallback] 模型返回无法解析: {Shorten(response.Content, 160)}");
                return false;
            }

            var target = (parsed["target"]?.GetValue<string>() ?? "").Trim();
            var why = parsed["reason"]?.GetValue<string>() ?? "";
            var x = ReadDouble(parsed["x"]);
            var y = ReadDouble(parsed["y"]);

            if (string.IsNullOrWhiteSpace(target) && (x < 0 || y < 0))
            {
                MainFile.Logger.Info($"[VisionFallback] 模型认为没有可点按钮: {why}");
                return false;
            }
            if (IsDangerous(target))
            {
                MainFile.Logger.Warn($"[VisionFallback] 拒绝危险点击目标「{target}」: {why}");
                return false;
            }

            manager.AiLog.Log("AI_THINK", $"[视觉兜底] {why}");
            MainFile.Logger.Info($"[VisionFallback] 目标「{target}」坐标({x:0.###},{y:0.###}) 原因: {why}");

            var clicked = MainThread.Invoke(() => ClickByTextOrCoordinate(target, x, y, manager, reason));
            if (!clicked)
            {
                MainFile.Logger.Warn($"[VisionFallback] 未能执行点击 target={target} x={x} y={y}");
                return false;
            }

            // 给界面一点时间响应；后续 watchdog 若发现仍未推进会再次截图尝试。
            await Task.Delay(900, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[VisionFallback] 异常: {ex.Message}");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _inFlight, 0);
        }
    }

    /// <summary>
    /// 不依赖模型的纯控件兜底：按关键字（进入/继续/下一幕/确认等）查找当前可见按钮并点击，
    /// 用于 Boss 战后进入下一幕这类标准文字按钮，后端挂掉时也能推进。
    /// </summary>
    public static bool TryClickVisibleButtonByKeywords(string context, params string[] keywords)
    {
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            return false;
        try
        {
            return MainThread.Invoke(() =>
            {
                try
                {
                    var root = NOverlayStack.Instance?.Peek() as Node ?? NGame.Instance;
                    if (root == null)
                        return false;
                    var candidates = new List<(Control Control, string Label)>();
                    CollectButtons(root, candidates, 0);
                    foreach (var (control, label) in candidates)
                    {
                        var normalized = Normalize(label);
                        if (normalized.Length == 0)
                            continue;
                        foreach (var keyword in keywords)
                        {
                            var k = Normalize(keyword);
                            if (k.Length == 0)
                                continue;
                            if (!normalized.Contains(k, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (IsDangerous(label))
                                continue;
                            ClickButton(control);
                            MainFile.Logger.Info($"[Solo] 兜底按文字点击按钮: [{label}] ({context})");
                            AiTakeoverManager.Instance?.AiLog.Log("AI_ACTION", $"兜底点击按钮: {label} | {context}");
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    MainFile.Logger.Warn($"[Solo] keyword click failed: {ex.Message}");
                }
                return false;
            });
        }
        finally
        {
            Interlocked.Exchange(ref _inFlight, 0);
        }
    }

    private static bool IsDangerous(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return false;
        var lower = target.ToLowerInvariant();
        return DangerousWords.Any(w => lower.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    private static JsonObject? ParsePlan(string content)
    {
        try
        {
            var json = ResponseParser.ExtractJson(content);
            if (JsonNode.Parse(json) is JsonObject obj)
                return obj;
        }
        catch { }
        return null;
    }

    private static double ReadDouble(JsonNode? node)
    {
        if (node is not JsonValue v)
            return -1;
        if (v.TryGetValue<double>(out var d))
            return d;
        if (v.TryGetValue<int>(out var i))
            return i;
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, out var parsed))
            return parsed;
        return -1;
    }

    private static string Shorten(string text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text : text[..max] + "…";

    // ---- 点击执行（主线程） --------------------------------------------------------------

    private static bool ClickByTextOrCoordinate(string target, double x, double y,
        AiTakeoverManager manager, string reason)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(target))
            {
                var matched = FindButtonByText(target);
                if (matched != null)
                {
                    MainFile.Logger.Info($"[VisionFallback] 按文字点击控件: {matched.GetType().Name}「{target}」");
                    ClickButton(matched);
                    manager.AiLog.Log("AI_ACTION", $"视觉兜底: 点击「{target}」| {reason}");
                    return true;
                }
            }

            if (x < 0 || y < 0)
                return false;

            // 兼容模型偶尔返回 0~100 的百分比
            if (x > 1.0) x /= 100.0;
            if (y > 1.0) y /= 100.0;
            x = Math.Clamp(x, 0.0, 1.0);
            y = Math.Clamp(y, 0.0, 1.0);

            var viewport = NGame.Instance?.GetViewport();
            if (viewport == null)
                return false;
            var size = viewport.GetVisibleRect().Size;
            if (size.X <= 0 || size.Y <= 0)
                return false;
            var pos = new Vector2((float)(x * size.X), (float)(y * size.Y));

            var motion = new InputEventMouseMotion { Position = pos, GlobalPosition = pos };
            Input.ParseInputEvent(motion);
            var down = new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = true,
                Position = pos,
                GlobalPosition = pos,
                ButtonMask = MouseButtonMask.Left
            };
            Input.ParseInputEvent(down);
            var up = new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = false,
                Position = pos,
                GlobalPosition = pos,
                ButtonMask = 0
            };
            Input.ParseInputEvent(up);

            MainFile.Logger.Info($"[VisionFallback] 按坐标点击 ({pos.X:0},{pos.Y:0}) target={target}");
            manager.AiLog.Log("AI_ACTION", $"视觉兜底: 坐标点击「{target}」({pos.X:0},{pos.Y:0}) | {reason}");
            return true;
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[VisionFallback] 点击执行失败: {ex.Message}");
            return false;
        }
    }

    private static void ClickButton(Control control)
    {
        if (control is NClickableControl clickable)
        {
            clickable.ForceClick();
            return;
        }
        if (control is BaseButton button)
        {
            button.EmitSignal(BaseButton.SignalName.Pressed);
            return;
        }
        try { control.EmitSignal("pressed"); } catch { }
    }

    private static string ExtractLabel(Control control)
    {
        if (control is Button button && !string.IsNullOrWhiteSpace(button.Text))
            return button.Text.Trim();
        if (control is LinkButton link && !string.IsNullOrWhiteSpace(link.Text))
            return link.Text.Trim();
        // 自定义按钮（如 NEventOptionButton）：取子节点里的 Label/RichTextLabel/Button 文本
        var parts = new List<string>();
        CollectText(control, parts, 3);
        return string.Join(" ", parts).Trim();
    }

    private static void CollectText(Node node, List<string> parts, int depth)
    {
        if (depth < 0 || parts.Count > 6)
            return;
        foreach (var child in node.GetChildren())
        {
            if (child is Label label && !string.IsNullOrWhiteSpace(label.Text))
                parts.Add(label.Text.Trim());
            else if (child is RichTextLabel rtl && !string.IsNullOrWhiteSpace(rtl.Text))
                parts.Add(StripBBCode(rtl.Text).Trim());
            else if (child is Button b && !string.IsNullOrWhiteSpace(b.Text))
                parts.Add(b.Text.Trim());
            else
                CollectText(child, parts, depth - 1);
        }
    }

    private static string StripBBCode(string text)
        => System.Text.RegularExpressions.Regex.Replace(text, @"\[.*?\]", "");

    private static Control? FindButtonByText(string target)
    {
        var root = NOverlayStack.Instance?.Peek() as Node ?? NGame.Instance;
        if (root == null)
            return null;
        var wanted = Normalize(target);
        if (wanted.Length == 0)
            return null;

        var candidates = new List<(Control Control, string Label)>();
        CollectButtons(root, candidates, 0);
        foreach (var (control, label) in candidates)
        {
            var normalized = Normalize(label);
            if (normalized.Length == 0)
                continue;
            if (normalized.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                || wanted.Contains(normalized, StringComparison.OrdinalIgnoreCase))
                return control;
        }
        return null;
    }

    private static void CollectButtons(Node node, List<(Control Control, string Label)> candidates, int depth)
    {
        if (depth > 14 || candidates.Count > 120)
            return;
        var typeName = node.GetType().Name;
        if (node is BaseButton || typeName.Contains("Button", StringComparison.OrdinalIgnoreCase)
                              || typeName.Contains("Clickable", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (node is Control control && control.IsVisibleInTree()
                    && (node is not BaseButton baseButton || !baseButton.Disabled))
                {
                    var label = ExtractLabel(control);
                    if (!string.IsNullOrWhiteSpace(label))
                        candidates.Add((control, label));
                }
            }
            catch { }
        }
        foreach (var child in node.GetChildren())
            CollectButtons(child, candidates, depth + 1);
    }

    private static List<string> CollectVisibleButtonLabels()
    {
        try
        {
            var root = NOverlayStack.Instance?.Peek() as Node ?? NGame.Instance;
            if (root == null)
                return new List<string>();
            var candidates = new List<(Control Control, string Label)>();
            CollectButtons(root, candidates, 0);
            return candidates.Select(c => c.Label).Distinct().Take(30).ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static string Normalize(string text)
        => System.Text.RegularExpressions.Regex.Replace(
            PromptTextHelper.CleanText(text ?? ""), @"[\s\[\]()（）:：,，.。!！?？·\-_/]", "")
            .ToLowerInvariant();
}
