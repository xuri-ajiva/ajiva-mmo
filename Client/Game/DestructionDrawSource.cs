using System.Diagnostics;
using System.Numerics;
using Client.Networking;
using Client.Renderer.Instancing;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Resources;
using Client.Wgsl;
using Common.Ecs;
using Common.Physics;
using GlmSharp;
using Interception;

namespace Client.Game;

/// <summary>
/// Draws the destructibles' pieces (<see cref="ClientDestruction.Draws"/>): one mesh per group of pieces, made when the
/// group changes, flat-shaded and textured by position so cut faces need nothing more. Physics moves things once a
/// tick, so loose parts glide from where they were at the tick before to where they are, one tick behind.
/// </summary>
[ExcludeFromInterception]
public sealed class DestructionDrawSource(ClientDestruction destruction, ResourceManager loader, ClientNetworkManager network)
    : IEntityDrawSource, IDisposable
{
    private static readonly vec4 StandingColor = new(0.82f, 0.8f, 0.74f, 1);
    private static readonly vec4 LooseColor = new(0.86f, 0.62f, 0.4f, 1);

    private readonly Dictionary<ConvexHull[], PbrInstancedMeshBuffer> _meshes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ConvexHull[]> _seen = new(ReferenceEqualityComparer.Instance);
    private Dictionary<EntityId, RigidTransform> _previous = [];
    private Dictionary<EntityId, RigidTransform> _current = [];
    private DestructionDraw[]? _draws;

    /// <summary>Groups being drawn.</summary>
    public i32 Count => _meshes.Count;

    public void CollectDraws(EntityDraws draws)
    {
        var latest = destruction.Draws;
        if (latest.Length == 0 && _meshes.Count == 0) return;
        if (!ReferenceEquals(latest, _draws))
        {
            _draws = latest;
            (_previous, _current) = (_current, _previous);
            _current.Clear();
            foreach (var draw in latest) _current[draw.Key] = draw.Transform;
        }

        var interval = network.GlobalTicks?.Interval.TotalSeconds ?? 0.05;
        var t = (f32)Math.Clamp(Stopwatch.GetElapsedTime(destruction.DrawsAt).TotalSeconds / interval, 0, 1);
        _seen.Clear();
        foreach (var draw in latest)
        {
            _seen.Add(draw.Pieces);
            if (!_meshes.TryGetValue(draw.Pieces, out var buffer))
                _meshes[draw.Pieces] = buffer = CreateDraw(draw.Pieces, draw.Loose);
            var at = draw.Transform;
            if (draw.Loose && _previous.TryGetValue(draw.Key, out var before))
                at = new RigidTransform(Vector3.Lerp(before.Position, at.Position, t),
                    Quaternion.Slerp(before.Rotation, at.Rotation, t));
            buffer.InstanceInfos[0].SetTransform(Matrix4x4.CreateFromQuaternion(at.Rotation) *
                                                 Matrix4x4.CreateTranslation(at.Position));
            draws.Add(buffer, draw.Key);
        }

        foreach (var (pieces, buffer) in _meshes.ToArray())
        {
            if (_seen.Contains(pieces)) continue;
            buffer.Dispose();
            _meshes.Remove(pieces);
        }
    }

    private PbrInstancedMeshBuffer CreateDraw(ConvexHull[] pieces, bool loose)
    {
        var vertices = new List<SceneVertex>();
        var indices = new List<u32>();
        foreach (var hull in pieces)
        {
            var points = hull.VertexList;
            for (var f = 0; f < hull.FaceCount; f++)
            {
                var normal = hull.FaceNormal(f);
                var tangent = Perpendicular(normal);
                var bitangent = Vector3.Cross(normal, tangent);
                var loop = hull.FaceIndices(f);
                var first = (u32)vertices.Count;
                foreach (var index in loop)
                {
                    var p = points[index];
                    var uv = new vec2(Vector3.Dot(p, tangent), Vector3.Dot(p, bitangent));
                    vertices.Add(new SceneVertex
                    {
                        Position = new vec3(p.X, p.Y, p.Z),
                        Tex0Coord = uv,
                        Tex1Coord = uv,
                        Normal = new vec3(normal.X, normal.Y, normal.Z),
                        Tangent = new vec4(tangent.X, tangent.Y, tangent.Z, 1),
                    });
                }

                for (var i = 1; i + 1 < loop.Length; i++)
                {
                    indices.Add(first);
                    indices.Add(first + (u32)i);
                    indices.Add(first + (u32)i + 1);
                }
            }
        }

        var mesh = loader.CreatePbrMesh("Destructible", vertices.ToArray(), indices.ToArray());
        var material = new PbrMaterial(
            baseColorFactor: loose ? LooseColor : StandingColor, metallicFactor: 0, roughnessFactor: 0.85f,
            occlusionStrength: 1, objectId: 0, materialId: 0, emissiveFactor: new vec3(0), normalScale: 1,
            textureFlags: 0, alphaCutoff: 0.5f, alphaMode: 0, pattern: 0, patternScale: 0, wetness: 0, retroreflection: 0);
        var instance = new SceneInstance();
        instance.SetTransform(Matrix4x4.Identity);
        return new PbrInstancedMeshBuffer(mesh, material, instance);
    }

    private static Vector3 Perpendicular(Vector3 n) =>
        Vector3.Normalize(MathF.Abs(n.X) < 0.57f ? new Vector3(0, n.Z, -n.Y) : new Vector3(n.Y, -n.X, 0));

    public void Dispose()
    {
        foreach (var buffer in _meshes.Values) buffer.Dispose();
        _meshes.Clear();
    }
}
