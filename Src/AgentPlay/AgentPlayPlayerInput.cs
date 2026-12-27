using Godot;

/// <summary>Per-tick agent input injected into the player's <see cref="IPlayerInput"/> seam.</summary>
public sealed class AgentPlayPlayerInput : IPlayerInput
{
    public const float AimDistance = 200f;

    private Player? _player;
    private Vector2 _aimDirection = Vector2.Right;

    public Vector2 MoveDirection { get; private set; }

    public bool ShootRequested { get; private set; }

    public Vector2 AimDirection => _aimDirection;

    public Vector2 AimPosition
    {
        get
        {
            Vector2 origin = _player != null && GodotObject.IsInstanceValid(_player)
                ? _player.GlobalPosition
                : Vector2.Zero;
            return origin + (_aimDirection * AimDistance);
        }
    }

    public void Attach(Player player)
    {
        _player = player;
        player.InputSource = this;
    }

    public void SetTickInput(Vector2 move, Vector2 aim, bool shoot)
    {
        MoveDirection = move.LengthSquared() > 1f ? move.Normalized() : move;
        if (aim.LengthSquared() > 0f)
        {
            _aimDirection = aim.Normalized();
        }

        ShootRequested = shoot;
    }

    public void ReleaseInputs()
    {
        MoveDirection = Vector2.Zero;
        ShootRequested = false;
    }

    public void Reset()
    {
        ReleaseInputs();
        _aimDirection = Vector2.Right;
        _player = null;
    }
}
