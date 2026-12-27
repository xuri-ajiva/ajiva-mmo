using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Resources;
using Engine.Interception;

namespace Engine.Client.Renderer.Shadows;

/// <summary>Finds which instances of the dynamic draws moved, so only the shadow maps near them are drawn again.</summary>
[ExcludeFromInterception] // Runs over every dynamic instance each frame.
internal sealed class CasterMotion
{
    /// <summary>
    /// Entities glide to their place, in ever smaller steps. A point that moves less than this, in metres, since its last
    /// report hasn't moved.
    /// </summary>
    private const f32 Tolerance = 0.002f;

    private readonly Dictionary<PbrInstancedMeshBuffer, Known> _known = [];
    private readonly List<Vector4> _moved = [];
    private readonly List<PbrInstancedMeshBuffer> _gone = [];
    private u32 _frame;

    /// <summary>Compares the draws with the last call and returns a sphere around every place something left or came to.</summary>
    public ReadOnlySpan<Vector4> Update(IReadOnlyList<PbrInstancedMeshBuffer> draws)
    {
        _frame++;
        _moved.Clear();
        foreach (var draw in draws)
        {
            if (!draw.CastsShadows || draw.Transparent) continue;
            if (!_known.TryGetValue(draw, out var known)) _known.Add(draw, known = new Known());
            known.SeenAt = _frame;
            Compare(draw, known);
        }

        _gone.Clear();
        foreach (var (draw, known) in _known)
        {
            if (known.SeenAt == _frame) continue;
            Report(CollectionsMarshal.AsSpan(known.Instances));
            _gone.Add(draw);
        }

        foreach (var draw in _gone) _known.Remove(draw);
        return CollectionsMarshal.AsSpan(_moved);
    }

    private void Compare(PbrInstancedMeshBuffer draw, Known known)
    {
        var geometry = draw.Mesh.Geometry;
        var mesh = new Vector4(geometry.Center, geometry.Radius);
        // Not whether it has more or less detail than before: DetailWalk knows whether that shows.
        var sameMesh = ReferenceEquals(known.Data, draw.Mesh.Data) && known.Mesh == mesh;
        (known.Data, known.Mesh) = (draw.Mesh.Data, mesh);

        var version = draw.InstancesVersion;
        if (sameMesh && version != 0 && version == known.Version) return;
        known.Version = version;

        var instances = draw.InstanceInfos;
        if (known.Instances.Count > instances.Length)
            Report(CollectionsMarshal.AsSpan(known.Instances)[instances.Length..]);
        var compared = Math.Min(known.Instances.Count, instances.Length);
        CollectionsMarshal.SetCount(known.Instances, instances.Length);
        var before = CollectionsMarshal.AsSpan(known.Instances);
        for (var i = 0; i < instances.Length; i++)
        {
            var transform = instances[i].GetTransform();
            if (i < compared)
            {
                if (sameMesh && !Moved(before[i].Transform, transform, geometry.Radius)) continue;
                Report(before.Slice(i, 1));
            }

            before[i] = (transform, Sphere(transform, mesh));
            Report(before.Slice(i, 1));
        }
    }

    private void Report(ReadOnlySpan<(Matrix4x4 Transform, Vector4 Sphere)> instances)
    {
        foreach (ref readonly var instance in instances)
            if (instance.Sphere.W > 0) _moved.Add(instance.Sphere);
    }

    private static bool Moved(in Matrix4x4 a, in Matrix4x4 b, f32 radius)
    {
        var turned = Vector3.Max(Vector3.Max(Vector3.Abs(Row(a.M11, a.M12, a.M13) - Row(b.M11, b.M12, b.M13)),
            Vector3.Abs(Row(a.M21, a.M22, a.M23) - Row(b.M21, b.M22, b.M23))),
            Vector3.Abs(Row(a.M31, a.M32, a.M33) - Row(b.M31, b.M32, b.M33))) * radius;
        var most = Vector3.Max(turned, Vector3.Abs(a.Translation - b.Translation));
        return MathF.Max(most.X, MathF.Max(most.Y, most.Z)) > Tolerance;

        static Vector3 Row(f32 x, f32 y, f32 z) => new(x, y, z);
    }

    private static Vector4 Sphere(in Matrix4x4 transform, Vector4 mesh)
    {
        var scale = MathF.Sqrt(MathF.Max(new Vector3(transform.M11, transform.M12, transform.M13).LengthSquared(),
            MathF.Max(new Vector3(transform.M21, transform.M22, transform.M23).LengthSquared(),
                new Vector3(transform.M31, transform.M32, transform.M33).LengthSquared())));
        return new Vector4(Vector3.Transform(new Vector3(mesh.X, mesh.Y, mesh.Z), transform), mesh.W * scale);
    }

    private sealed class Known
    {
        public PbrMeshData? Data;
        public Vector4 Mesh; // Its sphere.
        public readonly List<(Matrix4x4 Transform, Vector4 Sphere)> Instances = [];
        public u64 Version;
        public u32 SeenAt;
    }
}
