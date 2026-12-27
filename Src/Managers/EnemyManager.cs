using Godot;
using System;
using System.Collections.Generic;

public partial class EnemyManager : Node
{
    public static EnemyManager Instance => ((SceneTree)Engine.GetMainLoop()).Root.GetNode<EnemyManager>("EnemyManager");

    [Export] public Godot.Collections.Array<PackedScene> EnemyScenes = new Godot.Collections.Array<PackedScene>();
    
    [ExportGroup("Spawn Timing")]
    [Export] public float BaseSpawnInterval = 3.0f;     // Starting spawn interval (easier)
    [Export] public float MinSpawnInterval = 0.5f;      // Fastest spawn interval (hardest)
    
    private float _currentSpawnInterval;

    [ExportGroup("Spawn Location")]
    [Export] public float MinSpawnRadius = 300.0f;
    [Export] public float MaxSpawnRadius = 600.0f;
    
    [ExportGroup("Limits")]
    [Export] public int BaseMaxEnemies = 10;            // Starting max enemies
    [Export] public int MaxMaxEnemies = 30;             // Maximum enemies at hardest point
    [Export] public bool SpawningEnabled = true;

    /// <summary>Seed for spawn positions and enemy choice (0 = random).</summary>
    [Export] public ulong Seed = 0;

    private int _currentMaxEnemies;
    private List<Enemy> _activeEnemies = new List<Enemy>();
    private TileMapLayer _worldTileMap;
    private Vector2I _floorAtlasCoord;
    private Vector2I _wallAtlasCoord;
    private AStarGrid2D _astar;
    private Timer _spawnTimer;
    private RandomNumberGenerator _rng = new RandomNumberGenerator();
    private ulong _spawnSeed;
    private ulong _naturalSpawnCounter;
    private ulong _directorSpawnCounter;
    private bool _deterministicSpawnStreams;
    
    // Director action modifiers (decay over time)
    private float _spawnRateMultiplier = 1.0f;
    private const float MultiplierDecayRate = 0.1f; // Return to 1.0 over time

    public override void _Ready()
    {
        ulong seed = ExperimentOptions.Current != null
            ? (ulong)ExperimentOptions.Current.Seed
            : CalibrationOptions.Current != null
                ? (ulong)CalibrationOptions.Current.Seed
                : Seed;
        _spawnSeed = seed;
        _deterministicSpawnStreams = ExperimentOptions.Current != null;
        if (seed != 0) _rng.Seed = seed;

        _currentSpawnInterval = BaseSpawnInterval;
        _currentMaxEnemies = BaseMaxEnemies;
        
        _spawnTimer = new Timer();
        _spawnTimer.WaitTime = _currentSpawnInterval;
        _spawnTimer.Timeout += OnSpawnTimerTimeout;
        AddChild(_spawnTimer);
        _spawnTimer.Start();
    }

    public override void _Process(double delta)
    {
        UpdateDifficultyScaling();
        DecayMultiplier((float)delta);
    }
    
    private void DecayMultiplier(float delta)
    {
        // Slowly return multiplier to 1.0
        _spawnRateMultiplier = Mathf.MoveToward(_spawnRateMultiplier, 1.0f, MultiplierDecayRate * delta);
    }

    /// <summary>
    /// Updates spawn interval and max enemies based on GameManager's difficulty curve.
    /// </summary>
    private void UpdateDifficultyScaling()
    {
        float curveValue = GameManager.Instance?.CurrentDifficulty ?? 0f;
        
        // Interpolate spawn interval (higher curve = faster spawns = lower interval)
        float baseInterval = Mathf.Lerp(BaseSpawnInterval, MinSpawnInterval, curveValue);
        
        // Apply Director action multiplier
        _currentSpawnInterval = baseInterval * _spawnRateMultiplier;
        _currentSpawnInterval = Mathf.Clamp(_currentSpawnInterval, MinSpawnInterval * 0.5f, BaseSpawnInterval * 2.0f);
        _spawnTimer.WaitTime = _currentSpawnInterval;
        
        // Interpolate max enemies (higher curve = more enemies allowed)
        _currentMaxEnemies = Mathf.RoundToInt(Mathf.Lerp(BaseMaxEnemies, MaxMaxEnemies, curveValue));
    }

    /// <summary>
    /// Get current spawn interval (for Director actions to modify).
    /// </summary>
    public float GetCurrentSpawnInterval() => _currentSpawnInterval;
    
    /// <summary>
    /// Modify spawn rate via multiplier (used by Director actions).
    /// Multiplier > 1 = slower spawns, Multiplier < 1 = faster spawns.
    /// Decays back to 1.0 over time.
    /// </summary>
    public void ModifySpawnRate(float multiplier)
    {
        _spawnRateMultiplier *= multiplier;
        _spawnRateMultiplier = Mathf.Clamp(_spawnRateMultiplier, 0.3f, 3.0f);
    }

    public void SetWorldTileMap(TileMapLayer tileMap, Vector2I floorCoord, Vector2I wallCoord)
    {
        _worldTileMap = tileMap;
        _floorAtlasCoord = floorCoord;
        _wallAtlasCoord = wallCoord;
        InitializeAStar();
        GD.Print("[EnemyManager] WorldTileMap and coords set.");
    }

    public IReadOnlyList<Enemy> ActiveEnemies => _activeEnemies;

    /// <summary>Removes spawned enemies and stops natural spawning before another run.</summary>
    public void ClearForRun()
    {
        if (_spawnTimer != null) _spawnTimer.Stop();

        foreach (Node child in GetTree().Root.GetChildren())
        {
            if (child is Enemy enemy && IsInstanceValid(enemy) && !enemy.IsQueuedForDeletion())
            {
                enemy.QueueFree();
            }
        }

        _activeEnemies.Clear();
        _worldTileMap = null;
        _astar = null;
        _spawnRateMultiplier = 1.0f;
        _currentSpawnInterval = BaseSpawnInterval;
        _currentMaxEnemies = BaseMaxEnemies;
    }

    /// <summary>Resets all spawn state for a seeded run and restarts the spawn timer.</summary>
    public void ResetForRun(ulong seed)
    {
        ClearForRun();

        _spawnSeed = seed;
        _deterministicSpawnStreams = seed != 0;
        _rng = new RandomNumberGenerator();
        if (seed != 0) _rng.Seed = seed;
        _naturalSpawnCounter = 0;
        _directorSpawnCounter = 0;

        _spawnTimer.WaitTime = _currentSpawnInterval;
        _spawnTimer.Start();
    }

    /// <summary>Tile edge length in pixels, or 0 when no tilemap is assigned yet.</summary>
    public int TileSize
    {
        get
        {
            if (_worldTileMap?.TileSet == null) return 0;
            return _worldTileMap.TileSet.TileSize.X;
        }
    }

    public Vector2I WorldToCell(Vector2 globalPosition)
    {
        if (_worldTileMap == null) return Vector2I.Zero;
        return _worldTileMap.LocalToMap(_worldTileMap.ToLocal(globalPosition));
    }

    public Vector2 CellCenterGlobal(Vector2I cell)
    {
        if (_worldTileMap == null) return Vector2.Zero;
        return _worldTileMap.ToGlobal(_worldTileMap.MapToLocal(cell));
    }

    /// <summary>True when the cell holds the floor atlas tile.</summary>
    public bool IsFloorCell(Vector2I cell)
    {
        if (_worldTileMap == null) return false;
        if (_worldTileMap.GetCellSourceId(cell) == -1) return false;
        return _worldTileMap.GetCellAtlasCoords(cell) == _floorAtlasCoord;
    }

    public bool IsFloorTile(Vector2 globalPosition) => IsFloorCell(WorldToCell(globalPosition));

    /// <summary>True when the A* grid has a path between the two world positions.</summary>
    public bool IsFloorReachable(Vector2 from, Vector2 to)
    {
        if (_astar == null || _worldTileMap == null) return false;

        Vector2I startCell = WorldToCell(from);
        Vector2I endCell = WorldToCell(to);

        if (!_astar.IsInBoundsv(startCell) || !_astar.IsInBoundsv(endCell)) return false;
        if (_astar.IsPointSolid(startCell) || _astar.IsPointSolid(endCell)) return false;

        return _astar.GetIdPath(startCell, endCell).Count > 0;
    }

    /// <summary>
    /// Samples random cells around <paramref name="globalPosition"/> until one holds a floor tile.
    /// </summary>
    public bool TryGetRandomFloorTileNear(Vector2 globalPosition, float radiusPixels, out Vector2I cell)
    {
        cell = default;
        if (_worldTileMap == null) return false;

        for (int attempt = 0; attempt < 20; attempt++)
        {
            Vector2 offset = new Vector2(
                _rng.RandfRange(-radiusPixels, radiusPixels),
                _rng.RandfRange(-radiusPixels, radiusPixels));

            Vector2I candidate = WorldToCell(globalPosition + offset);
            if (!IsFloorCell(candidate)) continue;

            cell = candidate;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Rebuilds the A* grid from the current world tilemap. Call after the dungeon geometry changed.
    /// </summary>
    public void RebuildNavigation() => InitializeAStar();

    private void InitializeAStar()
    {
        if (_worldTileMap == null || _worldTileMap.TileSet == null) return;

        _astar = new AStarGrid2D();
        _astar.Region = _worldTileMap.GetUsedRect();
        _astar.CellSize = _worldTileMap.TileSet.TileSize;
        _astar.DiagonalMode = AStarGrid2D.DiagonalModeEnum.OnlyIfNoObstacles;
        _astar.Update();

        foreach (Vector2I cellPos in _worldTileMap.GetUsedCells())
        {
            Vector2I atlasCoord = _worldTileMap.GetCellAtlasCoords(cellPos);
            if (atlasCoord != _floorAtlasCoord)
            {
                _astar.SetPointSolid(cellPos, true);
            }
        }
    }

    public Vector2[] GetPath(Vector2 start, Vector2 end)
    {
        if (_astar == null || _worldTileMap == null) return Array.Empty<Vector2>();

        Vector2I startCell = _worldTileMap.LocalToMap(_worldTileMap.ToLocal(start));
        Vector2I endCell = _worldTileMap.LocalToMap(_worldTileMap.ToLocal(end));
        
        var idPath = _astar.GetIdPath(startCell, endCell);
        
        List<Vector2> path = new List<Vector2>();
        foreach (Vector2I cell in idPath)
        {
            path.Add(_worldTileMap.ToGlobal(_worldTileMap.MapToLocal(cell)));
        }
        
        return path.ToArray();
    }

    private void OnSpawnTimerTimeout()
    {
        if (!SpawningEnabled) return;
        
        if (_activeEnemies.Count >= _currentMaxEnemies) 
        {
            // GD.Print("[EnemyManager] Max enemies reached.");
            return;
        }
        
        if (_worldTileMap == null)
        {
            GD.Print("[EnemyManager] WorldTileMap is null.");
            return;
        }
        
        if (GameManager.Instance.Player == null)
        {
            GD.Print("[EnemyManager] Player is null.");
            return;
        }

        TrySpawnEnemy();
    }

    public Enemy ForceSpawnEnemy()
    {
        if (_worldTileMap == null || GameManager.Instance.Player == null) 
        {
            GD.Print("[EnemyManager] Cannot force spawn: Missing dependencies.");
            return null;
        }
        return TrySpawnEnemy(director: true);
    }

    /// <summary>Spawns one enemy of the given scene at an exact world position.</summary>
    public Enemy? SpawnEnemyAt(PackedScene scene, Vector2 position)
    {
        if (scene == null) return null;
        return SpawnEnemy(scene, position);
    }

    /// <summary>
    /// Spawns a fixed perturbation horde around the player. Count, relative positions and enemy
    /// types are derived only from <paramref name="seed"/>, so every arm receives the same horde.
    /// </summary>
    public int SpawnFixedHorde(int count, ulong seed)
    {
        if (count <= 0 || _worldTileMap == null || GameManager.Instance.Player == null || EnemyScenes.Count == 0)
        {
            return 0;
        }

        var rng = new RandomNumberGenerator { Seed = seed == 0 ? 1UL : seed };
        Vector2 center = GameManager.Instance.Player.GlobalPosition;
        float baseAngle = rng.RandfRange(0f, Mathf.Tau);
        float distanceStep = (MaxSpawnRadius - MinSpawnRadius) / 2f;
        int spawned = 0;

        for (int i = 0; i < count; i++)
        {
            float angle = baseAngle + (i * Mathf.Tau / count);
            float distance = MinSpawnRadius + distanceStep * (i % 3);
            Vector2 spawnPos = center + Vector2.FromAngle(angle) * distance;
            Vector2I cell = WorldToCell(spawnPos);

            if (!IsFloorCell(cell) && !TryFindFloorCell(cell, 12, out cell) &&
                !TryGetRandomFloorCellAround(center, rng, out cell))
            {
                continue;
            }

            PackedScene scene = EnemyScenes[i % EnemyScenes.Count];
            if (SpawnEnemyAt(scene, CellCenterGlobal(cell)) != null) spawned++;
        }

        return spawned;
    }

    private bool TryGetRandomFloorCellAround(Vector2 center, RandomNumberGenerator rng, out Vector2I floorCell)
    {
        floorCell = default;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            float angle = rng.RandfRange(0f, Mathf.Tau);
            float distance = rng.RandfRange(MinSpawnRadius, MaxSpawnRadius);
            Vector2I candidate = WorldToCell(center + Vector2.FromAngle(angle) * distance);
            if (!IsFloorCell(candidate)) continue;

            floorCell = candidate;
            return true;
        }

        return false;
    }

    private bool TryFindFloorCell(Vector2I origin, int maxRadius, out Vector2I floorCell)
    {
        floorCell = origin;
        for (int radius = 1; radius <= maxRadius; radius++)
        {
            for (int dy = -radius; dy <= radius; dy++)
            {
                for (int dx = -radius; dx <= radius; dx++)
                {
                    var candidate = origin + new Vector2I(dx, dy);
                    if (!IsFloorCell(candidate)) continue;

                    floorCell = candidate;
                    return true;
                }
            }
        }

        return false;
    }

    private ulong NextSpawnSeed(bool director)
    {
        unchecked
        {
            ulong index = director ? ++_directorSpawnCounter : ++_naturalSpawnCounter;
            ulong salt = director ? 0x9E3779B9UL : 0xD1B54A32UL;
            ulong value = _spawnSeed + (index * 0x9E3779B97F4A7C15UL) + salt;
            value ^= value >> 30;
            value *= 0xBF58476D1CE4E5B9UL;
            value ^= value >> 27;
            value *= 0x94D049BB133111EBUL;
            value ^= value >> 31;
            return value == 0 ? 1UL : value;
        }
    }

    private Enemy TrySpawnEnemy(bool director = false)
    {
        if (EnemyScenes.Count == 0) 
        {
            GD.Print("[EnemyManager] No EnemyScenes assigned!");
            return null;
        }
        // In an experiment run each natural spawn gets its own stream. Director actions therefore
        // cannot shift the natural wave sequence, which keeps arms paired by seed.
        RandomNumberGenerator rng = _rng;
        if (_spawnSeed != 0 && _deterministicSpawnStreams)
        {
            rng = new RandomNumberGenerator { Seed = NextSpawnSeed(director) };
        }

        // Pick random enemy
        var scene = EnemyScenes[rng.RandiRange(0, EnemyScenes.Count - 1)];
        
        // Find valid position
        Vector2 playerPos = GameManager.Instance.Player.GlobalPosition;
        Enemy spawnedEnemy = null;

        for (int i = 0; i < 10; i++) // Try 10 times
        {
            float angle = rng.RandfRange(0, Mathf.Tau);
            float dist = rng.RandfRange(MinSpawnRadius, MaxSpawnRadius);
            Vector2 offset = Vector2.FromAngle(angle) * dist;
            Vector2 spawnPos = playerPos + offset;

            Vector2I cellPos = _worldTileMap.LocalToMap(_worldTileMap.ToLocal(spawnPos));
            
            // Check if cell exists
            int sourceId = _worldTileMap.GetCellSourceId(cellPos);
            if (sourceId != -1)
            {
                // Check if it is a floor tile using atlas coordinates
                Vector2I atlasCoord = _worldTileMap.GetCellAtlasCoords(cellPos);
                if (atlasCoord == _floorAtlasCoord)
                {
                     spawnedEnemy = SpawnEnemy(scene, spawnPos);
                     break;
                }
                // else { GD.Print($"[EnemyManager] Tile at {cellPos} is not floor. Atlas: {atlasCoord}, Expected: {_floorAtlasCoord}"); }
            }
            // else { GD.Print($"[EnemyManager] No tile at {cellPos}"); }
        }

        if (spawnedEnemy == null)
        {
            // GD.Print("[EnemyManager] Failed to find valid spawn position after 10 tries.");
        }
        return spawnedEnemy;
    }

    private Enemy SpawnEnemy(PackedScene scene, Vector2 position)
    {
        var enemy = scene.Instantiate<Enemy>();
        enemy.GlobalPosition = position;
        GetTree().Root.AddChild(enemy); 
        // Registration happens in Enemy._Ready()
        return enemy;
    }

    public void RegisterEnemy(Enemy enemy)
    {
        if (!_activeEnemies.Contains(enemy))
        {
            _activeEnemies.Add(enemy);
        }
    }

    public void UnregisterEnemy(Enemy enemy)
    {
        if (_activeEnemies.Contains(enemy))
        {
            _activeEnemies.Remove(enemy);
        }
    }

    public void BuffAllEnemies(float percentage)
    {
        GD.Print($"[EnemyManager] Buffing {_activeEnemies.Count} enemies by {percentage * 100}%");
        foreach (var enemy in _activeEnemies)
        {
            if (IsInstanceValid(enemy))
            {
                enemy.ApplyBuff(percentage);
            }
        }
    }

    public void DebuffAllEnemies(float percentage)
    {
        GD.Print($"[EnemyManager] Debuffing {_activeEnemies.Count} enemies by {percentage * 100}%");
        foreach (var enemy in _activeEnemies)
        {
            if (IsInstanceValid(enemy))
            {
                enemy.ApplyDebuff(percentage);
            }
        }
    }
}
