using Engine.Client.Renderer.ClientCommon;
using System.Numerics;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Resources;
using Engine.Client.WebGpu;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Ecs;
using Engine.Common.Core.SpacialPartitioning;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Client.Renderer;

/// <summary>Whatever draws an entity, tools can find, outline and tint it.</summary>
public sealed class EntityDrawsTests
{
    private static readonly ResourceManager Loader = new(null!,
        new GpuRetireQueue(NullLogger<GpuRetireQueue>.Instance), NullLogger<ResourceManager>.Instance);

    private readonly NClientEcsWorld _world = new();
    private readonly EntityDraws _draws;

    public EntityDrawsTests()
    {
        _world.InitGrid(new SpacialGridInfo(new ChunkCoord(16, 16, 16, 1)));
        _draws = new EntityDraws(_world);
    }

    [Fact]
    public void A_pixel_names_the_entity_of_batched_and_single_draws()
    {
        var (a, b, piece) = (Entity(0), Entity(1), Entity(2));
        var (batch, single) = (Draw(0, 1), Draw(2));
        _draws.Add(batch, [a, b]);
        _draws.Add(single, piece);

        Assert.Equal((a, b), (_draws.At(batch.Material.ObjectId, 0), _draws.At(batch.Material.ObjectId, 1)));
        Assert.Equal(piece, _draws.At(single.Material.ObjectId, 0));

        foreach (var (id, instance) in ((uint, uint)[])[(0, 0), (batch.Material.ObjectId, 2), (single.Material.ObjectId, 1),
                     (3, 0), (PbrMaterials.LevelObject | 1, 0), (uint.MaxValue, 0)])
            Assert.Equal(EntityId.Invalid, _draws.At(id, instance));

        _draws.Begin();
        Assert.Equal(EntityId.Invalid, _draws.At(1, 0));
    }

    [Fact]
    public void Every_draw_is_tinted_by_its_entitys_chunk_until_that_is_turned_off()
    {
        var (batch, single) = (Draw(1, 20), Draw(-1));
        _draws.Add(batch, [Entity(1), Entity(20)]);
        _draws.Add(single, Entity(-1));

        _draws.Tint();
        Assert.Equal(default, batch.InstanceInfos[0].HighlightColorRef);

        _draws.ChunkColors = true;
        _draws.Tint();
        Vector4[] tints = [batch.InstanceInfos[0].HighlightColorRef, batch.InstanceInfos[1].HighlightColorRef, single.InstanceInfos[0].HighlightColorRef];
        Assert.Equal(3, tints.Distinct().Count());
        Assert.All(tints, tint => Assert.NotEqual(Vector4.Zero, tint));

        _draws.ChunkColors = false;
        _draws.Tint();
        Assert.Equal(default, batch.InstanceInfos[1].HighlightColorRef);
        Assert.Equal(default, single.InstanceInfos[0].HighlightColorRef);
    }

    [Fact]
    public void Chunks_look_different_from_all_their_neighbours()
    {
        foreach (var chunk in (ChunkCoord[])[new(0, 0, 0, 0), new(-1, 0, 3, 0), new(-7, -2, -5, 0)])
            for (var x = -1; x <= 1; x++)
                for (var y = -1; y <= 1; y++)
                    for (var z = -1; z <= 1; z++)
                        if ((x, y, z) != (0, 0, 0))
                            Assert.NotEqual(EntityDraws.ChunkColor(chunk),
                                EntityDraws.ChunkColor(new ChunkCoord(chunk.X + x, chunk.Y + y, chunk.Z + z, 0)));
    }

    [Fact]
    public void Boxes_follow_the_drawn_instances_and_leave_out_hidden_ones()
    {
        var (a, b) = (Entity(0), Entity(1));
        var draw = Draw(5, 6);
        draw.InstanceInfos[1].SetTransform(default);
        _draws.Add(draw, [a, b]);

        var box = Assert.Single(_draws.BoxesOf(new HashSet<EntityId> { a, b }));
        Assert.Equal((new Vector3(-1, -2, -3), new Vector3(1, 2, 3)), (box.Min, box.Max));
        Assert.Equal(new Vector3(5, 0, 0), box.Transform.Translation);
    }

    private EntityId Entity(float x)
    {
        var entity = _world.CreateEntity();
        _world.Position.Set(entity, new Position(new Vector3(x, 0, 0)));
        return entity;
    }

    private static PbrInstancedMeshBuffer Draw(params float[] places)
    {
        var extents = new Vector3(1, 2, 3);
        var geometry = new MeshGeometry(default, default, default, default, 0, Vector3.Zero, extents.Length(), extents);
        return new PbrInstancedMeshBuffer(new PbrMesh(new PbrMeshData(Loader, "Box", geometry)), default, places.Select(x =>
        {
            var instance = new SceneInstance();
            instance.SetTransform(Matrix4x4.CreateTranslation(x, 0, 0));
            return instance;
        }));
    }
}
