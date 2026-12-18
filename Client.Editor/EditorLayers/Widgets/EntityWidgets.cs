using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Client.Renderer;
using Client.Renderer.Instancing;
using Client.Renderer.PbrRenderer;
using Client.Renderer.Renderers;
using Client.Renderer.Resources;
using Client.Wgsl;
using Common;
using Common.Ecs;
using Common.Systems;
using Hexa.NET.ImGui;
using WebGpuSharp;

namespace Client.Editor.EditorLayers.Widgets;

public class EntityWidgets(
    NClientEcsWorld world,
    IRenderableInstanceCollectionBuilder renderBuilder,
    Instanced3dDeferredRenderer renderer,
    Scene scene,
    PeriodicUpdater periodicUpdater) : IEditorWidget, IEditorWidgetStatusRight, IEditorWidgetStatusCenter
{
    private bool _entityInspectorEnabled = true, _controlsEnabled = true;
    private EntityId _selectedEntityId = EntityId.Invalid;
    private u32 _selectedObjectId = 0;
    private u32 _selectedInstanceId = 0;
    private u32? gizmoEntityId;

    public void Render()
    {
        using var tracer = Instrumentation.Instance?.StartActivity(ActivityKind.Internal);
        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        var showEntityInspector = _entityInspectorEnabled;
        if (showEntityInspector && ImGui.Begin("Entity Inspector", ref _entityInspectorEnabled))
        {
            if (gizmoEntityId is null)
            {
                if (scene.RenderableInstances.GizmoMeshes.FirstOrDefault() is { } gizmos)
                {
                    gizmoEntityId = (u32)gizmos.InstanceInfos.Length;
                    gizmos._instanceInfos.Add(new GizmoShader.Instance());
                }
            }

            using var sync = world.Sync.EnterScope();
            var selectedIndex = _selectedEntityId.Index;
            if (ImGui.DragInt("##EntityId", ref selectedIndex))
                _selectedEntityId = world.FindAt(selectedIndex) is var found && found != EntityId.Invalid
                    ? found
                    : new EntityId(selectedIndex, 0);
            if (world.TryGetPlacement(_selectedEntityId, out var transform))
            {
                var (position, rotation, scale, level) = transform;
                if (ImGui.DragFloat3("##EntityPosition", ref position))
                    world.Position.Set(_selectedEntityId, new Position(position) { Level = level });

                if (ImGui.DragFloat4("##EntityRotation", ref Unsafe.As<Quaternion, Vector4>(ref rotation)))
                    world.Rotation.Set(_selectedEntityId, new Rotation(rotation));

                if (ImGui.DragFloat3("##EntityScale", ref scale))
                    world.Scale.Set(_selectedEntityId, new Scale { Value = scale });

                if (world.NetState.Has(_selectedEntityId))
                {
                    var netState = world.NetState.Get(_selectedEntityId);
                    ImGui.Text($"Network ID: {netState.Id}");
                    ImGui.Text($"CreatedTick: {netState.CreatedTick}");
                    ImGui.Text($"DeletedTick: {netState.DeletedTick}");
                    ImGui.Text($"GhostChunk: {netState.GhostChunk}");
                }
                else
                {
                    ImGui.Text("No Network State");
                }

                if (world.Grid?.GetChunkCoord(transform.Position, transform.Level) is { } chunk)
                {
                    ImGui.Text($"Chunk Coord: {chunk}");
                    var spatialChunk = world.Grid.GetChunkData(chunk);
                    ImGui.Text($"Chunk Entities: {spatialChunk.Entities.Length}");
                    ImGui.Text($"Contains Entity: {spatialChunk.Entities.Contains(_selectedEntityId)}");
                }
                else
                {
                    ImGui.Text("No Spatial Chunk");
                }

                if (gizmoEntityId is { } gizmoId && scene.RenderableInstances.GizmoMeshes.FirstOrDefault() is
                        { } gizmos)
                {
                    var tmp = new GizmoShader.Instance();
                    tmp.SetTransform(Matrix4x4.CreateScale(transform.Scale) *
                                     Matrix4x4.CreateTranslation(transform.Position));
                    tmp.HighlightColorRef = new Vector4(1, 1, 1, 1);
                    gizmos.InstanceInfos[(i32)gizmoId] = tmp;
                }
            }
            else
            {
                ImGui.Text("Entity has no Position component");
            }
        }

        if (showEntityInspector) ImGui.End();

        // End must follow every Begin, also when Begin returns false (collapsed, or a hidden dock tab).
        var showControls = _controlsEnabled;
        if (showControls && ImGui.Begin("Controls", ref _controlsEnabled))
        {
            ImGui.InputFloat("SmoothingFrames", ref renderBuilder.SmoothingFrames, 0.1f, 1f);
            ImGui.Checkbox("Chunk colors", ref renderBuilder.ChunkColors);
            //ImGui.Text($"SFrame: {1f - MathF.Pow(0.01f, info.DeltaTime * renderBuilder.SmoothingFrames)}");
            var dynamicInstances = renderer.DynamicInstances;
            ImGui.Text("Rendering Stats:");
            ImGui.Text($"Opaque Instancing: {dynamicInstances.OpaqueMeshes.Count}");
            ImGui.Text($"Opaque Total Instances: {dynamicInstances.OpaqueMeshes.Sum(x => x._instanceInfos.Count)}");
            ImGui.TextWrapped($"Instance Builder: {renderBuilder.Stats()}");
            if (ImGui.Button("ReInitialize Renderable Meshes"))
            {
                renderBuilder.RequestReBuild();
            }

            if (ImGui.Button("Trace Renderer"))
            {
                periodicUpdater.TraceNext(UpdateCycle.Render);
            }

            ImGui.SameLine();
            if (ImGui.Button("Trace Update"))
            {
                periodicUpdater.TraceNext(UpdateCycle.Update);
            }

            ImGui.Separator();

            if (ImGui.Button("Load Sponza"))
            {
                scene.LoadLevel("Sponza");
            }

            if (ImGui.Button("Unlaod Level"))
            {
                scene.UnloadLevel();
            }

            ImGui.Text("Under Mouse Sample:");
            ImGui.Text($"Mouse Position: {ImGui.GetMousePos()}");
            if (renderer.PixelReadResult is { } pos && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
            {
                _selectedObjectId = pos.ObjectId;
                _selectedInstanceId = pos.InstanceId;
                _selectedEntityId = renderBuilder.GetEntityId(_selectedObjectId, _selectedInstanceId);
            }

            if (renderer.PixelReadResult is { } selected)
            {
                ImGui.Text($"Object ID: {selected.ObjectId}");
                ImGui.Text($"Instance ID: {selected.InstanceId}");
                ImGui.Text($"Depth: {selected.Depth}");
                var selRenderEnt = renderBuilder.GetEntityId(_selectedObjectId, _selectedInstanceId);
                ImGui.Text($"Entity ID: {selRenderEnt}");
            }
            else
            {
                ImGui.Text("No object under mouse");
            }

            ImGui.DragFloat("GizmoSie", ref renderer.GizmoUniform.GizmoPixelSize, 1, 0, 100);

            var forwardPlus = renderer.RenderPath == RenderPath.ForwardPlus;
            if (ImGui.Checkbox("Forward+", ref forwardPlus))
                renderer.RenderPath = forwardPlus ? RenderPath.ForwardPlus : RenderPath.Deferred;
            var indirect = renderer.IndirectLighting;
            var indirectEnabled = indirect.Enabled;
            if (ImGui.Checkbox("Indirect light (Forward+)", ref indirectEnabled))
                renderer.IndirectLighting = indirect with { Enabled = indirectEnabled };
            var indirectRadius = indirect.Radius;
            if (ImGui.DragFloat("Indirect radius", ref indirectRadius, 0.05f, 0.1f, 10f))
                renderer.IndirectLighting = renderer.IndirectLighting with { Radius = indirectRadius };
            var indirectThickness = indirect.Thickness;
            if (ImGui.DragFloat("Indirect thickness", ref indirectThickness, 0.01f, 0.01f, 5f))
                renderer.IndirectLighting = renderer.IndirectLighting with { Thickness = indirectThickness };
            var exposure = renderer.ColorGrading.Exposure;
            if (ImGui.DragFloat("Exposure", ref exposure, 0.01f, 0.01f, 16f))
                renderer.ColorGrading = renderer.ColorGrading with { Exposure = exposure };
            foreach (var toneMapper in Enum.GetValues<ToneMapper>())
            {
                if (toneMapper != ToneMapper.Clamp) ImGui.SameLine();
                if (ImGui.RadioButton(toneMapper.ToString(), renderer.ColorGrading.ToneMapper == toneMapper))
                    renderer.ColorGrading = renderer.ColorGrading with { ToneMapper = toneMapper };
            }

            if (_selectedObjectId != 0 && _selectedObjectId <= dynamicInstances.OpaqueMeshes.Count)
            {
                var y = ImGui.GetCursorPosY();
                ImGui.Text("Textures");
                var imageButtonSize = ImGui.GetContentRegionAvail().X;
                var selectedBuffer = dynamicInstances.OpaqueMeshes[(i32)_selectedObjectId - 1];
                if (selectedBuffer.BaseColorTexture is { } texture)
                {
                    unsafe
                    {
                        ImGui.Image(new ImTextureRef(texId: texture.View.ImGuiId), new Vector2(imageButtonSize));
                    }
                }

                if (selectedBuffer.NormalTexture is { } normalTexture)
                {
                    unsafe
                    {
                        ImGui.Image(new ImTextureRef(texId: normalTexture.View.ImGuiId), new Vector2(imageButtonSize));
                    }
                }

                if (selectedBuffer.EmissiveTexture is { } emission)
                {
                    unsafe
                    {
                        ImGui.Image(new ImTextureRef(texId: emission.View.ImGuiId), new Vector2(imageButtonSize));
                    }
                }

                //ImGui.Text(selectedBuffer.MaterialUniform.ToString());

                if (_selectedInstanceId < selectedBuffer.InstanceInfos.Length)
                {
                    ref var selectedInstance = ref selectedBuffer.InstanceInfos[(i32)_selectedInstanceId];
                    ImGui.Text($"Instance");
                    ImGui.DragFloat4($"##Position", ref selectedInstance.Transform0Ref, 0.1f);
                    ImGui.DragFloat4($"##Rotation", ref selectedInstance.Transform1Ref, 0.1f);
                    ImGui.DragFloat4($"##Scale", ref selectedInstance.Transform2Ref, 0.1f);
                    ImGui.DragFloat4($"##ScaleA", ref selectedInstance.Transform3Ref, 0.1f);
                    ImGui.Text("Highlight Color");
                    ImGui.ColorEdit4($"##HighlightColor", ref selectedInstance.HighlightColorRef);
                }
            }


            ImGui.NextColumn();
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            ImGui.Text("Tint");
            ImGui.NextColumn();
            //ImGui.ColorEdit4("##Tint", ref _cubeColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoAlpha);
            ImGui.Spacing();
            ImGui.Separator();

            ImGui.Columns(1);
            var hi = 0;
            foreach (var buffer in dynamicInstances.OpaqueMeshes)
            {
                if (hi > 50) break;
                for (var i = 0; i < buffer.InstanceInfos.Length && i < 100; i++)
                {
                    ref var instance = ref buffer.InstanceInfos[i];
                    ImGui.Text($"Instance {hi}");
                    ImGui.DragFloat4($"##Position{hi}", ref instance.Transform0Ref, 0.1f);
                    ImGui.DragFloat4($"##Rotation{hi}", ref instance.Transform1Ref, 0.1f);
                    ImGui.DragFloat4($"##Scale{hi}", ref instance.Transform2Ref, 0.1f);
                    ImGui.DragFloat4($"##ScaleA{hi}", ref instance.Transform3Ref, 0.1f);
                    ImGui.Text("Highlight Color");
                    ImGui.ColorEdit4($"##HighlightColor{hi}", ref instance.HighlightColorRef);
                    hi++;
                }
            }
        }

        if (showControls) ImGui.End();
    }

    public void RenderMenu()
    {
        if (ImGui.BeginMenu("Entities"))
        {
            ImGui.MenuItem("Entity Inspector", string.Empty, ref _entityInspectorEnabled);
            ImGui.MenuItem("Controls", string.Empty, ref _controlsEnabled);
            ImGui.EndMenu();
        }
    }

    public void RenderStatusRight()
    {
    }

    public void RenderStatusCenter()
    {
        ImGui.TextColored(new Vector4(.9f, .9f, .5f, 1f), nameof(NClientEcsWorld));
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip($"Entities: {world.EntityCount}");
        }

        ImGui.TextColored(new Vector4(.5f, .5f, .9f, 1f), nameof(Scene));
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(
                $"(Opaque: {scene.RenderableInstances.OpaqueMeshes.Sum(x => x._instanceInfos.Count)}; Transparent: {scene.RenderableInstances.TransparentMeshes.Sum(x => x._instanceInfos.Count)}; Gizmo: {scene.RenderableInstances.GizmoMeshes.Sum(x => x._instanceInfos.Count)}");
        }
    }
}