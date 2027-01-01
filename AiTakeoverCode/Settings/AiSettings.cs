namespace AiTakeover.AiTakeoverCode.Settings;

/// <summary>
/// All player-editable settings. Persisted by RitsuLib at <c>SaveScope.Global</c> (one set of
/// values shared by every save slot).
/// </summary>
public sealed class AiSettings
{
    /// <summary>
    /// Schema version written into <c>settings.json</c>. Files from before the field existed read
    /// back as 0, which is how <see cref="AiSettingsStore"/> knows it may apply one-off default
    /// migrations (a changed default alone never reaches an existing settings file).
    /// 设置文件结构版本；旧文件为 0，用于一次性默认值迁移。
    /// </summary>
    public const int CurrentSchemaVersion = 3;

    /// <summary>Version of this settings file. 当前设置文件版本。</summary>
    public int SettingsSchemaVersion { get; set; }

    // ---- AI backend ----

    /// <summary>Active backend name: DeepSeek / OpenAI / Ollama / RemoteQwen. 当前使用的 AI 后端。</summary>
    public string ActiveBackend { get; set; } = "DeepSeek";

    // Stored as-is in settings.json; the settings page only ever displays them masked.
    public string DeepSeekApiKey { get; set; } = "";
    public string DeepSeekModel { get; set; } = "deepseek-v4-flash";
    public string DeepSeekBaseUrl { get; set; } = "https://api.deepseek.com/v1";

    public string OpenAiApiKey { get; set; } = "";
    public string OpenAiModel { get; set; } = "gpt-4o";
    public string OpenAiBaseUrl { get; set; } = "https://api.openai.com/v1";

    public string OllamaModel { get; set; } = "llama3";
    public string OllamaBaseUrl { get; set; } = "http://localhost:11434";

    // 远程 Qwen 端点（OpenAI 兼容，如 llama.cpp / llama-swap / vLLM 等局域网或 Tailscale 服务）
    public string RemoteQwenApiKey { get; set; } = "local";
    public string RemoteQwenModel { get; set; } = "qwen4-35b-a3b-ud-iq4_xs";
    public string RemoteQwenBaseUrl { get; set; } = "http://100.81.79.78:8080/v1";

    /// <summary>Ask DeepSeek-compatible models to emit reasoning. 启用模型思考模式（更慢、更贵）。</summary>
    public bool EnableModelThinking { get; set; }

    // ---- Decision ----

    public int DecisionTimeoutMs { get; set; } = 30000;

    /// <summary>
    /// Upper bound for one out-of-combat decision (card reward / map / shop / rest site / treasure /
    /// event / card selection): used both as the single request timeout and as the outer cap the room
    /// patches apply around the decision. 非战斗决策的上限时间（单次请求超时 + 房间补丁外层上限）。
    /// </summary>
    public int NonCombatDecisionTimeoutMs { get; set; } = 45000;

    /// <summary>
    /// 多人地图投票：AI 调用模型前先等待队友投票的最长时间（秒）。窗口内任一队友投出可达节点，
    /// AI 直接跟随其坐标而不再调用模型；超时后回退到 LLM 自主决策。0 表示不等待。
    /// </summary>
    public int MapVoteFollowSeconds { get; set; } = 30;

    /// <summary>
    /// AI 托管：开启后由内置 LLM 后端接管**你本人这个座位**——单人局走 SoloRunController，
    /// 多人局（房主/客户端）走 LocalTakeoverAutopilot（出牌/药水/结束回合/选路/奖励/事件/商店/篝火/选牌）。
    /// 不会新增额外座位；关闭后立即释放控制权。
    /// </summary>
    public bool EnableAiTakeover { get; set; }

    /// <summary>
    /// 切换「AI 托管」开关的全局快捷键，例如 <c>F1</c>、<c>F2</c>、<c>Ctrl+F1</c>。
    /// 留空表示禁用快捷键。
    /// </summary>
    public string TakeoverHotkey { get; set; } = "F1";

    /// <summary>
    /// Hard cap for processing one combat turn with the built-in backend. The dsh bridge keeps its own
    /// (much larger) budget because an external agent legitimately thinks for minutes.
    /// 内置后端单个战斗回合的硬上限。
    /// </summary>
    public int CombatTurnBudgetSeconds { get; set; } = 45;

    /// <summary>
    /// dsh path: when the external agent asks to end the turn while playable cards are still in
    /// hand, refuse the first request and list them; the next request always goes through (so a
    /// deliberately kept card can never deadlock the turn).
    /// dsh 结束回合时若手牌仍有可打牌，先拒绝一次并列出剩余牌。
    /// </summary>
    public bool EndTurnHandGuard { get; set; } = true;

    public int NonCombatRetryCount { get; set; } = 2;

    /// <summary>Put the draw / discard / exhaust pile contents into combat prompts. 战斗提示词中包含牌堆内容。</summary>
    public bool EnablePileDetail { get; set; } = true;

    /// <summary>Let the AI call read-only tools (read_pile / card_info / read_relics …) during combat decisions. 允许 AI 主动读取信息。</summary>
    public bool EnableReadTools { get; set; } = true;

    /// <summary>Same tool access for out-of-combat decisions (map / reward / shop / rest / event). 战斗外决策也允许调用工具。</summary>
    public bool EnableOutOfCombatReadTools { get; set; } = true;

    /// <summary>
    /// Lets the AI capture the current game screen and attach it to the follow-up request.
    /// Only models with image input support can use it. 允许 AI 截取当前游戏画面（仅视觉模型有效）。
    /// </summary>
    public bool EnableScreenshotTool { get; set; }

    /// <summary>Custom display name for the AI. Empty falls back to a fixed default. AI 的自定义昵称。</summary>
    public string AiNickname { get; set; } = "";

    // ---- 单人托管（AI 独自爬塔）----

    /// <summary>Character id used by the "start AI solo climb" button; empty = random.</summary>
    public string SoloCharacterId { get; set; } = "";

    /// <summary>Ascension level for a new AI solo climb; 0 = no ascension. 单人爬塔的进阶难度。</summary>
    public int SoloAscensionLevel { get; set; }

    // ---- External agent bridge (dsh) ----

    /// <summary>Starts the local TCP bridge an external dsh plugin connects to. 启动外部 Agent 桥接。</summary>
    public bool EnableAgentBridge { get; set; }

    /// <summary>Loopback port the dsh plugin connects to. 外部 Agent 桥接端口。</summary>
    public int AgentBridgePort { get; set; } = 26333;

    /// <summary>Optional request token; empty means any local process may connect. 可选的请求 token。</summary>
    public string AgentBridgeToken { get; set; } = "";

    /// <summary>Allows the external agent to perform actions (not just read state). 允许外部 Agent 执行动作。</summary>
    public bool AgentBridgeAllowActions { get; set; } = true;

    /// <summary>
    /// How long the external agent may stay silent before the AI stops waiting and hands the
    /// decision to its own backend. 0 disables the fallback (keep waiting like before).
    /// dsh 静默多少秒后回退到自带后端；0 = 不回退。
    /// </summary>
    public int AgentFallbackSeconds { get; set; } = 30;

    // ---- Maintenance ----

    public bool AutoRefreshCache { get; set; } = true;
    public bool EnableDecisionLog { get; set; } = true;
    public bool EnableTrafficLog { get; set; }
    public int LogRetention { get; set; } = 5;

    public void ResetToDefaults()
    {
        var defaults = new AiSettings();

        SettingsSchemaVersion = CurrentSchemaVersion;
        ActiveBackend = defaults.ActiveBackend;
        DeepSeekApiKey = defaults.DeepSeekApiKey;
        DeepSeekModel = defaults.DeepSeekModel;
        DeepSeekBaseUrl = defaults.DeepSeekBaseUrl;
        OpenAiApiKey = defaults.OpenAiApiKey;
        OpenAiModel = defaults.OpenAiModel;
        OpenAiBaseUrl = defaults.OpenAiBaseUrl;
        OllamaModel = defaults.OllamaModel;
        OllamaBaseUrl = defaults.OllamaBaseUrl;
        RemoteQwenApiKey = defaults.RemoteQwenApiKey;
        RemoteQwenModel = defaults.RemoteQwenModel;
        RemoteQwenBaseUrl = defaults.RemoteQwenBaseUrl;
        EnableModelThinking = defaults.EnableModelThinking;

        DecisionTimeoutMs = defaults.DecisionTimeoutMs;
        NonCombatDecisionTimeoutMs = defaults.NonCombatDecisionTimeoutMs;
        MapVoteFollowSeconds = defaults.MapVoteFollowSeconds;
        EnableAiTakeover = defaults.EnableAiTakeover;
        TakeoverHotkey = defaults.TakeoverHotkey;
        CombatTurnBudgetSeconds = defaults.CombatTurnBudgetSeconds;
        EndTurnHandGuard = defaults.EndTurnHandGuard;
        NonCombatRetryCount = defaults.NonCombatRetryCount;
        EnablePileDetail = defaults.EnablePileDetail;
        EnableReadTools = defaults.EnableReadTools;
        EnableOutOfCombatReadTools = defaults.EnableOutOfCombatReadTools;
        EnableScreenshotTool = defaults.EnableScreenshotTool;
        AiNickname = defaults.AiNickname;

        SoloCharacterId = defaults.SoloCharacterId;
        SoloAscensionLevel = defaults.SoloAscensionLevel;

        EnableAgentBridge = defaults.EnableAgentBridge;
        AgentBridgePort = defaults.AgentBridgePort;
        AgentBridgeToken = defaults.AgentBridgeToken;
        AgentBridgeAllowActions = defaults.AgentBridgeAllowActions;
        AgentFallbackSeconds = defaults.AgentFallbackSeconds;

        AutoRefreshCache = defaults.AutoRefreshCache;
        EnableDecisionLog = defaults.EnableDecisionLog;
        EnableTrafficLog = defaults.EnableTrafficLog;
        LogRetention = defaults.LogRetention;
    }
}
