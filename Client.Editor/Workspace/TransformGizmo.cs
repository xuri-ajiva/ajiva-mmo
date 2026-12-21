using System.Numerics;
using Client.Renderer.PbrRenderer;
using Hexa.NET.ImGui;

namespace Client.Editor.Workspace;

public enum GizmoMode : u8 { Translate, Rotate, Scale }
public enum GizmoSpace : u8 { World, Local }

/// <summary>
/// Lightweight screen-projected 3D transform gizmo drawn on ImGui's window draw list. Works cleanly with reversed-Z
/// perspective without external native libraries.
/// </summary>
public sealed class TransformGizmo
{
    public GizmoMode Mode { get; set; } = GizmoMode.Translate;
    public GizmoSpace Space { get; set; } = GizmoSpace.World;
    public bool Snap { get; set; }
    public f32 TranslateSnap { get; set; } = 0.5f;
    public f32 RotateSnapDegrees { get; set; } = 15f;
    public f32 ScaleSnap { get; set; } = 0.1f;

    /// <summary>Active axis index (0=X, 1=Y, 2=Z) while dragging, or -1 when idle.</summary>
    private i32 _activeAxis = -1;
    private Vector3 _dragStartPos;
    private Quaternion _dragStartRot;
    private Vector3 _dragStartScale;
    private Vector2 _dragStartMouse;
    private Vector2 _dragAxisScreenDir;
    private f32 _dragPixelsPerUnit = 100f;

    public bool IsDragging => _activeAxis >= 0;

    /// <summary>
    /// Draws the gizmo at <paramref name="position"/> and handles interactive dragging when <paramref name="readOnly"/>
    /// is false. Returns true if the transform changed this frame.
    /// </summary>
    public bool DrawAndInteract(Vector2 imageMin, Vector2 imageSize, in CameraView view,
        ref Vector3 position, ref Quaternion rotation, ref Vector3 scale, bool readOnly,
        out bool dragStarted, out bool dragEnded)
    {
        dragStarted = false;
        dragEnded = false;

        if (!Project(position, view.ViewProjectionMatrix, imageMin, imageSize, out var originScreen))
            return false;

        var draw = ImGui.GetWindowDrawList();
        var dist = MathF.Max(0.5f, Vector3.Distance(view.Position, position));
        var axisLen = dist * 0.16f;

        var rotBasis = Space == GizmoSpace.Local ? rotation : Quaternion.Identity;
        ReadOnlySpan<Vector3> axes =
        [
            Vector3.Transform(Vector3.UnitX, rotBasis),
            Vector3.Transform(Vector3.UnitY, rotBasis),
            Vector3.Transform(Vector3.UnitZ, rotBasis),
        ];
        ReadOnlySpan<u32> colors =
        [
            ImGui.ColorConvertFloat4ToU32(new Vector4(0.95f, 0.25f, 0.25f, 1f)),
            ImGui.ColorConvertFloat4ToU32(new Vector4(0.25f, 0.90f, 0.30f, 1f)),
            ImGui.ColorConvertFloat4ToU32(new Vector4(0.25f, 0.55f, 0.98f, 1f)),
        ];
        var highlightColor = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 0.92f, 0.25f, 1f));
        ReadOnlySpan<string> labels = ["X", "Y", "Z"];

        var mouse = ImGui.GetMousePos();
        var hoveredAxis = -1;
        var bestDist = 14f;
        Span<Vector2> tips = stackalloc Vector2[3];
        Span<bool> valid = stackalloc bool[3];

        for (var i = 0; i < 3; i++)
        {
            valid[i] = Project(position + axes[i] * axisLen, view.ViewProjectionMatrix, imageMin, imageSize, out tips[i]);
            if (!valid[i]) continue;

            if (!readOnly && _activeAxis < 0)
            {
                var d = DistanceToSegment(mouse, originScreen, tips[i]);
                if (d < bestDist)
                {
                    bestDist = d;
                    hoveredAxis = i;
                }
            }
        }

        for (var i = 0; i < 3; i++)
        {
            if (!valid[i]) continue;
            var isHot = _activeAxis == i || (_activeAxis < 0 && hoveredAxis == i);
            var col = isHot ? highlightColor : colors[i];
            var thickness = isHot ? 3.5f : 2.2f;
            draw.AddLine(originScreen, tips[i], col, thickness);

            if (Mode == GizmoMode.Scale)
                draw.AddRectFilled(tips[i] - new Vector2(4), tips[i] + new Vector2(4), col);
            else if (Mode == GizmoMode.Rotate)
                draw.AddCircle(tips[i], 5.5f, col, 12, thickness);
            else
                draw.AddCircleFilled(tips[i], isHot ? 5f : 3.5f, col);

            draw.AddText(tips[i] + new Vector2(6, -6), col, labels[i]);
        }

        draw.AddCircleFilled(originScreen, 4f, ImGui.ColorConvertFloat4ToU32(new Vector4(1, 1, 1, 0.9f)));

        if (readOnly)
        {
            _activeAxis = -1;
            return false;
        }

        if (_activeAxis < 0 && hoveredAxis >= 0 && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            _activeAxis = hoveredAxis;
            _dragStartPos = position;
            _dragStartRot = rotation;
            _dragStartScale = scale;
            _dragStartMouse = mouse;
            var seg = tips[hoveredAxis] - originScreen;
            var segLen = MathF.Max(1f, seg.Length());
            _dragAxisScreenDir = seg / segLen;
            _dragPixelsPerUnit = segLen / axisLen;
            dragStarted = true;
            return false;
        }

        if (_activeAxis >= 0)
        {
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _activeAxis = -1;
                dragEnded = true;
                return false;
            }

            var deltaPixels = Vector2.Dot(mouse - _dragStartMouse, _dragAxisScreenDir);
            var deltaUnits = deltaPixels / MathF.Max(1f, _dragPixelsPerUnit);
            var axis = axes[_activeAxis];

            switch (Mode)
            {
                case GizmoMode.Translate:
                    if (Snap && TranslateSnap > 0)
                        deltaUnits = MathF.Round(deltaUnits / TranslateSnap) * TranslateSnap;
                    position = _dragStartPos + axis * deltaUnits;
                    return true;

                case GizmoMode.Rotate:
                    var radians = deltaPixels * 0.01f;
                    if (Snap && RotateSnapDegrees > 0)
                    {
                        var step = RotateSnapDegrees * (MathF.PI / 180f);
                        radians = MathF.Round(radians / step) * step;
                    }

                    rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(axis, radians) * _dragStartRot);
                    return true;

                case GizmoMode.Scale:
                    var factor = 1f + deltaUnits;
                    if (Snap && ScaleSnap > 0)
                        factor = MathF.Round(factor / ScaleSnap) * ScaleSnap;
                    factor = MathF.Max(0.05f, factor);
                    var nextScale = _dragStartScale;
                    if (_activeAxis == 0) nextScale.X *= factor;
                    else if (_activeAxis == 1) nextScale.Y *= factor;
                    else nextScale.Z *= factor;
                    scale = nextScale;
                    return true;
            }
        }

        return false;
    }

    private static bool Project(Vector3 world, Matrix4x4 viewProj, Vector2 min, Vector2 size, out Vector2 screen)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), viewProj);
        if (clip.W <= 1e-4f)
        {
            screen = default;
            return false;
        }

        var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
        screen = new Vector2(
            min.X + (ndc.X * 0.5f + 0.5f) * size.X,
            min.Y + (0.5f - ndc.Y * 0.5f) * size.Y);
        return true;
    }

    private static f32 DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        var lenSq = ab.LengthSquared();
        if (lenSq < 1e-4f) return Vector2.Distance(p, a);
        var t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }
}
