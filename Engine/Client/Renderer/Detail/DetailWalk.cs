using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using Engine.Common.Core.Assets;
using Engine.Interception;

namespace Engine.Client.Renderer.Detail;

/// <summary>What a <see cref="DetailView"/> draws.</summary>
public enum DetailViewKind
{
    /// <summary>All with all their textures.</summary>
    Picture,

    /// <summary>Shapes, and the textures that cut holes into them.</summary>
    Shadow,

    /// <summary>Like <see cref="Shadow"/>, and the textures of glass, which tints the light.</summary>
    TintedShadow,
}

/// <summary>
/// What <see cref="SurfaceView.Loaded"/> shows, in bits of <see cref="PbrMaterial.TextureFlags"/> that nothing else uses:
/// 0 if there is nothing to load or drop, <see cref="Complete"/> plus how many steps are missing, or <see cref="Spare"/>.
/// </summary>
internal static class LoadedDetail
{
    public const i32 Shift = 16;
    public const u32 Mask = 15u << Shift;
    public const u32 Complete = 1, Spare = 15;
    public const i32 MostMissing = 4;
}

/// <summary>What of a shadow map is out of date.</summary>
[Flags]
public enum DetailChanges
{
    None = 0,
    Static = 1,
    Moving = 2,
    Glass = 4,
}

/// <summary>
/// Goes over what is drawn and finds how closely each mesh and texture is looked at (<see cref="DetailItem.Sight"/>), by
/// the camera and by whatever else draws the scene.
/// </summary>
[ExcludeFromInterception] // Runs over every instance several times a second.
public sealed class DetailWalk
{
    private readonly List<Looker> _views = [];
    private readonly List<i32> _near = []; // Those that see the draw.
    private readonly List<(StreamedAsset Texture, f32 PerUnit)> _textures = [];

    /// <summary>How many instances of a moving draw to look at before looking at the clock.</summary>
    private const i32 InstancesAtOnce = 128;

    private i32 _next;

    // Moving draws come and go between frames, so their places in the list say nothing.
    private readonly HashSet<PbrInstancedMeshBuffer> _looked = [];
    private (PbrInstancedMeshBuffer? Draw, i32 Next) _partly;

    private struct Looker
    {
        public DetailView View;
        public DetailViewKind Kind;
        public DetailChanges Changes;
        public bool IsWaiting;
    }

    /// <summary>Forgets the views, and starts over.</summary>
    public void Clear()
    {
        _views.Clear();
        _looked.Clear();
        (_next, _partly) = (0, default);
    }

    /// <returns>Its number, for <see cref="ChangesFor"/>.</returns>
    public i32 Add(in DetailView view, DetailViewKind kind)
    {
        _views.Add(new Looker { View = view, Kind = kind });
        return _views.Count - 1;
    }

    /// <summary>What a view would now see better than before the last parts arrived.</summary>
    public DetailChanges ChangesFor(i32 view) => _views[view].Changes;

    /// <summary>
    /// Whether a <see cref="DetailViewKind.Picture"/> would show that finer parts are still on their way. The loader only
    /// knows what a view needs once a whole walk had it.
    /// </summary>
    public bool IsWaiting(i32 view) => _views[view].IsWaiting;

    /// <summary>Raises the sight of what the draws use.</summary>
    /// <param name="moving">Whether they are drawn into sun shadows anew every frame.</param>
    public void Look(IReadOnlyList<PbrInstancedMeshBuffer> draws, bool moving)
    {
        foreach (var draw in draws) Look(draw, moving, draw.InstanceInfos);
    }

    /// <summary>
    /// Like <see cref="Look(IReadOnlyList{PbrInstancedMeshBuffer}, bool)"/> for draws that don't move and then for those
    /// that do, going on where the last call stopped.
    /// </summary>
    /// <param name="most">Stops after about this long.</param>
    /// <returns>Whether that was all of them.</returns>
    public bool LookOn(IReadOnlyList<PbrInstancedMeshBuffer> draws, IReadOnlyList<PbrInstancedMeshBuffer> moving, TimeSpan most)
    {
        var start = Stopwatch.GetTimestamp();
        while (_next < draws.Count)
        {
            var draw = draws[_next++];
            Look(draw, moving: false, draw.InstanceInfos);
            if (_next % 16 == 0 && Stopwatch.GetElapsedTime(start) >= most) return false;
        }

        foreach (var draw in moving)
        {
            if (_looked.Contains(draw)) continue;
            var next = ReferenceEquals(_partly.Draw, draw) ? _partly.Next : 0;
            while (next < draw.InstanceInfos.Length)
            {
                var end = Math.Min(next + InstancesAtOnce, draw.InstanceInfos.Length);
                Look(draw, moving: true, draw.InstanceInfos[next..end]);
                _partly = (draw, next = end);
                if (Stopwatch.GetElapsedTime(start) >= most) return false;
            }

            _looked.Add(draw);
        }

        return true;
    }

    private void Look(PbrInstancedMeshBuffer draw, bool moving, ReadOnlySpan<SceneInstance> instances)
    {
        if (draw.MeshPending) return;
        var mesh = draw.Mesh.Data.Detail is { Steps.Length: > 0 } detail ? detail : null;
        ListTextures(draw);
        if (mesh is null && _textures.Count == 0) return;

        var transparent = draw.Transparent;
        // The first texture is the base color, if there is any.
        var cuts = _textures.Count > 0 && ReferenceEquals(_textures[0].Texture, draw.BaseColorTexture?.Data.Detail) &&
                   draw.Material.AlphaMode != (u32)AlphaMode.Opaque;
        var views = CollectionsMarshal.AsSpan(_views);
        _near.Clear();
        for (var i = 0; i < views.Length; i++)
        {
            ref readonly var view = ref views[i];
            if (view.Kind == DetailViewKind.Shadow && transparent) continue;
            if (view.Kind != DetailViewKind.Picture && mesh is null && !cuts) continue;
            if (draw.WorldBounds is var (from, to) && !view.View.Sees(from, to)) continue;
            _near.Add(i);
        }

        if (_near.Count == 0) return;
        var geometry = draw.Mesh.Geometry;
        var half = geometry.Deforms ? new Vector3(geometry.Radius) : geometry.HalfExtents;
        f32 shape = 0, picture = 0, cut = 0;
        // What was wrong until parts arrived that no shadow map knows of yet.
        var shapeBefore = mesh?.ErrorBefore ?? 0;
        var cutBefore = cuts ? _textures[0].Texture.ErrorBefore * _textures[0].PerUnit : 0;
        var shapePassing = mesh?.PassingError ?? 0;
        f32 texturePassing = 0;
        foreach (var (texture, perUnit) in _textures) texturePassing = MathF.Max(texturePassing, texture.PassingError * perUnit);
        foreach (ref readonly var instance in instances)
        {
            var transform = instance.GetTransform();
            var center = Vector3.Transform(geometry.Center, transform);
            var (x, y, z) = (Row(transform.M11, transform.M12, transform.M13), Row(transform.M21, transform.M22, transform.M23),
                Row(transform.M31, transform.M32, transform.M33));
            var reach = Vector3.Abs(x) * half.X + Vector3.Abs(y) * half.Y + Vector3.Abs(z) * half.Z;
            var scale = MathF.Sqrt(MathF.Max(x.LengthSquared(), MathF.Max(y.LengthSquared(), z.LengthSquared())));
            foreach (var i in _near)
            {
                ref var view = ref views[i];
                var sight = view.View.Sight(center - reach, center + reach);
                shape = MathF.Max(shape, sight.Mesh * scale);
                if (view.Kind == DetailViewKind.Picture)
                {
                    picture = MathF.Max(picture, sight.Texture * scale);
                    view.IsWaiting |= sight.Mesh * scale * shapePassing > 1 || sight.Texture * scale * texturePassing > 1;
                    continue;
                }

                cut = MathF.Max(cut, sight.Texture * scale);
                if (sight.Mesh * scale * shapeBefore > 1 || sight.Texture * scale * cutBefore > 1)
                    view.Changes |= transparent ? DetailChanges.Glass : moving ? DetailChanges.Moving : DetailChanges.Static;
            }
        }

        mesh?.Sight = MathF.Max(mesh.Sight, shape);
        for (var i = 0; i < _textures.Count; i++)
        {
            var (texture, perUnit) = _textures[i];
            texture.Sight = MathF.Max(texture.Sight, (i == 0 && cuts ? MathF.Max(picture, cut) : picture) * perUnit);
        }

        static Vector3 Row(f32 x, f32 y, f32 z) => new(x, y, z);
    }

    /// <summary>Notes on the draws' materials what is loaded of them, for <see cref="SurfaceView.Loaded"/>.</summary>
    public void Mark(IReadOnlyList<PbrInstancedMeshBuffer> draws)
    {
        foreach (var draw in draws)
        {
            ListTextures(draw);
            if (draw.Mesh.Data.Detail is { Steps.Length: > 0 } mesh) _textures.Add((mesh, 0));
            var (missing, spare) = (draw.MeshPending ? LoadedDetail.MostMissing : 0, false);
            foreach (var (part, _) in _textures)
            {
                missing = Math.Max(missing, part.Wanted - part.Loaded);
                spare |= part.Loaded > part.Wanted;
            }

            var state = missing > 0 ? LoadedDetail.Complete + (u32)Math.Min(missing, LoadedDetail.MostMissing)
                : spare ? LoadedDetail.Spare
                : _textures.Count > 0 ? LoadedDetail.Complete : 0;
            ref var flags = ref draw.Material.TextureFlags;
            var marked = flags & ~LoadedDetail.Mask | state << LoadedDetail.Shift;
            if (marked == flags) continue;
            flags = marked;
            draw.WriteMaterial();
        }
    }

    /// <summary>Lists the draw's textures that can get finer, with how much of the surface each takes up once.</summary>
    private void ListTextures(PbrInstancedMeshBuffer draw)
    {
        _textures.Clear();
        var (density, flags) = (draw.Mesh.Data.TextureDensity, draw.Material.TextureFlags);
        List(draw.BaseColorTexture, PbrMaterials.BaseColorBit);
        List(draw.NormalTexture, PbrMaterials.NormalBit);
        List(draw.MetallicRoughnessTexture, PbrMaterials.MetallicRoughnessBit);
        List(draw.EmissiveTexture, PbrMaterials.EmissiveBit);
        List(draw.OcclusionTexture, PbrMaterials.OcclusionBit);

        void List(AjivaTexture? texture, u32 bit)
        {
            if (texture?.Data.Detail is not { Steps.Length: > 0 } detail) return;
            var perUnit = (flags & bit << PbrMaterials.SecondUvShift) != 0 ? density.Y : density.X;
            if (perUnit > 0) _textures.Add((detail, 1 / perUnit));
        }
    }
}
