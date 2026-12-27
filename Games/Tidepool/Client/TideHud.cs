using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Engine.Client.Desktop.Platform;
using Engine.Client.Core.Game;
using Engine.Client.Renderer.PbrRenderer;
using Engine.Client.Renderer.Renderers;
using Engine.Common.Core.Systems;
using Hexa.NET.ImGui;

namespace Tidepool.Client;

/// <summary>Over the scene: names and lines, what the player has, the map, the fight, and the fish house's trade.</summary>
public sealed class TideHud(TidePlay play, Instanced3dDeferredRenderer renderer, PlayerCamera camera) : IViewportOverlay
{
    /// <summary>The mouse points at the water, which is this high in the level.</summary>
    private const f32 WaterLevel = -0.3f;

    /// <summary>Not so many that nobody can read them, in metres.</summary>
    private const f32 NamesWithin = 40;

    private const ImGuiWindowFlags Panel = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoMove |
        ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav;

    private static readonly u32 White = Color(1, 1, 1, 0.95f), Dim = Color(1, 1, 1, 0.65f), Shade = Color(0, 0, 0, 0.5f),
        Gold = Color(1, 0.8f, 0.3f, 1), Red = Color(1, 0.35f, 0.3f, 1), Green = Color(0.4f, 0.95f, 0.5f, 1), Line = Color(1, 1, 1, 0.45f);

    private static readonly u32[] Waters = [Color(0.1f, 0.5f, 0.5f, 0.8f), Color(0.05f, 0.27f, 0.45f, 0.8f), Color(0.03f, 0.12f, 0.27f, 0.8f)];
    private static readonly u32 Land = Color(0.35f, 0.42f, 0.2f, 0.85f);

    private bool _writes, _startsToWrite;
    private string _text = "";

    public void Draw(UpdateInfo info, Vector2 imageMin, Vector2 imageSize)
    {
        if (!renderer.ActiveWorld.IsLive) return;
        using var sync = play.Sync.EnterScope();
        var draw = ImGui.GetWindowDrawList();
        var line = ImGui.GetTextLineHeightWithSpacing();
        if (play.You == 0)
        {
            Centered(draw, imageMin + imageSize / 2, White, "Waiting for the server");
            return;
        }

        var view = camera.Views.Shown;
        // Over the scene itself, not over a panel. Pressed, the button makes the scene's own canvas the active item.
        var points = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        TakeInput(view, points, (ImGui.GetMousePos() - imageMin) / imageSize);

        DrawAnglers(draw, view, imageMin, imageSize, line);
        DrawGoods(draw, imageMin + new Vector2(16, 16), line);
        DrawMap(draw, imageMin + new Vector2(imageSize.X - 236, 16));
        DrawNews(draw, imageMin + new Vector2(16, imageSize.Y - 16 - line), line);
        DrawHint(draw, imageMin + new Vector2(imageSize.X / 2, imageSize.Y - 3 * line));
        if (play.Fight is { } fight) DrawFight(draw, fight, imageMin + new Vector2(imageSize.X / 2 + 120, imageSize.Y / 2 - 150));
        else if (play.Activity == Activity.Biting) DrawBite(draw, imageMin + new Vector2(imageSize.X / 2, imageSize.Y * 0.3f));
        if (play.Cards.Length > 0) ShowCards(imageMin + imageSize / 2);
        else if (play.IsInTown) ShowTrade(imageMin + new Vector2(imageSize.X - 16, 252));
        if (_writes) ShowWriting(imageMin + new Vector2(16, imageSize.Y - 11 * line));
    }

    private void TakeInput(in CameraView view, bool points, Vector2 mouse)
    {
        var io = ImGui.GetIO();
        var keys = !io.WantTextInput && !_writes && camera.Detached == DetachedCamera.None;
        play.Pulls = points && ImGui.IsMouseDown(ImGuiMouseButton.Left) || keys && ImGui.IsKeyDown(ImGuiKey.Space);
        if (points && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            if (play.Activity != Activity.Idle) play.Do(player => player.Hook());
            else if (WaterAt(view, mouse) is { } at) play.Do(player => player.Cast(at));
        }

        if (!keys) return;
        if (ImGui.IsKeyPressed(ImGuiKey.Space, false)) play.Do(player => player.Hook());
        if (ImGui.IsKeyPressed(ImGuiKey.B, false)) play.Do(player => player.Board());
        if (ImGui.IsKeyPressed(ImGuiKey.E, false)) play.Do(player => player.Use());
        if (ImGui.IsKeyPressed(ImGuiKey.Enter, false)) (_writes, _startsToWrite, _text) = (true, true, "");
    }

    /// <param name="mouse">Of the picture's size.</param>
    private static Vector2? WaterAt(in CameraView view, Vector2 mouse)
    {
        var (forward, right, up) = view.Rays;
        var ray = forward + right * (mouse.X * 2 - 1) + up * (1 - mouse.Y * 2);
        if (ray.Y > -1e-4f) return null;
        return TideWorld.FromWorld(view.Position + ray * ((WaterLevel - view.Position.Y) / ray.Y));
    }

    private void DrawAnglers(ImDrawListPtr draw, in CameraView view, Vector2 imageMin, Vector2 imageSize, f32 line)
    {
        var matrix = view.ViewProjectionMatrix;
        var own = TideWorld.ToWorld(play.At);
        foreach (var angler in play.Shown)
        {
            if (angler.Line is var (tip, bobber))
            {
                var isBiting = angler.Activity is Activity.Biting or Activity.Fighting;
                var bob = bobber + new Vector3(0, isBiting ? 0.25f * (f32)Math.Sin(play.Seconds * 14) : 0.05f * (f32)Math.Sin(play.Seconds * 3), 0);
                if (Project(tip) is { } from && Project(bob) is { } to)
                {
                    draw.AddLine(from, to, Line, 1);
                    draw.AddCircleFilled(to, 4, isBiting ? Red : White);
                }
            }

            if (Vector3.Distance(own, angler.At) > NamesWithin) continue;
            if (Project(angler.At + new Vector3(0, Props.HeightOf(angler.Craft), 0)) is not { } at) continue;
            if (!angler.IsOwn && play.NameOf(angler.Id) is { } name) Centered(draw, at, Dim, name);
            if (play.SaidBy(angler.Id) is { } said) Centered(draw, at - new Vector2(0, line), White, said);
        }

        Vector2? Project(Vector3 point)
        {
            var clip = Vector4.Transform(point, matrix);
            return clip.W <= 0.01f ? null : imageMin + new Vector2(clip.X / clip.W + 1, 1 - clip.Y / clip.W) / 2 * imageSize;
        }
    }

    private void DrawGoods(ImDrawListPtr draw, Vector2 at, f32 line)
    {
        var (goods, data) = (play.Goods, GameData.Instance);
        var place = Coast.IsLand(play.At.X, play.At.Y) ? "Land" : data.Zones[(i32)Coast.ZoneAt(play.At.X, play.At.Y)].Name;
        draw.AddRectFilled(at, at + new Vector2(230, line * 5 + 12), Shade, 6);
        at += new Vector2(10, 6);
        draw.AddText(at, White, play.Name);
        draw.AddText(at + new Vector2(0, line), Gold, TideNews.Money(goods.Cents));
        draw.AddText(at + new Vector2(0, line * 2), White, $"{(play.Craft == Craft.Skiff ? "Skiff" : play.Craft == Craft.Foot ? "On foot" : data.Boats[(i32)play.Craft - 1].Name)}, {place}");
        var capacity = data.Boats[goods.Boat].Cooler;
        draw.AddText(at + new Vector2(0, line * 3), goods.Cooler.Length >= capacity ? Red : White,
            $"Cooler {goods.Cooler.Length} / {capacity}, {TideNews.Money(goods.Cooler.Sum(fish => fish.Cents))}");
        draw.AddText(at + new Vector2(0, line * 4), Dim, $"{BitOperations.PopCount(goods.Species)} of {data.Species.Count} species");
    }

    private void DrawMap(ImDrawListPtr draw, Vector2 at)
    {
        const f32 size = 220, scale = size / TideWorld.Size;
        const i32 strips = 55;
        draw.PushClipRect(at, at + new Vector2(size), true);
        for (var strip = 0; strip < strips; strip++)
        {
            var (top, bottom) = (at.Y + strip * size / strips, at.Y + (strip + 1) * size / strips);
            var coast = (f32)Coast.XAt((strip + 0.5f) * TideWorld.Size / strips);
            Band(0, coast, Land);
            Band(coast, coast + (f32)Coast.ShoreWidth, Waters[0]);
            Band(coast + (f32)Coast.ShoreWidth, (f32)Coast.OffshoreX, Waters[1]);
            Band((f32)Coast.OffshoreX, TideWorld.Size, Waters[2]);

            void Band(f32 from, f32 to, u32 color) =>
                draw.AddRectFilled(new Vector2(at.X + from * scale, top), new Vector2(at.X + to * scale, bottom), color);
        }

        const f32 cell = size / Overview.Cells;
        for (var i = 0; i < play.Map.Players.Length; i++)
        {
            if (play.Map.Players[i] == 0) continue;
            var corner = at + new Vector2(i % Overview.Cells, i / Overview.Cells) * cell;
            draw.AddRectFilled(corner, corner + new Vector2(cell), Color(1, 0.9f, 0.5f, Math.Min(0.15f + play.Map.Players[i] / 40f, 0.85f)));
        }

        for (var town = 0; town < Coast.Towns; town++) draw.AddCircleFilled(at + Coast.HouseOf(town) * scale, 2.5f, White);
        foreach (var frenzy in play.Map.Frenzies) draw.AddCircle(at + frenzy.At * scale, Math.Max(frenzy.Radius * scale, 4), Gold, 0, 2);
        draw.AddCircleFilled(at + play.At * scale, 4, Red);
        draw.PopClipRect();
        draw.AddRect(at, at + new Vector2(size), Shade, 0, 0, 2);
    }

    private void DrawNews(ImDrawListPtr draw, Vector2 at, f32 line)
    {
        foreach (var (text, tone, left) in play.News.Lines)
        {
            var color = tone switch { Tone.Good => Green, Tone.Great => Gold, Tone.Bad => Red, _ => White };
            var fade = (u32)(Math.Clamp(left * 4, 0, 1) * 255);
            draw.AddText(at + Vector2.One, fade << 24, text);
            draw.AddText(at, (color & 0xFFFFFF) | fade << 24, text);
            at.Y -= line;
        }
    }

    private void DrawHint(ImDrawListPtr draw, Vector2 at)
    {
        var isAtDock = Coast.IsOnDock(play.At.X, play.At.Y);
        var hint = play.Activity switch
        {
            Activity.Waiting => "Wait for a bite",
            Activity.Biting => "Click or Space!",
            Activity.Fighting => "Hold the button or Space to raise the bar; keep the fish in it",
            _ when isAtDock => play.Craft == Craft.Foot ? "B: into the boat" : "B: ashore, and sell the catch",
            _ => "Click the water to cast   WASD: go   E: crab trap   Enter: say   Right button: turn",
        };
        Centered(draw, at, Dim, hint);
    }

    private void DrawBite(ImDrawListPtr draw, Vector2 at)
    {
        var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), play.BiteEnds).TotalSeconds;
        draw.AddRectFilled(at - new Vector2(90, 20), at + new Vector2(90, 24), Shade, 8);
        Centered(draw, at, Red, "A bite: pull!");
        draw.AddRectFilled(at + new Vector2(-80, 16), at + new Vector2(-80 + 160 * (f32)Math.Clamp(left / 1.5, 0, 1), 19), Red);
    }

    private static void DrawFight(ImDrawListPtr draw, Fight fight, Vector2 at)
    {
        const f32 height = 300, width = 34;
        draw.AddRectFilled(at - new Vector2(10), at + new Vector2(width + 34, height + 10), Shade, 6);
        draw.AddRectFilled(at, at + new Vector2(width, height), Waters[1], 4);
        f32 Y(f64 value) => at.Y + height * (f32)(1 - value);
        draw.AddRectFilled(new Vector2(at.X, Y(fight.Bar + fight.BarHeight)), new Vector2(at.X + width, Y(fight.Bar)), fight.IsInside ? Green : Dim, 4);
        var fish = new Vector2(at.X + width / 2, Y(fight.Fish));
        draw.AddCircleFilled(fish, 8, Gold);
        draw.AddTriangleFilled(fish + new Vector2(6, 0), fish + new Vector2(15, -6), fish + new Vector2(15, 6), Gold);
        draw.AddRectFilled(at + new Vector2(width + 10, 0), at + new Vector2(width + 20, height), Shade);
        draw.AddRectFilled(new Vector2(at.X + width + 10, Y(Math.Clamp(fight.Progress, 0, 1))), at + new Vector2(width + 20, height),
            fight.Progress < 0.2 ? Red : Green);
    }

    private void ShowTrade(Vector2 topRight)
    {
        ImGui.SetNextWindowPos(topRight, ImGuiCond.Always, new Vector2(1, 0));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 8));
        if (ImGui.Begin("##FishHouse", Panel))
        {
            var (goods, data) = (play.Goods, GameData.Instance);
            ImGui.Text("Fish house");
            Offer($"Sell {goods.Cooler.Length} fish for {TideNews.Money(goods.Cooler.Sum(fish => fish.Cents))}", goods.Cooler.Length > 0, player => player.Sell());
            ImGui.Separator();
            foreach (var boat in data.Boats.Skip(1))
            {
                var isNext = boat.Level == goods.Boat + 1;
                Offer(boat.Level <= goods.Boat ? $"{boat.Name}: yours" : $"{boat.Name}, room for {boat.Cooler}: {TideNews.Money(boat.Price * 100)}",
                    isNext && goods.Cents >= boat.Price * 100, player => player.BuyBoat(boat.Level));
            }

            ImGui.Separator();
            foreach (var box in data.Boxes)
            {
                var count = goods.Boxes[box.Tier];
                var price = FishRules.PriceOf(box, count.Bought);
                var isSoldOut = box.MaxBought is { } most && count.Bought >= most;
                Offer(isSoldOut ? $"{box.Name}: sold out" : $"{box.Name}: {TideNews.Money(price)}", !isSoldOut && goods.Boat >= box.BoatLevel && goods.Cents >= price,
                    player => player.OpenBox(box.Tier));
                if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) continue;
                var (rare, epic, legendary) = FishRules.OddsOf(box, count.SinceEpic, count.SinceLegendary);
                ImGui.BeginTooltip();
                ImGui.TextUnformatted($"Rare {Percent(rare)}, epic {Percent(epic)}, legendary {Percent(legendary)}");
                if (goods.Boat < box.BoatLevel) ImGui.TextUnformatted($"Needs a {data.Boats[box.BoatLevel].Name}");
                ImGui.EndTooltip();
            }

            ImGui.Separator();
            // Unformatted: a % would be the start of a placeholder.
            foreach (var stat in data.Stats)
                ImGui.TextUnformatted($"{stat.Name} +{Percent(FishRules.Effect((StatId)stat.Id, goods.Stats[stat.Id]))}");
        }

        ImGui.End();
        ImGui.PopStyleVar();
    }

    private static string Percent(f64 share) => string.Create(CultureInfo.InvariantCulture, $"{share * 100:0.#}%");

    private void Offer(string text, bool canDo, Action<TidePlay> what)
    {
        ImGui.BeginDisabled(!canDo);
        if (ImGui.Button(text, new Vector2(270, 0))) play.Do(what);
        ImGui.EndDisabled();
    }

    private void ShowCards(Vector2 middle)
    {
        ImGui.SetNextWindowPos(middle, ImGuiCond.Always, new Vector2(0.5f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12, 10));
        if (ImGui.Begin("##Cards", Panel))
        {
            ImGui.Text("Take one");
            for (var i = 0; i < play.Cards.Length; i++)
            {
                var (index, card) = (i, play.Cards[i]);
                var color = Convert.ToInt32(GameData.Instance.Rarities[card.Rarity].Color[1..], 16);
                ImGui.PushStyleColor(ImGuiCol.Button, Color((color >> 16) / 400f, (color >> 8 & 255) / 400f, (color & 255) / 400f, 1));
                if (ImGui.Button($"{TideNews.NameOf(card)}\n{GameData.Instance.Stats[(i32)card.Stat].Description}##{i}", new Vector2(380, 48)))
                    play.Do(player => player.Pick(index));
                ImGui.PopStyleColor();
            }
        }

        ImGui.End();
        ImGui.PopStyleVar();
    }

    private void ShowWriting(Vector2 at)
    {
        ImGui.SetNextWindowPos(at);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8, 6));
        if (ImGui.Begin("##Say", Panel))
        {
            if (_startsToWrite) ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(360);
            var isDone = ImGui.InputText("##text", ref _text, 120, ImGuiInputTextFlags.EnterReturnsTrue);
            if (isDone && _text.Trim() is { Length: > 0 } text) play.Do(player => player.Say(text));
            if (isDone || !_startsToWrite && !ImGui.IsItemActive()) _writes = false;
            // It becomes active in the frame after it got the focus.
            _startsToWrite = _startsToWrite && !ImGui.IsItemActive();
        }

        ImGui.End();
        ImGui.PopStyleVar();
    }

    private static void Centered(ImDrawListPtr draw, Vector2 at, u32 color, string text)
    {
        at -= ImGui.CalcTextSize(text) / 2;
        draw.AddText(at + Vector2.One, Color(0, 0, 0, 0.8f), text);
        draw.AddText(at, color, text);
    }

    /// <summary>As ImGui packs colours: red in the lowest byte.</summary>
    private static u32 Color(f32 r, f32 g, f32 b, f32 a) =>
        (u32)(r * 255) | (u32)(g * 255) << 8 | (u32)(b * 255) << 16 | (u32)(a * 255) << 24;
}
