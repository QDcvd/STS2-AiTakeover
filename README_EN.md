<div align="center">
  <h1>AI Takeover (AiTakeover)</h1>
  <p><em>Let an LLM play your own seat — singleplayer and multiplayer</em></p>

  <p>
    <a href="README.md">简体中文</a> | <b>English</b>
  </p>
</div>

> [!NOTE]
> This mod does one thing: **AI takeover** — the built-in LLM drives your own seat, in singleplayer and multiplayer.

## What it is

A Slay the Spire 2 mod that hands the game state to the LLM backend you configure (any OpenAI-compatible endpoint: local llama.cpp / Ollama / LM Studio, DeepSeek API, ...) and lets it play **your own character**:

- Combat: play cards, use potions, end turn
- Routing: map vote
- Out of combat: card rewards, events, shop, rest site, treasure chests, card-selection screens

Works in singleplayer and multiplayer. **Multiplayer does not add an extra seat**: every action goes through the local player's normal APIs, so other players see the same thing as a human clicking.

Multiplayer friendly: the manifest sets `affects_gameplay: false`, so **teammates can join your room without installing the mod** (the game only logs a non-gameplay mod mismatch warning).

## Install

1. Put the `AiTakeover/` folder (from a release or your own build) into the game's `mods/` folder;
2. Install the dependency [**RitsuLib**](https://github.com/BAKAOLC/STS2-RitsuLib) (Steam Workshop);
3. Launch the game and open **Settings → Mod Settings → AI Takeover**.

Logs live in `%AppData%\SlayTheSpire2\logs\`.

## Quick start

1. **Configure the backend**: Settings → AI Engine → choose `OpenAI` (any OpenAI-compatible endpoint, e.g. `http://127.0.0.1:8080/v1`), fill in model ID, base URL and API key (any non-empty value for local servers), then run the connection test;
2. **Turn it on**: Settings → **AI Takeover** → enable "AI takeover" (press the toggle hotkey in game — default **F1**; change it in the "Toggle hotkey" field on the AI Takeover page, leave empty to disable);
3. **Play**: in singleplayer the solo automation takes over the run; in multiplayer the takeover loop plays your seat.

## Behaviour

### Multiplayer takeover

- Polls a state snapshot every 250ms (`controlled.kind=local`), routes each phase through the same `DecisionService` decisions as singleplayer (identical combat prompt, context, read tools, memory and fallback), then executes the result through `AgentActions`;
- Allowed tools are local-player actions only: `sts2_play_card / sts2_play_cards / sts2_use_potion / sts2_end_turn / sts2_choose / sts2_select_cards / sts2_proceed / sts2_decide`;
- **Timeouts**: 30s per combat request (`DecisionTimeoutMs`), 45s out of combat (`NonCombatDecisionTimeoutMs`), both configurable;
- **Rule fallback** when the model times out / errors / returns an unusable action: combat uses the deterministic `CombatRulePlanner`, following the same priorities as the prompt — read the incoming-damage / block gap, take lethal kills on attackers first, cover the gap with block or Weak, then play setup (energy / draw / Vulnerable / powers) and attacks (single-target picks the highest incoming-damage enemy), and never stack block once the gap is covered. Damage is adjusted for Strength/Vulnerable, block for own Frail, and Vulnerable/Strength setup cards are scored ahead of attacks (matching the ordering seen in successful decisions); both solo and multiplayer fallbacks auto-drink a defensive/healing potion when the turn is lethal or HP is at or below 35% with an uncovered gap — solo plans the whole turn, multiplayer returns the next best action per snapshot. Card-selection screens are tried with 1, 2, 3... picks until the game's range fits; other phases pick the first option or proceed. Each snapshot token is acted on once; a failed action backs off 3s and retries, so teammates are never stuck;
- **Wait for teammates on the map**: within `MapVoteFollowSeconds` (default 30s), if a human teammate has voted for a reachable node the AI follows that vote without asking the model; only after the window expires does the model decide. 0 disables waiting;
- **Parked card-selection decisions**: hand/pile selections are taken over by the mod and answered by the same backend (`sts2_decide`); on timeout it picks `min_select` cards, then falls back to the heuristic;
- **Pause / release**: Settings → AI Takeover → "Pause / Resume AI" pauses or resumes at any time; turning the "AI takeover" switch off releases within a second; an actively driving external dsh agent takes priority.

### Singleplayer takeover

Full `SoloRunController` automation: routing, combat, rewards, shop, rest site, events and treasure are all automatic. Use "Pause / Resume AI" in the settings page to pause or resume at any time; "Start AI solo climb" starts a run from the main menu immediately.

## Settings pages (Settings → Mod Settings → AI Takeover)

| Page | Contents |
|---|---|
| **AI Engine** | Backend (DeepSeek / OpenAI / Ollama / RemoteQwen), API key, model, base URL, fetch models, connection test, thinking mode |
| **Decisions** | Combat timeout (30s), out-of-combat limit (45s), map-vote follow window (30s), combat turn hard limit, end-turn hand guard, out-of-combat retries, pile detail, read tools (in/out of combat), screenshot tool (vision models) |
| **AI Takeover** | Master switch, **toggle hotkey** (default `F1`; `F2`, `H`, `Ctrl+F1` ...; empty disables), solo character / ascension, "Start AI solo climb", "Pause / Resume AI", AI nickname |
| **External Agent (dsh)** | Enable bridge, port (26333), token, allow actions, silence fallback seconds |
| **Maintenance** | Content cache auto-refresh / rebuild, decision & traffic log switches, log retention, open log folder, reset settings |

## External agent takeover (dsh, optional)

Besides the built-in backend, an external agent can drive your local player through a loopback TCP bridge (`controlled.kind=local`):

1. Install the [dsh-sts2](https://github.com/YuWan886/dsh-sts2) plugin (`dsh plugin --profile web add -w dsh-sts2`) and restart dsh;
2. Settings → External Agent (dsh) → enable "Enable external agent bridge", check the port (default `26333`), set a token if you like;
3. Tell dsh: `Play this Slay the Spire 2 run. Call sts2_autoplay first, then keep playing until the run ends.`

- The bridge only listens on `127.0.0.1`;
- When both are available, dsh takes priority over the built-in takeover;
- After dsh stays silent for the configured seconds (default 30s) the built-in backend takes over again;
- Protocol details: [`docs/dsh-agent-bridge.md`](docs/dsh-agent-bridge.md).

## Other features

- **Combat math + rules**: the mod computes this turn's incoming damage, current block, remaining gap and per-enemy contribution (multi-hit, Vulnerable and Weak already folded in). Combat prompts carry a priority rule set: read the gap first, aim for zero damage when possible (lethal first, then block/debuff to cover the gap, potions as a last resort), minimize HP loss otherwise and kill the highest-threat enemy, drink potions instead of hoarding them, play in order (setup -> attacks -> block -> X-cost last) and never confuse Vulnerable (+50% damage taken) with Weak (-25% damage dealt);
- **Reads the table**: combat prompts include hand, draw/discard/exhaust pile contents (never the order); read-only tools for piles, relics, potions, map and deck stats; optional screenshot tool for vision models;
- **Localized**: settings page and messages follow the game language (Simplified Chinese / English).

## Data & privacy

No telemetry, no statistics of any kind.

- Settings (including API keys and Bilibili cookies) are stored in plain text in RitsuLib's settings file: `%AppData%\SlayTheSpire2\steam\<steamid>\mod_data\AiTakeover\settings.json`;
- Decision log: `user://ai_takeover/logs/session.log` (on by default); traffic log: `user://ai_takeover/logs/ai_traffic.log` (off by default); "Open log folder" in the settings page;
- The loopback bridge only listens when you enable it.

## Build from source

Requirements: **.NET 9 SDK**; the game installed (`Sts2PathDiscovery.props` auto-detects the Steam install, override with `local.props` or `-p:Sts2Path=...`).

```sh
dotnet build AiTakeover.csproj -c Release
```

The build deploys the loader (`AiTakeover.dll`), the content variant for your game version (`lib/<version>/AiTakeover.Content.dll`), the localization pack (`AiTakeover.pck`) and the manifest (`AiTakeover.json`) to `mods/AiTakeover/`.

- Multi-version bundle (one variant per `sts2.dll` snapshot): `tools/build-variants.ps1`
- Deploy script: `tools/deploy-mod.ps1`; variant manifest: `tools/generate-variants-manifest.ps1`

### Layout

| Path | Purpose |
|---|---|
| `AiTakeover.json` | Mod manifest (`id=AiTakeover`, `affects_gameplay=false`) |
| `AiTakeoverCode/` | Content assembly source (`AiTakeover.Content`) |
| `AiTakeoverCode/Agent/` | State snapshot, action layer, external agent (dsh) bridge |
| `AiTakeoverCode/Decision/` | Decision service, prompt building, validation, executors, heuristics |
| `AiTakeoverCode/Solo/` | Solo automation (`SoloRunController`, ...) and multiplayer takeover (`LocalTakeoverAutopilot`) |
| `AiTakeoverCode/Patches/` | Harmony patches |
| `AiTakeoverCode/Backend/` | LLM backends (DeepSeek / OpenAI-compatible / Ollama; RemoteQwen is an OpenAI-compatible backend with its own settings slot, defaulting to a LAN/remote Qwen server) |
| `AiTakeoverCode/Settings/` | Settings model and settings page |
| `AiTakeover/localization/` | Chinese / English strings (packed into `AiTakeover.pck`) |
| `docs/` | Behaviour and developer docs |

## Compatibility

- **Game version**: the bundled variant is v0.115.0 (`min_game_version: 0.111.1`; use `tools/build-variants.ps1` for other versions);
- **Required dependency**: [RitsuLib](https://github.com/BAKAOLC/STS2-RitsuLib);
- **Multiplayer**: teammates do not need this mod (`affects_gameplay=false`, only a non-gameplay mismatch warning is logged);
- Other workshop mods (TheShame, STS2_Things, Multiplayer Limit Break, Show Player Hand Cards, intentgraph2, ...) work as usual; the AI reads runtime state, so modded cards / relics / enemies / events need no extra adaptation;
- **HextechRunes**: the old AI-seat bridge patches were removed; only the rune heuristic remains, and multiplayer takeover handles rune screens through the snapshot `rune_select` phase.

## Known limitations

- Quality follows the model you configure; small local models make worse decisions, and timeouts/errors fall back to rules;
- In multiplayer, the worst case for a teammate waiting on you is "model timeout (30s) + fallback action"; on the map it is up to `MapVoteFollowSeconds` (30s) extra;
- Game version differences between peers (e.g. `0.111.1` vs `0.115.0`) are still rejected by the game's handshake — that is vanilla behaviour, not the mod.

## Credits

- Settings framework: [RitsuLib](https://github.com/BAKAOLC/STS2-RitsuLib)
- External agent plugin: [dsh-sts2](https://github.com/YuWan886/dsh-sts2)
- Slay the Spire 2 (Mega Crit)
