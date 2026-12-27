using System.Numerics;
using Engine.Editor.Documents;
using Engine.Editor.Workspace;
using Engine.Common.Core.Ecs;
using Engine.Common.Physics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tests.Editor;

public sealed class PlaySessionTests : IDisposable
{
    private const string Level = """
                                 {
                                   "assets": { "shapes": "../Props/shapes.obj" },
                                   "nodes": [
                                     { "name": "Floor", "position": [0, -1, 0], "scale": [50, 1, 50], "model": "@shapes" },
                                     {
                                       "name": "Crate", "position": [0, 6, 0],
                                       "components": { "RigidBody": { "Type": "Dynamic", "Shape": "Box", "Size": [0.5, 0.5, 0.5], "Material": "Wood" } }
                                     },
                                     {
                                       "name": "Sleeper", "position": [200, 6, 0],
                                       "components": {
                                         "RigidBody": { "Type": "Dynamic", "Shape": "Box", "Size": [0.5, 0.5, 0.5], "Material": "Wood" },
                                         "Velocity": { "Resting": true }
                                       }
                                     },
                                     { "name": "Spinner", "position": [0, 20, 0], "components": { "Velocity": { "Angular": [0, 1, 0] } } },
                                     { "name": "Lift", "position": [100, 6, 0], "trigger": { "size": [4, 20, 4], "gravity": [0, 5, 0] } },
                                     {
                                       "name": "Lifted", "position": [100, 6, 0],
                                       "components": { "RigidBody": { "Type": "Dynamic", "Shape": "Sphere", "Size": [0.5, 0, 0], "Material": "Wood" } }
                                     }
                                   ]
                                 }
                                 """;

    private readonly PreviewKit _kit = new();
    private readonly LevelDocument _level = LevelDocument.Parse(Level, PreviewKit.LevelPath);
    private readonly LevelShadowSync _preview;

    public PlaySessionTests() => _preview = new LevelShadowSync(_kit.World, _kit.Assets);

    public void Dispose() => _kit.Dispose();

    private EntityId Entity(string node) => _preview.EntitiesOf(_level.Nodes.Single(n => n.Name == node).Id)[0];
    private Vector3 PositionOf(string node) => _kit.World.World.Position.Get(Entity(node)).Value;

    private async Task<PlaySession> PlayAsync()
    {
        var version = _kit.Assets.Version;
        _preview.Sync(_level, _kit.Contains);
        await _kit.LoadedAsync(version);
        _preview.Sync(_level, _kit.Contains);
        return new PlaySession(_kit.World, await _kit.Assets.CollidersAsync(_preview.Collision, TestContext.Current.CancellationToken),
            NullLogger.Instance);
    }

    private static void Run(PlaySession play, f32 seconds, Action? eachFrame = null)
    {
        for (var time = 0f; time < seconds; time += 1 / 60f)
        {
            eachFrame?.Invoke();
            play.Update(1 / 60f);
        }
    }

    [Fact]
    public async Task Bodies_fall_on_the_level_and_volumes_and_spin_act()
    {
        using var play = await PlayAsync();
        Run(play, 4);

        Assert.InRange(PositionOf("Crate").Y, -1, 3); // on the model, which is flat and wide
        Assert.Equal(new Vector3(200, 6, 0), PositionOf("Sleeper")); // nothing touched it, so it stays in the air
        Assert.True(PositionOf("Lifted").Y > 10, $"{PositionOf("Lifted")}");
        Assert.NotEqual(Quaternion.Identity, _kit.World.World.Rotation.Get(Entity("Spinner")).Value);
    }

    [Fact]
    public async Task Stopping_puts_everything_back()
    {
        using (var play = await PlayAsync()) Run(play, 1);
        Assert.NotEqual(new Vector3(0, 6, 0), PositionOf("Crate"));

        _preview.Clear();
        _preview.Sync(_level, _kit.Contains);

        Assert.Equal(new Vector3(0, 6, 0), PositionOf("Crate"));
        Assert.Equal(Quaternion.Identity, _kit.World.World.Rotation.Get(Entity("Spinner")).Value);

        using var again = new PlaySession(_kit.World, null, NullLogger.Instance);
        Run(again, 3);
        Assert.InRange(PositionOf("Crate").Y, 0.4f, 0.6f); // on the ground that stands in for a level
    }

    [Fact]
    public async Task Bodies_are_carried_and_thrown()
    {
        using var play = await PlayAsync();
        var found = play.Find(new Vector3(200, 6, 10), -Vector3.UnitZ, 60);
        Assert.Equal(Entity("Sleeper"), found?.Entity);
        Assert.InRange(found!.Value.Point.Z, 0.49f, 0.51f);

        var target = new Vector3(205, 8, 3);
        Run(play, 2, () => play.Hold(found.Value.Entity, target));
        Assert.InRange(Vector3.Distance(target, PositionOf("Sleeper")), 0, 0.1f);

        play.Throw(found.Value.Entity, new Vector3(0, 0, -18));
        Run(play, 0.5f);
        Assert.InRange(PositionOf("Sleeper").Z, -7, -4);
    }
}
