using System.Numerics;
using System.Runtime.InteropServices;
using Client.Renderer.Culling;
using Interception;

namespace Client.Renderer.Shadows;

/// <summary>Shadow maps of one size, each a cube of six faces.</summary>
/// <param name="FaceSize">Texels per side of a face.</param>
/// <param name="Count">How many lights can have one.</param>
public readonly record struct ShadowMapClass(u32 FaceSize, i32 Count);

/// <param name="Classes">The maps there are, largest first.</param>
/// <param name="FacesPerFrame">The most cube faces drawn per frame, whatever happens in the scene.</param>
/// <param name="FadeSeconds">How long a light takes to come on once its map is drawn, and a shadow to come and go.</param>
/// <param name="LeastPixels">Lights whose reach looks smaller than this on screen get no map.</param>
public sealed record LightShadowSettings(
    IReadOnlyList<ShadowMapClass> Classes,
    i32 FacesPerFrame = 24,
    f32 FadeSeconds = 0.3f,
    f32 LeastPixels = 24f)
{
    public LightShadowSettings() : this([new(512, 8), new(256, 32), new(128, 128)]) { }

    /// <summary>Maps for a number of lights: few large ones, more of the smaller, each size taking about as much memory.</summary>
    public static LightShadowSettings For(i32 lights)
    {
        var large = Math.Min((lights + 20) / 21, lights);
        var medium = Math.Min(large * 4, lights - large);
        return new LightShadowSettings([new(512, large), new(256, medium), new(128, lights - large - medium)]);
    }
}

/// <summary>A point light that could cast shadows.</summary>
/// <param name="Id">Unique among the lights of a frame and the same from frame to frame.</param>
/// <param name="Radius">How far its light reaches.</param>
public readonly record struct ShadowLight(u64 Id, Vector3 Position, f32 Radius);

/// <summary>Which map belongs to which light.</summary>
/// <param name="Class">Index into <see cref="LightShadowSettings.Classes"/>.</param>
/// <param name="Index">The map within its class.</param>
public readonly record struct ShadowMapSlot(i32 Class, i32 Index);

/// <summary>A map to draw this frame, all six faces, as seen from <paramref name="Light"/>.</summary>
public readonly record struct LightShadowDraw(ShadowMapSlot Slot, ShadowLight Light);

/// <summary>How to shade with a light's map.</summary>
/// <param name="DrawnFor">The light when its map was drawn: look the map up from there, not from where the light is.</param>
/// <param name="Strength">0 to 1: how much of the shadow to apply.</param>
public readonly record struct LightShadow(ShadowMapSlot Slot, ShadowLight DrawnFor, f32 Strength);

/// <summary>
/// Shares a fixed number of shadow maps among any number of point lights, and spreads drawing them over frames, so a
/// place with thousands of lights costs no more per frame than any other: its lights come on one after the other, those
/// that look largest first. Decides only; the caller draws <see cref="Draws"/>.
/// </summary>
/// <remarks>
/// A light keeps its map until another needs it, also while it is out of view, and the map is drawn again only when the
/// light or its casters move. A map is never taken from a visible light at once, but after its shadow has faded out. A
/// light that should have a larger or smaller map keeps the old one until the new one is drawn.
/// <para>
/// A light that is to get a map stays dark until it has one, so it never shines through a wall, unless it was already
/// shining without: then its shadow fades in. Lights too small for a map, or past the number of maps, shine without.
/// </para>
/// </remarks>
[ExcludeFromInterception] // Runs over every light each frame.
public sealed class LightShadowPool
{
    private const i32 FacesPerMap = 6;

    /// <summary>How much larger another light must look to take the place of one that has a map.</summary>
    private const f32 HolderAdvantage = 1.25f;

    private readonly LightShadowSettings _settings;
    private readonly Stack<i32>[] _free;
    // Scratch, per class: maps not yet promised to a light this frame, and maps fading out for a waiting light.
    private readonly i32[] _unclaimed, _leaving;
    private readonly i32 _mapCount;

    private readonly Dictionary<u64, Holder> _holders = [];
    private readonly PriorityQueue<i32, f32> _largest = new();
    private readonly List<Holder> _wanted = [];
    private readonly List<(f32 Priority, Holder Holder)> _stale = [];
    private readonly List<LightShadowDraw> _draws = [];
    private readonly List<u64> _gone = [];
    // Lights in view without a holder in the last frame, and in this one. They shine without a shadow.
    private HashSet<u64> _shone = [], _shining = [];
    private u32 _frame;

    public LightShadowPool(LightShadowSettings settings)
    {
        if (settings.Classes.Count == 0) throw new ArgumentException("There are no maps to share.", nameof(settings));
        if (settings.FacesPerFrame < FacesPerMap)
            throw new ArgumentException($"A map has {FacesPerMap} faces; fewer per frame would draw none.", nameof(settings));
        _settings = settings;
        _unclaimed = new i32[settings.Classes.Count];
        _leaving = new i32[settings.Classes.Count];
        _free = new Stack<i32>[settings.Classes.Count];
        for (var c = 0; c < _free.Length; c++)
        {
            if (c > 0 && settings.Classes[c].FaceSize >= settings.Classes[c - 1].FaceSize)
                throw new ArgumentException("The classes must go from large maps to small ones.", nameof(settings));
            _free[c] = new Stack<i32>(settings.Classes[c].Count);
            for (var i = settings.Classes[c].Count - 1; i >= 0; i--) _free[c].Push(i);
            _mapCount += settings.Classes[c].Count;
        }
    }

    /// <summary>The maps to draw before shading this frame.</summary>
    public ReadOnlySpan<LightShadowDraw> Draws => CollectionsMarshal.AsSpan(_draws);

    /// <summary>How many lights wait for their map to be drawn, or drawn again.</summary>
    public i32 Waiting { get; private set; }

    /// <summary>How bright the light is this frame, 0 to 1: 0 while it waits for its first map.</summary>
    public f32 Brightness(u64 lightId) => _holders.TryGetValue(lightId, out var holder) ? holder.Brightness : 1;

    /// <summary>Makes every map out of date, for a change to the scene as a whole.</summary>
    public void InvalidateAll()
    {
        foreach (var holder in _holders.Values) holder.Outdated = true;
    }

    /// <summary>Makes the maps out of date that something moved in.</summary>
    /// <param name="moved">Spheres around where things were and are: center and, in w, radius.</param>
    public void Invalidate(ReadOnlySpan<Vector4> moved)
    {
        if (moved.IsEmpty) return;
        foreach (var holder in _holders.Values)
        {
            if (holder.Outdated || holder.Drawn is not { } drawn) continue;
            foreach (ref readonly var sphere in moved)
            {
                var reach = drawn.Radius + sphere.W;
                if (Vector3.DistanceSquared(drawn.Position, new Vector3(sphere.X, sphere.Y, sphere.Z)) >= reach * reach)
                    continue;
                holder.Outdated = true;
                break;
            }
        }
    }

    /// <summary>The light's shadow this frame; false while it has none, and it shines through everything.</summary>
    public bool TryGet(u64 lightId, out LightShadow shadow)
    {
        if (_holders.TryGetValue(lightId, out var holder) && holder is { Map: { } map, Drawn: { } drawn })
        {
            shadow = new LightShadow(map, drawn, holder.Strength);
            return true;
        }

        shadow = default;
        return false;
    }

    /// <summary>Chooses this frame's shadows and fills <see cref="Draws"/>.</summary>
    /// <param name="lights">All lights that could cast shadows, in and out of view. One that is missing loses its map.</param>
    /// <param name="pixelsPerRadian">Screen height over the vertical field of view, for how large a light looks.</param>
    public void Update(ReadOnlySpan<ShadowLight> lights, in Frustum view, Vector3 cameraPosition, f32 pixelsPerRadian,
        f32 deltaTime)
    {
        _frame++;
        _draws.Clear();
        ChooseLights(lights, view, cameraPosition, pixelsPerRadian);
        ForgetGoneLights();
        AssignClasses();
        Fade(deltaTime);
        foreach (var holder in _wanted) FindMap(holder);
        DrawStaleMaps();
    }

    /// <summary>Puts the lights that look largest into <see cref="_wanted"/>, largest first, as many as there are maps.</summary>
    private void ChooseLights(ReadOnlySpan<ShadowLight> lights, in Frustum view, Vector3 cameraPosition, f32 pixelsPerRadian)
    {
        _largest.Clear();
        (_shone, _shining) = (_shining, _shone);
        _shining.Clear();
        for (var i = 0; i < lights.Length; i++)
        {
            ref readonly var light = ref lights[i];
            var known = _holders.TryGetValue(light.Id, out var holder);
            var reach = new Vector3(light.Radius);
            var visible = view.Intersects(light.Position - reach, light.Position + reach);
            if (known) (holder!.Light, holder.SeenAt, holder.Visible) = (light, _frame, visible);
            if (!visible) continue;
            if (!known) _shining.Add(light.Id);

            var pixels = Pixels(light, cameraPosition, pixelsPerRadian);
            if (pixels < _settings.LeastPixels) continue;
            var rank = known ? pixels * HolderAdvantage : pixels;
            if (_largest.Count < _mapCount) _largest.Enqueue(i, rank);
            else if (_largest.TryPeek(out _, out var least) && rank > least) _largest.EnqueueDequeue(i, rank);
        }

        _wanted.Clear();
        while (_largest.TryDequeue(out var i, out _))
        {
            ref readonly var light = ref lights[i];
            ref var holder = ref CollectionsMarshal.GetValueRefOrAddDefault(_holders, light.Id, out _);
            holder ??= new Holder { Brightness = _shone.Contains(light.Id) ? 1 : 0 };
            _shining.Remove(light.Id);
            if (holder.WantedAt != _frame - 1) holder.StaleSince = _frame;
            (holder.Light, holder.SeenAt, holder.Visible, holder.WantedAt) = (light, _frame, true, _frame);
            holder.Pixels = Pixels(light, cameraPosition, pixelsPerRadian);
            _wanted.Add(holder);
        }

        _wanted.Reverse();
    }

    /// <summary>The height on screen of everything the light reaches, at most that of 1 radian from inside it.</summary>
    private static f32 Pixels(in ShadowLight light, Vector3 cameraPosition, f32 pixelsPerRadian) =>
        pixelsPerRadian * light.Radius / MathF.Max(Vector3.Distance(light.Position, cameraPosition), light.Radius);

    private void ForgetGoneLights()
    {
        _gone.Clear();
        foreach (var (id, holder) in _holders)
        {
            if (holder.SeenAt == _frame && (holder.WantedAt == _frame || holder.Map is not null ||
                                            holder.NextMap is not null || (holder.Visible && holder.Brightness < 1)))
                continue;
            Release(ref holder.Map);
            Release(ref holder.NextMap);
            _gone.Add(id);
            // It shines on without a holder, so it must not go dark if it is wanted again.
            if (holder.SeenAt == _frame && holder.Visible) _shining.Add(id);
        }

        foreach (var id in _gone) _holders.Remove(id);
    }

    /// <summary>Gives every wanted light the class that fits its size on screen, or the nearest with a map left.</summary>
    private void AssignClasses()
    {
        for (var c = 0; c < _unclaimed.Length; c++) _unclaimed[c] = _settings.Classes[c].Count;
        foreach (var holder in _wanted)
        {
            var best = 0;
            if (holder.Map is { } map && Fits(map.Class, holder.Pixels, HolderAdvantage)) best = map.Class;
            else
                while (best + 1 < _unclaimed.Length && !Fits(best, holder.Pixels, 1)) best++;

            var c = best;
            while (c < _unclaimed.Length && _unclaimed[c] == 0) c++;
            if (c == _unclaimed.Length) c = Array.FindLastIndex(_unclaimed, best, count => count > 0);
            _unclaimed[c]--;
            holder.Class = c;
        }
    }

    /// <summary>Whether a class has about a texel per pixel, with some play so lights don't go back and forth.</summary>
    private bool Fits(i32 c, f32 pixels, f32 play) =>
        (c + 1 == _settings.Classes.Count || pixels * play > _settings.Classes[c + 1].FaceSize) &&
        (c == 0 || pixels <= _settings.Classes[c].FaceSize * play);

    private void Fade(f32 deltaTime)
    {
        Array.Clear(_leaving);
        var step = _settings.FadeSeconds > 0 ? deltaTime / _settings.FadeSeconds : 1;
        foreach (var holder in _holders.Values)
        {
            if (holder.Map is not { } map || holder.Drawn is null)
            {
                // Gave up waiting, so it shines without a shadow.
                if (holder.WantedAt != _frame) holder.Brightness = Math.Min(holder.Brightness + step, 1);
                continue;
            }

            holder.Brightness = Math.Min(holder.Brightness + step, 1);
            if (holder.Wants(map, _frame)) holder.Leaving = false;
            holder.Strength = Math.Clamp(holder.Strength + (holder.Leaving ? -step : step), 0, 1);
            if (!holder.Leaving) continue;
            if (holder.Strength > 0 && holder.Visible)
            {
                _leaving[map.Class]++;
                continue;
            }

            Release(ref holder.Map);
            holder.Drawn = null;
            (holder.Leaving, holder.Strength) = (false, 0);
        }
    }

    /// <summary>Gets <paramref name="holder"/> a map of its class: a free one, or one that has to be vacated first.</summary>
    private void FindMap(Holder holder)
    {
        if (holder.NextMap is { } next && next.Class != holder.Class) Release(ref holder.NextMap);
        if (holder.NextMap is not null || holder.Map?.Class == holder.Class) return;
        if (!_free[holder.Class].TryPop(out var index))
        {
            if (Vacate(holder.Class) is not { } vacated) return;
            index = vacated;
        }

        holder.NextMap = new ShadowMapSlot(holder.Class, index);
        holder.StaleSince = _frame;
    }

    /// <summary>
    /// Takes a map of class <paramref name="c"/> from a light out of view, or makes one in view give up its own, the
    /// one that looks smallest, unless one already does: null until that has faded out.
    /// </summary>
    private i32? Vacate(i32 c)
    {
        Holder? visible = null;
        foreach (var holder in _holders.Values)
        {
            // Reserved but not drawn: nobody sees it go.
            if (holder.NextMap is { } next && next.Class == c && !holder.Wants(next, _frame))
            {
                holder.NextMap = null;
                return next.Index;
            }

            if (holder.Map is not { } map || map.Class != c || holder.Wants(map, _frame)) continue;
            if (!holder.Visible)
            {
                holder.Map = null;
                holder.Drawn = null;
                (holder.Leaving, holder.Strength) = (false, 0);
                return map.Index;
            }

            if (!holder.Leaving && (visible is null || holder.Pixels < visible.Pixels)) visible = holder;
        }

        if (_leaving[c] > 0) _leaving[c]--;
        else visible?.Leaving = true;
        return null;
    }

    /// <summary>Spends the frame's faces on the maps that need drawing: large lights first, but waiting counts too.</summary>
    private void DrawStaleMaps()
    {
        _stale.Clear();
        foreach (var holder in _wanted)
        {
            if (holder.NextMap is null && (holder.Map is null || (holder.Drawn == holder.Light && !holder.Outdated)))
                holder.StaleSince = _frame;
            else _stale.Add((holder.Pixels * (1 + _frame - holder.StaleSince), holder));
        }

        _stale.Sort(static (a, b) => b.Priority.CompareTo(a.Priority));
        var count = Math.Min(_stale.Count, _settings.FacesPerFrame / FacesPerMap);
        for (var i = 0; i < count; i++)
        {
            var holder = _stale[i].Holder;
            if (holder.NextMap is { } next)
            {
                Release(ref holder.Map);
                (holder.Map, holder.NextMap, holder.Leaving) = (next, null, false);
            }

            // A light that was dark comes on with its whole shadow; one that shone gets it bit by bit.
            if (holder.Drawn is null) holder.Strength = holder.Brightness < 1 ? 1 : 0;
            (holder.Drawn, holder.Outdated) = (holder.Light, false);
            holder.StaleSince = _frame;
            _draws.Add(new LightShadowDraw(holder.Map!.Value, holder.Light));
        }

        Waiting = 0;
        foreach (var holder in _wanted)
            if (holder.NextMap is not null || holder.Map is null || holder.Outdated || holder.Drawn != holder.Light) Waiting++;
    }

    private void Release(ref ShadowMapSlot? slot)
    {
        if (slot is { } map) _free[map.Class].Push(map.Index);
        slot = null;
    }

    /// <summary>A light that has a map or is about to get one.</summary>
    private sealed class Holder
    {
        public ShadowLight Light;
        public ShadowMapSlot? Map;
        /// <summary>The light <see cref="Map"/> was drawn for; null while there is nothing in it.</summary>
        public ShadowLight? Drawn;
        /// <summary>A map of another class, taking over from <see cref="Map"/> once it is drawn.</summary>
        public ShadowMapSlot? NextMap;
        /// <summary>The class it should have, while <see cref="WantedAt"/> is this frame.</summary>
        public i32 Class;
        public f32 Pixels;
        public f32 Strength;
        public f32 Brightness;
        public bool Visible;
        /// <summary>Something moved in <see cref="Map"/> since it was drawn.</summary>
        public bool Outdated;
        /// <summary>Its shadow is fading out, to give <see cref="Map"/> to another light.</summary>
        public bool Leaving;
        public u32 SeenAt, WantedAt, StaleSince;

        public bool Wants(ShadowMapSlot map, u32 frame) => WantedAt == frame && map.Class == Class;
    }
}
