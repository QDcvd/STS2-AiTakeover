using Godot;
using STS2RitsuLib;
using STS2RitsuLib.Settings;
using STS2RitsuLib.Ui.Toast;
using STS2RitsuLib.Utils.Persistence;
using AiTakeover.AiTakeoverCode.Agent;
using AiTakeover.AiTakeoverCode.Backend;
using AiTakeover.AiTakeoverCode.Cache;
using AiTakeover.AiTakeoverCode.Compat;
using AiTakeover.AiTakeoverCode.Solo;
using AiTakeover.AiTakeoverCode.Localization;

namespace AiTakeover.AiTakeoverCode.Settings;

/// <summary>
/// RitsuLib settings page for every user-editable option. All controls bind directly to the
/// live <see cref="AiSettings"/> / <see cref="PersonalityData"/> instances, so changes apply
/// immediately and are persisted by RitsuLib.
/// </summary>
public static class AiSettingsPage
{
    private const string LogDir = ModPaths.LogDir;

    private static readonly string[] BackendNames = ["DeepSeek", "OpenAI", "Ollama", "RemoteQwen"];

    // ---- AiSettings bindings ----

    private static ModSettingsValueBinding<AiSettings, string> B(Func<AiSettings, string> get, Action<AiSettings, string> set) =>
        new(MainFile.ModId, AiSettingsStore.DataKey, SaveScope.Global, get, set);

    private static ModSettingsValueBinding<AiSettings, bool> B(Func<AiSettings, bool> get, Action<AiSettings, bool> set) =>
        new(MainFile.ModId, AiSettingsStore.DataKey, SaveScope.Global, get, set);

    private static ModSettingsValueBinding<AiSettings, int> B(Func<AiSettings, int> get, Action<AiSettings, int> set) =>
        new(MainFile.ModId, AiSettingsStore.DataKey, SaveScope.Global, get, set);

    private static readonly ModSettingsValueBinding<AiSettings, string> ActiveBackend =
        B(s => s.ActiveBackend, (s, v) => s.ActiveBackend = v);

    // API keys are never read back into the settings UI: the field always starts empty, so the stored
    // key is not shown on screen. Committing a value replaces the key; an empty commit is ignored
    // (focus loss without typing) — use the "clear key" rows to remove a key.
    private static readonly ModSettingsValueBinding<AiSettings, string> DeepSeekApiKey =
        B(_ => "",
            (s, v) => { if (!string.IsNullOrEmpty(v)) s.DeepSeekApiKey = v; });
    private static readonly ModSettingsValueBinding<AiSettings, string> DeepSeekModel =
        B(s => s.DeepSeekModel, (s, v) => s.DeepSeekModel = v);
    private static readonly ModSettingsValueBinding<AiSettings, string> DeepSeekBaseUrl =
        B(s => s.DeepSeekBaseUrl, (s, v) => s.DeepSeekBaseUrl = v);

    private static readonly ModSettingsValueBinding<AiSettings, string> OpenAiApiKey =
        B(_ => "",
            (s, v) => { if (!string.IsNullOrEmpty(v)) s.OpenAiApiKey = v; });
    private static readonly ModSettingsValueBinding<AiSettings, string> OpenAiModel =
        B(s => s.OpenAiModel, (s, v) => s.OpenAiModel = v);
    private static readonly ModSettingsValueBinding<AiSettings, string> OpenAiBaseUrl =
        B(s => s.OpenAiBaseUrl, (s, v) => s.OpenAiBaseUrl = v);

    private static readonly ModSettingsValueBinding<AiSettings, string> OllamaModel =
        B(s => s.OllamaModel, (s, v) => s.OllamaModel = v);
    private static readonly ModSettingsValueBinding<AiSettings, string> OllamaBaseUrl =
        B(s => s.OllamaBaseUrl, (s, v) => s.OllamaBaseUrl = v);

    private static readonly ModSettingsValueBinding<AiSettings, string> RemoteQwenApiKey =
        B(_ => "",
            (s, v) => { if (!string.IsNullOrEmpty(v)) s.RemoteQwenApiKey = v; });
    private static readonly ModSettingsValueBinding<AiSettings, string> RemoteQwenModel =
        B(s => s.RemoteQwenModel, (s, v) => s.RemoteQwenModel = v);
    private static readonly ModSettingsValueBinding<AiSettings, string> RemoteQwenBaseUrl =
        B(s => s.RemoteQwenBaseUrl, (s, v) => s.RemoteQwenBaseUrl = v);

    private static readonly ModSettingsValueBinding<AiSettings, bool> EnableModelThinking =
        B(s => s.EnableModelThinking, (s, v) => s.EnableModelThinking = v);

    private static readonly ModSettingsValueBinding<AiSettings, int> DecisionTimeoutMs =
        B(s => s.DecisionTimeoutMs, (s, v) => s.DecisionTimeoutMs = v);
    private static readonly ModSettingsValueBinding<AiSettings, int> NonCombatDecisionTimeoutMs =
        B(s => s.NonCombatDecisionTimeoutMs, (s, v) => s.NonCombatDecisionTimeoutMs = v);
    private static readonly ModSettingsValueBinding<AiSettings, int> MapVoteFollowSeconds =
        B(s => s.MapVoteFollowSeconds, (s, v) => s.MapVoteFollowSeconds = v);
    private static readonly ModSettingsValueBinding<AiSettings, int> CombatTurnBudgetSeconds =
        B(s => s.CombatTurnBudgetSeconds, (s, v) => s.CombatTurnBudgetSeconds = v);
    private static readonly ModSettingsValueBinding<AiSettings, int> NonCombatRetryCount =
        B(s => s.NonCombatRetryCount, (s, v) => s.NonCombatRetryCount = v);

    private static readonly ModSettingsValueBinding<AiSettings, bool> EnablePileDetail =
        B(s => s.EnablePileDetail, (s, v) => s.EnablePileDetail = v);
    private static readonly ModSettingsValueBinding<AiSettings, bool> EnableReadTools =
        B(s => s.EnableReadTools, (s, v) => s.EnableReadTools = v);
    private static readonly ModSettingsValueBinding<AiSettings, bool> EnableOutOfCombatReadTools =
        B(s => s.EnableOutOfCombatReadTools, (s, v) => s.EnableOutOfCombatReadTools = v);
    private static readonly ModSettingsValueBinding<AiSettings, bool> EnableScreenshotTool =
        B(s => s.EnableScreenshotTool, (s, v) => s.EnableScreenshotTool = v);
    private static readonly ModSettingsValueBinding<AiSettings, bool> EndTurnHandGuard =
        B(s => s.EndTurnHandGuard, (s, v) => s.EndTurnHandGuard = v);

    private static readonly ModSettingsValueBinding<AiSettings, bool> EnableAiTakeover =
        B(s => s.EnableAiTakeover, (s, v) => s.EnableAiTakeover = v);
    private static readonly ModSettingsValueBinding<AiSettings, string> SoloCharacter =
        B(s => s.SoloCharacterId, (s, v) => s.SoloCharacterId = v);
    private static readonly ModSettingsValueBinding<AiSettings, int> SoloAscension =
        B(s => s.SoloAscensionLevel, (s, v) => s.SoloAscensionLevel = v);
    private static readonly ModSettingsValueBinding<AiSettings, string> AiNickname =
        B(s => s.AiNickname, (s, v) => s.AiNickname = AiNames.Normalize(v));
    private static readonly ModSettingsValueBinding<AiSettings, string> TakeoverHotkey =
        B(s => s.TakeoverHotkey, (s, v) => s.TakeoverHotkey = (v ?? "").Trim());

    // ---- External agent bridge (dsh) ----

    private static readonly ModSettingsValueBinding<AiSettings, bool> EnableAgentBridge =
        B(s => s.EnableAgentBridge, (s, v) => s.EnableAgentBridge = v);
    private static readonly ModSettingsValueBinding<AiSettings, int> AgentBridgePort =
        B(s => s.AgentBridgePort, (s, v) => s.AgentBridgePort = v);
    private static readonly ModSettingsValueBinding<AiSettings, string> AgentBridgeToken =
        B(s => s.AgentBridgeToken, (s, v) => s.AgentBridgeToken = v);
    private static readonly ModSettingsValueBinding<AiSettings, bool> AgentBridgeAllowActions =
        B(s => s.AgentBridgeAllowActions, (s, v) => s.AgentBridgeAllowActions = v);
    private static readonly ModSettingsValueBinding<AiSettings, int> AgentFallbackSeconds =
        B(s => s.AgentFallbackSeconds, (s, v) => s.AgentFallbackSeconds = v);
    private static readonly ModSettingsValueBinding<AiSettings, bool> AutoRefreshCache =
        B(s => s.AutoRefreshCache, (s, v) => s.AutoRefreshCache = v);
    private static readonly ModSettingsValueBinding<AiSettings, bool> EnableDecisionLog =
        B(s => s.EnableDecisionLog, (s, v) => s.EnableDecisionLog = v);
    private static readonly ModSettingsValueBinding<AiSettings, bool> EnableTrafficLog =
        B(s => s.EnableTrafficLog, (s, v) => s.EnableTrafficLog = v);
    private static readonly ModSettingsValueBinding<AiSettings, int> LogRetention =
        B(s => s.LogRetention, (s, v) => s.LogRetention = v);

    /// <summary>
    /// Registers the settings entry point plus one child page per category. The single page grew to
    /// well over a hundred rows, so the mod page is now a category list and every category opens its
    /// own page (child of the mod page, same sidebar group, reachable from search too).
    /// 设置页拆分为「主页导航 + 每个分类一页」。
    /// </summary>
    public static void Register()
    {
        RegisterLandingPage();

        RegisterCategoryPage("engine", 10, ConfigureEngine,
            S("settings.section.engine", "AI Engine"),
            S("settings.section.engine.desc", "AI 后端、接口地址、模型与连通性测试。"));
        RegisterCategoryPage("decision", 20, ConfigureDecision,
            S("settings.section.decision", "Decisions"),
            S("settings.section.decision.desc", "决策超时、重试，以及 AI 可调用的读取工具与截图。"));
        RegisterCategoryPage("solo", 70, ConfigureSolo,
            S("settings.section.solo", "Solo Climb"),
            S("settings.section.solo.desc", "单人 AI 爬塔：角色、进阶、启动与暂停。"));
        RegisterCategoryPage("agent", 80, ConfigureAgent,
            S("settings.section.agent", "External Agent (dsh)"),
            S("settings.section.agent.desc", "dsh 外部 Agent 桥接：端口、令牌、接管与聊天。"));
        RegisterCategoryPage("maintenance", 90, ConfigureMaintenance,
            S("settings.section.maintenance", "Maintenance"),
            S("settings.section.maintenance.desc", "内容缓存、日志与恢复默认。"));
    }

    private static void RegisterLandingPage()
    {
        RitsuLibFramework.RegisterModSettings(MainFile.ModId, page => page
            .WithTitle(S("settings.page.title", "AI Teammate"))
            .WithModDisplayName(S("settings.page.title", "AI Teammate"))
            .WithDescription(S("settings.page.description", "Each category has its own page — pick one below."))
            .WithVisibleOnHostSurfaces(ModSettingsHostSurface.All)
            .AddSection("categories", section => section
                .WithTitle(S("settings.categories.title", "Categories"))
                .AddSubpage("open_engine", S("settings.section.engine", "AI Engine"), "engine",
                    S("settings.category.open", "Open"),
                    S("settings.section.engine.desc", "AI 后端、接口地址、模型与连通性测试。"))
                .AddSubpage("open_decision", S("settings.section.decision", "Decisions"), "decision",
                    S("settings.category.open", "Open"),
                    S("settings.section.decision.desc", "决策超时、重试，以及 AI 可调用的读取工具与截图。"))
                .AddSubpage("open_solo", S("settings.section.solo", "Solo Climb"), "solo",
                    S("settings.category.open", "Open"),
                    S("settings.section.solo.desc", "单人 AI 爬塔：角色、进阶、启动与暂停。"))
                .AddSubpage("open_agent", S("settings.section.agent", "External Agent (dsh)"), "agent",
                    S("settings.category.open", "Open"),
                    S("settings.section.agent.desc", "dsh 外部 Agent 桥接：端口、令牌、接管与聊天。"))
                .AddSubpage("open_maintenance", S("settings.section.maintenance", "Maintenance"), "maintenance",
                    S("settings.category.open", "Open"),
                    S("settings.section.maintenance.desc", "内容缓存、日志与恢复默认。"))
            ));
    }

    /// <summary>
    /// Registers one category page. Failure is logged instead of thrown: a broken page must not take
    /// the rest of the settings (or the mod) down with it.
    /// 注册单个分类页；失败只记日志，不影响其它页面。
    /// </summary>
    private static void RegisterCategoryPage(string pageId, int sortOrder,
        Action<ModSettingsSectionBuilder> configure, ModSettingsText title, ModSettingsText description)
    {
        try
        {
            RitsuLibFramework.RegisterModSettings(MainFile.ModId, page => page
                .AsChildOf(MainFile.ModId)
                .WithSortOrder(sortOrder)
                .WithTitle(title)
                .WithDescription(description)
                .WithVisibleOnHostSurfaces(ModSettingsHostSurface.All)
                .AddSection(pageId, configure), pageId);
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Settings] 注册设置页 {pageId} 失败: {ex.Message}");
        }
    }

    private static void ConfigureEngine(ModSettingsSectionBuilder section) => section
                .AddChoice("active_backend", S("settings.backend.active", "Active backend"), ActiveBackend,
                    BackendNames.Select(name => new ModSettingsChoiceOption<string>(name, ModSettingsText.Literal(name))),
                    description: S("settings.backend.active.desc", "The LLM service used for decisions and chat."),
                    presentation: ModSettingsChoicePresentation.Dropdown)
                .AddString("deepseek_api_key", S("settings.backend.deepseek_key", "DeepSeek API Key"), DeepSeekApiKey,
                    placeholder: ApiKeyPlaceholder(s => s.DeepSeekApiKey),
                    description: S("settings.backend.deepseek_key.desc",
                        "The saved key is never shown. Type a new key to replace it, or use the clear row below."))
                    .WithEntryVisibleWhen("deepseek_api_key", () => IsBackend("DeepSeek"))
                .AddDynamicChoice("deepseek_model", S("settings.backend.deepseek_model.pick", "DeepSeek model list"),
                    DeepSeekModel,
                    () => BuildModelOptions("DeepSeek", AiSettingsStore.Current.DeepSeekModel),
                    description: S("settings.backend.model_pick.desc",
                        "Models reported by the endpoint. Pick one to use it; “Fetch models” refreshes this list."),
                    presentation: ModSettingsChoicePresentation.Dropdown)
                    .WithEntryVisibleWhen("deepseek_model", () => IsBackend("DeepSeek"))
                .AddString("deepseek_base_url", S("settings.backend.deepseek_url", "DeepSeek Base URL"), DeepSeekBaseUrl)
                    .WithEntryVisibleWhen("deepseek_base_url", () => IsBackend("DeepSeek"))
                .AddButton("deepseek_api_key_clear", S("settings.backend.deepseek_key.clear", "Clear DeepSeek key"),
                    S("settings.backend.deepseek_key.clear.button", "Clear key"), ClearDeepSeekApiKey,
                    ModSettingsButtonTone.Normal,
                    S("settings.backend.deepseek_key.clear.desc", "Remove the saved DeepSeek key from this PC."))
                    .WithEntryVisibleWhen("deepseek_api_key_clear", () => IsBackend("DeepSeek"))
                .AddString("openai_api_key", S("settings.backend.openai_key", "OpenAI API Key"), OpenAiApiKey,
                    placeholder: ApiKeyPlaceholder(s => s.OpenAiApiKey),
                    description: S("settings.backend.openai_key.desc",
                        "The saved key is never shown. Type a new key to replace it, or use the clear row below."))
                    .WithEntryVisibleWhen("openai_api_key", () => IsBackend("OpenAI"))
                .AddDynamicChoice("openai_model", S("settings.backend.openai_model.pick", "OpenAI model list"),
                    OpenAiModel,
                    () => BuildModelOptions("OpenAI", AiSettingsStore.Current.OpenAiModel),
                    description: S("settings.backend.model_pick.desc",
                        "Models reported by the endpoint. Pick one to use it; “Fetch models” refreshes this list."),
                    presentation: ModSettingsChoicePresentation.Dropdown)
                    .WithEntryVisibleWhen("openai_model", () => IsBackend("OpenAI"))
                .AddString("openai_base_url", S("settings.backend.openai_url", "OpenAI Base URL"), OpenAiBaseUrl)
                    .WithEntryVisibleWhen("openai_base_url", () => IsBackend("OpenAI"))
                .AddButton("openai_api_key_clear", S("settings.backend.openai_key.clear", "Clear OpenAI key"),
                    S("settings.backend.openai_key.clear.button", "Clear key"), ClearOpenAiApiKey,
                    ModSettingsButtonTone.Normal,
                    S("settings.backend.openai_key.clear.desc", "Remove the saved OpenAI key from this PC."))
                    .WithEntryVisibleWhen("openai_api_key_clear", () => IsBackend("OpenAI"))
                .AddString("remoteqwen_api_key", S("settings.backend.remoteqwen_key", "Remote Qwen API Key"), RemoteQwenApiKey,
                    placeholder: ApiKeyPlaceholder(s => s.RemoteQwenApiKey),
                    description: S("settings.backend.remoteqwen_key.desc",
                        "Key for the remote OpenAI-compatible endpoint. The saved key is never shown; use the clear row below to remove it."))
                    .WithEntryVisibleWhen("remoteqwen_api_key", () => IsBackend("RemoteQwen"))
                .AddDynamicChoice("remoteqwen_model", S("settings.backend.remoteqwen_model.pick", "Remote Qwen model list"),
                    RemoteQwenModel,
                    () => BuildModelOptions("RemoteQwen", AiSettingsStore.Current.RemoteQwenModel),
                    description: S("settings.backend.model_pick.desc",
                        "Models reported by the endpoint. Pick one to use it; “Fetch models” refreshes this list."),
                    presentation: ModSettingsChoicePresentation.Dropdown)
                    .WithEntryVisibleWhen("remoteqwen_model", () => IsBackend("RemoteQwen"))
                .AddString("remoteqwen_base_url", S("settings.backend.remoteqwen_url", "Remote Qwen Base URL"), RemoteQwenBaseUrl)
                    .WithEntryVisibleWhen("remoteqwen_base_url", () => IsBackend("RemoteQwen"))
                .AddButton("remoteqwen_api_key_clear", S("settings.backend.remoteqwen_key.clear", "Clear Remote Qwen key"),
                    S("settings.backend.remoteqwen_key.clear.button", "Clear key"), ClearRemoteQwenApiKey,
                    ModSettingsButtonTone.Normal,
                    S("settings.backend.remoteqwen_key.clear.desc", "Remove the saved Remote Qwen key from this PC."))
                    .WithEntryVisibleWhen("remoteqwen_api_key_clear", () => IsBackend("RemoteQwen"))
                .AddDynamicChoice("ollama_model", S("settings.backend.ollama_model.pick", "Ollama model list"),
                    OllamaModel,
                    () => BuildModelOptions("Ollama", AiSettingsStore.Current.OllamaModel),
                    description: S("settings.backend.model_pick.desc",
                        "Models reported by the endpoint. Pick one to use it; “Fetch models” refreshes this list."),
                    presentation: ModSettingsChoicePresentation.Dropdown)
                    .WithEntryVisibleWhen("ollama_model", () => IsBackend("Ollama"))
                .AddString("ollama_base_url", S("settings.backend.ollama_url", "Ollama Base URL"), OllamaBaseUrl)
                    .WithEntryVisibleWhen("ollama_base_url", () => IsBackend("Ollama"))
                .AddToggle("thinking", S("settings.backend.thinking", "Enable model thinking"), EnableModelThinking,
                    description: S("settings.backend.thinking.desc", "The model produces more reasoning, at the cost of slower responses and higher usage."))
                .AddButton("fetch_models", S("settings.backend.fetch.label", "Available models"),
                    S("settings.backend.fetch.button", "Fetch models"), FetchModels,
                    ModSettingsButtonTone.Normal,
                    S("settings.backend.fetch.desc",
                        "Asks the active backend which models it serves (GET /models, or Ollama /api/tags) and fills the model list above."))
                .AddButton("test_connection", S("settings.backend.test.label", "Test connection"),
                    S("settings.backend.test.button", "Test backend"), TestConnection,
                    ModSettingsButtonTone.Accent,
                    S("settings.backend.test.desc", "Send a minimal request to the active backend."));
    private static void ConfigureDecision(ModSettingsSectionBuilder section) => section
                .AddIntSlider("decision_timeout", S("settings.decision.timeout", "Combat decision timeout (ms)"), DecisionTimeoutMs,
                    5000, 120000, 1000,
                    description: S("settings.decision.timeout.desc", "Maximum wait for a single combat decision."))
                .AddIntSlider("non_combat_timeout", S("settings.decision.non_combat_timeout", "Out-of-combat decision limit (ms)"),
                    NonCombatDecisionTimeoutMs, 5000, 180000, 1000,
                    description: S("settings.decision.non_combat_timeout.desc",
                        "Upper bound for one card reward / map / shop / rest site / treasure / event decision: the request timeout and the outer cap the room patches apply."))
                .AddIntSlider("map_vote_follow", S("settings.decision.map_vote_follow", "Follow teammate map vote (s)"),
                    MapVoteFollowSeconds, 0, 300, 5,
                    description: S("settings.decision.map_vote_follow.desc",
                        "On a map vote, wait this long for a teammate's vote before asking the model; if a teammate has voted on a reachable node, follow them instead. 0 disables waiting."))
                .AddIntSlider("combat_turn_budget", S("settings.decision.combat_turn_budget", "Combat turn hard limit (s)"),
                    CombatTurnBudgetSeconds, 15, 180, 5,
                    description: S("settings.decision.combat_turn_budget.desc",
                        "Hard cap for processing one combat turn with the built-in backend. The dsh bridge keeps its own, larger budget."))
                .AddToggle("end_turn_hand_guard", S("settings.decision.end_turn_hand_guard", "Check the hand before ending the turn"),
                    EndTurnHandGuard,
                    description: S("settings.decision.end_turn_hand_guard.desc",
                        "When dsh asks to end the turn with playable cards still in hand, refuse that one request and list them; the next sts2_end_turn goes through. Costs one extra round trip."))
                .AddIntSlider("non_combat_retry", S("settings.decision.retry", "Out-of-combat retries"), NonCombatRetryCount,
                    0, 5, 1,
                    description: S("settings.decision.retry.desc", "Retries after a failed card, event, or shop decision."))
                .AddToggle("pile_detail", S("settings.decision.pile_detail", "Show pile contents to the AI"), EnablePileDetail,
                    description: S("settings.decision.pile_detail.desc",
                        "Include the draw, discard and exhaust pile contents in combat prompts. Turn off for small-context local models."))
                .AddToggle("read_tools", S("settings.decision.read_tools", "Tools in combat decisions"), EnableReadTools,
                    description: S("settings.decision.read_tools.desc",
                        "Allow one extra request per combat decision so the AI can call read tools (piles, relics, potions, teammates) before acting. Costs extra tokens and latency."))
                .AddToggle("read_tools_out_of_combat", S("settings.decision.read_tools_out_of_combat", "Tools in out-of-combat decisions"),
                    EnableOutOfCombatReadTools,
                    description: S("settings.decision.read_tools_out_of_combat.desc",
                        "Allow up to two extra requests for map / reward / shop / rest / event decisions so the AI can inspect the map, relics, potions and deck on demand."))
                .AddToggle("screenshot_tool", S("settings.decision.screenshot", "Let the AI see the game screen"),
                    EnableScreenshotTool,
                    description: S("settings.decision.screenshot.desc",
                        "Adds a screenshot tool to decisions. The current frame is attached to the follow-up request as an image; only vision-capable models can use it, and it costs extra tokens."))
                .AddParagraph("screenshot_model_hint", ModSettingsText.Dynamic(() => DescribeActiveModelVision()))
                    .WithEntryVisibleWhen("screenshot_model_hint", () => AiSettingsStore.Current.EnableScreenshotTool);
    private static void ConfigureSolo(ModSettingsSectionBuilder section) => section
                .AddToggle("ai_takeover", S("settings.solo.enabled", "AI takeover"), EnableAiTakeover,
                    description: S("settings.solo.enabled.desc", "When enabled, the AI drives your own seat: singleplayer runs and multiplayer runs alike (cards, potions, end turn, map, rewards, events, shop, rest, card picks). No extra seat is added; turning it off releases control at once. Press F1 in game to toggle this switch."))
                .AddDynamicChoice("solo_character", S("settings.solo.character", "AI character"), SoloCharacter,
                    BuildSoloCharacterOptions,
                    description: S("settings.solo.character.desc", "Character used by “Start AI Climb”; in-combat behavior is decided by the personality and LLM."),
                    presentation: ModSettingsChoicePresentation.Dropdown)
                .AddIntSlider("solo_ascension", S("settings.solo.ascension", "Ascension level"), SoloAscension,
                    0, MegaCrit.Sts2.Core.Entities.Ascension.AscensionManager.maxAscensionAllowed, 1,
                    valueFormatter: level => level <= 0
                        ? AiLoc.T("settings.solo.ascension.none", "None")
                        : level.ToString(),
                    description: S("settings.solo.ascension.desc", "Ascension level used by “Start AI Climb”. Higher levels apply the usual ascension rules to the AI's run."))
                .AddButton("start_solo_run", S("settings.solo.start.label", "Start AI solo climb"),
                    S("settings.solo.start.button", "Start new run"), StartSoloRun,
                    ModSettingsButtonTone.Accent,
                    S("settings.solo.start.desc", "Immediately start a singleplayer run controlled by the AI from the main menu."))
                .AddButton("solo_pause", S("settings.solo.pause.label", "Pause / Resume AI"),
                    S("settings.solo.pause.button", "Toggle"), ToggleSoloPause,
                    ModSettingsButtonTone.Normal,
                    S("settings.solo.pause.desc", "Pause or resume the AI's automation now."))
                .AddString("ai_nickname", S("settings.nickname.label", "AI nickname"), AiNickname,
                    description: S("settings.nickname.desc", "Display name of the AI in prompts and tools. Leave empty to use the default name."))
                .AddString("takeover_hotkey", S("settings.solo.hotkey", "Toggle hotkey"), TakeoverHotkey,
                    maxLength: 32,
                    description: S("settings.solo.hotkey.desc", "Global hotkey that toggles AI takeover, e.g. F1, F2, H or Ctrl+F1. Leave empty to disable the hotkey."));
    private static void ConfigureAgent(ModSettingsSectionBuilder section) => section
                .AddToggle("agent_bridge", S("settings.agent.enabled", "Enable external agent bridge"), EnableAgentBridge,
                    description: S("settings.agent.enabled.desc",
                        "Opens a localhost-only port that the dsh plugin connects to. The external agent can read the game and, if allowed below, play it."))
                .AddIntSlider("agent_port", S("settings.agent.port", "Bridge port"), AgentBridgePort,
                    1024, 65535, 1,
                    description: S("settings.agent.port.desc",
                        "Must match the port in the dsh plugin config (default 26333)."))
                .AddString("agent_token", S("settings.agent.token", "Access token"), AgentBridgeToken,
                    description: S("settings.agent.token.desc",
                        "Optional. When set, the dsh plugin must send the same token. Leave empty to allow any local process."))
                .AddToggle("agent_actions", S("settings.agent.actions", "Allow the external agent to play"), AgentBridgeAllowActions,
                    description: S("settings.agent.actions.desc",
                        "Turn off to expose read-only tools. Actions are singleplayer-only and are refused while \"AI climbs alone\" is active."))
                .AddIntSlider("agent_fallback", S("settings.agent.fallback", "Fall back when dsh is silent"), AgentFallbackSeconds,
                    0, 300, 5,
                    description: S("settings.agent.fallback.desc",
                        "Seconds the AI waits for dsh before using its own backend. When no dsh request arrived for that long, decisions skip the bridge entirely, so a connected-but-idle agent can no longer freeze the AI. 0 keeps waiting forever."))
                .AddParagraph("agent_status", ModSettingsText.Dynamic(DescribeAgentBridgeStatus))
                .AddButton("agent_restart", S("settings.agent.restart.label", "Bridge"),
                    S("settings.agent.restart.button", "Restart"), RestartAgentBridge,
                    ModSettingsButtonTone.Normal,
                    S("settings.agent.restart.desc", "Apply the port/token changes immediately and rebind the bridge."));
    private static void ConfigureMaintenance(ModSettingsSectionBuilder section) => section
                .AddToggle("auto_cache", S("settings.maintenance.auto_cache", "Auto-refresh content cache"), AutoRefreshCache,
                    description: S("settings.maintenance.auto_cache.desc", "Regenerate the card, relic, and potion index when the game version changes."))
                .AddButton("regen_cache", S("settings.maintenance.cache.label", "Content cache"),
                    S("settings.maintenance.cache.button", "Regenerate now"), RegenerateCache)
                .AddToggle("decision_log", S("settings.maintenance.decision_log", "Decision log"), EnableDecisionLog,
                    description: S("settings.maintenance.decision_log.desc", "Record AI thoughts and actions to user://ai_takeover/logs."))
                .AddToggle("traffic_log", S("settings.maintenance.traffic_log", "Request/response log"), EnableTrafficLog,
                    description: S("settings.maintenance.traffic_log.desc", "Record full LLM requests and responses; large files, off by default."))
                .AddIntSlider("log_retention", S("settings.maintenance.retention", "Log retention count"), LogRetention, 1, 20, 1)
                .AddButton("open_log_dir", S("settings.maintenance.log_dir", "Log directory"),
                    S("settings.maintenance.log_dir.button", "Open"), OpenLogDirectory)
                .AddButton("reset_defaults", S("settings.maintenance.reset.label", "Reset all settings"),
                    S("settings.maintenance.reset.button", "Reset"), ResetToDefaults,
                    ModSettingsButtonTone.Danger,
                    S("settings.maintenance.reset.desc", "Restore all settings to defaults (including API keys); personality data is kept."));

    private static bool IsBackend(string name) =>
        string.Equals(AiSettingsStore.Current.ActiveBackend, name, StringComparison.Ordinal);

    // ---- External agent bridge ------------------------------------------------

    private static string DescribeAgentBridgeStatus()
    {
        try
        {
            if (!AiSettingsStore.Current.EnableAgentBridge)
                return AiLoc.T("settings.agent.status.off", "Off.");

            if (AgentBridgeService.IsRunning)
            {
                var port = AgentBridgeService.Port.ToString();
                var clients = AgentBridgeService.ConnectedClients;
                if (clients > 0)
                {
                    return AiLoc.T("settings.agent.status.connected",
                        "Running on 127.0.0.1:{Port} — {Count} dsh client(s) connected.",
                        ("Port", port), ("Count", clients.ToString()));
                }

                return AiLoc.T("settings.agent.status.running",
                    "Running on 127.0.0.1:{Port} — no dsh client connected yet.", ("Port", port));
            }

            var error = AgentBridgeService.LastError;
            return string.IsNullOrWhiteSpace(error)
                ? AiLoc.T("settings.agent.status.starting", "Starting…")
                : AiLoc.T("settings.agent.status.error", "Not running: {Message}", ("Message", error));
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static void RestartAgentBridge(IModSettingsUiActionHost host)
    {
        try
        {
            AgentBridgeService.Restart();
            RitsuToastService.ShowInfo(DescribeAgentBridgeStatus());
        }
        catch (Exception ex)
        {
            RitsuToastService.ShowError(ex.Message);
        }
    }

    private static IReadOnlyList<ModSettingsChoiceOption<string>> BuildSoloCharacterOptions()
    {
        return SoloRunController.GetSoloCharacterOptions()
            .Select(o => new ModSettingsChoiceOption<string>(o.Id, ModSettingsText.Literal(o.Name)))
            .ToList();
    }

    private static void StartSoloRun(IModSettingsUiActionHost host)
    {
        _ = StartSoloRunAsync();
    }

    private static async Task StartSoloRunAsync()
    {
        var (ok, message) = await SoloRunController.StartNewSoloRunAsync();
        if (ok)
            RitsuToastService.ShowInfo(message);
        else
            RitsuToastService.ShowError(message);
    }

    private static void ToggleSoloPause(IModSettingsUiActionHost host)
    {
        AiFlowControl.ToggleManualPause();
        if (AiFlowControl.IsPaused)
            RitsuToastService.ShowInfo(AiLoc.T("toast.solo_paused", "AI paused. Press again when you're ready to resume."));
        else
            RitsuToastService.ShowInfo(AiLoc.T("toast.solo_resumed", "AI resumed the climb."));
    }

    private static void TestConnection(IModSettingsUiActionHost host)
    {
        var backend = AiSettingsStore.Current.ActiveBackend;
        RitsuToastService.ShowInfo(AiLoc.T("toast.testing_backend", "Testing {Backend}…", ("Backend", backend)));
        _ = Task.Run(async () =>
        {
            var (success, message) = await BackendFactory.TestConnectionAsync(backend, CancellationToken.None);
            MainThread.Post(() =>
            {
                if (success)
                    RitsuToastService.ShowInfo(message);
                else
                    RitsuToastService.ShowError(message);
            });
        });
    }

    /// <summary>Model drop-down options: the fetched list, always including the currently typed model.</summary>
    private static IReadOnlyList<ModSettingsChoiceOption<string>> BuildModelOptions(string backend, string current)
    {
        var models = ModelCatalog.Get(backend).ToList();
        if (!string.IsNullOrWhiteSpace(current) && !models.Contains(current, StringComparer.Ordinal))
            models.Insert(0, current);
        if (models.Count == 0)
            models.Add("");

        return models
            .Select(model => new ModSettingsChoiceOption<string>(model,
                ModSettingsText.Literal(string.IsNullOrEmpty(model)
                    ? AiLoc.T("settings.backend.model_pick.empty", "No models fetched yet")
                    : model)))
            .ToList();
    }

    private static string ActiveModelName()
    {
        var settings = AiSettingsStore.Current;
        return settings.ActiveBackend switch
        {
            "OpenAI" => settings.OpenAiModel,
            "Ollama" => settings.OllamaModel,
            "RemoteQwen" => settings.RemoteQwenModel,
            _ => settings.DeepSeekModel
        };
    }

    /// <summary>Heuristic hint (never a hard block): is the active model likely to accept images?</summary>
    private static string DescribeActiveModelVision()
    {
        var model = ActiveModelName();
        if (string.IsNullOrWhiteSpace(model))
            return AiLoc.T("settings.decision.screenshot.model_missing",
                "No model is configured for the active backend.");

        return ModelCatalog.LooksVisionCapable(model)
            ? AiLoc.T("settings.decision.screenshot.model_ok",
                "Active model {Model} looks vision-capable.", ("Model", model))
            : AiLoc.T("settings.decision.screenshot.model_warn",
                "Active model {Model} does not look like a vision model; the screenshot tool will likely fail.",
                ("Model", model));
    }

    private static void FetchModels(IModSettingsUiActionHost host)
    {
        var backend = AiSettingsStore.Current.ActiveBackend;
        RitsuToastService.ShowInfo(AiLoc.T("toast.models_fetching", "Fetching the model list from {Backend}…",
            ("Backend", backend)));

        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var result = await ModelCatalog.RefreshAsync(backend, cts.Token);
            MainThread.Post(() =>
            {
                if (result.IsSuccess)
                {
                    RitsuToastService.ShowInfo(AiLoc.T("toast.models_fetched",
                        "{Count} models fetched for {Backend}.", ("Count", result.Models.Count.ToString()),
                        ("Backend", backend)));
                    RequestRefresh(host);
                }
                else
                {
                    RitsuToastService.ShowError(AiLoc.T("toast.models_fetch_failed",
                        "Could not fetch models: {Message}", ("Message", result.ErrorMessage)));
                }
            });
        });
    }

    private static void RequestRefresh(IModSettingsUiActionHost host)
    {
        try { host.RequestRefresh(); }
        catch { /* the settings page may already be closed */ }
    }

    /// <summary>Placeholder for a write-only cookie field, mirroring the API-key hint.</summary>
    private static ModSettingsText ApiKeyPlaceholder(Func<AiSettings, string> readKey) =>
        ModSettingsText.Dynamic(() => string.IsNullOrEmpty(readKey(AiSettingsStore.Current))
            ? AiLoc.T("settings.backend.key.empty", "Not set — paste your API key")
            : AiLoc.T("settings.backend.key.saved", "Saved — type a new key to replace it"));

    private static void ClearDeepSeekApiKey(IModSettingsUiActionHost host) =>
        ClearApiKey(host, DeepSeekApiKey, s => s.DeepSeekApiKey = "");

    private static void ClearOpenAiApiKey(IModSettingsUiActionHost host) =>
        ClearApiKey(host, OpenAiApiKey, s => s.OpenAiApiKey = "");

    private static void ClearRemoteQwenApiKey(IModSettingsUiActionHost host) =>
        ClearApiKey(host, RemoteQwenApiKey, s => s.RemoteQwenApiKey = "");

    private static void ClearApiKey(IModSettingsUiActionHost host,
        ModSettingsValueBinding<AiSettings, string> binding, Action<AiSettings> clear)
    {
        try
        {
            clear(AiSettingsStore.Current);
            host.MarkDirty(binding);
            host.RequestRefresh();
            AiSettingsStore.Save();
            RitsuToastService.ShowInfo(AiLoc.T("toast.api_key_cleared", "API key removed."));
        }
        catch (Exception ex)
        {
            RitsuToastService.ShowError(AiLoc.T("toast.api_key_clear_failed",
                "Could not remove the API key: {Error}", ("Error", ex.Message)));
        }
    }

    // ---- Voice (MiniMax TTS) ------------------------------------------------

    /// <summary>Dropdown options for the fetched voice list; always contains the current id.</summary>
    private static void RegenerateCache(IModSettingsUiActionHost host)
    {
        try
        {
            var cache = AiTakeoverManager.Instance.CacheService ?? new ContentCacheService();
            cache.RegenerateCache();
            RitsuToastService.ShowInfo(AiLoc.T("toast.cache_regenerated", "Content cache regenerated."));
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Settings] 重新生成缓存失败: {ex.Message}");
            RitsuToastService.ShowError(AiLoc.T("toast.cache_regen_failed", "Failed to regenerate the cache: {Message}",
                ("Message", ex.Message)));
        }
    }

    private static void OpenLogDirectory(IModSettingsUiActionHost host)
    {
        try
        {
            if (!ModPaths.EnsureDir(LogDir))
                return;

            OS.ShellOpen(ProjectSettings.GlobalizePath(LogDir));
        }
        catch (Exception ex)
        {
            MainFile.Logger.Warn($"[Settings] 打开日志目录失败: {ex.Message}");
        }
    }

    private static void ResetToDefaults(IModSettingsUiActionHost host)
    {
        AiSettingsStore.Current.ResetToDefaults();
        AiSettingsStore.Save();
        host.RequestRefresh();
        RitsuToastService.ShowInfo(AiLoc.T("toast.defaults_restored", "Settings restored to defaults."));
    }

    private static ModSettingsText S(string key, string fallback) => AiLoc.Settings(key, fallback);
}
