using Engine.Editor.Workspace;
using Engine.Client.Renderer;
using Engine.Common.Core.Assets;
using Hexa.NET.ImGui;

namespace Engine.Editor.Documents;

/// <summary>
/// Plays documents in their shadow worlds. Whoever changes a document's entities calls <see cref="Stop"/> first and, if
/// it played, makes them all anew, so nothing that happened while playing ends up in the document.
/// </summary>
internal sealed class PlayMode(ILogger logger)
{
    private readonly Dictionary<RenderWorld, Session> _sessions = [];

    /// <summary>Whether the world plays, or is about to.</summary>
    public bool IsActive(RenderWorld world) => _sessions.ContainsKey(world);

    /// <summary>Null until its colliders are there.</summary>
    public PlaySession? SessionOf(RenderWorld world) => _sessions.GetValueOrDefault(world)?.Playing;

    /// <param name="colliders">Loads what bodies collide with; null for a flat ground.</param>
    public void Start(RenderWorld world, Func<CancellationToken, Task<LevelColliderSet>>? colliders)
    {
        if (IsActive(world)) return;
        var session = _sessions[world] = new Session();
        if (colliders is null) session.Playing = new PlaySession(world, null, logger);
        else session.Colliders = Task.Run(() => colliders(session.Cancel.Token));
    }

    /// <returns>Whether it was active.</returns>
    public bool Stop(RenderWorld world)
    {
        if (!_sessions.Remove(world, out var session)) return false;
        session.Cancel.Cancel();
        session.Playing?.Dispose();
        return true;
    }

    /// <summary>Goes on with the world that is shown; the others wait.</summary>
    public void Update(RenderWorld shown, f32 deltaTime)
    {
        if (!_sessions.TryGetValue(shown, out var session)) return;
        if (session.Playing is null && session.Colliders is { IsCompleted: true } colliders)
        {
            LevelColliderSet? level = null;
            if (colliders.IsCompletedSuccessfully) level = colliders.Result;
            else logger.LogWarning(colliders.Exception, "{World} plays on a flat ground: its collision could not be loaded", shown.Name);
            session.Playing = new PlaySession(shown, level, logger);
        }

        session.Playing?.Update(deltaTime);
    }

    /// <summary>The buttons for a world that may play.</summary>
    /// <returns>What was asked for.</returns>
    public Request DrawButtons(RenderWorld world)
    {
        if (!_sessions.TryGetValue(world, out var session))
        {
            var play = ImGui.SmallButton("Play");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Lets time pass in here: physics, wind, spinning. Stop puts everything back.\nWhile playing: G walks. " +
                                 GravityGun.Help);
            return play ? Request.Start : Request.None;
        }

        var stop = ImGui.SmallButton("Stop");
        if (session.Playing is not { } playing)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("Loading collision...");
            return stop ? Request.Stop : Request.None;
        }

        ImGui.SameLine();
        if (ImGui.SmallButton(playing.Paused ? "Go on" : "Pause")) playing.Paused = !playing.Paused;
        ImGui.SameLine();
        ImGui.TextDisabled($"{playing.Time:F1} s, {playing.Counts.Awake} bodies moving");
        return stop ? Request.Stop : Request.None;
    }

    public enum Request
    {
        None,
        Start,
        Stop,
    }

    private sealed class Session
    {
        public readonly CancellationTokenSource Cancel = new();
        public Task<LevelColliderSet>? Colliders;
        public PlaySession? Playing;
    }
}
