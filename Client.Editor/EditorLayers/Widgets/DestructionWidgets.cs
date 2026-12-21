using System.Numerics;
using Client.Game;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Client.Renderer.Resources;
using Client.Wgsl;
using Common.Physics;
using GlmSharp;
using Hexa.NET.ImGui;

namespace Client.Editor.EditorLayers.Widgets;

/// <summary>
/// The destruction demo (<see cref="DestructionDemo"/>): build a house where the middle of the view meets the world,
/// bore a beam or slice a plane along the view, and draw the pieces. On this client only, until cuts are synced (P9).
/// </summary>
internal sealed class DestructionWidgets(
    ClientPhysicsSystem physics,
    Instanced3dDeferredRenderer renderer,
    ICamera camera,
    ResourceManager loader) : IEditorWidget, IDisposable
{
    private static readonly vec4 StandingColor = new(0.82f, 0.8f, 0.74f, 1);
    private static readonly vec4 LooseColor = new(0.9f, 0.58f, 0.32f, 1);

    private readonly Dictionary<ConvexHull[], PbrInstancedMeshBuffer> _draws = new(ReferenceEqualityComparer.Instance);
    private bool _windowOpen = true;
    private i32 _width = 6, _depth = 6, _rows = 3;
    private f32 _beamRadius = 0.6f, _tiltDegrees = 20;

    private DestructionDemo Demo => physics.Destruction;

    public void RenderMenu()
    {
        if (!ImGui.BeginMenu("Physics"))
            return;
        ImGui.MenuItem("Destruction Demo", string.Empty, ref _windowOpen);
        ImGui.EndMenu();
    }

    public void Render()
    {
        UpdateDraws();
        if (!_windowOpen)
            return;

        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        if (ImGui.Begin("Destruction Demo", ref _windowOpen))
        {
            ImGui.TextWrapped("Aims at the middle of the view. Only this client sees it: cuts aren't sent to the servers yet.");
            var view = camera.View;
            var (forward, right, _) = view.Rays;

            ImGui.SeparatorText("House");
            ImGui.SliderInt("Width", ref _width, 2, 16);
            ImGui.SliderInt("Depth", ref _depth, 2, 16);
            ImGui.SliderInt("Rows", ref _rows, 1, 8);
            if (ImGui.Button("Build where I look")) Demo.Build(view.Position, forward, _width, _depth, _rows);

            ImGui.SeparatorText("Cut");
            ImGui.SliderFloat("Beam radius", ref _beamRadius, 0.1f, 3, "%.2f m");
            if (ImGui.Button("Bore along the view")) Demo.Bore(view.Position, forward, _beamRadius);
            ImGui.SliderFloat("Slice tilt", ref _tiltDegrees, -80, 80, "%.0f°");
            ImGui.SetItemTooltip("0° slices level with the view's horizon; tilted, the top slides off.");
            if (ImGui.Button("Slice through the view"))
                Demo.Slice(view.Position, forward, right, _tiltDegrees * MathF.PI / 180);

            ImGui.Separator();
            if (ImGui.Button("Clear")) Demo.Clear();
            ImGui.SameLine();
            ImGui.Text($"{_draws.Count} bodies drawn");
            if (Demo.Status.Length > 0) ImGui.TextWrapped(Demo.Status);
        }

        ImGui.End();
    }

    /// <summary>One mesh per group of pieces, made when the group changes; the instance follows its body.</summary>
    private void UpdateDraws()
    {
        var draws = Demo.Draws;
        if (draws.Length == 0 && _draws.Count == 0) return;

        var seen = new HashSet<ConvexHull[]>(ReferenceEqualityComparer.Instance);
        renderer.ExtraDynamicMeshes.Clear();
        foreach (var draw in draws)
        {
            seen.Add(draw.Pieces);
            if (!_draws.TryGetValue(draw.Pieces, out var buffer))
                _draws[draw.Pieces] = buffer = CreateDraw(draw.Pieces, draw.Loose);
            buffer.InstanceInfos[0].SetTransform(Matrix4x4.CreateFromQuaternion(draw.Transform.Rotation) *
                                                 Matrix4x4.CreateTranslation(draw.Transform.Position));
            renderer.ExtraDynamicMeshes.Add(buffer);
        }

        foreach (var (pieces, buffer) in _draws.ToArray())
        {
            if (seen.Contains(pieces)) continue;
            buffer.Dispose();
            _draws.Remove(pieces);
        }
    }

    /// <summary>Flat-shaded faces, textured by position so any cut face gets coordinates.</summary>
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

        var mesh = loader.CreatePbrMesh("DestructionDemo", vertices.ToArray(), indices.ToArray());
        var material = new PbrMaterial(
            baseColorFactor: loose ? LooseColor : StandingColor, metallicFactor: 0, roughnessFactor: 0.85f,
            occlusionStrength: 1, objectId: 0, materialId: 0, emissiveFactor: new vec3(0), normalScale: 1,
            textureFlags: 0, alphaCutoff: 0.5f, alphaMode: 0);
        var instance = new SceneInstance();
        instance.SetTransform(Matrix4x4.Identity);
        return new PbrInstancedMeshBuffer(mesh, material, instance);
    }

    private static Vector3 Perpendicular(Vector3 n) =>
        Vector3.Normalize(MathF.Abs(n.X) < 0.57f ? new Vector3(0, n.Z, -n.Y) : new Vector3(n.Y, -n.X, 0));

    public void Dispose()
    {
        renderer.ExtraDynamicMeshes.Clear();
        foreach (var buffer in _draws.Values) buffer.Dispose();
        _draws.Clear();
    }
}
