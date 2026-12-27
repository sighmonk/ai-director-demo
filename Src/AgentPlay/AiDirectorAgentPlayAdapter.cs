using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using AgentPlay.Core;
using Godot;

/// <summary>
/// AI Director Demo host adapter for godot-agent-play: runs seeded <see cref="Level"/> instances
/// in-process, resets the autoload managers between runs, maps canonical action JSON to the
/// <see cref="IPlayerInput"/> seam and captures observations with Director and performance metrics.
/// </summary>
public partial class AiDirectorAgentPlayAdapter : Node, IAgentPlayAdapter
{
    public const string StatePreparing = "Preparing";
    public const string StateRunning = "Running";
    public const string StateDead = "Dead";
    public const string StateTimeUp = "TimeUp";
    public const ulong FallbackSeed = 1;

    [Export] private PackedScene? LevelScene;

    private readonly AgentPlayPlayerInput _playerInput = new();
    private Level? _level;
    private Player? _player;
    private HealthComponent? _health;
    private Director? _director;
    private bool _runActive;
    private ulong _seed;
    private string _state = StatePreparing;

    public AgentPlayManifest Manifest => AiDirectorAgentPlayManifest.Current;

    public bool IsRunActive => _runActive;

    public bool IsRunRunning => _runActive && (_state == StatePreparing || _state == StateRunning);

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Pausable;
    }

    public override void _ExitTree()
    {
        if (_runActive)
        {
            StopRun();
        }
    }

    public void StartRun(ulong seed)
    {
        if (_runActive)
        {
            throw new InvalidOperationException("Stop the current run before starting another one.");
        }

        PackedScene levelScene = LevelScene
            ?? throw new InvalidOperationException("AiDirectorAgentPlayAdapter has no level scene assigned.");

        ulong effectiveSeed = seed == 0 ? FallbackSeed : seed;
        _seed = effectiveSeed;
        _state = StatePreparing;
        _runActive = true;
        _playerInput.Reset();

        ResetManagers(effectiveSeed);

        Level level = levelScene.Instantiate<Level>();
        int dungeonSeed = (int)(effectiveSeed % 2147483647UL);
        if (dungeonSeed == 0) dungeonSeed = 1;
        level.GetNode<DungeonGenerator>("DungeonGenerator").Seed = dungeonSeed;
        Director director = level.GetNode<Director>("Director");
        director.SelectionSeed = effectiveSeed;
        _director = director;
        _level = level;
        AddChild(level);
    }

    public void StopRun()
    {
        _runActive = false;
        _state = StatePreparing;
        _playerInput.Reset();
        CleanupLevel();

        if (!IsInsideTree())
        {
            return;
        }

        Node root = GetTree().Root;
        root.GetNodeOrNull<GameManager>("GameManager")?.ResetForRun();
        root.GetNodeOrNull<DataManager>("DataManager")?.ResetForRun();
        root.GetNodeOrNull<EnemyManager>("EnemyManager")?.ClearForRun();
        root.GetNodeOrNull<PickupManager>("PickupManager")?.ClearForRun();
    }

    public void ReleaseInputs()
    {
        _playerInput.ReleaseInputs();
    }

    public string NormalizeAction(string actionJson)
    {
        return AgentPlayActionJson.Normalize(actionJson);
    }

    public void ApplyAction(string normalizedActionJson)
    {
        if (!_runActive)
        {
            return;
        }

        AgentPlayAction action = AgentPlayActionJson.Parse(normalizedActionJson);
        _playerInput.SetTickInput(
            new Vector2((float)action.MoveX, (float)action.MoveY),
            new Vector2((float)action.AimX, (float)action.AimY),
            action.Shoot);
    }

    public IAgentPlayPolicy CreatePolicy(string name, string? optionsJson)
    {
        return AiDirectorAgentPlayPolicy.Create(name, optionsJson);
    }

    public AgentPlayObservation Observe(long tick)
    {
        if (!_runActive)
        {
            throw new InvalidOperationException("Start the run before observing.");
        }

        PromoteIfReady();

        GameManager game = GameManager.Instance;
        if (_state == StateRunning && game.SessionTime >= game.SessionDuration)
        {
            _state = StateTimeUp;
        }

        return BuildObservation(tick, game);
    }

    private void PromoteIfReady()
    {
        if (_state != StatePreparing)
        {
            return;
        }

        Player? player = GameManager.Instance.Player;
        if (player == null || !IsInstanceValid(player))
        {
            return;
        }

        _player = player;
        _health = player.GetNodeOrNull<HealthComponent>("HealthComponent");
        if (_health != null)
        {
            _health.Died += OnPlayerDied;
        }

        _playerInput.Attach(player);
        _state = StateRunning;
    }

    private void OnPlayerDied()
    {
        if (_runActive && _state == StateRunning)
        {
            _state = StateDead;
        }
    }

    private AgentPlayObservation BuildObservation(long tick, GameManager game)
    {
        DirectorData? directorData = DataManager.Instance.DirectorData;
        PerformanceData? performance = directorData != null && IsInstanceValid(directorData)
            ? directorData.Performance
            : null;
        if (performance != null && !IsInstanceValid(performance))
        {
            performance = null;
        }

        HealthComponent? health = _health != null && IsInstanceValid(_health) ? _health : null;
        Player? player = _player != null && IsInstanceValid(_player) ? _player : null;
        Vector2 playerPosition = player != null ? player.GlobalPosition : Vector2.Zero;
        Vector2 aim = _playerInput.AimDirection;
        double healthValue = health != null ? health.CurrentHealth : 0.0;
        double maxHealthValue = health != null ? health.MaxHealth : 0.0;

        double sessionDuration = RoundNumber(game.SessionDuration);
        double time = RoundNumber(game.SessionTime);
        int kills = performance != null ? performance.TotalKills : 0;
        double damage = RoundNumber(performance != null ? performance.TotalDamageTaken : 0.0);
        int shotsFired = performance != null ? performance.ShotsFired : 0;
        int shotsHit = performance != null ? performance.ShotsHit : 0;

        string directorState = "Maintain";
        double ratio = 1.0;
        double benefitPoints = 0.0;
        double negativePoints = 0.0;
        if (_director != null && IsInstanceValid(_director))
        {
            directorState = _director.StateMachine?.CurrentState.ToString() ?? "Maintain";
            ratio = RoundNumber(_director.CurrentRatio);
            benefitPoints = RoundNumber(_director.BenefitActionPoints);
            negativePoints = RoundNumber(_director.NegativeActionPoints);
        }

        EnemyManager enemyManager = EnemyManager.Instance;
        int enemyCount = 0;
        double[] enemyValues = new double[enemyManager.ActiveEnemies.Count * 4];
        IReadOnlyList<Enemy> activeEnemies = enemyManager.ActiveEnemies;
        for (int i = 0; i < activeEnemies.Count; i++)
        {
            Enemy enemy = activeEnemies[i];
            if (!IsInstanceValid(enemy) || enemy.IsQueuedForDeletion())
            {
                continue;
            }

            Vector2 position = enemy.GlobalPosition;
            HealthComponent? enemyHealth = enemy.HealthComponent;
            bool validHealth = enemyHealth != null && IsInstanceValid(enemyHealth);
            enemyValues[enemyCount * 4] = RoundNumber(position.X);
            enemyValues[(enemyCount * 4) + 1] = RoundNumber(position.Y);
            enemyValues[(enemyCount * 4) + 2] = RoundNumber(validHealth ? enemyHealth!.CurrentHealth : 0.0);
            enemyValues[(enemyCount * 4) + 3] = RoundNumber(validHealth ? enemyHealth!.MaxHealth : 0.0);
            enemyCount++;
        }

        int healthPacks = PickupManager.Instance.ActiveCount;
        double playerX = RoundNumber(playerPosition.X);
        double playerY = RoundNumber(playerPosition.Y);
        double aimX = RoundNumber(aim.X);
        double aimY = RoundNumber(aim.Y);
        double healthRounded = RoundNumber(healthValue);
        double maxHealthRounded = RoundNumber(maxHealthValue);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteNumber("tick", tick);
            writer.WriteNumber("seed", _seed);
            writer.WriteString("state", _state);
            writer.WriteNumber("time", time);
            writer.WriteNumber("sessionDuration", sessionDuration);
            writer.WriteNumber("kills", kills);
            writer.WriteNumber("damageTaken", damage);
            writer.WriteNumber("shotsFired", shotsFired);
            writer.WriteNumber("shotsHit", shotsHit);
            writer.WriteNumber("health", healthRounded);
            writer.WriteNumber("maxHealth", maxHealthRounded);
            writer.WriteStartObject("player");
            writer.WriteNumber("x", playerX);
            writer.WriteNumber("y", playerY);
            writer.WriteEndObject();
            writer.WriteStartObject("aim");
            writer.WriteNumber("x", aimX);
            writer.WriteNumber("y", aimY);
            writer.WriteEndObject();
            writer.WriteStartArray("enemies");
            for (int i = 0; i < enemyCount; i++)
            {
                writer.WriteStartObject();
                writer.WriteNumber("x", enemyValues[i * 4]);
                writer.WriteNumber("y", enemyValues[(i * 4) + 1]);
                writer.WriteNumber("health", enemyValues[(i * 4) + 2]);
                writer.WriteNumber("maxHealth", enemyValues[(i * 4) + 3]);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteNumber("healthPacks", healthPacks);
            writer.WriteStartObject("director");
            writer.WriteString("state", directorState);
            writer.WriteNumber("ratio", ratio);
            writer.WriteNumber("benefitPoints", benefitPoints);
            writer.WriteNumber("negativePoints", negativePoints);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        string json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        var numbers = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["tick"] = tick,
            ["time"] = time,
            ["sessionDuration"] = sessionDuration,
            ["kills"] = kills,
            ["health"] = healthRounded,
            ["maxHealth"] = maxHealthRounded,
            ["damage"] = damage,
            ["enemies"] = enemyCount,
            ["shotsFired"] = shotsFired,
            ["shotsHit"] = shotsHit,
            ["healthPacks"] = healthPacks,
            ["ratio"] = ratio,
            ["benefitPoints"] = benefitPoints,
            ["negativePoints"] = negativePoints,
        };
        var texts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["state"] = _state,
            ["directorState"] = directorState,
        };
        return new AgentPlayObservation(json, numbers, texts);
    }

    private void ResetManagers(ulong seed)
    {
        GameManager.Instance.ResetForRun();
        DataManager.Instance.ResetForRun();
        EnemyManager.Instance.ResetForRun(seed);
        PickupManager.Instance.ResetForRun(seed);
    }

    private void CleanupLevel()
    {
        if (_health != null && IsInstanceValid(_health))
        {
            _health.Died -= OnPlayerDied;
        }

        _health = null;
        _player = null;
        _director = null;
        Level? level = _level;
        _level = null;
        if (level == null || !IsInstanceValid(level))
        {
            return;
        }

        if (level.GetParent() == this)
        {
            RemoveChild(level);
        }

        level.Free();
    }

    private static double RoundNumber(double value)
    {
        double rounded = Math.Round(value, 4);
        return rounded == 0.0 ? 0.0 : rounded;
    }
}
