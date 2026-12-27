using System.Numerics;
using Engine.Client.Renderer.ClientCommon;
using Engine.Client.Core.Game;
using Engine.Client.Core.Networking;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Engine.Common.Core.Systems;

namespace AimArena.Client;

/// <summary>What the HUD shows of the game.</summary>
/// <param name="You">The player's number, or 0 while it takes no part.</param>
public sealed record ArenaStatus(i32 You, Weapon Weapon, i32 Ammo, PlayerScore[] Scores);

/// <summary>
/// The player's side of the arena: fires while the mouse button is down, tells the server, and shows the shot at once
/// without waiting for it. Whether it hit is for the server to say.
/// </summary>
public sealed class ArenaPlay(ArenaInbox inbox, ArenaEffects effects, ArenaSounds sounds, ArenaSteps steps, ClientNetworkManager network,
    ClientPhysicsSystem physics, NClientEcsWorld world, PlayerCamera camera, MouseCapture? mouse = null) : IGameLayer, IEventHandler<AjivaMouseEvent>
{
    /// <summary>How many shots at most make up for a slow frame.</summary>
    private const i32 MaxShotsAtOnce = 5;

    private volatile bool _held;
    private volatile bool _pressed;
    private volatile ArenaStatus _status = new(0, Weapon.Pistol, 0, []);
    private bool _enabled = true;
    private u32 _shot;

    /// <summary>The first tick, as they are shown, in which the weapon can fire again.</summary>
    private f64 _next;

    public ArenaStatus Status => _status;
    public ref bool Enabled => ref _enabled;

    public void Attach()
    {
    }

    public void Detach()
    {
    }

    public void OnEvent(ref AjivaEvent<AjivaMouseEvent> inputEvent)
    {
        ref readonly var mouseEvent = ref inputEvent.EventData;
        if (mouseEvent.Button != AjivaMouseButton.Left) return;
        switch (mouseEvent.Type)
        {
            case AjivaMouseEventType.ButtonDown when mouseEvent.Captured:
                (_held, _pressed) = (true, true);
                break;
            case AjivaMouseEventType.ButtonUp:
                _held = false;
                break;
        }
    }

    public void Update(UpdateInfo info)
    {
        sounds.Update(info.TotalTime);
        inbox.TakeIn(this);
        var pressed = _pressed;
        _pressed = false;
        if (mouse is { Captured: false }) _held = false;
        if (!network.IsConnected)
        {
            if (_status.You != 0) _status = new ArenaStatus(0, Weapon.Pistol, 0, []);
            return;
        }

        if (_status.You != 0) steps.Update(info.DeltaTime);
        if (_status.You == 0 || !(pressed || _held) || camera.Detached != DetachedCamera.None || physics.ShownTick is not { } shown ||
            network.GlobalTicks is not { } ticks) return;
        if (pressed && _status.Ammo == 0) sounds.Empty();
        var stats = WeaponStats.Of(_status.Weapon);
        var frame = info.DeltaTime / ticks.Interval.TotalSeconds;
        for (var shots = 0; shots < MaxShotsAtOnce && _next <= shown && _status.Ammo > 0; shots++)
        {
            if (!stats.Automatic && (!pressed || shots > 0)) return;
            // After a pause the next shot is now; in a burst it is when the weapon was ready, between two frames.
            Fire(stats, Math.Max(_next, shown - frame));
        }
    }

    private void Fire(WeaponStats stats, f64 tick)
    {
        var view = camera.View;
        var (from, aim) = (view.Position, Vector3.Normalize(view.Rays.Forward));
        _next = tick + stats.Interval;
        _shot++;
        _status = _status with { Ammo = _status.Ammo - 1 };
        foreach (var server in network.GameServers) server.Client.GetProxy<IArenaPlayer>().Fire(tick, stats.Weapon, _shot, from, aim);
        ShowShot(_status.You, stats.Weapon, _shot, from, aim);
    }

    internal void Start(i32 you, Vector3 feet, f32 yaw)
    {
        (_shot, _next) = (0, 0);
        _status = new ArenaStatus(you, Weapon.Pistol, 0, []);
        camera.StandAt(feet, yaw);
        sounds.Preload();
    }

    internal void Take(Weapon weapon, i32 ammo, u32 after)
    {
        // Shots of the same weapon that the server hadn't heard of yet will still count.
        if (weapon == _status.Weapon) ammo -= (i32)(_shot - after);
        _status = _status with { Weapon = weapon, Ammo = Math.Max(ammo, 0) };
        sounds.TakeWeapon();
    }

    internal void ShowScores(PlayerScore[] scores) => _status = _status with { Scores = scores };

    internal void ShowHit(Vector3 at)
    {
        effects.Hit(at);
        sounds.Hit();
    }

    internal void ShowBreak(Vector3 at, TargetKind kind, i32 by, i32 points)
    {
        var own = by == _status.You;
        effects.Break(at, kind, own ? $"+{points}" : $"Player {by} +{points}", own);
        sounds.Break(at, kind, points, own);
    }

    internal void ShowShot(i32 player, Weapon weapon, u32 shot, Vector3 from, Vector3 aim)
    {
        var own = player == _status.You;
        sounds.Shot(player, weapon, from, own);
        var stats = WeaponStats.Of(weapon);
        // Beside the eye, where a weapon would be, so that the player sees its own shots from the side.
        var right = Vector3.Normalize(Vector3.Cross(aim, Vector3.UnitY) + new Vector3(1e-6f, 0, 0));
        var muzzle = from + aim * 0.5f + (own ? right * 0.18f - Vector3.UnitY * 0.16f : -Vector3.UnitY * 0.25f);
        for (var pellet = 0; pellet < stats.Pellets; pellet++)
        {
            var way = stats.DirectionOf(shot, pellet, aim) * WeaponStats.Range;
            RayHit? wall;
            using (world.Sync.EnterScope()) wall = physics.Physics.RayCastNear(from, from + way, LayerMask.Of(CollisionLayer.World));
            effects.Shot(weapon, muzzle, wall?.Point ?? from + way, wall?.Normal);
        }
    }
}
