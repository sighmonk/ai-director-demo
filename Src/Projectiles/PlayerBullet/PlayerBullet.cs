using Godot;
using System;

public partial class PlayerBullet : Area2D
{
    [Export] private float damage = 10f;
    [Export] private float pierce = 1f;
    [Export] private float speed = 400;
    [Export] private float lifespan = 5f;
    public Vector2 Direction { get; set; }

    private float _age;

    public override void _Ready()
    {
        BodyEntered += OnBodyEntered;
    }

    private void OnBodyEntered(Node2D body)
    {
        if (body is TileMapLayer)
        {
            QueueFree();
        }
    }

    public override void _PhysicsProcess(double delta)
    {
        _age += (float)delta;
        if (_age >= lifespan)
        {
            QueueFree();
            return;
        }

        Position += Direction * speed * (float)delta;
    }
    public float GetDamage()
    {
        return damage;
    }
    public void HandleContact()
    {
        pierce -= 1;
        if (pierce <= 0)
        {
            QueueFree();
        }
    }
}
