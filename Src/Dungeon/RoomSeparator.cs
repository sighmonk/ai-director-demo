using Godot;
using System.Collections.Generic;
using System.Threading.Tasks;

/// <summary>
/// Deterministic fixed-step cell separation (see <see cref="RoomSeparation"/>). Advances one
/// simulation step per physics tick, exposes snapped positions for the visualiser and emits
/// <see cref="SimulationCompleted"/> once the cells are stable or the timeout is reached.
/// </summary>
public partial class RoomSeparator : Node2D
{
    public int TileSize = 16;
    public float SimulationTimeout = 10.0f;

    private ulong _seed = 1;
    private RoomSeparation? _separation;
    private bool _simulationRunning;

    public async Task<List<Rect2I>> SeparateCells(List<Rect2I> cells)
    {
        _separation = new RoomSeparation(cells, TileSize, _seed);
        _simulationRunning = true;
        SetPhysicsProcess(true);
        await ToSignal(this, SignalName.SimulationCompleted);
        _simulationRunning = false;
        SetPhysicsProcess(false);
        return GetFinalPositions();
    }

    public void SetSeed(int seed)
    {
        _seed = seed == 0 ? 1UL : (ulong)seed;
    }

    public List<Rect2I> GetCurrentPositions()
    {
        if (_separation == null) return new List<Rect2I>();
        return _separation.GetPositions();
    }

    private List<Rect2I> GetFinalPositions()
    {
        return GetCurrentPositions();
    }

    public override void _PhysicsProcess(double delta)
    {
        if (!_simulationRunning || _separation == null) return;

        bool settled = _separation.Step();
        if (settled || _separation.ElapsedSeconds > SimulationTimeout)
        {
            _simulationRunning = false;
            EmitSignal(SignalName.SimulationCompleted);
        }
    }

    [Signal]
    public delegate void SimulationCompletedEventHandler();
}