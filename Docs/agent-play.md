# Agent play (godot-agent-play)

The game integrates [godot-agent-play](https://github.com/sighmonk/godot-agent-play), a generic
headless agent-play harness: a deterministic fixed-tick bridge exposes `reset`, `observe`, `step`,
`run_until`, `list_scenarios`, `save_replay` and `load_replay` over MCP so an AI agent can play,
script policies and verify replays. The tool lives in its own repository; this project carries a
pinned copy of its addon and a game-owned adapter.

| Path | Purpose |
| --- | --- |
| `addons/agent_play/Core/` | Generic protocol, manifest, observation, condition parser, replay format (pure C#) |
| `addons/agent_play/Godot/` | Generic `AgentPlayHarness`, `AgentPlayBridge` and `AgentPlayRunner` scenes/scripts |
| `Src/AgentPlay/AgentPlayActionJson.cs` | Canonical action JSON (`moveX`, `moveY`, `aimX`, `aimY`, `shoot`) |
| `Src/AgentPlay/AiDirectorAgentPlayManifest.cs` | Adapter manifest: schemas, metrics, policies and scenarios |
| `Src/AgentPlay/AiDirectorAgentPlayPolicy.cs` | `chase_shoot` and `idle` policies |
| `Src/AgentPlay/AgentPlayPlayerInput.cs` | `IPlayerInput` implementation injected into `Player` |
| `Src/AgentPlay/AiDirectorAgentPlayAdapter.cs` | Starts seeded `Level` instances, resets managers, observes state and maps actions |
| `Src/AgentPlay/*.tscn` | Editor-authored adapter, bridge and runner scenes |

The addon and adapter are development tooling only. `project kitchen.csproj` removes
`Src/AgentPlay/**`, `addons/agent_play/**` and `Tests/**` from `ExportDebug` / `ExportRelease`
builds so the exported game assembly does not reference them.

## Actions and observations

Actions are JSON objects:

```json
{ "moveX": 1, "moveY": 0, "aimX": 0.6, "aimY": 0.8, "shoot": true }
```

- `moveX`/`moveY` (default `0`): movement input in world axes, each within `[-1, 1]`; combined length
  above 1 is normalized before it reaches `Player`.
- `aimX`/`aimY` (default `0`): aim direction relative to the player; normalized when applied. Zero
  keeps the previous direction (starting at `(1, 0)`).
- `shoot` (default `false`): fires one shot during the physics tick while true.

The observation JSON contains `schemaVersion` (1), `tick`, `seed`, `state` (`Preparing`, `Running`,
`Dead`, `TimeUp`), `time` (`GameManager.SessionTime`, including the ~1.9 s preparation), `sessionDuration`,
`kills`, `damageTaken`, `shotsFired`, `shotsHit`, `health`, `maxHealth`, `player.{x,y}`,
`aim.{x,y}`, `enemies[]` with `{x, y, health, maxHealth}`, `healthPacks`, and `director` with
`{state, ratio, benefitPoints, negativePoints}`.

Condition metrics: text `state`, `directorState`; numbers `tick`, `time`, `sessionDuration`,
`kills`, `health`, `maxHealth`, `damage`, `enemies`, `shotsFired`, `shotsHit`, `healthPacks`,
`ratio`, `benefitPoints`, `negativePoints`.

## Policies and scenarios

- `chase_shoot` (default): moves straight toward the nearest enemy until `stopDistance`, aims at it
  and fires when the harness tick is divisible by `fireIntervalTicks` within `shootRange`. Options:
  `stopDistance` (0–600, default 80), `shootRange` (0–800, default 350), `fireIntervalTicks`
  (1–120, default 12). The policy does not path-find around walls.
- `idle`: stands still and never shoots.

Manifest scenarios (seed `111111`):

| Scenario | Policy | Condition | Timeout |
| --- | --- | --- | --- |
| `idle-10s` | `idle` | `state == "Dead" or time >= 10` | 30 s |
| `chase-15s` | `chase_shoot` | `state == "Dead" or time >= 15` | 40 s |
| `first-kill` | `chase_shoot` | `kills >= 1 or state == "Dead" or time >= 45` | 60 s |

## Running

The runner scene works without the MCP server. `--fixed-fps 60` is required: `GameManager`,
`EnemyManager`, `PickupManager` and the Director advance gameplay and timers in `_Process`, so only a
fixed process step keeps runs deterministic.

```powershell
godot --headless --path . --fixed-fps 60 res://Src/AgentPlay/AgentPlayRunner.tscn -- --scenario=first-kill
godot --headless --path . --fixed-fps 60 res://Src/AgentPlay/AgentPlayRunner.tscn -- --seed=111111 --policy=chase_shoot --until="time >= 12" --ticks=900
```

Start the MCP server from a `godot-agent-play` checkout (Node 22+) and pass the same fixed step via
repeatable `--godot-arg`:

```powershell
node C:\path\to\godot-agent-play\mcp-server\bin\godot-agent-play.js `
  --project C:\path\to\ai-director-demo `
  --bridge-scene res://Src/AgentPlay/AgentPlayBridge.tscn `
  --godot-arg=--fixed-fps --godot-arg=60
```

Generate a client configuration with the same flags:

```powershell
node C:\path\to\godot-agent-play\mcp-server\bin\godot-agent-play.js config --client copilot `
  --project . --bridge-scene res://Src/AgentPlay/AgentPlayBridge.tscn `
  --godot-arg=--fixed-fps --godot-arg=60
```

Replays are written to `.agent-play/replays` by default (gitignored).

## Determinism and reset hooks

Several small hooks make in-process reruns and replays byte-identical:

- **Seed propagation**: `StartRun(seed)` seeds `DungeonGenerator.Seed` (seed modulo `int.MaxValue`,
  never 0), `Director.SelectionSeed`, `EnemyManager.ResetForRun(seed)` and
  `PickupManager.ResetForRun(seed)`; seed `0` maps to `1`.
- **Manager resets**: `GameManager.ResetForRun()` clears the session clock and player/dungeon
  references; `DataManager.ResetForRun()` clears `DirectorData`, totals and player; the enemy and
  pickup managers free spawned nodes, reset timers/RNG/streams and restart their spawn state.
  `StopRun()` also cleans these up so nothing leaks into the next run.
- **Deterministic separation**: `RoomSeparator` uses the pure fixed-step `RoomSeparation` solver
  instead of `RigidBody2D` physics; engine physics outcomes depended on global physics-server state
  and changed between runs in one process.
- **Async fix**: `DungeonGenerator` awaits separation instead of `Task.ContinueWith` +
  `CallDeferred`, so completion always lands on the same tick at `--fixed-fps 60`.
- **Pause-safe processing**: `RoomSeparator` is pausable (it no longer forces `ProcessMode.Always`),
  so the tree pause between harness steps freezes dungeon generation.
- **Pause-safe lifetimes**: `PlayerBullet` counts its lifespan in `_PhysicsProcess` instead of a
  `SceneTreeTimer` (scene-tree timers run in real time even while paused).
- **Player lookup**: `EnemyRed` reads the player from `GameManager.Player` instead of a hard-coded
  `/root/Level/Player` path, so spawning `Level` inside the adapter still works.

The adapter itself owns a `Level` instance under its node, promotes `Preparing` to `Running` when
the player spawns, and switches to `Dead` on `HealthComponent.Died` or `TimeUp` when
`SessionTime >= SessionDuration`. `IsRunRunning` stays true while preparing so harness steps drive
dungeon generation; after `Dead`/`TimeUp` the harness pauses the tree.

## Limitations and manual steps

- **Export presets (manual editor step)**: `export_presets.cfg` is Godot-owned; add
  `Src/AgentPlay/*, addons/agent_play/*` to the `exclude_filter` of all three presets in the Godot
  editor so the development scenes are not packaged. The assembly exclusion is already in the
  `.csproj`.
- The `chase_shoot` policy walks straight toward the nearest enemy and can be blocked by walls; use
  `step` with explicit actions for finer control.
- The default `addons/agent_play/` copy is pinned to the upstream commit recorded in the migration
  PR; update it from `godot-agent-play` when its protocol changes.
