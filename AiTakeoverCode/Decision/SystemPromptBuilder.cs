using System.Text;
using AiTakeover.AiTakeoverCode.Localization;

namespace AiTakeover.AiTakeoverCode.Decision;

/// <summary>
/// 决策提示词的系统部分（固定文案；人格 / 长期记忆相关功能已移除）。
/// </summary>
public static class SystemPromptBuilder
{
    public static string BuildSystemPrompt(bool requireJson = false, bool includeTeamPrinciples = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine(AiLoc.T("prompt.system.intro",
            "You are the AI takeover player in Slay the Spire 2; you drive the local player's seat and act on the game state you are given."));

        if (includeTeamPrinciples)
            sb.AppendLine(AiLoc.T("prompt.system.team",
                "Teamwork: check teammates and synergy first, protect low-HP teammates, don't steal kills, and consult [reference material] before deciding."));

        sb.AppendLine(requireJson
            ? AiLoc.T("prompt.system.output_json", "Output requirement: return valid JSON only; output nothing else.")
            : AiLoc.T("prompt.system.output_text", "Output requirement: English, concise, like a real player; avoid generic analysis tone."));
        sb.AppendLine(AiLoc.T("prompt.system.output_language",
            "Output language: all player-facing text must be in English."));

        return sb.ToString();
    }

    /// <summary>
    /// System prompt for a run an external agent (dsh) drives: that agent brings its own persona, so
    /// the mod must not layer any personality profile on top of it. 外接 Agent 接管时不再注入人格设定。
    /// </summary>
    public static string BuildExternalAgentSystemPrompt(bool requireJson, bool includeTeamPrinciples)
    {
        var sb = new StringBuilder();
        sb.AppendLine(AiLoc.T("prompt.system.external_agent",
            "An external agent drives this run and defines the character's persona, voice and tactics; this mod injects no personality."));

        if (includeTeamPrinciples)
            sb.AppendLine(AiLoc.T("prompt.system.team",
                "Teamwork: check teammates and synergy first, protect low-HP teammates, don't steal kills, and consult [reference material] before deciding."));

        sb.AppendLine(requireJson
            ? AiLoc.T("prompt.system.output_json", "Output requirement: return valid JSON only; output nothing else.")
            : AiLoc.T("prompt.system.output_text", "Output requirement: English, concise, like a real player; avoid generic analysis tone."));
        sb.AppendLine(AiLoc.T("prompt.system.output_language",
            "Output language: all player-facing text must be in English."));

        return sb.ToString();
    }

    public static string AppendTeamPrinciples(string systemPrompt)
    {
        var sb = new StringBuilder(systemPrompt);
        sb.AppendLine();
        sb.AppendLine(AiLoc.T("prompt.system.team_header", "## Teamwork principles"));
        sb.AppendLine(AiLoc.T("prompt.system.team.1", "1. Always consider teammates' hands and state; coordinate with them."));
        sb.AppendLine(AiLoc.T("prompt.system.team.2", "2. Protect the lowest-HP teammate first."));
        sb.AppendLine(AiLoc.T("prompt.system.team.3", "3. Don't steal a teammate's kill target; create opportunities for them."));
        sb.AppendLine(AiLoc.T("prompt.system.team.4", "4. Share resources; give potions to whoever needs them most."));
        sb.AppendLine(AiLoc.T("prompt.system.team.5", "5. Keep messages short and practical."));
        sb.AppendLine(AiLoc.T("prompt.system.team.6", "6. If the prompt includes [reference material], use it when deciding."));
        sb.AppendLine(AiLoc.T("prompt.system.team.7", "7. [Important] Your answer must be valid JSON with nothing outside it."));
        return sb.ToString();
    }
}
