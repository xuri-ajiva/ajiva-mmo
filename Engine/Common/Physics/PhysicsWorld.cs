using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Engine.Common.Physics;

/// <summary>
/// Rigid bodies and their contacts. Knows nothing of the ECS or the network; the server and the clients each run one
/// and copy poses in and out.
/// </summary>
/// <remarks>
/// <para>A step: find pairs (awake bodies against each other with a sort along X, and against the grid of static and
/// sleeping ones), make contact manifolds, then substeps of Box2D v3's soft step: integrate velocities, warm start,
/// solve with push-out, integrate positions, relax. Then bounce, remember impulses for the next step's warm start, and
/// put islands to sleep that have rested long enough.</para>
/// <para>Not thread-safe. Single-threaded for now; islands and graph colouring are where it would split.</para>
/// </remarks>
public sealed class PhysicsWorld
{
    private readonly PhysicsSettings _settings;
    private readonly RestingGrid _grid;
    private readonly Narrowphase _narrowphase = new();

    private Body[] _bodies = new Body[64];
    private i32 _slotCount;
    private readonly Stack<i32> _freeSlots = new();
    private i32 _bodyCount;

    private readonly List<i32> _awake = [];
    private readonly Dictionary<i32, List<i32>> _sleepGroups = [];
    private readonly Stack<List<i32>> _spareGroups = new();
    private i32 _nextSleepGroup;

    private ContactConstraint[] _contacts = new ContactConstraint[64];
    private i32 _contactCount;
    private Dictionary<ContactKey, CachedContact> _cache = [];
    private Dictionary<ContactKey, CachedContact> _nextCache = [];
    private readonly List<ShapeContact> _shapeContacts = [];

    // Scratch, kept between steps so a step doesn't allocate once sizes have settled.
    private readonly List<(i32 A, i32 B)> _pairs = [];
    private readonly List<i32> _found = [];
    private f32[] _sortKeys = [];
    private i32[] _sorted = [];
    private i32[] _islandParent = [];
    private f32[] _islandRest = [];
    private i32[] _islandGroup = [];
    private readonly List<i32> _sleepers = [];

    private readonly List<BodyId> _fellAsleep = [];
    private readonly List<Impact> _impacts = [];
    private readonly List<BodyId> _discarded = [];
    private PhysicsVolume[] _volumes = [];
    private Aabb[] _volumeBounds = [];
    private List<BodyId> _wokeUp = [];
    private List<BodyId> _wokePending = [];
    private readonly Comparison<i32> _byIsland;

    public PhysicsWorld(PhysicsSettings? settings = null)
    {
        _settings = settings ?? new PhysicsSettings();
        _settings.Validate();
        _grid = new RestingGrid(_settings.GridCellSize);
        _byIsland = (x, y) => Find(x).CompareTo(Find(y));
    }

    public PhysicsSettings Settings => _settings;

    /// <summary>Which bodies collide. A change wakes everything, as what held a body up may let it through now.</summary>
    public CollisionMatrix Matrix
    {
        get;
        set
        {
            if (field.SameAs(value)) return;
            field = value;
            foreach (var group in _sleepGroups.Keys.ToArray()) WakeGroup(group);
        }
    } = CollisionMatrix.All;

    public i32 BodyCount => _bodyCount;
    public i32 AwakeCount => _awake.Count;
    public i32 ContactCount => _contactCount;

    /// <summary>Bodies that fell asleep in the last step. They need one last pose and no updates until they wake.</summary>
    public ReadOnlySpan<BodyId> FellAsleep => CollectionsMarshal.AsSpan(_fellAsleep);

    /// <summary>
    /// Where dynamic bodies hit something in the last step: a contact pushed while they approached faster than
    /// <see cref="PhysicsSettings.ImpactSpeed"/>. Resting and sliding contacts aren't impacts. Two bodies may be listed
    /// more than once, such as one that hits several triangles of a mesh.
    /// </summary>
    public ReadOnlySpan<Impact> Impacts => CollectionsMarshal.AsSpan(_impacts);

    /// <summary>Bodies that woke in the last step, by a contact, or by a call made before it. Some may be destroyed since.</summary>
    public ReadOnlySpan<BodyId> WokeUp => CollectionsMarshal.AsSpan(_wokeUp);

    /// <summary>
    /// Dynamic bodies that entered or passed through a volume with <see cref="PhysicsVolume.Discards"/> in the last step.
    /// They still exist: whoever decides about them destroys them.
    /// </summary>
    public ReadOnlySpan<BodyId> Discarded => CollectionsMarshal.AsSpan(_discarded);

    /// <summary>Replaces all volumes, and wakes what sleeps where one moves bodies or did.</summary>
    public void SetVolumes(IEnumerable<PhysicsVolume> volumes)
    {
        WakeInVolumes();
        _volumes = [.. volumes.OrderBy(volume => volume.Priority)];
        _volumeBounds = [.. _volumes.Select(volume => volume.Bounds)];
        WakeInVolumes();
    }

    public ReadOnlySpan<PhysicsVolume> Volumes => _volumes;

    /// <summary>Gravity, and the wind and its drag, at a point for something of a layer.</summary>
    public (Vector3 Gravity, Vector3 Wind, f32 Drag) SurroundingsAt(Vector3 point, CollisionLayer layer = CollisionLayer.Object)
    {
        // Volumes are in order of priority, so the last one with an effect wins.
        var gravity = _settings.Gravity;
        var wind = Vector3.Zero;
        var drag = 0f;
        for (var i = 0; i < _volumes.Length; i++)
        {
            ref readonly var volume = ref _volumes[i];
            if (!volume.Moves || !volume.Layers.Contains(layer) || !_volumeBounds[i].Contains(new Aabb(point, point)) || !volume.Contains(point)) continue;
            gravity = volume.Gravity ?? gravity;
            if (volume.Drag is not { } slows) continue;
            (wind, drag) = (volume.Wind, slows);
        }

        return (gravity, wind, drag);
    }

    /// <summary>Whether a straight way goes through a volume with <see cref="PhysicsVolume.Discards"/>.</summary>
    public bool IsDiscarded(Vector3 from, Vector3 to, CollisionLayer layer = CollisionLayer.Object)
    {
        var way = new Aabb(Vector3.Min(from, to), Vector3.Max(from, to));
        for (var i = 0; i < _volumes.Length; i++)
            if (_volumes[i].Discards && _volumes[i].Layers.Contains(layer) && way.Overlaps(_volumeBounds[i]) && _volumes[i].Crosses(from, to)) return true;
        return false;
    }

    private void WakeInVolumes()
    {
        for (var i = 0; i < _volumes.Length; i++)
            if (_volumes[i].Moves) WakeAround(_volumeBounds[i], -1);
    }

    /// <summary>The <paramref name="index"/>th awake body, for copying poses out; indices change when bodies sleep or wake.</summary>
    public BodyId AwakeBody(i32 index) => IdOf(_awake[index]);

    public BodyId CreateBody(in BodyDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc.Shape);
        if (desc.Shape.Kind == ShapeKind.Mesh && desc.Type != BodyType.Static)
            throw new ArgumentException("A triangle mesh can only be static.", nameof(desc));
        if (desc.Type == BodyType.Dynamic && desc.Material.Density <= 0)
            throw new ArgumentOutOfRangeException(nameof(desc), "A dynamic body needs a positive density.");

        var index = _freeSlots.TryPop(out var free) ? free : _slotCount++;
        if (index >= _bodies.Length) Array.Resize(ref _bodies, _bodies.Length * 2);

        var mass = desc.Shape.ComputeMass(desc.Material.Density > 0 ? desc.Material.Density : 1);
        var rotation = Quaternion.Normalize(desc.Rotation);
        ref var body = ref _bodies[index];
        var generation = body.Generation + 1;
        body = new Body
        {
            Shape = desc.Shape,
            Type = desc.Type,
            Material = desc.Material,
            Layer = desc.Layer,
            LocalCenter = mass.Center,
            Center = desc.Position + Vector3.Transform(mass.Center, rotation),
            Rotation = rotation,
            Extent = desc.Shape.ExtentFrom(mass.Center),
            LinearDamping = desc.LinearDamping,
            AngularDamping = desc.AngularDamping,
            GravityScale = desc.GravityScale,
            UserData = desc.UserData,
            Generation = generation,
            InUse = true,
            SleepGroup = -1,
            AwakeIndex = -1,
        };
        body.StartCenter = body.Center;
        body.StartRotation = body.Rotation;

        if (desc.Type != BodyType.Static)
        {
            body.LinearVelocity = desc.LinearVelocity;
            body.AngularVelocity = desc.AngularVelocity;
        }

        if (desc.Type == BodyType.Dynamic)
        {
            body.Mass = mass.Mass;
            body.InverseMass = 1 / mass.Mass;
            body.InverseInertiaLocal = mass.Inertia.Inverse();
            body.InverseInertiaWorld = body.InverseInertiaLocal.Rotated(rotation);
        }

        _bodyCount++;
        switch (desc.Type)
        {
            case BodyType.Static:
                AddToGrid(index);
                break;
            case BodyType.Dynamic when desc.StartAsleep:
                body.LinearVelocity = Vector3.Zero;
                body.AngularVelocity = Vector3.Zero;
                _sleepers.Clear();
                _sleepers.Add(index);
                PutToSleep(_sleepers, report: false);
                break;
            default:
                AddAwake(index);
                break;
        }

        return new BodyId(index, generation);
    }

    public void DestroyBody(BodyId id)
    {
        var index = Validate(id);
        ref var body = ref _bodies[index];
        if (body.SleepGroup >= 0) WakeGroup(body.SleepGroup);
        if (body.Type == BodyType.Static) WakeAround(body.Bounds, index);
        if (body.AwakeIndex >= 0) RemoveAwake(index);
        _grid.Remove(index, body.GridCells);
        var generation = body.Generation;
        body = default;
        body.Generation = generation;
        _freeSlots.Push(index);
        _bodyCount--;
    }

    /// <summary>
    /// The first body a ray meets within <paramref name="maxDistance"/>, if any. Checks every body's bounds, so it is
    /// for the odd query (aiming, placing), not for thousands a step; <see cref="RayCastNear"/> is for those.
    /// </summary>
    /// <param name="direction">Needn't be unit length.</param>
    /// <param name="ignore">Skips bodies for which it returns true.</param>
    public RayHit? RayCast(Vector3 origin, Vector3 direction, f32 maxDistance, Func<BodyId, bool>? ignore = null)
    {
        direction = Vector3.Normalize(direction);
        var inverse = new Vector3(1 / direction.X, 1 / direction.Y, 1 / direction.Z);
        RayHit? best = null;
        var reach = maxDistance;
        for (var i = 0; i < _slotCount; i++)
        {
            ref readonly var body = ref _bodies[i];
            if (!body.InUse || !EntersBox(body.Bounds, origin, inverse, reach)) continue;
            var id = new BodyId(i, body.Generation);
            if (ignore?.Invoke(id) == true) continue;
            if (!RayCasts.Cast(body.Shape, body.Transform, origin, direction, reach, out var distance, out var normal)) continue;
            reach = distance;
            best = new RayHit(id, distance, origin + direction * distance, normal);
        }

        return best;
    }

    /// <summary>
    /// <see cref="RayCast"/> for a short way, such as a bullet's in one tick: only looks at bodies near it.
    /// </summary>
    /// <param name="layers">Bodies of other layers are passed through.</param>
    public RayHit? RayCastNear(Vector3 from, Vector3 to, LayerMask layers)
    {
        var distance = Vector3.Distance(from, to);
        if (distance <= 0) return null;
        _found.Clear();
        FindNear(new Aabb(Vector3.Min(from, to), Vector3.Max(from, to)), _found, layers);
        return RayCastAmong(_found, from, (to - from) / distance, distance);
    }

    /// <summary>Adds the bodies whose bounds overlap a box to <paramref name="found"/>.</summary>
    public void Find(in Aabb box, List<BodyId> found)
    {
        _found.Clear();
        FindNear(box, _found);
        foreach (var index in _found) found.Add(IdOf(index));
    }

    internal void FindNear(in Aabb box, List<i32> found) => FindNear(box, found, LayerMask.All);

    internal void FindNear(in Aabb box, List<i32> found, LayerMask layers)
    {
        var first = found.Count;
        _grid.Query(box, found, _slotCount);
        var kept = first;
        for (var i = first; i < found.Count; i++)
            if (_bodies[found[i]].Bounds.Overlaps(box) && layers.Contains(_bodies[found[i]].Layer)) found[kept++] = found[i];
        found.RemoveRange(kept, found.Count - kept);
        foreach (var index in _awake)
            if (_bodies[index].Bounds.Overlaps(box) && layers.Contains(_bodies[index].Layer)) found.Add(index);
    }

    /// <summary><see cref="RayCast"/> against some bodies only.</summary>
    internal RayHit? RayCastAmong(List<i32> bodies, Vector3 origin, Vector3 direction, f32 maxDistance)
    {
        RayHit? best = null;
        foreach (var i in bodies)
        {
            ref readonly var body = ref _bodies[i];
            if (!RayCasts.Cast(body.Shape, body.Transform, origin, direction, maxDistance, out var distance, out var normal)) continue;
            maxDistance = distance;
            best = new RayHit(IdOf(i), distance, origin + direction * distance, normal);
        }

        return best;
    }

    /// <summary>Adds the contacts of a shape that is no body with some bodies, normals from the shape to them.</summary>
    internal void CollideWith(Shape shape, in RigidTransform at, List<i32> bodies, List<ShapeContact> contacts)
    {
        foreach (var i in bodies)
        {
            var start = contacts.Count;
            _narrowphase.CollideAll(shape, at, _bodies[i].Shape, _bodies[i].Transform, 0, contacts);
            for (var c = start; c < contacts.Count; c++)
            {
                var sc = contacts[c];
                sc.BodyIndex = i;
                contacts[c] = sc;
            }
        }
    }

    /// <summary>
    /// Gives a dynamic body a capped linear push along <paramref name="direction"/> (used by <see cref="Character"/>
    /// when walking into boxes). Static and kinematic bodies are ignored.
    /// </summary>
    internal void PushBody(i32 bodyIndex, Vector3 direction, f32 approachSpeed, Vector3 worldPoint, f32 maxImpulse)
    {
        if ((u32)bodyIndex >= (u32)_slotCount || approachSpeed <= 0) return;
        ref var body = ref _bodies[bodyIndex];
        if (!body.InUse || body.Type != BodyType.Dynamic || body.InverseMass <= 0) return;
        var targetSpeed = MathF.Min(approachSpeed * 0.85f, 6f);
        var currentSpeed = Vector3.Dot(body.LinearVelocity, direction);
        var dv = targetSpeed - currentSpeed;
        if (dv <= 0) return;
        var impulseMag = MathF.Min(dv / body.InverseMass, maxImpulse);
        if (impulseMag <= 0) return;
        ApplyLinearImpulse(IdOf(bodyIndex), direction * impulseMag, worldPoint);
    }

    private static bool EntersBox(in Aabb box, Vector3 origin, Vector3 inverseDirection, f32 maxDistance)
    {
        var t1 = (box.Min - origin) * inverseDirection;
        var t2 = (box.Max - origin) * inverseDirection;
        var near = Vector3.Min(t1, t2);
        var far = Vector3.Max(t1, t2);
        var enter = MathF.Max(MathF.Max(near.X, near.Y), MathF.Max(near.Z, 0));
        var exit = MathF.Min(MathF.Min(far.X, far.Y), MathF.Min(far.Z, maxDistance));
        return enter <= exit;
    }

    public bool IsValid(BodyId id) =>
        (u32)id.Index < (u32)_slotCount && _bodies[id.Index].InUse && _bodies[id.Index].Generation == id.Generation;

    /// <summary>The body's state. The reference is valid until the next <see cref="CreateBody"/>, which may move the storage.</summary>
    public ref readonly Body Get(BodyId id) => ref _bodies[Validate(id)];

    /// <summary>Sets a dynamic or kinematic body's velocity and wakes it.</summary>
    public void SetVelocity(BodyId id, Vector3 linear, Vector3 angular)
    {
        var index = Validate(id);
        ref var body = ref _bodies[index];
        if (body.Type == BodyType.Static) throw new InvalidOperationException("A static body has no velocity.");
        Wake(index);
        body.LinearVelocity = linear;
        body.AngularVelocity = angular;
    }

    /// <summary>Pushes a dynamic body at a world point and wakes it. Other types ignore it.</summary>
    public void ApplyLinearImpulse(BodyId id, Vector3 impulse, Vector3 worldPoint)
    {
        var index = Validate(id);
        ref var body = ref _bodies[index];
        if (body.Type != BodyType.Dynamic) return;
        Wake(index);
        body.LinearVelocity += impulse * body.InverseMass;
        body.AngularVelocity += body.InverseInertiaWorld.Transform(Vector3.Cross(worldPoint - body.Center, impulse));
    }

    /// <summary>
    /// Moves a body to a pose without regard to what is in the way (a teleport). A moved static body wakes what slept
    /// around its old and new place.
    /// </summary>
    public void SetTransform(BodyId id, Vector3 origin, Quaternion rotation)
    {
        var index = Validate(id);
        ref var body = ref _bodies[index];
        rotation = Quaternion.Normalize(rotation);
        if (body.Type == BodyType.Static)
        {
            WakeAround(body.Bounds, index);
            _grid.Remove(index, body.GridCells);
            Place(ref body, origin, rotation);
            AddToGrid(index);
            WakeAround(body.Bounds, index);
            return;
        }

        Wake(index);
        Place(ref body, origin, rotation);
    }

    /// <summary>
    /// Puts a body where its original in another world is, with its velocity there. Between two calls it moves like any
    /// other and is pushed with its own mass; while the original rests it stands still.
    /// </summary>
    /// <remarks>
    /// The original trembles as it settles, and wakes and sleeps on its own terms. If the copy passed all that on, bodies
    /// on both sides would keep each other awake: so while the original stays where the copy came to rest, the copy
    /// goes on resting, and it stops or goes to sleep without waking what lies against it.
    /// </remarks>
    /// <param name="id">Created dynamic.</param>
    /// <param name="resting">The original sleeps.</param>
    public void Follow(BodyId id, Vector3 origin, Quaternion rotation, Vector3 linear, Vector3 angular, bool resting)
    {
        var index = Validate(id);
        ref var body = ref _bodies[index];
        rotation = Quaternion.Normalize(rotation);
        var stays = StaysAt(body, origin + Vector3.Transform(body.LocalCenter, rotation), rotation);
        if (stays && !resting && (body.SleepGroup >= 0 || body.Type == BodyType.Static)) return;

        if (body.SleepGroup >= 0 && !stays) WakeGroup(body.SleepGroup);
        if (body.Type == BodyType.Static)
        {
            if (body.Origin == origin && body.Rotation == rotation) return;
            if (!stays) WakeAround(body.Bounds, index);
        }

        if (resting)
        {
            Freeze(index, origin, rotation);
            if (!stays) WakeAround(body.Bounds, index);
            return;
        }

        if (body.Type == BodyType.Static) Release(index);
        Place(ref body, origin, rotation);
        body.LinearVelocity = linear;
        body.AngularVelocity = angular;
    }

    /// <summary>Makes a body immovable where it is told to be, whatever state it is in, and wakes nothing.</summary>
    private void Freeze(i32 index, Vector3 origin, Quaternion rotation)
    {
        ref var body = ref _bodies[index];
        if (body.AwakeIndex >= 0) RemoveAwake(index);
        if (body.SleepGroup >= 0)
        {
            var members = _sleepGroups[body.SleepGroup];
            members.Remove(index);
            if (members.Count == 0)
            {
                _sleepGroups.Remove(body.SleepGroup);
                _spareGroups.Push(members);
            }

            body.SleepGroup = -1;
        }

        _grid.Remove(index, body.GridCells);
        body.Type = BodyType.Static;
        body.InverseMass = 0;
        body.InverseInertiaWorld = default;
        body.LinearVelocity = Vector3.Zero;
        body.AngularVelocity = Vector3.Zero;
        Place(ref body, origin, rotation);
        body.RestCenter = body.Center;
        body.RestRotation = body.Rotation;
        AddToGrid(index);
    }

    /// <summary>Undoes <see cref="Freeze"/>.</summary>
    private void Release(i32 index)
    {
        ref var body = ref _bodies[index];
        _grid.Remove(index, body.GridCells);
        body.GridCells = default;
        body.Type = BodyType.Dynamic;
        body.InverseMass = 1 / body.Mass;
        body.SleepTime = 0;
        AddAwake(index);
        UpdateAwakeBounds(index, 0);
    }

    /// <summary>Whether a pose is so close to where the body last came to rest that it counts as the same place.</summary>
    private bool StaysAt(in Body body, Vector3 center, Quaternion rotation)
    {
        var restDistance = _settings.SleepSpeed * _settings.TimeToSleep;
        var turned = 2 * MathF.Acos(MathF.Min(MathF.Abs(Quaternion.Dot(rotation, body.RestRotation)), 1));
        return Vector3.DistanceSquared(center, body.RestCenter) <= restDistance * restDistance &&
               turned * body.Extent <= restDistance;
    }

    public void Wake(BodyId id) => Wake(Validate(id));

    public void Step(f32 deltaTime)
    {
        if (deltaTime <= 0) return;
        _fellAsleep.Clear();
        _impacts.Clear();
        _discarded.Clear();
        var substeps = Math.Max(_settings.Substeps, (i32)MathF.Ceiling(deltaTime / _settings.MaxSubstep - 1e-3f));
        var h = deltaTime / substeps;

        for (var i = 0; i < _awake.Count; i++) UpdateAwakeBounds(_awake[i], deltaTime);
        FindPairs(deltaTime);
        BuildContacts(deltaTime);

        foreach (var index in _awake)
        {
            ref var body = ref _bodies[index];
            body.StartCenter = body.Center;
            body.StartRotation = body.Rotation;
            if (!body.IsDynamic) continue;
            body.InverseInertiaWorld = body.InverseInertiaLocal.Rotated(body.Rotation);
            ApplyVolumes(ref body);
        }

        var contactHertz = MathF.Min(_settings.ContactHertz, 0.25f / h);
        var contacts = _contacts.AsSpan(0, _contactCount);
        ContactSolver.Prepare(contacts, _bodies, Softness.Create(contactHertz, _settings.ContactDampingRatio, h),
            Softness.Create(2 * contactHertz, _settings.ContactDampingRatio, h));

        SetSpeedLimits(contacts, deltaTime);
        var inverseH = 1 / h;
        for (var substep = 0; substep < substeps; substep++)
        {
            IntegrateVelocities(h);
            ContactSolver.WarmStart(contacts, _bodies);
            ContactSolver.Solve(contacts, _bodies, inverseH, _settings.MaxPushOutSpeed, useBias: true);
            LimitSpeeds();
            IntegratePositions(h);
            ContactSolver.Solve(contacts, _bodies, inverseH, _settings.MaxPushOutSpeed, useBias: false);
        }

        ContactSolver.ApplyRestitution(contacts, _bodies, _settings.RestitutionThreshold);
        LimitSpeeds();
        FindImpacts(contacts);
        StoreImpulses();
        FindDiscarded();
        UpdateSleep(deltaTime);
        (_wokeUp, _wokePending) = (_wokePending, _wokeUp);
        _wokePending.Clear();
    }

    /// <summary>Works out what pulls a body this step.</summary>
    private void ApplyVolumes(ref Body body)
    {
        var (gravity, wind, drag) = SurroundingsAt(body.Center, body.Layer);
        body.Pull = gravity * body.GravityScale + wind * drag;
        body.VolumeDrag = drag;
    }

    private void FindDiscarded()
    {
        if (_volumes.Length == 0) return;
        foreach (var index in _awake)
        {
            ref readonly var body = ref _bodies[index];
            if (body.IsDynamic && IsDiscarded(body.StartCenter, body.Center, body.Layer)) _discarded.Add(IdOf(index));
        }
    }

    private void FindImpacts(ReadOnlySpan<ContactConstraint> contacts)
    {
        foreach (ref readonly var c in contacts)
        {
            var (fastest, speed) = (-1, _settings.ImpactSpeed);
            for (var i = 0; i < c.Count; i++)
            {
                ref readonly var p = ref c.Points[i];
                if (-p.RelativeVelocity > speed && p.MaxNormalImpulse > 0) (fastest, speed) = (i, -p.RelativeVelocity);
            }

            if (fastest < 0) continue;
            var at = _bodies[c.BodyA].StartCenter + c.Points[fastest].AnchorA;
            _impacts.Add(new Impact(IdOf(c.BodyA), IdOf(c.BodyB), at, speed));
        }
    }

    private void UpdateAwakeBounds(i32 index, f32 deltaTime)
    {
        ref var body = ref _bodies[index];
        var turn = MathF.Min(body.AngularVelocity.Length() * deltaTime, 2) * body.Extent;
        body.Bounds = body.Shape.ComputeBounds(body.Transform)
            .Swept(body.LinearVelocity * deltaTime)
            .Expanded(_settings.SpeculativeDistance + turn);
    }

    private void FindPairs(f32 deltaTime)
    {
        _pairs.Clear();

        // Against static and sleeping bodies. Waking appends to the awake list, and the loop picks those up too.
        for (var k = 0; k < _awake.Count; k++)
        {
            var i = _awake[k];
            _found.Clear();
            _grid.Query(_bodies[i].Bounds, _found, _slotCount);
            foreach (var j in _found)
            {
                ref var other = ref _bodies[j];
                if (!_bodies[i].Bounds.Overlaps(other.Bounds) || !Matrix.Collides(_bodies[i].Layer, other.Layer)) continue;
                if (other.SleepGroup >= 0)
                {
                    // Woken bodies join the awake list, so the sweep below pairs them with this one.
                    if (Touches(i, j, deltaTime)) WakeGroup(other.SleepGroup);
                    continue;
                }

                if (_bodies[i].IsDynamic) _pairs.Add((i, j));
            }
        }

        SweepAwake();
    }

    /// <summary>Awake against awake: sorted by the bounds' lower X, each body tests those that start before it ends.</summary>
    private void SweepAwake()
    {
        var count = _awake.Count;
        if (_sorted.Length < count)
        {
            _sorted = new i32[count * 2];
            _sortKeys = new f32[count * 2];
        }

        for (var k = 0; k < count; k++)
        {
            _sorted[k] = _awake[k];
            _sortKeys[k] = _bodies[_awake[k]].Bounds.Min.X;
        }

        Array.Sort(_sortKeys, _sorted, 0, count);
        for (var k = 0; k < count; k++)
        {
            var i = _sorted[k];
            ref readonly var bi = ref _bodies[i];
            var maxX = bi.Bounds.Max.X;
            for (var m = k + 1; m < count && _sortKeys[m] <= maxX; m++)
            {
                var j = _sorted[m];
                ref readonly var bj = ref _bodies[j];
                if (!bi.IsDynamic && !bj.IsDynamic) continue;
                if (bi.Bounds.Overlaps(bj.Bounds) && Matrix.Collides(bi.Layer, bj.Layer)) _pairs.Add((i, j));
            }
        }
    }

    private bool Touches(i32 awake, i32 sleeping, f32 deltaTime)
    {
        ref readonly var a = ref _bodies[awake];
        ref readonly var b = ref _bodies[sleeping];
        _shapeContacts.Clear();
        _narrowphase.CollideAll(a.Shape, a.Transform, b.Shape, b.Transform, Margin(a, b, deltaTime), _shapeContacts);
        return _shapeContacts.Count > 0;
    }

    private f32 Margin(in Body a, in Body b, f32 deltaTime) =>
        _settings.SpeculativeDistance + deltaTime * ((a.LinearVelocity - b.LinearVelocity).Length() +
                                                      a.AngularVelocity.Length() * a.Extent +
                                                      b.AngularVelocity.Length() * b.Extent);

    private void BuildContacts(f32 deltaTime)
    {
        _contactCount = 0;
        foreach (var (first, second) in _pairs)
        {
            var ia = Math.Min(first, second);
            var ib = Math.Max(first, second);
            ref readonly var a = ref _bodies[ia];
            ref readonly var b = ref _bodies[ib];
            _shapeContacts.Clear();
            _narrowphase.CollideAll(a.Shape, a.Transform, b.Shape, b.Transform, Margin(a, b, deltaTime), _shapeContacts);
            foreach (var contact in _shapeContacts) AddContact(ia, ib, contact.Feature, contact.Manifold);
        }
    }

    private void AddContact(i32 ia, i32 ib, i32 feature, in Manifold manifold)
    {
        ref readonly var a = ref _bodies[ia];
        ref readonly var b = ref _bodies[ib];
        if (_contactCount == _contacts.Length) Array.Resize(ref _contacts, _contacts.Length * 2);
        ref var c = ref _contacts[_contactCount++];
        c = default;
        c.BodyA = ia;
        c.BodyB = ib;
        c.Feature = feature;
        c.Normal = manifold.Normal;
        c.Tangent1 = Geometry.Perpendicular(manifold.Normal);
        c.Tangent2 = Vector3.Cross(manifold.Normal, c.Tangent1);
        c.Friction = MathF.Sqrt(a.Material.Friction * b.Material.Friction);
        c.Restitution = MathF.Max(a.Material.Restitution, b.Material.Restitution);
        c.MinSeparation = manifold.MinSeparation;
        c.Count = manifold.Count;

        // Last step's impulses only start this one if the contact still pushes the same way: at a seam or corner the
        // normal can turn, and the old push along the new normal would kick.
        var cached = _cache.TryGetValue(new ContactKey(ia, ib, feature), out var found) &&
                     found.GenerationA == a.Generation && found.GenerationB == b.Generation &&
                     Vector3.Dot(found.Normal, c.Normal) > WarmStartNormalDot;
        var inverseRotationA = Quaternion.Conjugate(a.Rotation);
        for (var i = 0; i < manifold.Count; i++)
        {
            ref readonly var mp = ref manifold.Points[i];
            ref var p = ref c.Points[i];
            p.AnchorA = mp.PointA - a.Center;
            p.AnchorB = mp.PointB - b.Center;
            p.AdjustedSeparation = mp.Separation - Vector3.Dot(p.AnchorB - p.AnchorA, c.Normal);
            p.LocalAnchorA = Vector3.Transform(p.AnchorA, inverseRotationA);
            if (cached) WarmStartFrom(found, ref p, c.Tangent1, c.Tangent2);
        }
    }

    private static void WarmStartFrom(in CachedContact cached, ref ContactPoint point, Vector3 tangent1, Vector3 tangent2)
    {
        const f32 matchDistanceSquared = 0.05f * 0.05f;
        for (var i = 0; i < cached.Count; i++)
        {
            ref readonly var old = ref cached.Points[i];
            if (Vector3.DistanceSquared(old.LocalAnchorA, point.LocalAnchorA) > matchDistanceSquared) continue;
            point.NormalImpulse = old.NormalImpulse;
            point.TangentImpulse1 = Vector3.Dot(old.FrictionImpulse, tangent1);
            point.TangentImpulse2 = Vector3.Dot(old.FrictionImpulse, tangent2);
            return;
        }
    }

    private void StoreImpulses()
    {
        _nextCache.Clear();
        foreach (ref readonly var c in _contacts.AsSpan(0, _contactCount))
        {
            var cached = new CachedContact
            {
                GenerationA = _bodies[c.BodyA].Generation,
                GenerationB = _bodies[c.BodyB].Generation,
                Normal = c.Normal,
                Count = c.Count,
            };
            for (var i = 0; i < c.Count; i++)
            {
                ref readonly var p = ref c.Points[i];
                if (p.MaxNormalImpulse > 0) _bodies[c.BodyA].IsTouching = _bodies[c.BodyB].IsTouching = true;
                cached.Points[i] = new CachedPoint(p.LocalAnchorA, p.NormalImpulse,
                    c.Tangent1 * p.TangentImpulse1 + c.Tangent2 * p.TangentImpulse2);
            }

            _nextCache[new ContactKey(c.BodyA, c.BodyB, c.Feature)] = cached;
        }

        (_cache, _nextCache) = (_nextCache, _cache);
    }

    private void IntegrateVelocities(f32 h)
    {
        var maxSpeed = _settings.MaxLinearSpeed;
        foreach (var index in _awake)
        {
            ref var body = ref _bodies[index];
            if (body.IsDynamic) IntegrateVelocity(ref body, h, maxSpeed);
        }
    }

    private static void IntegrateVelocity(ref Body body, f32 h, f32 maxSpeed)
    {
        var v = (body.LinearVelocity + body.Pull * h) / (1 + h * (body.LinearDamping + body.VolumeDrag));
        var speedSquared = v.LengthSquared();
        if (speedSquared > maxSpeed * maxSpeed) v *= maxSpeed / MathF.Sqrt(speedSquared);
        body.LinearVelocity = v;
        body.AngularVelocity /= 1 + h * (body.AngularDamping + body.VolumeDrag);
    }

    /// <summary>
    /// How fast contacts may make each body: as fast as it was, or twice as fast as what it touches (a light body struck
    /// by a heavy one at most doubles its speed), and the push-out speed on top. Real contacts stay below that; the
    /// solver doesn't when a splinter is pinched between contacts that can't all hold, and would shoot it away.
    /// </summary>
    private void SetSpeedLimits(ReadOnlySpan<ContactConstraint> contacts, f32 deltaTime)
    {
        var free = _settings.MaxPushOutSpeed + _settings.Gravity.Length() * deltaTime;
        foreach (var index in _awake)
        {
            ref var body = ref _bodies[index];
            body.IsTouching = false;
            body.SpeedLimit = SurfaceSpeed(body) + MathF.Max(free, _settings.MaxPushOutSpeed + body.Pull.Length() * deltaTime);
        }

        foreach (ref readonly var c in contacts)
        {
            ref var a = ref _bodies[c.BodyA];
            ref var b = ref _bodies[c.BodyB];
            var (speedA, speedB) = (SurfaceSpeed(a), SurfaceSpeed(b));
            a.SpeedLimit = MathF.Max(a.SpeedLimit, 2 * speedB + free);
            b.SpeedLimit = MathF.Max(b.SpeedLimit, 2 * speedA + free);
        }

        static f32 SurfaceSpeed(in Body body) => body.LinearVelocity.Length() + body.AngularVelocity.Length() * body.Extent;
    }

    private void LimitSpeeds()
    {
        foreach (var index in _awake)
        {
            ref var body = ref _bodies[index];
            if (!body.IsDynamic) continue;
            var speed = body.LinearVelocity.Length();
            if (speed > body.SpeedLimit) body.LinearVelocity *= body.SpeedLimit / speed;
            var spin = body.AngularVelocity.Length() * body.Extent;
            if (spin > body.SpeedLimit) body.AngularVelocity *= body.SpeedLimit / spin;
        }
    }

    private void IntegratePositions(f32 h)
    {
        foreach (var index in _awake) IntegratePosition(ref _bodies[index], h);
    }

    private static void IntegratePosition(ref Body body, f32 h)
    {
        body.Center += body.LinearVelocity * h;
        var w = body.AngularVelocity;
        if (w == Vector3.Zero) return;
        var q = body.Rotation;
        var spin = new Quaternion(w, 0) * q;
        body.Rotation = Quaternion.Normalize(new Quaternion(q.X + 0.5f * h * spin.X, q.Y + 0.5f * h * spin.Y,
            q.Z + 0.5f * h * spin.Z, q.W + 0.5f * h * spin.W));
    }

    /// <summary>
    /// Moves a body to where it is <paramref name="seconds"/> later, for a state that is that old. In free flight it
    /// falls as it does in <see cref="Step"/>. From where it comes near something it could hit, it only follows its
    /// velocity: what a contact would do can't be told for one body alone, and gravity would push a resting one into the
    /// ground. Does nothing to a body that sleeps.
    /// </summary>
    public void FlyOn(BodyId id, f32 seconds)
    {
        var index = Validate(id);
        ref var body = ref _bodies[index];
        if (body.Type == BodyType.Static || !body.IsAwake) return;
        var free = body.IsDynamic;
        for (var left = seconds; left > 0;)
        {
            var step = MathF.Min(left, _settings.Substeps * _settings.MaxSubstep);
            left -= step;
            UpdateAwakeBounds(index, step);
            free = free && !IsNearAnything(index, step);
            var h = step / _settings.Substeps;
            if (free) ApplyVolumes(ref body);
            for (var substep = 0; substep < _settings.Substeps; substep++)
            {
                if (free) IntegrateVelocity(ref body, h, _settings.MaxLinearSpeed);
                IntegratePosition(ref body, h);
            }
        }

        UpdateAwakeBounds(index, 0);
    }

    /// <summary>Whether a body could touch another in a step; needs its bounds for that step.</summary>
    private bool IsNearAnything(i32 index, f32 deltaTime)
    {
        _found.Clear();
        FindNear(_bodies[index].Bounds, _found);
        foreach (var other in _found)
        {
            if (other == index || !Matrix.Collides(_bodies[index].Layer, _bodies[other].Layer)) continue;
            if (Touches(index, other, deltaTime)) return true;
        }

        return false;
    }

    /// <summary>
    /// Islands are dynamic bodies linked by touching contacts (static and kinematic bodies don't link them). An island
    /// whose every body has rested for <see cref="PhysicsSettings.TimeToSleep"/> falls asleep as one group.
    /// </summary>
    private void UpdateSleep(f32 deltaTime)
    {
        if (_islandParent.Length < _slotCount)
        {
            var size = Math.Max(_slotCount, _islandParent.Length * 2);
            _islandParent = new i32[size];
            _islandRest = new f32[size];
            _islandGroup = new i32[size];
        }

        foreach (var index in _awake)
        {
            ref var body = ref _bodies[index];
            _islandParent[index] = index;
            _islandRest[index] = f32.MaxValue;
            _islandGroup[index] = -1;
            if (!body.IsDynamic) continue;
            var stays = StaysAt(body, body.Center, body.Rotation);
            var slow = MathF.Max(body.LinearVelocity.Length(), body.AngularVelocity.Length() * body.Extent) <= _settings.SleepSpeed;
            body.SleepTime = stays || slow ? body.SleepTime + deltaTime : 0;
            if (stays) continue;
            body.RestCenter = body.Center;
            body.RestRotation = body.Rotation;
        }

        foreach (ref readonly var c in _contacts.AsSpan(0, _contactCount))
        {
            if (c.MinSeparation > _settings.SpeculativeDistance) continue;
            ref var a = ref _bodies[c.BodyA];
            ref var b = ref _bodies[c.BodyB];
            if (a.IsDynamic && b.IsDynamic) Union(c.BodyA, c.BodyB);
            else if (a.IsDynamic && IsMovingKinematic(b)) a.SleepTime = 0;
            else if (b.IsDynamic && IsMovingKinematic(a)) b.SleepTime = 0;
        }

        foreach (var index in _awake)
        {
            if (!_bodies[index].IsDynamic) continue;
            var root = Find(index);
            _islandRest[root] = MathF.Min(_islandRest[root], _bodies[index].SleepTime);
        }

        // Collect each sleepy island's bodies, then put the islands to sleep one by one.
        _sleepers.Clear();
        foreach (var index in _awake)
            if (_bodies[index].IsDynamic && _islandRest[Find(index)] >= _settings.TimeToSleep)
                _sleepers.Add(index);
        if (_sleepers.Count == 0) return;

        _sleepers.Sort(_byIsland);
        var start = 0;
        for (var k = 1; k <= _sleepers.Count; k++)
        {
            if (k < _sleepers.Count && Find(_sleepers[k]) == Find(_sleepers[start])) continue;
            PutToSleep(CollectionsMarshal.AsSpan(_sleepers)[start..k], report: true);
            start = k;
        }
    }

    private static bool IsMovingKinematic(in Body body) =>
        body.Type == BodyType.Kinematic && (body.LinearVelocity != Vector3.Zero || body.AngularVelocity != Vector3.Zero);

    private i32 Find(i32 index)
    {
        while (_islandParent[index] != index)
        {
            _islandParent[index] = _islandParent[_islandParent[index]];
            index = _islandParent[index];
        }

        return index;
    }

    private void Union(i32 a, i32 b)
    {
        var ra = Find(a);
        var rb = Find(b);
        if (ra != rb) _islandParent[Math.Max(ra, rb)] = Math.Min(ra, rb);
    }

    private void PutToSleep(List<i32> bodies, bool report) => PutToSleep(CollectionsMarshal.AsSpan(bodies), report);

    private void PutToSleep(ReadOnlySpan<i32> bodies, bool report)
    {
        var group = _nextSleepGroup++;
        var members = _spareGroups.TryPop(out var spare) ? spare : [];
        foreach (var index in bodies)
        {
            ref var body = ref _bodies[index];
            if (body.AwakeIndex >= 0) RemoveAwake(index);
            body.LinearVelocity = Vector3.Zero;
            body.AngularVelocity = Vector3.Zero;
            body.SleepGroup = group;
            body.SleepTime = 0;
            AddToGrid(index);
            members.Add(index);
            if (report) _fellAsleep.Add(IdOf(index));
        }

        _sleepGroups.Add(group, members);
    }

    private void Wake(i32 index)
    {
        var group = _bodies[index].SleepGroup;
        if (group >= 0) WakeGroup(group);
        else if (_bodies[index].IsDynamic) _bodies[index].SleepTime = 0;
    }

    private void WakeGroup(i32 group)
    {
        if (!_sleepGroups.Remove(group, out var members)) return;
        foreach (var index in members)
        {
            ref var body = ref _bodies[index];
            _grid.Remove(index, body.GridCells);
            body.GridCells = default;
            body.SleepGroup = -1;
            body.SleepTime = 0;
            AddAwake(index);
            UpdateAwakeBounds(index, 0); // at rest, so no sweep is needed
            _wokePending.Add(IdOf(index));
        }

        members.Clear();
        _spareGroups.Push(members);
    }

    /// <summary>Wakes the sleeping bodies whose bounds overlap <paramref name="bounds"/>, for when what held them changes.</summary>
    private void WakeAround(in Aabb bounds, i32 except)
    {
        _found.Clear();
        _grid.Query(bounds, _found, _slotCount);
        foreach (var j in _found)
            if (j != except && _bodies[j].SleepGroup >= 0 && _bodies[j].Bounds.Overlaps(bounds))
                WakeGroup(_bodies[j].SleepGroup);
    }

    private void AddToGrid(i32 index)
    {
        ref var body = ref _bodies[index];
        body.Bounds = body.Shape.ComputeBounds(body.Transform).Expanded(_settings.BoundsMargin);
        body.GridCells = _grid.Add(index, body.Bounds);
    }

    private void AddAwake(i32 index)
    {
        ref var body = ref _bodies[index];
        body.AwakeIndex = _awake.Count;
        body.IsAwake = true;
        _awake.Add(index);
    }

    private void RemoveAwake(i32 index)
    {
        ref var body = ref _bodies[index];
        var slot = body.AwakeIndex;
        var last = _awake[^1];
        _awake[slot] = last;
        _bodies[last].AwakeIndex = slot;
        _awake.RemoveAt(_awake.Count - 1);
        body.AwakeIndex = -1;
        body.IsAwake = false;
    }

    private static void Place(ref Body body, Vector3 origin, Quaternion rotation)
    {
        body.Rotation = rotation;
        body.Center = origin + Vector3.Transform(body.LocalCenter, rotation);
        body.StartCenter = body.Center;
        body.StartRotation = rotation;
        if (body.IsDynamic) body.InverseInertiaWorld = body.InverseInertiaLocal.Rotated(rotation);
    }

    private BodyId IdOf(i32 index) => new(index, _bodies[index].Generation);

    private i32 Validate(BodyId id)
    {
        if (!IsValid(id)) throw new ArgumentException($"Body {id} doesn't exist (destroyed, or from another world).", nameof(id));
        return id.Index;
    }

    /// <summary>A contact between two bodies; <c>Feature</c> tells apart the several a body can have with one mesh.</summary>
    private readonly record struct ContactKey(i32 BodyA, i32 BodyB, i32 Feature);

    private readonly record struct CachedPoint(Vector3 LocalAnchorA, f32 NormalImpulse, Vector3 FrictionImpulse);

    [InlineArray(Manifold.MaxPoints)]
    private struct CachedPoints
    {
        private CachedPoint _element;
    }

    /// <summary>About 18°: a contact whose normal turned more than this starts cold.</summary>
    private const f32 WarmStartNormalDot = 0.95f;

    private struct CachedContact
    {
        public u32 GenerationA, GenerationB;
        public Vector3 Normal;
        public i32 Count;
        public CachedPoints Points;
    }
}
