using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Resources;
using Engine.Client.Renderer.Wgsl;
using Engine.Interception;

namespace Engine.Client.Renderer.Shadows;

/// <summary>Where a static draw changed.</summary>
/// <param name="Glass">Whether it is or was transparent.</param>
internal readonly record struct ChangedDraw(Vector3 Min, Vector3 Max, bool Glass);

/// <summary>
/// Finds which static draws changed since the last frame, so that only what shows them is drawn again. Not whether they
/// got more or less detail: <see cref="Detail.DetailWalk"/> knows whether that shows.
/// </summary>
/// <param name="shaded">Whether everything about their look counts, or only what they do to light.</param>
[ExcludeFromInterception] // Runs over every static draw each frame.
internal sealed class StaticDraws(bool shaded)
{
    private readonly List<Known> _known = [];
    private readonly List<ChangedDraw> _changed = [];
    private IReadOnlyList<PbrInstancedMeshBuffer>? _draws;
    private bool _drawPending;

    private readonly record struct Known(i32 Look, (Vector3 Min, Vector3 Max)? Bounds, bool Glass);

    /// <summary>Forgets the draws, so that everything counts as changed.</summary>
    public void Reset() => _draws = null;

    /// <param name="drawPending">Whether draws whose mesh is still a placeholder are drawn.</param>
    /// <param name="changed">Where something changed, before and after.</param>
    /// <returns>False if anything may have.</returns>
    public bool Update(IReadOnlyList<PbrInstancedMeshBuffer> draws, bool drawPending, out ReadOnlySpan<ChangedDraw> changed)
    {
        _changed.Clear();
        var known = ReferenceEquals(draws, _draws) && drawPending == _drawPending && draws.Count == _known.Count;
        (_draws, _drawPending) = (draws, drawPending);
        CollectionsMarshal.SetCount(_known, draws.Count);
        var before = CollectionsMarshal.AsSpan(_known);
        for (var i = 0; i < before.Length; i++)
        {
            var now = new Known(LookOf(draws[i], shaded), draws[i].WorldBounds, draws[i].Transparent);
            if (known && now != before[i]) known = Report(before[i]) && Report(now);
            before[i] = now;
        }

        changed = CollectionsMarshal.AsSpan(_changed);
        return known;
    }

    private bool Report(in Known draw)
    {
        if (draw.Bounds is not var (min, max)) return false;
        _changed.Add(new ChangedDraw(min, max, draw.Glass));
        return true;
    }

    /// <summary>A fingerprint of everything about a draw but its place.</summary>
    /// <param name="shaded">See <see cref="StaticDraws"/>.</param>
    public static i32 LookOf(PbrInstancedMeshBuffer draw, bool shaded)
    {
        var hash = new HashCode();
        hash.Add(draw.Mesh.Data);
        hash.Add(draw.MeshPending);
        hash.Add(draw.CastsShadows);
        hash.Add(draw.DoubleSided);
        hash.Add(draw.MaterialIndex);
        hash.Add(draw.InstanceInfos.Length);
        hash.Add(draw.FirstInstance);
        ref readonly var material = ref draw.Material;
        hash.Add(material.AlphaMode);
        if (shaded || material.AlphaMode != 0)
        {
            hash.Add(material.TextureFlags & PbrMaterials.BaseColorBit);
            hash.Add(draw.BaseColorTexture?.Data);
            hash.Add(material.BaseColorFactor);
            hash.Add(material.AlphaCutoff);
        }

        if (!shaded) return hash.ToHashCode();
        hash.Add(draw.NormalTexture?.Data);
        hash.Add(draw.MetallicRoughnessTexture?.Data);
        hash.Add(draw.OcclusionTexture?.Data);
        hash.Add(draw.EmissiveTexture?.Data);
        return hash.ToHashCode();
    }
}
