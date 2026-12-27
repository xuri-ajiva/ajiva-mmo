using System.Numerics;
using Engine.Client.Desktop.Platform;
using Engine.Client.Core.Game;
using Engine.Client.Renderer.Renderers;
using Engine.Common.Core.Systems;
using Hexa.NET.ImGui;

namespace AimArena.Client;

/// <summary>Crosshair, ammunition, scores and who broke what, over the scene. Plays the effects' particles as well.</summary>
public sealed class ArenaHud(ArenaPlay play, ArenaEffects effects, Instanced3dDeferredRenderer renderer, PlayerCamera camera) : IViewportOverlay
{
    private static readonly u32 White = Color(1, 1, 1, 0.95f), Dim = Color(1, 1, 1, 0.6f), Shade = Color(0, 0, 0, 0.45f),
        Gold = Color(1, 0.8f, 0.3f, 1), Red = Color(1, 0.3f, 0.25f, 1);

    private readonly List<ArenaEffects.Burst> _bursts = [];

    public void Draw(UpdateInfo info, Vector2 imageMin, Vector2 imageSize)
    {
        effects.TakeBursts(_bursts);
        // The editor shows other worlds than the game's as well.
        if (!renderer.ActiveWorld.IsLive) _bursts.Clear();
        foreach (var burst in _bursts) renderer.Particles.Burst(burst.Effect, burst.At, burst.Direction, burst.Scale);
        _bursts.Clear();

        var status = play.Status;
        if (status.You == 0 || !renderer.ActiveWorld.IsLive) return;
        var draw = ImGui.GetWindowDrawList();
        var line = ImGui.GetTextLineHeightWithSpacing();
        if (camera.IsFirstPerson)
        {
            DrawCrosshair(draw, imageMin + imageSize / 2);
            DrawWeapon(draw, status, imageMin + imageSize - new Vector2(220, line * 4), line);
        }

        DrawScores(draw, status, imageMin + new Vector2(imageSize.X - 220, 16), line);

        var at = imageMin + new Vector2(imageSize.X / 2 + 40, imageSize.Y / 2 - line);
        foreach (var message in effects.Messages.Reverse().Take(5))
        {
            draw.AddText(at, message.Own ? Gold : Dim, message.Text);
            at.Y -= line;
        }
    }

    private void DrawCrosshair(ImDrawListPtr draw, Vector2 center)
    {
        foreach (var direction in (ReadOnlySpan<Vector2>)[new(1, 0), new(-1, 0), new(0, 1), new(0, -1)])
            draw.AddLine(center + direction * 4, center + direction * 11, White, 2);
        if (!effects.ShowsHit) return;
        foreach (var direction in (ReadOnlySpan<Vector2>)[new(1, 1), new(-1, 1), new(1, -1), new(-1, -1)])
            draw.AddLine(center + direction * 5, center + direction * 12, Red, 2);
    }

    private static void DrawWeapon(ImDrawListPtr draw, ArenaStatus status, Vector2 at, f32 line)
    {
        draw.AddRectFilled(at - new Vector2(12, 8), at + new Vector2(200, line * 2 + 8), Shade, 6);
        draw.AddText(at, White, status.Weapon.ToString());
        draw.AddText(at + new Vector2(0, line), status.Ammo == 0 ? Red : White,
            status.Ammo == 0 ? "Empty: step on a plate" : $"{status.Ammo} / {WeaponStats.Of(status.Weapon).Ammo}");
    }

    private static void DrawScores(ImDrawListPtr draw, ArenaStatus status, Vector2 at, f32 line)
    {
        draw.AddRectFilled(at - new Vector2(12, 8), at + new Vector2(200, line * status.Scores.Length + 8), Shade, 6);
        foreach (var score in status.Scores)
        {
            var color = score.Player == status.You ? Gold : White;
            draw.AddText(at, color, score.Player == status.You ? "You" : $"Player {score.Player}");
            draw.AddText(at + new Vector2(90, 0), color, $"{score.Points}");
            draw.AddText(at + new Vector2(140, 0), Dim, $"{score.Broken} hit");
            at.Y += line;
        }
    }

    /// <summary>As ImGui packs colours: red in the lowest byte.</summary>
    private static u32 Color(f32 r, f32 g, f32 b, f32 a) =>
        (u32)(r * 255) | (u32)(g * 255) << 8 | (u32)(b * 255) << 16 | (u32)(a * 255) << 24;
}
