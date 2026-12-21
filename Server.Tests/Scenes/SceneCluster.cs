using System.Diagnostics.Metrics;
using System.Numerics;
using System.Runtime.InteropServices;
using Common.Assets;
using Common.Ecs;
using Common.Physics;
using Common.SpacialPartitioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Server.Common.Core;
using Server.Common.SpacialPartitioning;
using Server.Core;
using Server.Systems;
using Server.Visibility;

namespace Server.Tests.Scenes;

/// <summary>A worker's world, physics and chunk stream to one player, without the network.</summary>
internal sealed class SceneWorker
{
    public readonly i32 Index;
    public readonly HyperAreaCoord Area;
    public readonly NServerEcs World;
    public readonly PhysicsSystem Physics;
    public readonly ChunkVisibility Visibility = new();
    public readonly ChunkViewer Viewer = new(); // a player at the origin, which sees the whole scene

    public SceneWorker(i32 index, HyperAreaCoord area, SpacialGridInfo grid, LevelColliderSet level)
    {
        Index = index;
        Area = area;
        var metrics = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
        World = new NServerEcs(new ServerMetrics(metrics));
        World.Reset(grid);
        Physics = new PhysicsSystem(World, new GameServerInstanceConfig
        {
            GridInfo = grid,
            InitialRegion = new RegionAssignment(new ServerId((u16)(index + 1)), area, 0),
        }, NullLogger<PhysicsSystem>.Instance);
        Physics.UseLevel(level);
    }

    public bool Owns(ChunkCoord chunk) =>
        chunk.X >= Area.Min.X && chunk.X < Area.Max.X && chunk.Y >= Area.Min.Y && chunk.Y < Area.Max.Y &&
        chunk.Z >= Area.Min.Z && chunk.Z < Area.Max.Z;

    /// <summary>The components the rotating-box prefab spawns with.</summary>
    public EntityId SpawnRotatingBox(Vector3 at)
    {
        var id = World.CreateEntity(World.GroupAt(at));
        World.Position.Set(id, new Position(at));
        World.Rotation.Set(id, new Rotation(Quaternion.Identity));
        World.Scale.Set(id, new Scale { Value = Vector3.One });
        World.Velocity.Set(id, new Velocity { Angular = Vector3.UnitZ });
        World.RigidBody.Set(id, new RigidBody
        {
            Type = BodyType.Dynamic, Shape = ColliderShape.Box, Size = new Vector3(0.5f),
            Material = SurfaceMaterial.Wood,
        });
        World.Place(id);
        return id;
    }
}

/// <summary>
/// Takes chunk streams from several workers into one grid, as ClientGameLogic does: a chunk is one member list
/// whoever sends it, a full load replaces it, and components are read for the members in order. Each worker plans
/// its deliveries with <see cref="ChunkVisibility"/> as ChunkSystem does.
/// </summary>
internal sealed class SceneClient
{
    public readonly EcsWorld World = new(EcsSide.Client);

    /// <summary>The client runs the same physics on what it has, as the game client does.</summary>
    public readonly EcsPhysics Physics;

    /// <param name="simulationRadius">Around the focus; bodies farther out are only extrapolated (P6). 0 simulates all.</param>
    public SceneClient(SpacialGridInfo grid, LevelColliderSet level, Vector3 focus = default, f32 simulationRadius = 0)
    {
        _grid = grid;
        Physics = new EcsPhysics(World, World.DeletedBodies, NullLogger.Instance)
        {
            HoldBodiesAtRest = true, Focus = focus, SimulationRadius = simulationRadius, Corrections = Corrections,
        };
        Physics.SetStaticWorld(level.Colliders);
    }

    /// <summary>What corrections moved; the scene clears it.</summary>
    public readonly List<PoseCorrection> Corrections = [];

    private readonly SpacialGridInfo _grid;
    public readonly Dictionary<(i32 Server, EntityId Entity), EntityId> Ids = [];
    public i32 Unreadable;

    /// <summary>Component bytes received since the last report.</summary>
    public i64 Bytes;

    private readonly Dictionary<ChunkCoord, List<EntityId>> _chunks = [];
    private readonly ChunkUpdate _update = new();

    public bool Visible(EntityId local)
    {
        foreach (var members in _chunks.Values)
            if (members.Contains(local)) return true;
        return false;
    }

    /// <summary>Takes in what the worker sends now, at once.</summary>
    public void Receive(SceneWorker worker, u32 version)
    {
        foreach (var deliver in Send(worker, version)) deliver();
    }

    /// <summary>What the worker sends now, as calls that take it in: keep them a while for a network delay.</summary>
    public List<Action> Send(SceneWorker worker, u32 version)
    {
        var deliveries = new List<Action>();
        var (server, world) = (worker.Index, worker.World);
        Func<EntityId, ChunkCoord> chunkOf = id => world.Spacial.Get(id).CurrentChunk;
        worker.Visibility.Plan(world.Grid, [worker.Viewer], version, worker.Area);
        foreach (var index in worker.Viewer.Deliveries)
        {
            var (coord, chunk, seen, _) = worker.Visibility.Deliveries[index];
            _update.Build(world, _grid, coord, chunk, seen, chunkOf);
            EntityId[] left = [.. _update.Removed, .. _update.Moved], added = [.. _update.Added];
            var components = _update.Components.ToArray();
            deliveries.Add(() => Take(server, coord, seen == ChunkUpdate.NothingSeen, left, added, components));
        }

        return deliveries;
    }

    private void Take(i32 server, ChunkCoord coord, bool whole, EntityId[] left, EntityId[] added, u8[] components)
    {
        if (!_chunks.TryGetValue(coord, out var members)) _chunks[coord] = members = [];
        if (whole) members.Clear();
        foreach (var entity in left)
            if (Ids.TryGetValue((server, entity), out var local)) members.Remove(local);
        foreach (var entity in added)
        {
            if (!Ids.TryGetValue((server, entity), out var local))
                Ids[(server, entity)] = local = World.CreateEntity();
            members.Add(local);
        }

        Bytes += components.Length;
        try
        {
            EntityColumns.Read(components, World, CollectionsMarshal.AsSpan(members), ComponentSync.Clients,
                WireFrame.ForChunk(coord, _grid));
        }
        catch (InvalidDataException)
        {
            Unreadable++; // the game client logs these and drops the update
        }
    }
}
