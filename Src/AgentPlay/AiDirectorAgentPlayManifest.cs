using System.Collections.Generic;
using AgentPlay.Core;

/// <summary>Capability description of the AI Director Demo adapter for godot-agent-play.</summary>
public static class AiDirectorAgentPlayManifest
{
    private const string ActionSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "moveX": { "type": "number", "minimum": -1, "maximum": 1, "description": "Horizontal movement input; combined with moveY the applied length is clamped to 1." },
            "moveY": { "type": "number", "minimum": -1, "maximum": 1, "description": "Vertical movement input (world Y, down is positive); combined with moveX the applied length is clamped to 1." },
            "aimX": { "type": "number", "minimum": -1, "maximum": 1, "description": "Aim direction X relative to the player; aimX and aimY are normalized when applied." },
            "aimY": { "type": "number", "minimum": -1, "maximum": 1, "description": "Aim direction Y relative to the player; zero aim keeps the previous direction." },
            "shoot": { "type": "boolean", "description": "Fire one shot during this physics tick while true." }
          }
        }
        """;

    private const string ObservationSchema = """
        {
          "type": "object",
          "required": ["schemaVersion", "tick", "seed", "state", "time", "sessionDuration", "kills", "damageTaken", "shotsFired", "shotsHit", "health", "maxHealth", "player", "aim", "enemies", "healthPacks", "director"],
          "properties": {
            "schemaVersion": { "type": "integer", "const": 1 },
            "tick": { "type": "integer" },
            "seed": { "type": "integer" },
            "state": { "type": "string", "enum": ["Preparing", "Running", "Dead", "TimeUp"] },
            "time": { "type": "number" },
            "sessionDuration": { "type": "number" },
            "kills": { "type": "integer" },
            "damageTaken": { "type": "number" },
            "shotsFired": { "type": "integer" },
            "shotsHit": { "type": "integer" },
            "health": { "type": "number" },
            "maxHealth": { "type": "number" },
            "player": {
              "type": "object",
              "required": ["x", "y"],
              "properties": { "x": { "type": "number" }, "y": { "type": "number" } }
            },
            "aim": {
              "type": "object",
              "required": ["x", "y"],
              "properties": { "x": { "type": "number" }, "y": { "type": "number" } }
            },
            "enemies": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["x", "y", "health", "maxHealth"],
                "properties": {
                  "x": { "type": "number" },
                  "y": { "type": "number" },
                  "health": { "type": "number" },
                  "maxHealth": { "type": "number" }
                }
              }
            },
            "healthPacks": { "type": "integer" },
            "director": {
              "type": "object",
              "required": ["state", "ratio", "benefitPoints", "negativePoints"],
              "properties": {
                "state": { "type": "string" },
                "ratio": { "type": "number" },
                "benefitPoints": { "type": "number" },
                "negativePoints": { "type": "number" }
              }
            }
          }
        }
        """;

    private const string ChaseShootOptionsSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "stopDistance": { "type": "number", "minimum": 0, "maximum": 600, "description": "Distance in pixels at which the player stops moving toward the nearest enemy (default 80)." },
            "shootRange": { "type": "number", "minimum": 0, "maximum": 800, "description": "Maximum distance in pixels at which the policy fires (default 350)." },
            "fireIntervalTicks": { "type": "integer", "minimum": 1, "maximum": 120, "description": "Fire once when tick is divisible by this value (default 12, 0.2 s at 60 Hz)." }
          }
        }
        """;

    public static AgentPlayManifest Current { get; } = Build();

    private static AgentPlayManifest Build()
    {
        return new AgentPlayManifest(
            "ai-director-demo",
            "AI Director Demo: survive a seeded arena while the dynamic difficulty Director regulates enemies and the dungeon.",
            ActionSchema,
            new List<AgentPlayMetricDescriptor>
            {
                new("state", AgentPlayMetricKind.Text, "Run state: Preparing, Running, Dead or TimeUp."),
                new("directorState", AgentPlayMetricKind.Text, "Current Director difficulty state: Maintain, Reduce or Intensify."),
                new("tick", AgentPlayMetricKind.Number, "Harness tick of the observation."),
                new("time", AgentPlayMetricKind.Number, "Session time in seconds (includes dungeon preparation)."),
                new("sessionDuration", AgentPlayMetricKind.Number, "Configured session length in seconds."),
                new("kills", AgentPlayMetricKind.Number, "Enemies defeated this run."),
                new("health", AgentPlayMetricKind.Number, "Player health."),
                new("maxHealth", AgentPlayMetricKind.Number, "Player maximum health."),
                new("damage", AgentPlayMetricKind.Number, "Total damage taken this run."),
                new("enemies", AgentPlayMetricKind.Number, "Living enemies."),
                new("shotsFired", AgentPlayMetricKind.Number, "Shots fired this run."),
                new("shotsHit", AgentPlayMetricKind.Number, "Shots that hit an enemy this run."),
                new("healthPacks", AgentPlayMetricKind.Number, "Active health packs in the level."),
                new("ratio", AgentPlayMetricKind.Number, "Smoothed Director performance ratio (Cp / Ep)."),
                new("benefitPoints", AgentPlayMetricKind.Number, "Unspent Director benefit points."),
                new("negativePoints", AgentPlayMetricKind.Number, "Unspent Director negative points."),
            },
            new List<AgentPlayPolicyDescriptor>
            {
                new(
                    "chase_shoot",
                    "Move toward the nearest enemy until stopDistance, aim at it and fire on the configured tick interval while in shootRange.",
                    ChaseShootOptionsSchema),
                new("idle", "Stand still and never shoot."),
            },
            new List<AgentPlayScenario>
            {
                new(
                    "idle-10s",
                    "Stand still for ten simulated seconds.",
                    111111,
                    "idle",
                    "state == \"Dead\" or time >= 10",
                    30000),
                new(
                    "chase-15s",
                    "Chase and shoot for fifteen simulated seconds with the default policy.",
                    111111,
                    "chase_shoot",
                    "state == \"Dead\" or time >= 15",
                    40000),
                new(
                    "first-kill",
                    "Chase the nearest enemy and get the first kill.",
                    111111,
                    "chase_shoot",
                    "kills >= 1 or state == \"Dead\" or time >= 45",
                    60000),
            },
            defaultPolicy: "chase_shoot",
            observationSchemaJson: ObservationSchema);
    }
}
