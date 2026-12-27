using Engine.Interception;

namespace Engine.Client.Renderer.Detail;

/// <summary>One more part of something that can be in memory in part.</summary>
/// <param name="Error">How far what is there is off without it, in whatever <see cref="DetailItem.Sight"/> is per.</param>
public readonly record struct DetailStep(f32 Error, u64 Bytes);

/// <summary>
/// Something that is always there coarsely and gets finer step by step, such as a texture with its mips. Steps are loaded
/// in order and dropped in reverse.
/// </summary>
/// <param name="firstBytes">What it takes without any step.</param>
/// <param name="steps">Each with a smaller error than the one before.</param>
public class DetailItem(u64 firstBytes, params DetailStep[] steps)
{
    private readonly DetailStep[] _steps = steps;

    public ReadOnlySpan<DetailStep> Steps => _steps;

    /// <summary>How many steps are there.</summary>
    public i32 Loaded { get; private set; }

    /// <summary>How many there will be: other than <see cref="Loaded"/> while some are being loaded or dropped.</summary>
    public i32 Target { get; internal set; }

    /// <summary>Steps from here on can't be loaded.</summary>
    public i32 Available { get; private set; } = steps.Length;

    /// <summary>Whether some of what it should have isn't there yet but will be, as of the last <see cref="DetailPlan.Decide"/>.</summary>
    public bool IsWaiting { get; internal set; }

    /// <summary>How far it is off until the next step that is on its way arrives; 0 if none is.</summary>
    public f32 PassingError => IsWaiting && Loaded < _steps.Length ? _steps[Loaded].Error : 0;

    /// <summary>Errors above 1 / this can be seen, by whatever looks closest. 0 if nothing does.</summary>
    public f32 Sight { get; set; }

    /// <summary>How many want every step of it, wherever it is.</summary>
    public i32 WantedWhole { get; set; }

    /// <summary>How many steps it should have, whether they fit into memory or not.</summary>
    public i32 Wanted
    {
        get
        {
            var wanted = 0;
            while (wanted < Available && ErrorWithout(wanted) > 1) wanted++;
            return wanted;
        }
    }

    /// <summary>How wrong a picture is without a step, where 1 is just not visible.</summary>
    public f32 ErrorWithout(i32 step) => WantedWhole > 0 ? f32.MaxValue : Sight * _steps[step].Error;

    /// <summary>What it takes with this many steps.</summary>
    public u64 Bytes(i32 steps)
    {
        var bytes = firstBytes;
        for (var i = 0; i < steps; i++) bytes += _steps[i].Bytes;
        return bytes;
    }

    /// <summary><see cref="Target"/> is reached.</summary>
    public void Complete() => Loaded = Target;

    /// <summary><see cref="Target"/> can't be reached, and isn't tried again.</summary>
    public void Fail() => (Available, Target) = (Math.Min(Available, Loaded), Loaded);
}

/// <summary>What the last <see cref="DetailPlan.Decide"/> found.</summary>
/// <param name="Bytes">What everything takes, once what is being loaded is there.</param>
/// <param name="Waiting">Wanted steps that aren't there yet but will be.</param>
/// <param name="Refused">Wanted steps there is no room for, and their size.</param>
public readonly record struct DetailState(u64 Bytes, i32 Waiting, u64 WaitingBytes, i32 Refused, u64 RefusedBytes);

/// <summary>
/// Decides which steps of which items should be in memory: those without which a picture would be visibly wrong, the
/// largest error first. Below the budget nothing is dropped. At the budget, the step that is missed least makes room for
/// one that is missed clearly more.
/// </summary>
[ExcludeFromInterception] // Runs over everything loaded several times a second.
public sealed class DetailPlan
{
    /// <summary>
    /// How much more a step must be missed than those dropped for it. Else two that matter alike would take turns while
    /// the camera moves.
    /// </summary>
    public const f32 Advantage = 1.25f;

    private readonly List<(f32 Error, i32 Step, DetailItem Item)> _wanted = [];
    private readonly List<(f32 Error, i32 Step, DetailItem Item)> _held = [];

    /// <summary>
    /// Sets the <see cref="DetailItem.Target"/> of the items to change, and lists them. The caller loads or drops their steps
    /// and calls <see cref="DetailItem.Complete"/>; until then they are left alone.
    /// </summary>
    /// <param name="budget">In bytes, for all items together. First parts are kept even if they alone take more.</param>
    /// <param name="mostLoading">The most bytes to load at a time, unless a single step has more. 0 only drops.</param>
    /// <param name="changed">Filled with the items to change, those missed most first.</param>
    public DetailState Decide(IReadOnlyList<DetailItem> items, u64 budget, u64 mostLoading, List<DetailItem> changed)
    {
        changed.Clear();
        _wanted.Clear();
        _held.Clear();
        u64 used = 0, loading = 0;
        var (waiting, waitingBytes, refused, refusedBytes) = (0, 0ul, 0, 0ul);
        foreach (var item in items)
        {
            item.IsWaiting = false;
            used += item.Bytes(item.Target);
            for (var step = item.Loaded; step < item.Target; step++)
            {
                loading += item.Steps[step].Bytes;
                Wait(item, step);
            }

            var wanted = item.Wanted;
            if (item.Target != item.Loaded)
            {
                for (var step = item.Target; step < wanted; step++) Wait(item, step);
                continue;
            }

            for (var step = 0; step < item.Loaded; step++) _held.Add((item.ErrorWithout(step), step, item));
            for (var step = item.Loaded; step < wanted; step++) _wanted.Add((item.ErrorWithout(step), step, item));
        }

        _wanted.Sort(static (a, b) => b.Error.CompareTo(a.Error) is var order and not 0 ? order : a.Step.CompareTo(b.Step));
        _held.Sort(static (a, b) => a.Error.CompareTo(b.Error) is var order and not 0 ? order : b.Step.CompareTo(a.Step));

        var dropped = 0;
        while (used > budget && dropped < _held.Count) Drop();

        foreach (var (error, step, item) in _wanted)
        {
            var bytes = item.Steps[step].Bytes;
            if (mostLoading == 0 || loading > 0 && loading + bytes > mostLoading)
            {
                loading = mostLoading; // Nothing smaller goes first either.
                Wait(item, step);
                continue;
            }

            // Not without the step before it either.
            if (item.Target != step || !MakeRoom(bytes, error))
            {
                Refuse(bytes);
                continue;
            }

            if (item.Target == item.Loaded) changed.Add(item);
            item.Target = step + 1;
            used += bytes;
            loading += bytes;
            Wait(item, step);
        }

        return new DetailState(used, waiting, waitingBytes, refused, refusedBytes);

        void Wait(DetailItem item, i32 step)
        {
            item.IsWaiting = true;
            (waiting, waitingBytes) = (waiting + 1, waitingBytes + item.Steps[step].Bytes);
        }

        void Refuse(u64 bytes) => (refused, refusedBytes) = (refused + 1, refusedBytes + bytes);

        // Drops nothing unless that is enough.
        bool MakeRoom(u64 bytes, f32 error)
        {
            var needed = used + bytes;
            for (var i = dropped; needed > budget; i++)
            {
                if (i == _held.Count || _held[i].Error * Advantage > error) return false;
                needed -= Math.Min(needed, _held[i].Item.Steps[_held[i].Step].Bytes);
            }

            while (used + bytes > budget) Drop();
            return true;
        }

        void Drop()
        {
            var (_, step, item) = _held[dropped++];
            if (item.Target == item.Loaded) changed.Add(item);
            item.Target = step;
            used -= item.Steps[step].Bytes;
        }
    }
}
