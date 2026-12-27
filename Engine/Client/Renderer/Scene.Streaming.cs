using System.Numerics;
using Engine.Client.Renderer.Instancing;
using Engine.Client.Renderer.Resources;
using Engine.Common.Core.Assets;
using Engine.Common.Core.Assets.Generation;
using Engine.Interception;
using Microsoft.Extensions.Logging;

namespace Engine.Client.Renderer;

/// <remarks>
/// Levels that the level streams are loaded next to it when the camera comes near, each on its own, and drawn once all
/// of it has uploaded. Their draws are in the same collection, so shadows, probes and culling see one level.
/// </remarks>
public partial class Scene
{
    /// <summary>Object ids of streamed draws start here, above those of any level's own.</summary>
    private const u32 FirstStreamedObject = 1u << 20;

    private StreamedLevels? _streamed;
    private i32 _streamedObjects;

    /// <summary>
    /// Loads and unloads what the level streams, for a camera at this place. The renderer calls it before a frame reads
    /// anything of the scene.
    /// </summary>
    internal void StreamLevels(Vector3 camera) => Volatile.Read(ref _streamed)?.Update(camera);

    /// <summary>A streamed level from when it is wanted until it is no longer.</summary>
    [ExcludeFromInterception]
    private sealed class StreamedPart(StreamedLevel level)
    {
        public StreamedLevel Level => level;
        public LevelSession Session { get; } = new();
        public bool Loading { get; set; } = true;
        public StaticSceneDraws? Draws { get; set; }
        public LevelRenderData? Data { get; set; }
    }

    /// <summary>
    /// What is streamed into one level, from its load until another replaces it. All but <see cref="End"/> and
    /// <see cref="IsStreaming"/> runs on the render thread, between frames.
    /// </summary>
    [ExcludeFromInterception]
    private sealed class StreamedLevels : IStreamedLevelHost
    {
        private readonly Scene _scene;
        private readonly WorldRoot _root;
        private readonly LevelStreaming _streaming;
        private readonly Dictionary<StreamedLevel, StreamedPart> _parts = [];
        private RenderableInstanceCollection _collection;
        private LevelRenderData _level;

        /// <summary>What the scene has from here: <see cref="_level"/> with the lights, probes and zones of the parts.</summary>
        private LevelRenderData _published;
        private volatile bool _ended;
        private volatile bool _lookedAround;
        private i32 _loading;

        public StreamedLevels(Scene scene, WorldRoot root, RenderableInstanceCollection collection, LevelRenderData level)
        {
            (_scene, _root, _collection, _level, _published) = (scene, root, collection, level, level);
            _streaming = new LevelStreaming(this);
            _streaming.SetOuter(StreamedLevel.In(level.SubLevels, root));
        }

        /// <summary>Whether something near the camera is still to come.</summary>
        public bool IsStreaming => Volatile.Read(ref _loading) > 0 || (!_lookedAround && _level.SubLevels.Count > 0);

        public void Update(Vector3 camera)
        {
            if (_ended) return;
            var loaded = _streaming.LoadedCount;
            _streaming.Update(camera);
            _lookedAround = true;
            if (_streaming.LoadedCount < loaded) Publish();
        }

        /// <summary>Goes on in a new revision of the level. Parts it still streams move over without loading again.</summary>
        /// <returns>What to show as the level's data.</returns>
        public LevelRenderData MoveTo(RenderableInstanceCollection collection, LevelRenderData level)
        {
            foreach (var part in _parts.Values)
            {
                if (part.Draws is not { } draws) continue;
                TakeOut(draws);
                collection.Meshes.AddRange(draws.Buffers);
            }

            (_collection, _level) = (collection, level);
            _streaming.SetOuter(StreamedLevel.In(level.SubLevels, _root));
            _lookedAround = false;
            return _published = Merged();
        }

        /// <summary>Another level replaced it. Its draws go with its collection. Any thread.</summary>
        public void End()
        {
            _ended = true;
            _scene._loader.AfterFrame(() =>
            {
                foreach (var part in _parts.Values) part.Session.Cancel();
            });
        }

        void IStreamedLevelHost.Load(StreamedLevel level)
        {
            var part = new StreamedPart(level);
            _parts.Add(level, part);
            Interlocked.Increment(ref _loading);
            _ = Task.Run(() => _scene.RunStreamedLevelAsync(this, part), CancellationToken.None);
        }

        void IStreamedLevelHost.Unload(StreamedLevel level)
        {
            if (!_parts.Remove(level, out var part)) return;
            part.Session.Cancel();
            LoadingEnded(part);
            if (part.Draws is not null) Remove(part.Draws);
        }

        /// <summary>Draws the part, in place of what it showed before.</summary>
        public void Show(StreamedPart part, StaticSceneDraws draws, LevelRenderData data)
        {
            if (_ended || part.Session.Ended.IsCancellationRequested)
            {
                draws.Dispose();
                return;
            }

            if (part.Draws is not null) Remove(part.Draws);
            (part.Draws, part.Data) = (draws, data);
            foreach (var buffer in draws.Buffers) buffer.Write();
            _collection.Meshes.AddRange(draws.Buffers);
            _streaming.SetInner(part.Level, StreamedLevel.In(data.SubLevels, _root, part.Level));
            _lookedAround = false;
            LoadingEnded(part);
            Publish();
        }

        public void LoadingEnded(StreamedPart part)
        {
            if (!part.Loading) return;
            part.Loading = false;
            Interlocked.Decrement(ref _loading);
        }

        private void Remove(StaticSceneDraws draws)
        {
            TakeOut(draws);
            _scene._loader.Retire(draws);
            _scene._loader.AfterFrame(_scene._assets!.Trim);
        }

        private void TakeOut(StaticSceneDraws draws)
        {
            var gone = draws.Buffers.ToHashSet();
            _collection.Meshes.RemoveAll(gone.Contains);
        }

        private void Publish()
        {
            var merged = Merged();
            // Another level may be taking over on its loading thread; its data must stay then.
            if (ReferenceEquals(Interlocked.CompareExchange(ref _scene._levelData, merged, _published), _published)) _published = merged;
        }

        private LevelRenderData Merged()
        {
            List<LevelRenderData> parts = [.. _parts.Values.Select(part => part.Data).OfType<LevelRenderData>()];
            return parts.Count == 0 ? _level : _level with
            {
                Lights = [.. _level.Lights, .. parts.SelectMany(part => part.Lights)],
                Probes = [.. _level.Probes, .. parts.SelectMany(part => part.Probes)],
                Zones = [.. _level.Zones, .. parts.SelectMany(part => part.Zones)],
            };
        }
    }

    /// <summary>Loads a streamed level, then keeps it at the latest revision until it is no longer wanted.</summary>
    private async Task RunStreamedLevelAsync(StreamedLevels streamed, StreamedPart part)
    {
        var source = _assets!.Source;
        var ended = part.Session.Ended;
        source.Follow(part.Session);
        try
        {
            var shown = await ShowStreamedLevelAsync(streamed, part, null);
            await foreach (var (changed, _) in part.Session.Revisions.ReadAllAsync(ended))
            {
                if (shown?.IsAffectedBy(changed) ?? (changed is null || changed.Contains(part.Level.Level)))
                    shown = await ShowStreamedLevelAsync(streamed, part, shown);
            }
        }
        catch (OperationCanceledException) when (ended.IsCancellationRequested)
        {
        }
        finally
        {
            source.Unfollow(part.Session);
        }
    }

    /// <param name="shown">What is drawn of it now; it stays if the latest revision can't be loaded.</param>
    /// <returns>What is drawn of it after the next frame.</returns>
    [ExcludeFromInterception]
    private async Task<AssetClosure?> ShowStreamedLevelAsync(StreamedLevels streamed, StreamedPart part, AssetClosure? shown)
    {
        var assets = _assets!;
        var (level, token) = (part.Level, part.Session.Ended);
        StaticSceneDraws? draws = null;
        try
        {
            var closure = await assets.Source.LoadAsync(level.Level, 0, AssetChannels.Render, AssetResources.IsRenderBlob, token);
            if (shown?.HasSameContent(closure) == true) return closure;

            var entries = closure.Assets.ToDictionary(entry => entry.Id);
            var root = entries[closure.Root];
            var generated = root.Type == AssetType.Generator ? GeneratedLevel.Of(root, assets.Source.Blobs, level.Seed) : null;
            if (generated is not null)
                _loader.Logger.LogInformation("Streamed level {Level} is generated: {Fingerprint}", level.Name, generated.Fingerprint());
            var data = Placed(generated?.Render() ?? assets.Level(root), level);
            var objects = (u32)(Interlocked.Add(ref _streamedObjects, data.Geometry.Instances.Count) - data.Geometry.Instances.Count);
            draws = CreateStaticScene(assets, data.Geometry, entries, FirstStreamedObject + objects);
            foreach (var failure in await FillAsync(assets, draws, entries, token))
                _loader.Logger.LogError(failure, "Streamed level {Level} is drawn without one of its assets", level.Name);

            var next = draws;
            draws = null;
            _loader.AfterFrame(() => streamed.Show(part, next, data));
            _loader.Logger.LogInformation("Streamed level {Level} loaded: revision {Revision}, {Draws} mesh draws", level.Name,
                closure.Revision, next.Buffers.Length);
            return closure;
        }
        catch (Exception e)
        {
            draws?.Dispose();
            if (e is OperationCanceledException && token.IsCancellationRequested) throw;
            _loader.Logger.LogError(e, "Streamed level {Level} could not be loaded", level.Name);
            _loader.AfterFrame(() => streamed.LoadingEnded(part));
            return shown;
        }
    }

    /// <summary>What a streamed level has, in the world.</summary>
    private static LevelRenderData Placed(LevelRenderData data, StreamedLevel level)
    {
        var place = level.Placement;
        var matrix = place.Matrix;
        return data with
        {
            Geometry = data.Geometry with
            {
                Instances = [.. data.Geometry.Instances.Select(mesh => mesh with { Transform = mesh.Transform * matrix })],
            },
            Lights = [.. data.Lights.Select(light => place.Place(light) with { Name = $"{level.Name}/{light.Name}" })],
            Probes = [.. data.Probes.Select(probe => place.Place(probe) with { Name = $"{level.Name}/{probe.Name}" })],
            Zones = [.. data.Zones.Select(zone => place.Place(zone) with { Name = $"{level.Name}/{zone.Name}" })],
        };
    }
}
