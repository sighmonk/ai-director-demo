using GdUnit4;
using static GdUnit4.Assertions;
using Godot;
using System.Threading.Tasks;

namespace ProjectKitchen.Tests.Gameplay;

/// <summary>
/// A player bullet overlapping an enemy hitbox applies damage and emits WeaponHit once.
/// </summary>
[TestSuite]
[RequireGodotRuntime]
public partial class EnemyBulletHitTest
{
    private Enemy? _enemy;
    private PlayerBullet? _bullet;
    private int _weaponHits;

    [AfterTest]
    public void Teardown()
    {
        SignalManager.Instance.WeaponHit -= OnWeaponHit;

        if (_enemy != null && GodotObject.IsInstanceValid(_enemy))
        {
            EnemyManager.Instance.UnregisterEnemy(_enemy);
            _enemy.Free();
        }
        if (_bullet != null && GodotObject.IsInstanceValid(_bullet))
        {
            _bullet.Free();
        }
        _enemy = null;
        _bullet = null;
    }

    private void OnWeaponHit() => _weaponHits++;

    [TestCase]
    public async Task BulletContact_DamagesOnceAndEmitsWeaponHitOnce()
    {
        var tree = (SceneTree)Engine.GetMainLoop();

        _enemy = GD.Load<PackedScene>("res://Src/Enemies/Enemy.tscn").Instantiate<Enemy>();
        _enemy.GlobalPosition = new Vector2(1000, 1000);
        _enemy.HitboxComponent.AddChild(new CollisionShape2D
        {
            Shape = new CapsuleShape2D { Radius = 7f, Height = 18f },
        });
        tree.Root.AddChild(_enemy);

        HealthComponent health = _enemy.HealthComponent;
        AssertFloat(health.CurrentHealth).IsEqual(health.MaxHealth);

        SignalManager.Instance.WeaponHit += OnWeaponHit;

        _bullet = GD.Load<PackedScene>("res://Src/Projectiles/PlayerBullet/PlayerBullet.tscn")
            .Instantiate<PlayerBullet>();
        _bullet.GlobalPosition = _enemy.GlobalPosition;
        _bullet.Direction = Vector2.Zero;
        float damage = _bullet.GetDamage();
        tree.Root.AddChild(_bullet);

        for (int i = 0; i < 10 && _weaponHits == 0; i++)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.PhysicsFrame);
        }
        // Extra frames catch duplicate signal deliveries from the same overlap.
        await tree.ToSignal(tree, SceneTree.SignalName.PhysicsFrame);
        await tree.ToSignal(tree, SceneTree.SignalName.PhysicsFrame);

        AssertInt(_weaponHits).IsEqual(1);
        AssertFloat(health.CurrentHealth).IsEqual(health.MaxHealth - damage);
    }
}
