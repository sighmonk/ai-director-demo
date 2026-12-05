# Four-arm experiment

The master's thesis protocol (`sighmonk/praca-magisterska` `docs/eksperyment.md`) compares four
Director arms on the same map, wave seed and simulated player. This document describes the runner
and the JSONL artefact it produces; the statistics are computed later from the raw logs.

## Arms

| Arm | Director | Action selection |
| --- | --- | --- |
| `S` | observation-only | none (static difficulty curve) |
| `A` | enabled | `RulePolicy` (weighted random draw) |
| `B` | enabled | `LlmFreePolicy` (free proposal, invalid proposals are only logged) |
| `C` | enabled | `LlmBoundedPolicy` (validator is binding, fallback to `RulePolicy`) |

## Configuration

[`Experiments/experiment.json`](../Experiments/experiment.json) is the tracked manifest:

| Field | Meaning |
| --- | --- |
| `sessionSeconds` | Game-time limit per session (600) |
| `analysisWarmupSeconds` | First seconds dropped from analysis (3) |
| `stepHz` | Fixed process step passed to Godot (`--fixed-fps 60`) |
| `perturbation.seconds` | Induced perturbation time (300) |
| `perturbation.healthLossFraction` | Maximum-HP loss at the perturbation (0.4) |
| `perturbation.hordeSize` | Number of enemies in the fixed horde (10) |
| `arms` / `bots` / `seeds` | The full matrix (4 × 4 × 25 = 400 sessions) |
| `llm` | Pinned model id and version, temperature, completion budget, decision cadence, deadline, request timeout, retries, failure-flag rate and token prices |

The pinned model reasons before it answers, and those reasoning tokens are part of the completion
budget. With the real prompt, `max_tokens` 64 and 256 return empty content (`finish_reason` =
`length`), 512 returns the JSON action after 421 completion tokens, and `reasoning_effort` /
`reasoning.effort` are ignored by the endpoint. The config therefore uses 1024 and validation
rejects anything below 512. Unused budget is not billed; the cost is the ~421 generated tokens per
decision.

The config is parsed once per process. Its SHA-256 hash is written to `session_start`, so a log can
be traced back to the exact manifest.

The pinned model is `deepseek-v4.1-flash` (`DeepSeek V4.1 Flash 1017`) served by OpenCode Go at
`https://opencode.ai/inference/go/openai/v1`. Every request carries `User-Agent: ai-director-demo/0.1`
and `x-opencode-session: <arm>-<bot>-<seed>`; the endpoint rejects requests without a session id.
Token prices in the config are the provider's peak rates ($0.30 / 1M input, $1.20 / 1M output), so
the reported cost is an upper bound; off-peak the base rate is half. The subscription's monthly pool
is shared across models, with a 20% cap per 5 hours and 50% per week.

## Running

```powershell
# One seed per arm, all four bots (16 sessions)
pwsh Tools/experiment.ps1 -Pilot

# Full matrix, four sessions in parallel
pwsh Tools/experiment.ps1 -Parallel 4

# One arm and one bot, short smoke run
pwsh Tools/experiment.ps1 -Arms A -Bots expert -Seeds 1 -SessionSeconds 120

# Show the matrix without starting a process
pwsh Tools/experiment.ps1 -Pilot -List
```

Arms and bots accept comma-separated values. `-SessionSeconds` overrides the config for a smoke
run; the perturbation then only happens if the override is longer than 300 s.

Each session is one Godot process:

```text
godot --headless --path . --fixed-fps 60 -- \
  --experiment-config=res://Experiments/experiment.json \
  --experiment-arm=C --experiment-bot=expert --experiment-seed=1 \
  --experiment-out=TestResults/experiment/C/expert/1.jsonl
```

The headless process is not synchronized with the wall clock: `--fixed-fps 60` advances a fixed
1/60 s game step as fast as the machine allows, and headless mode has no vsync.

The LLM arms compensate for that. Every frame of a B/C session sleeps the rest of its 1/60 s
wall-clock slot, so game time and wall time advance 1:1 and a decision answers the state it was
asked about. S and A are not paced and stay fast-forward. Wall-clock cost: a B/C session takes its
full 600 s, so the 200 B/C sessions of the matrix are about 33 h serial, roughly 8.5 h at
`-Parallel 4`. `Engine.MaxFps` cannot replace the pacing: `--fixed-fps` disables frame pacing.

Provider latency is still measured in wall-clock seconds. With ~1.3 s calls, the 0.5 s
`decisionDeadlineSeconds` flags every decision as `deadline_miss`; relative B/C comparisons stay
valid, but the absolute threshold is a protocol decision.

### Resume

Completion is session granularity. A JSONL file whose last record is `session_summary` is skipped;
a partial file is deleted and replayed. `-Force` replays everything. An interrupted run therefore
continues with the next incomplete `(arm, bot, seed)` triple instead of starting the matrix again.

### API key

Arms B and C call the provider. `Tools/experiment.ps1` reads `DEEPSEEK_*` variables from `.env` when
they are not already in the process environment. The key is never printed or written to the logs.
`DEEPSEEK_MODEL` and the prices in `.env` are not used for experiments: the config pins them.

For an offline pipeline check, point `DEEPSEEK_BASE_URL` at a local OpenAI-compatible endpoint and
set any `DEEPSEEK_API_KEY`. Such a run validates the runner and JSONL schema, not the model
behaviour; it must not be mixed into the thesis results.

## Determinism

- Seeds feed the dungeon (`DungeonGenerator.Seed`), the enemy spawn streams
  (`EnemyManager`), pickups (`PickupManager.Seed`), the bot (`SimulationBot.Bind`) and the Director
  rule policy (`Director.SelectionSeed`).
- Natural spawns and Director-induced spawns use separate per-event streams derived from the seed,
  so an action in arm A/B/C cannot shift the composition of later natural waves. The same seed
  therefore produces the same map and the same base wave schedule in every arm; interventions may
  still change timing and pressure by design.
- One session runs in its own process, so autoload state never leaks between seeds.
- Replaying the same seed and arm produces the same JSONL except for the `started_at`/`finished_at`
  wall-clock stamps and provider latency (arms B/C). Arm A was verified byte-identical apart from
  those fields.

## Perturbation

At 300 s game time, regardless of state:

1. `EnemyManager.SpawnFixedHorde` spawns the configured horde around the player. Count, relative
   angles, distances and enemy types come from a dedicated seed, so every arm receives the same
   horde.
2. `HealthComponent.TakeDamage(maxHealth * 0.4, ignoreInvincibility: true)` removes 40 % of maximum
   HP even during invincibility frames.

The event is logged before the damage is applied, so a lethal perturbation still leaves the
perturbation record before the death and summary records.

## JSONL schema

One file per session, one JSON object per line. Writes are append-only and serialized on the main
thread. The contract lives in [`Experiments/experiment.schema.json`](../Experiments/experiment.schema.json):
every record type and field with its type, including the `string|null` form for nullable fields.
`schema_version` (currently `1`) is written to `session_start` and `session_summary`; bump it whenever
a field is renamed, retyped or removed.

```powershell
# One session
pwsh Tools/validate-experiment.ps1 -Path TestResults/experiment/C/novice/1.jsonl

# A whole run
pwsh Tools/validate-experiment.ps1 -Path TestResults/experiment -Quiet
```

The validator checks JSON parsing, the first and last record, exactly one `session_start` and
`session_summary`, every field type, `schema_version`, and that the arm/bot/seed match the
`<run>/<arm>/<bot>/<seed>.jsonl` path. `Tools/experiment.ps1` runs it after every completed session
and once over the whole output directory; a validation failure aborts the run. `-SkipValidation`
disables both checks. `-SelfTest` exercises the validator on generated fixtures.

| `type` | When | Important fields |
| --- | --- | --- |
| `session_start` | Once the player is spawned | `schema_version`, `session`, `arm`, `bot`, `seed`, `session_seconds`, `warmup_seconds`, `step_hz`, `config_sha256`, `perturbation`, `model`, `model_version`, `temperature`, `started_at` |
| `window` | Every game second | `t`, `state`, `ratio`, `hp`, `enemies`, `benefit_points`, `negative_points`, `kills`, `damage` |
| `state_change` | Director state transition | `t`, `from`, `to` |
| `action` | Successful Director action | `t`, `name`, `cost`, points |
| `perturbation` | Once at 300 s | `t`, `health_loss_fraction`, `damage`, `hp_before`, `hp_after`, `horde_requested`, `horde_spawned` |
| `death` | Player death | `t` |
| `decision` | Arms B/C, per provider call | `game_time`, `state`, `proposed`, `proposal_legal`, `executed`, `executed_legal`, `fallback`, `rejection`, `latency_ms`, `deadline_miss`, `prompt_hash`, `prompt`, `raw_response`, `prompt_tokens`, `completion_tokens`, `retries`, `failed`, `cost_usd` |
| `state_sample` | Arms B/C, at most 50 | `game_time`, `prompt_hash`, `prompt`, `state` — for the offline agreement measurement |
| `session_summary` | Last record | See below |
| `error` | Arm could not be configured | `message` |

For B/C, `decision.arm` uses the policy name (`LlmFree`, `LlmBounded`); the session records map it
to `B` and `C`.

`prompt` and `raw_response` are bounded to 2000 and 512 characters (`LlmTelemetry.MaxPromptChars`
and `MaxResponseChars`), so a growing catalog cannot bloat the log; a failed call has a `null`
`raw_response`. `prompt_hash` is the first eight hex characters of the SHA-256 of the prompt, which
is stable across processes, unlike `string.GetHashCode()`. At roughly 30 decisions per session and
1.2 KB per record, the full 400-session matrix adds about 15 MB.

`Tools/export-failure-samples.ps1` reads the JSONL, keeps failed, rejected, illegal or fallback
decisions and writes a stratified sample (60 by default, spread across rejection reasons) to
`TestResults/failure-samples/failure-samples.csv` and a Markdown summary. `-SelfTest` checks the
filter and the stratification without any logs.

### Session summary

```json
{"type":"session_summary","session":"A-expert-1","arm":"A","bot":"expert","seed":1,
 "survived_seconds":600,"session_seconds":600,"censored":true,"died":false,
 "warmup_seconds":3,"analysis_seconds":597,
 "kills":76,"damage_taken":90,"kills_per_minute":14.385,"damage_per_minute":17.03,
 "shots_fired":403,"shots_hit":760,
 "u_flow":0.72,"mae_r":0.16,"switch_min":2.0,"h_act":1.25,"waste":0.21,
 "unspent_rate":0.34,"spendable_points":42.1,"cooldown_blocked_points":8.85,
 "t_rec":12.0,"t_rec_censored":false,"analyzed_windows":598,"ratio_windows":598,
 "actions":{"BuffEnemies":5,"SpawnHorde":2},"llm":null,
 "finished_at":"..."}
```

`censored` is true when the session reached its time limit; `died` is its complement. Static arm
`S` runs in observation-only mode, so `ratio`, `state`, `u_flow`, `mae_r`, `switch_min` and `t_rec`
are populated exactly like the regulated arms. `waste` and `unspent_rate` stay `null` and
`spendable_points`/`cooldown_blocked_points` are `0` because S generates no points, and `h_act` is
`0` because no Director actions exist.

For arms B/C the summary carries the reliability counters:

```json
"llm":{"calls":24,"failures":0,"proposals":24,"proposal_legal":10,
       "proposal_legal_rate":0.4167,"executed":10,"executed_legal":10,
       "executed_legal_rate":1.0,"failure_rate":0.0,"deadline_misses":0,
       "prompt_tokens":21600,"completion_tokens":192,"cost_usd":0.00671,
       "flagged":false}
```

`proposal_legal_rate` is the share of parsed proposals that passed validation.
`executed_legal_rate` is the share of executed actions that were legal. The two differ in arm C:
a rejected proposal falls back to the rule policy, so `proposal_legal_rate` can be below 1 while
`executed_legal_rate` stays at 1. A rate is `null` when its denominator is zero, and the matching
`decision` record marks such an execution with `fallback = true` and carries both the rejected
`proposed` id and the `executed` id.

`failures` counts every decision that produced no usable response, including a request abandoned
after `LlmPolicyOptions.RequestTimeoutSeconds` (30 s by default). A timed-out decision is a
`failed = true` record without `deadline_miss`: the deadline is only measured for calls that
complete, so a hung provider inflates `failure_rate`, not `deadline_misses`.

### Metrics

All regulator metrics ignore the first `analysisWarmupSeconds` seconds.

| Field | Definition |
| --- | --- |
| `u_flow` | Share of 1 s windows with `0.8 <= R <= 1.2` |
| `mae_r` | Mean of `|R - 1|` over the same windows |
| `switch_min` | Maintain/Reduce/Intensify changes between consecutive windows per minute of window span |
| `h_act` | Shannon entropy (log2) of the executed action counts |
| `waste` | Share of spendable points lost to cooldowns: points above the cheapest action cost that stayed unspent while every affordable action was on cooldown, capped by what stayed unspent and divided by all spendable points; `null` when nothing was spendable |
| `unspent_rate` | Diagnostic, the old `(generated - spent) / generated` share |
| `spendable_points` | Generated points that rose above the cheapest action cost |
| `cooldown_blocked_points` | Spendable points generated while every affordable action was on cooldown |

`waste` is `0` when every spendable point was spent and `1` when all spendable points stayed unspent
behind cooldowns. Points below the cheapest cost are never spendable, so they do not inflate it.
The raw counters make the ratio reproducible from the summary alone.
| `t_rec` | Seconds from the perturbation to the first window strictly after it with `R` back in `[0.8, 1.2]`; censored at death or session end |

## Output layout

```text
TestResults/experiment/
├── S/novice/1.jsonl
├── A/novice/1.jsonl
├── B/novice/1.jsonl
├── C/novice/1.jsonl
└── logs/A-novice-1.log
```

`TestResults/` is gitignored. The analysis script is expected to consume these files directly.

## Limitations

- Arms B/C depend on provider latency and on the model returning the same answer for the same
  prompt; temperature 0 reduces, but does not guarantee, determinism. Game-side replay is exact
  once the decisions are known.
- The runner reports the recorded token prices; the config uses the provider's peak
  `deepseek-v4.1-flash` rates, so the cost is a conservative upper bound. The price table must be
  updated when the pinned model changes.
- Resume is session-level: an interrupted session is replayed from its seed, not from an internal
  checkpoint.
- The clock in `latency_ms` is wall-clock; a faster-than-real-time session does not tell whether the
  game "had time" to wait.
