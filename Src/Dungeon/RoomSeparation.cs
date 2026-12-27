using System;
using System.Collections.Generic;
using Godot;

/// <summary>
/// Deterministic fixed-step cell separation for <see cref="RoomSeparator"/>. Every cell is a body
/// with an expanded footprint; overlap relaxation and damped velocities spread overlapping cells
/// apart without touching the engine physics server, so the same seed produces the same layout on
/// every run and across processes.
/// </summary>
public sealed class RoomSeparation
{
    public const float FixedStepSeconds = 1f / 60f;
    public const int RelaxationIterations = 8;
    public const float InitialSpeed = 4f;
    public const float LinearDamping = 1.5f;
    public const float PositionCorrection = 0.8f;
    public const float StableOverlap = 0.25f;
    public const float StableSpeedSquared = 0.25f;
    public const float StableSeconds = 0.5f;

    private Body[] _bodies;
    private readonly int _tileSize;
    private ulong _rngState;

    public RoomSeparation(IReadOnlyList<Rect2I> cells, int tileSize, ulong seed)
    {
        _tileSize = tileSize;
        _rngState = seed == 0 ? 1UL : seed;
        _bodies = new Body[cells.Count];
        for (int i = 0; i < cells.Count; i++)
        {
            Rect2I cell = cells[i];
            float width = Math.Max(1, cell.Size.X);
            float height = Math.Max(1, cell.Size.Y);
            _bodies[i] = new Body
            {
                X = cell.Position.X + (cell.Size.X * 0.5f),
                Y = cell.Position.Y + (cell.Size.Y * 0.5f),
                VX = NextRange(-InitialSpeed, InitialSpeed),
                VY = NextRange(-InitialSpeed, InitialSpeed),
                InvMass = 1000f / (width * height),
                HalfWidth = (cell.Size.X + (tileSize * 2)) * 0.5f,
                HalfHeight = (cell.Size.Y + (tileSize * 2)) * 0.5f,
                Width = cell.Size.X,
                Height = cell.Size.Y,
            };
        }
    }

    public int Count => _bodies.Length;

    public float ElapsedSeconds { get; private set; }

    public float StableTime { get; private set; }

    /// <summary>Advances the simulation by one fixed step; returns true once it is stable.</summary>
    public bool Step()
    {
        ElapsedSeconds += FixedStepSeconds;
        if (_bodies.Length == 0)
        {
            StableTime = StableSeconds;
            return true;
        }

        float damping = MathF.Max(0f, 1f - (LinearDamping * FixedStepSeconds));
        for (int i = 0; i < _bodies.Length; i++)
        {
            ref Body body = ref _bodies[i];
            body.VX *= damping;
            body.VY *= damping;
            body.X += body.VX * FixedStepSeconds;
            body.Y += body.VY * FixedStepSeconds;
        }

        for (int iteration = 0; iteration < RelaxationIterations; iteration++)
        {
            bool resolved = false;
            for (int i = 0; i < _bodies.Length; i++)
            {
                for (int j = i + 1; j < _bodies.Length; j++)
                {
                    if (!ResolvePair(i, j))
                    {
                        continue;
                    }

                    resolved = true;
                }
            }

            if (!resolved)
            {
                break;
            }
        }

        float maxOverlap = MaxOverlap();
        float maxSpeedSquared = 0f;
        for (int i = 0; i < _bodies.Length; i++)
        {
            ref Body body = ref _bodies[i];
            float speedSquared = (body.VX * body.VX) + (body.VY * body.VY);
            if (speedSquared > maxSpeedSquared)
            {
                maxSpeedSquared = speedSquared;
            }
        }

        if (maxOverlap <= StableOverlap && maxSpeedSquared <= StableSpeedSquared)
        {
            StableTime += FixedStepSeconds;
        }
        else
        {
            StableTime = 0f;
        }

        return StableTime + 1e-6f >= StableSeconds;
    }

    /// <summary>Current cell rectangles snapped back to the tile grid.</summary>
    public List<Rect2I> GetPositions()
    {
        var result = new List<Rect2I>(_bodies.Length);
        for (int i = 0; i < _bodies.Length; i++)
        {
            ref Body body = ref _bodies[i];
            float topLeftX = body.X - (body.Width * 0.5f);
            float topLeftY = body.Y - (body.Height * 0.5f);
            int gridX = Mathf.RoundToInt(topLeftX / _tileSize) * _tileSize;
            int gridY = Mathf.RoundToInt(topLeftY / _tileSize) * _tileSize;
            result.Add(new Rect2I(gridX, gridY, body.Width, body.Height));
        }

        return result;
    }

    private bool ResolvePair(int i, int j)
    {
        float dx = _bodies[j].X - _bodies[i].X;
        float dy = _bodies[j].Y - _bodies[i].Y;
        float overlapX = (_bodies[i].HalfWidth + _bodies[j].HalfWidth) - MathF.Abs(dx);
        if (overlapX <= 0f)
        {
            return false;
        }

        float overlapY = (_bodies[i].HalfHeight + _bodies[j].HalfHeight) - MathF.Abs(dy);
        if (overlapY <= 0f)
        {
            return false;
        }

        float invSum = _bodies[i].InvMass + _bodies[j].InvMass;
        if (invSum <= 0f)
        {
            return false;
        }

        if (overlapX <= overlapY)
        {
            float sign = dx > 0f ? 1f : dx < 0f ? -1f : (((i + j) % 2) == 0 ? 1f : -1f);
            float correction = overlapX * PositionCorrection;
            _bodies[i].X -= sign * correction * (_bodies[i].InvMass / invSum);
            _bodies[j].X += sign * correction * (_bodies[j].InvMass / invSum);
            float relative = (_bodies[j].VX - _bodies[i].VX) * sign;
            if (relative < 0f)
            {
                float impulse = -relative / invSum;
                _bodies[i].VX -= impulse * _bodies[i].InvMass * sign;
                _bodies[j].VX += impulse * _bodies[j].InvMass * sign;
            }
        }
        else
        {
            float sign = dy > 0f ? 1f : dy < 0f ? -1f : (((i + j) % 2) == 0 ? 1f : -1f);
            float correction = overlapY * PositionCorrection;
            _bodies[i].Y -= sign * correction * (_bodies[i].InvMass / invSum);
            _bodies[j].Y += sign * correction * (_bodies[j].InvMass / invSum);
            float relative = (_bodies[j].VY - _bodies[i].VY) * sign;
            if (relative < 0f)
            {
                float impulse = -relative / invSum;
                _bodies[i].VY -= impulse * _bodies[i].InvMass * sign;
                _bodies[j].VY += impulse * _bodies[j].InvMass * sign;
            }
        }

        return true;
    }

    private float MaxOverlap()
    {
        float maxOverlap = 0f;
        for (int i = 0; i < _bodies.Length; i++)
        {
            for (int j = i + 1; j < _bodies.Length; j++)
            {
                float overlapX = (_bodies[i].HalfWidth + _bodies[j].HalfWidth) - MathF.Abs(_bodies[j].X - _bodies[i].X);
                if (overlapX <= maxOverlap)
                {
                    continue;
                }

                float overlapY = (_bodies[i].HalfHeight + _bodies[j].HalfHeight) - MathF.Abs(_bodies[j].Y - _bodies[i].Y);
                if (overlapY <= maxOverlap)
                {
                    continue;
                }

                maxOverlap = MathF.Min(overlapX, overlapY);
            }
        }

        return maxOverlap;
    }

    private float NextRange(float min, float max)
    {
        _rngState += 0x9E3779B97F4A7C15UL;
        ulong z = _rngState;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        float unit = (z >> 40) * (1f / 16777216f);
        return min + ((max - min) * unit);
    }

    private struct Body
    {
        public float X;
        public float Y;
        public float VX;
        public float VY;
        public float InvMass;
        public float HalfWidth;
        public float HalfHeight;
        public int Width;
        public int Height;
    }
}
