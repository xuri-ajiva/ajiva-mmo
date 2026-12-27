using System.Numerics;
using Engine.Client.Renderer.PbrRenderer;

namespace Engine.Client.Renderer.Culling;

/// <summary>
/// One view's draws for one frame: those whose world box the frustum touches, opaque materials before masked
/// ones and each group nearest first, so the depth test rejects as much as it can before any shading. Masked
/// materials can discard, which costs them early depth testing, so they come last, over depth the opaque ones wrote.
/// Transparent ones are in a list of their own, in no order.
/// </summary>
/// <remarks>Reused frame after frame; building allocates only when the scene grows.</remarks>
public sealed class ViewDrawList
{
    private readonly List<PbrInstancedMeshBuffer> _draws = [], _transparent = [];
    private (bool Masked, f32 Distance, PbrInstancedMeshBuffer Draw)[] _sorted = [];

    /// <summary>The opaque and masked draws.</summary>
    public IReadOnlyList<PbrInstancedMeshBuffer> Draws => _draws;

    public IReadOnlyList<PbrInstancedMeshBuffer> Transparent => _transparent;

    /// <summary>Draws left out by the last <see cref="Build"/> because their box was outside the frustum.</summary>
    public i32 Culled { get; private set; }

    /// <param name="viewProjection">System.Numerics order, depth 0 to 1.</param>
    /// <param name="staticDraws">Draws with world boxes; pending meshes are left out unless
    /// <paramref name="drawPending"/>.</param>
    /// <param name="dynamicDraws">Draws that may have no box; those without one are never culled and come after the
    /// boxed draws of their group.</param>
    public void Build(Matrix4x4 viewProjection, Vector3 cameraPosition,
        IReadOnlyList<PbrInstancedMeshBuffer> staticDraws, bool drawPending,
        IReadOnlyList<PbrInstancedMeshBuffer> dynamicDraws)
    {
        var frustum = new Frustum(viewProjection);
        var total = staticDraws.Count + dynamicDraws.Count;
        if (_sorted.Length < total) _sorted = new (bool, f32, PbrInstancedMeshBuffer)[total];

        _transparent.Clear();
        var count = 0;
        var culled = 0;
        foreach (var draw in staticDraws)
        {
            if (draw.MeshPending && !drawPending) continue;
            if (!Add(draw)) culled++;
        }

        foreach (var draw in dynamicDraws)
            if (!Add(draw)) culled++;

        var sorted = _sorted.AsSpan(0, count);
        sorted.Sort(static (a, b) => a.Masked != b.Masked ? a.Masked.CompareTo(b.Masked) : a.Distance.CompareTo(b.Distance));
        _draws.Clear();
        foreach (var entry in sorted) _draws.Add(entry.Draw);
        // Drop references to this frame's draws, so a level unloaded later isn't kept alive by the scratch array.
        sorted.Clear();
        Culled = culled;

        bool Add(PbrInstancedMeshBuffer draw)
        {
            var distance = f32.MaxValue;
            if (draw.WorldBounds is var (min, max))
            {
                if (!frustum.Intersects(min, max)) return false;
                distance = Vector3.DistanceSquared(cameraPosition, Vector3.Clamp(cameraPosition, min, max));
            }

            if (draw.Transparent) _transparent.Add(draw);
            else _sorted[count++] = (draw.Material.AlphaMode == 1u /* Mask */, distance, draw);
            return true;
        }
    }
}
