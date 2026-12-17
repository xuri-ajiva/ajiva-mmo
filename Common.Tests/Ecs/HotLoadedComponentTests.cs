using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Common.Ecs;
using Xunit;

namespace Common.Tests.Ecs;

/// <summary>
/// A dungeon's assembly (Common.Tests.HotLoad, which this project doesn't reference) adds a component to running
/// worlds and goes away again.
/// </summary>
public sealed class HotLoadedComponentTests
{
    private const string ComponentName = "Common.Tests.HotLoad.CryptCurse";

    private sealed class DungeonContext() : AssemblyLoadContext("dungeon", isCollectible: true)
    {
        // Null: Common comes from the host, so both sides have the same component registry.
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }

    [Fact]
    public void A_component_can_be_added_to_a_running_world_and_its_assembly_unloaded_again()
    {
        var server = new EcsWorld(EcsSide.Server);
        var client = new EcsWorld(EcsSide.Client);
        var entity = server.CreateEntity();
        server.Store<Health>().Set(entity, new Health { Current = 7 });

        // Twice: the second load has to work like the first, as when a dungeon is entered again.
        for (var round = 0; round < 2; round++)
        {
            var context = UseDungeon(server, client, entity);
            for (var attempt = 0; attempt < 10 && context.IsAlive; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.False(context.IsAlive, "something still holds on to the dungeon's assembly");
            Assert.Null(ComponentTypes.Find(ComponentName));
            Assert.Equal(7, server.Store<Health>().Get(entity).Current);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference UseDungeon(EcsWorld server, EcsWorld client, EntityId entity)
    {
        var context = new DungeonContext();
        var assembly = context.LoadFromAssemblyPath(
            Path.Combine(AppContext.BaseDirectory, "hot", "Common.Tests.HotLoad.dll"));
        Assert.Null(ComponentTypes.Find(ComponentName));
        ComponentTypes.RegisterFrom(assembly);
        var type = ComponentTypes.Find(ComponentName)!;

        // Prefab data names the component by id; nothing here knows the struct.
        u8[] stored = [3, 0, 0, 0, 0, 0, 0x80, 0x3f];
        type.Set(server, entity, stored);
        var columns = new List<u8>();
        EntityColumns.Write(columns, server, [entity], ComponentSync.Clients);
        u8[] data = [.. columns];
        var copy = client.CreateEntity();
        Assert.Empty(EntityColumns.Read(data, client, [copy], ComponentSync.Clients));
        Assert.True(client.Store(type).Has(copy));

        server.DropStore(type);
        client.DropStore(type);
        Assert.Equal(1, ComponentTypes.Unregister(assembly).Count);

        // A client without the assembly skips the component and still reads the others.
        var other = client.CreateEntity();
        Assert.Equal([type.Id], EntityColumns.Read(data, client, [other], ComponentSync.Clients));
        Assert.Equal(7, client.Store<Health>().Get(other).Current);

        context.Unload();
        return new WeakReference(context);
    }
}
