using System.Numerics;
using Engine.Interception;

namespace Engine.Common.Core.Assets;

/// <summary>What <see cref="LevelStreaming"/> decides for. Called while it runs, from its caller's thread.</summary>
public interface IStreamedLevelHost
{
    /// <summary>Someone came near: load it, and tell <see cref="LevelStreaming.SetInner"/> what it streams itself.</summary>
    void Load(StreamedLevel level);

    /// <summary>It is far away, or no longer part of the world. Those inside it went before.</summary>
    void Unload(StreamedLevel level);
}

/// <summary>
/// Decides which streamed levels should be there around a viewer. One is loaded within its
/// <see cref="StreamedLevel.LoadDistance"/> and kept up to its <see cref="StreamedLevel.UnloadDistance"/>, so that
/// walking along the edge doesn't load it over and over. Levels inside a streamed level are known only once that has
/// been read.
/// </summary>
/// <remarks>Not thread-safe.</remarks>
[ExcludeFromInterception]
public sealed class LevelStreaming(IStreamedLevelHost host)
{
    private sealed class Node(StreamedLevel level)
    {
        public StreamedLevel Level { get; } = level;
        public bool Loaded { get; set; }
        public List<Node> Inner { get; } = [];
    }

    private readonly List<Node> _nodes = [];
    private readonly Dictionary<StreamedLevel, Node> _known = [];

    /// <summary>Loaded levels, or those being loaded.</summary>
    public i32 LoadedCount { get; private set; }

    /// <summary>What the level that the world was started with streams. Those it streamed before stay as they are.</summary>
    public void SetOuter(IReadOnlyList<StreamedLevel> levels) => Set(_nodes, levels);

    /// <summary>What a loaded streamed level streams itself. Ignored if it has been unloaded in the meantime.</summary>
    public void SetInner(StreamedLevel outer, IReadOnlyList<StreamedLevel> levels)
    {
        if (_known.TryGetValue(outer, out var node) && node.Loaded) Set(node.Inner, levels);
    }

    /// <param name="reach">Loads levels at least this near, whatever their own distance; for one who needs them earlier.</param>
    public void Update(Vector3 viewer, f32 reach = 0) => Update(_nodes, viewer, reach);

    private void Update(List<Node> nodes, Vector3 viewer, f32 reach)
    {
        foreach (var node in nodes)
        {
            var distance = node.Level.DistanceTo(viewer);
            if (!node.Loaded && distance <= Math.Max(node.Level.LoadDistance, reach))
            {
                node.Loaded = true;
                LoadedCount++;
                host.Load(node.Level);
            }
            else if (node.Loaded && distance > Math.Max(node.Level.UnloadDistance, reach * 1.1f))
            {
                Unload(node);
            }

            Update(node.Inner, viewer, reach);
        }
    }

    private void Set(List<Node> nodes, IReadOnlyList<StreamedLevel> levels)
    {
        var wanted = levels.ToHashSet();
        for (var i = nodes.Count - 1; i >= 0; i--)
        {
            if (wanted.Contains(nodes[i].Level)) continue;
            Unload(nodes[i]);
            _known.Remove(nodes[i].Level);
            nodes.RemoveAt(i);
        }

        foreach (var level in wanted)
        {
            if (_known.ContainsKey(level)) continue;
            var node = new Node(level);
            _known.Add(level, node);
            nodes.Add(node);
        }
    }

    private void Unload(Node node)
    {
        Set(node.Inner, []);
        if (!node.Loaded) return;
        node.Loaded = false;
        LoadedCount--;
        host.Unload(node.Level);
    }
}
