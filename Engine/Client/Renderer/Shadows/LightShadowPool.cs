using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Client.Renderer.Culling;
using Engine.Interception;

namespace Engine.Client.Renderer.Shadows;

/// <summary>Shadow maps of one size, each a cube of six faces.</summary>
/// <param name="FaceSize">Texels per side of a face.</param>
/// <param name="Count">How many lights can have one.</param>
public readonly record struct ShadowMapClass(u32 FaceSize, i32 Count);

/// <param name="Classes">The maps there are, largest first.</param>
/// <param name="FacesPerFrame">The most cube faces drawn per frame, whatever happens in the scene.</param>
/// <param name="FadeSeconds">How long a light takes to come on once its map is drawn, and a shadow to come and go.</param>
/// <param name="LeastPixels">Lights whose reach looks smaller than this on screen get no map.</param>
/// <param name="HoldSeconds">
/// How long a light in view at least keeps a shadow it got, and goes without one it lost, so that lights of about the
/// same size don't take turns while the camera moves.
/// </param>
public sealed record LightShadowSettings(
    IReadOnlyList<ShadowMapClass> Classes,
    i32 FacesPerFrame = 24,
    f32 FadeSeconds = 0.3f,
    f32 LeastPixels = 24f,
    f32 HoldSeconds = 4f)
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
/// <param name="Moves">Whether it is one that moves: without a shadow that stands out more, so it is preferred.</param>
/// <param name="Direction">Of a light that shines only that way, of length 1.</param>
/// <param name="OuterAngle">How far from <paramref name="Direction"/> it shines, in degrees; 180 for everywhere.</param>
public readonly record struct ShadowLight(u64 Id, Vector3 Position, f32 Radius, bool Moves = false,
    Vector3 Direction = default, f32 OuterAngle = 180);

/// <summary>Which map belongs to which light.</summary>
/// <param name="Class">Index into <see cref="LightShadowSettings.Classes"/>.</param>
/// <param name="Index">The map within its class.</param>
public readonly record struct ShadowMapSlot(i32 Class, i32 Index);

/// <summary>A map to draw this frame, every face that <paramref name="Light"/> reaches, as seen from it.</summary>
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
/// light that should have a larger or smaller map keeps the old one until the new one is drawn. That needs a free map:
/// there is a spare one in each class, which the next light in line finds again where the last one moved away.
/// <para>
/// A light that is to get a map stays dark until it has one, so it never shines through a wall, unless it was already
/// shining without: then its shadow fades in. Lights too small for a map, or past the number of maps, shine without.
/// </para>
/// </remarks>
[ExcludeFromInterception] // Runs over every light each frame.
public sealed class LightShadowPool
{
    public const i32 FacesPerMap = 6;

    /// <summary>How much earlier than others a light gets its map drawn that stays dark until then.</summary>
    private const f32 DarkUrgency = 4;

    /// <summary>How much larger another light must look to take the place of one that has a map.</summary>
    private const f32 HolderAdvantage = 1.25f;

    /// <summary>How much larger another light must look to be preferred to one that moves.</summary>
    private const f32 MovingAdvantage = 1.5f;

    /// <summary>Added to the rank of lights that keep their shadow, or taken from it; more than any size on screen.</summary>
    private const f32 Held = 1e6f;

    /// <summary>
    /// Maps each class has besides <see cref="ShadowMapClass.Count"/>: the textures need room for them, and
    /// <see cref="ShadowMapSlot.Index"/> goes up to them.
    /// </summary>
    public const i32 SpareMaps = 1;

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
    private readonly SphereGrid _moved = new();
    // Lights in view without a holder in the last frame, and in this one. They shine without a shadow.
    private HashSet<u64> _shone = [], _shining = [];
    private readonly Dictionary<u64, f64> _lostAt = []; // Lights in view that gave up their map, for as long as they go without.
    private u32 _frame;
    private f64 _time;

    public LightShadowPool(LightShadowSettings settings)
    {
        if (settings.Classes.Count == 0) throw new ArgumentException("There are no maps to share.", nameof(settings));
        Settings = settings;
        _unclaimed = new i32[settings.Classes.Count];
        _leaving = new i32[settings.Classes.Count];
        _free = new Stack<i32>[settings.Classes.Count];
        for (var c = 0; c < _free.Length; c++)
        {
            if (c > 0 && settings.Classes[c].FaceSize >= settings.Classes[c - 1].FaceSize)
                throw new ArgumentException("The classes must go from large maps to small ones.", nameof(settings));
            _free[c] = new Stack<i32>(settings.Classes[c].Count);
            if (settings.Classes[c].Count > 0)
                for (var i = settings.Classes[c].Count + SpareMaps - 1; i >= 0; i--) _free[c].Push(i);
            _mapCount += settings.Classes[c].Count;
        }
    }

    /// <summary>Can change while maps are in use, except for the classes.</summary>
    public LightShadowSettings Settings
    {
        get;
        set
        {
            if (field is not null && !field.Classes.SequenceEqual(value.Classes))
                throw new ArgumentException("Other classes need another pool.", nameof(value));
            if (value.FacesPerFrame < FacesPerMap)
                throw new ArgumentException($"A map has {FacesPerMap} faces; fewer per frame would draw none.", nameof(value));
            field = value;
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
        _moved.Fill(moved);
        foreach (var holder in _holders.Values)
        {
            if (holder.Outdated || holder.Drawn is not { } drawn) continue;
            holder.Outdated = _moved.Touches(drawn.Position, drawn.Radius);
        }
    }

    /// <summary>Makes the maps out of date that show something of a box.</summary>
    public void Invalidate(Vector3 min, Vector3 max)
    {
        foreach (var holder in _holders.Values)
            if (!holder.Outdated && holder.Drawn is { } drawn &&
                Vector3.DistanceSquared(Vector3.Clamp(drawn.Position, min, max), drawn.Position) <= drawn.Radius * drawn.Radius)
                holder.Outdated = true;
    }

    /// <summary>Makes the map of a light out of date, if it has one.</summary>
    public void Invalidate(u64 lightId)
    {
        if (_holders.TryGetValue(lightId, out var holder)) holder.Outdated = true;
    }

    /// <summary>The lights with a map that has been drawn, as they were then, and the size of its faces.</summary>
    public void ListDrawn(List<(ShadowLight Light, u32 FaceSize)> lights)
    {
        lights.Clear();
        foreach (var holder in _holders.Values)
            if (holder is { Map: { } map, Drawn: { } drawn }) lights.Add((drawn, Settings.Classes[map.Class].FaceSize));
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
        _time += deltaTime;
        foreach (var (id, lostAt) in _lostAt)
            if (_time - lostAt >= Settings.HoldSeconds) _lostAt.Remove(id);
        _draws.Clear();
        ChooseLights(lights, view, cameraPosition, pixelsPerRadian);
        ForgetGoneLights();
        AssignClasses();
        Fade(deltaTime);
        foreach (var holder in _wanted) FindMap(holder);
        DrawStaleMaps();
    }

    /// <summary>Puts the lights that look largest into <see cref="_wanted"/>, largest first, as many as may have a map.</summary>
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
            var pixels = Pixels(light, cameraPosition, pixelsPerRadian);
            if (known) (holder!.Light, holder.SeenAt, holder.Visible, holder.Pixels) = (light, _frame, visible, pixels);
            if (!visible) continue;
            if (!known) _shining.Add(light.Id);

            var rank = known ? pixels * HolderAdvantage : pixels;
            if (rank < Settings.LeastPixels) continue;
            if (light.Moves) rank *= MovingAdvantage;
            if (known && holder!.Leaving || _lostAt.ContainsKey(light.Id)) rank -= Held;
            else if (known && holder!.Drawn is not null && _time - holder.GainedAt < Settings.HoldSeconds) rank += Held;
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

        _wanted.Sort(static (a, b) => b.ClassRank.CompareTo(a.ClassRank) is var order and not 0 ? order : a.Light.Id.CompareTo(b.Light.Id));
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
        for (var c = 0; c < _unclaimed.Length; c++) _unclaimed[c] = Settings.Classes[c].Count;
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
        (c + 1 == Settings.Classes.Count || pixels * play > Settings.Classes[c + 1].FaceSize) &&
        (c == 0 || pixels <= Settings.Classes[c].FaceSize * play);

    private void Fade(f32 deltaTime)
    {
        Array.Clear(_leaving);
        var step = Settings.FadeSeconds > 0 ? deltaTime / Settings.FadeSeconds : 1;
        foreach (var holder in _holders.Values)
        {
            if (holder.Map is not { } map || holder.Drawn is null)
            {
                // Gave up waiting, so it shines without a shadow.
                if (holder.WantedAt != _frame) holder.Brightness = Math.Min(holder.Brightness + step, 1);
                continue;
            }

            holder.Brightness = Math.Min(holder.Brightness + step, 1);
            if (holder.WantedAt == _frame) holder.Leaving = false;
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
            if (holder.Visible) _lostAt[holder.Light.Id] = _time;
        }
    }

    /// <summary>Reserves a map of its class for <paramref name="holder"/>, once there is one nobody sees.</summary>
    private void FindMap(Holder holder)
    {
        if (holder.Map is not null && holder.NextMap is { } next && next.Class != holder.Class) Release(ref holder.NextMap);
        if (holder.NextMap is not null || holder.Map?.Class == holder.Class) return;
        var found = TakeUnseen(holder.Class);
        if (found is null) MakeRoom(holder.Class);
        // A light that is dark for want of a map takes any, and one of its class later.
        for (var c = _free.Length - 1; found is null && holder.Map is null && c >= 0; c--) found = TakeUnseen(c);
        if (found is null) return;
        holder.NextMap = found;
        holder.StaleSince = _frame;
    }

    /// <summary>A map of class <paramref name="c"/> that is free, or that of the light out of view that would look smallest.</summary>
    private ShadowMapSlot? TakeUnseen(i32 c)
    {
        if (_free[c].TryPop(out var index)) return new ShadowMapSlot(c, index);
        Holder? smallest = null;
        foreach (var holder in _holders.Values)
        {
            if (holder.WantedAt == _frame) continue;
            // Reserved but not drawn: nobody sees it go.
            if (holder.NextMap is { } next && next.Class == c)
            {
                holder.NextMap = null;
                return next;
            }

            if (!holder.Visible && holder.Map?.Class == c && (smallest is null || holder.Pixels < smallest.Pixels))
                smallest = holder;
        }

        if (smallest is null) return null;
        var taken = smallest.Map;
        (smallest.Map, smallest.Drawn, smallest.Leaving, smallest.Strength) = (null, null, false, 0);
        return taken;
    }

    /// <summary>
    /// Makes the light that looks smallest give up its map of class <paramref name="c"/>, unless one already does. Only
    /// lights that aren't to have a map do; the others move to another class when they find a map there.
    /// </summary>
    private void MakeRoom(i32 c)
    {
        if (_leaving[c] > 0)
        {
            _leaving[c]--;
            return;
        }

        Holder? smallest = null;
        foreach (var holder in _holders.Values)
            if (holder.WantedAt != _frame && holder.Map?.Class == c && !holder.Leaving &&
                (smallest is null || holder.Pixels < smallest.Pixels)) smallest = holder;
        smallest?.Leaving = true;
    }

    /// <summary>Spends the frame's faces on the maps that need drawing: large lights first, but waiting counts too.</summary>
    private void DrawStaleMaps()
    {
        _stale.Clear();
        foreach (var holder in _wanted)
        {
            if (holder.NextMap is null && (holder.Map is null || (holder.Drawn == holder.Light && !holder.Outdated)))
                holder.StaleSince = _frame;
            else _stale.Add((holder.Pixels * (1 + _frame - holder.StaleSince) * (holder.Brightness < 1 ? DarkUrgency : 1), holder));
        }

        _stale.Sort(static (a, b) => b.Priority.CompareTo(a.Priority));
        var count = Math.Min(_stale.Count, Settings.FacesPerFrame / FacesPerMap);
        for (var i = 0; i < count; i++)
        {
            var holder = _stale[i].Holder;
            if (holder.NextMap is { } next)
            {
                Release(ref holder.Map);
                (holder.Map, holder.NextMap, holder.Leaving) = (next, null, false);
            }

            // A light that was dark comes on with its whole shadow; one that shone gets it bit by bit.
            if (holder.Drawn is null) (holder.Strength, holder.GainedAt) = (holder.Brightness < 1 ? 1 : 0, _time);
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
        /// <summary>When it got its shadow.</summary>
        public f64 GainedAt;

        /// <summary>For the order in which lights choose their class: those in a larger one keep it more easily.</summary>
        public f32 ClassRank => Map is { } map ? Pixels * MathF.Pow(HolderAdvantage, -map.Class) : Pixels / HolderAdvantage;
    }
}
