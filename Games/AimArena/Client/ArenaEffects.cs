using System.Diagnostics;
using System.Numerics;
using Engine.Client.Renderer;
using Engine.Client.Renderer.Particles;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Common.Core.Ecs;

namespace AimArena.Client;

/// <summary>
/// What is seen of shots and breaking targets: tracers and beams as lines, and bursts of particles. Other threads add to
/// it; the render thread draws.
/// </summary>
public sealed class ArenaEffects : IDebugLineSource
{
    private const f32 TracerLength = 2.5f;

    /// <summary>How long a shot that hits in the same moment stays visible, in seconds.</summary>
    private const f32 SniperTrail = 0.6f, BeamTrail = 0.05f;

    private const f32 HitMarkerSeconds = 0.15f, MessageSeconds = 2.5f;

    private readonly record struct Trail(Weapon Weapon, Vector3 From, Vector3 To, Vector3? Wall, i64 Fired);

    public readonly record struct Burst(ParticleEffectKind Effect, Vector3 At, Vector3 Direction, f32 Scale);

    public readonly record struct Message(string Text, bool Own, i64 At);

    private readonly Lock _lock = new();
    private readonly List<Trail> _trails = [];
    private readonly List<Burst> _bursts = [];
    private readonly List<Message> _messages = [];
    private i64 _lastHit;

    /// <param name="to">Where it ends unless a target is in the way.</param>
    /// <param name="wall">The normal of the wall there, if there is one.</param>
    public void Shot(Weapon weapon, Vector3 from, Vector3 to, Vector3? wall)
    {
        using var scope = _lock.EnterScope();
        _trails.Add(new Trail(weapon, from, to, wall, Stopwatch.GetTimestamp()));
    }

    public void Hit(Vector3 at)
    {
        using var scope = _lock.EnterScope();
        _lastHit = Stopwatch.GetTimestamp();
        _bursts.Add(new Burst(ParticleEffectKind.Sparks, at, Vector3.UnitY, 0.25f));
    }

    public void Break(Vector3 at, TargetKind kind, string text, bool own)
    {
        using var scope = _lock.EnterScope();
        _messages.Add(new Message(text, own, Stopwatch.GetTimestamp()));
        switch (kind)
        {
            case TargetKind.Crate:
                _bursts.Add(new Burst(ParticleEffectKind.WallDebris, at, Vector3.UnitY, 0.5f));
                break;
            case TargetKind.Stone:
                _bursts.Add(new Burst(ParticleEffectKind.WallDebris, at, Vector3.UnitY, 0.8f));
                _bursts.Add(new Burst(ParticleEffectKind.Smoke, at, Vector3.UnitY, 0.8f));
                break;
            case TargetKind.Glass:
                _bursts.Add(new Burst(ParticleEffectKind.Magic, at, Vector3.UnitY, 0.6f));
                break;
            case TargetKind.Glowing:
                _bursts.Add(new Burst(ParticleEffectKind.Explosion, at, Vector3.UnitY, 0.5f));
                _bursts.Add(new Burst(ParticleEffectKind.Fireworks, at, Vector3.UnitY, 0.5f));
                break;
        }
    }

    public bool ShowsHit
    {
        get
        {
            using var scope = _lock.EnterScope();
            return _lastHit != 0 && Stopwatch.GetElapsedTime(_lastHit).TotalSeconds < HitMarkerSeconds;
        }
    }

    /// <summary>The newest last.</summary>
    public Message[] Messages
    {
        get
        {
            using var scope = _lock.EnterScope();
            _messages.RemoveAll(static message => Stopwatch.GetElapsedTime(message.At).TotalSeconds > MessageSeconds);
            return [.. _messages];
        }
    }

    /// <summary>Moves the bursts that are due into <paramref name="due"/>. Particles belong to the render thread.</summary>
    public void TakeBursts(List<Burst> due)
    {
        using var scope = _lock.EnterScope();
        due.AddRange(_bursts);
        _bursts.Clear();
    }

    public void AddLines(DebugLines lines, in CameraViews camera)
    {
        using var scope = _lock.EnterScope();
        for (var i = _trails.Count - 1; i >= 0; i--)
        {
            var trail = _trails[i];
            if (Draw(trail, (f32)Stopwatch.GetElapsedTime(trail.Fired).TotalSeconds, lines, camera.Shown.Position)) continue;
            _trails.RemoveAt(i);
            if (trail is { Wall: { } normal, Weapon: not Weapon.Beam })
                _bursts.Add(new Burst(ParticleEffectKind.Sparks, trail.To, normal, 0.15f));
        }
    }

    /// <returns>False once it is over.</returns>
    private static bool Draw(in Trail trail, f32 age, DebugLines lines, Vector3 eye)
    {
        var speed = WeaponStats.Of(trail.Weapon).Speed;
        var way = trail.To - trail.From;
        if (speed == 0)
        {
            var lasts = trail.Weapon == Weapon.Sniper ? SniperTrail : BeamTrail;
            if (age >= lasts) return false;
            var color = trail.Weapon == Weapon.Sniper ? new Vector4(0.4f, 0.65f, 1, 1 - age / lasts) : new Vector4(1, 0.3f, 0.7f, 1);
            AddThick(lines, trail.From, trail.To, eye, trail.Weapon == Weapon.Sniper ? 0.01f : 0.02f, color);
            return true;
        }

        var length = way.Length();
        var head = speed * age;
        if (head - TracerLength >= length) return false;
        var direction = way / length;
        AddThick(lines, trail.From + direction * MathF.Max(0, head - TracerLength), trail.From + direction * MathF.Min(head, length), eye,
            0.008f, new Vector4(1, 0.85f, 0.4f, 1));
        return true;
    }

    /// <summary>Lines are a pixel wide, so a thicker one is several.</summary>
    private static void AddThick(DebugLines lines, Vector3 from, Vector3 to, Vector3 eye, f32 radius, Vector4 color)
    {
        var side = Vector3.Cross(to - from, (from + to) / 2 - eye);
        if (side.LengthSquared() < 1e-8f)
        {
            lines.Add(from, to, color);
            return;
        }

        side = Vector3.Normalize(side) * radius;
        for (var i = -2; i <= 2; i++) lines.Add(from + side * (i / 2f), to + side * (i / 2f), color);
    }
}
