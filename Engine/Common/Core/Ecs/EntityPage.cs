using System.Numerics;
using System.Runtime.InteropServices;
using Engine.Common.Core.Systems;
using Engine.Interception;

namespace Engine.Common.Core.Ecs;

/// <summary>Work on one page of a query's entities; see <see cref="EntityQuery.ForEachPage"/>.</summary>
public delegate void PageJob(in EntityPage page);

/// <summary>
/// Up to <see cref="Size"/> neighbouring entities with their components as spans, so a system can work on many at once.
/// A slot is an entity's position in the page. Slots that are not in <see cref="Present"/> belong to entities without
/// all of the query's components: leave their values as they are.
/// </summary>
[ExcludeFromInterception]
public readonly ref struct EntityPage
{
    public const i32 Size = ComponentStore.PageSize;

    /// <summary>64 slots share one word of <see cref="Present"/>.</summary>
    public const i32 Words = Size / 64;

    private readonly PagePass _pass;
    private readonly i32 _page;

    internal EntityPage(PagePass pass, i32 page, ReadOnlySpan<u64> present)
    {
        _pass = pass;
        _page = page;
        Present = present;
    }

    /// <summary>The page's number in its world; pages of one pass may run in any order.</summary>
    public i32 Index => _page;

    /// <summary>One bit per slot: the entities that match the query.</summary>
    public ReadOnlySpan<u64> Present { get; }

    /// <summary>The slots in <see cref="Present"/>, for code that handles entities one by one.</summary>
    public MaskedMembers Slots => new(MemoryMarshal.AsBytes(Present));

    public EntityId Id(i32 slot) => _pass.World.IdAt((_page << ComponentStore.PageShift) + slot);

    /// <param name="store">One of the query's stores.</param>
    public ReadOnlySpan<T> Read<T>(DenseStore<T> store) where T : struct, IEcsComponent<T> => store.Page(_page);

    /// <summary>The values for writing. Nothing counts as changed until <see cref="MarkChanged(ComponentStore)"/>.</summary>
    /// <inheritdoc cref="Read{T}"/>
    public Span<T> Edit<T>(DenseStore<T> store) where T : struct, IEcsComponent<T> => store.Page(_page);

    /// <summary>Notes that every entity in <see cref="Present"/> got a new value.</summary>
    public void MarkChanged(ComponentStore store)
    {
        for (var word = 0; word < Words; word++) MarkChanged(store, word, ~0UL);
    }

    /// <summary>Notes new values for <paramref name="entities"/>, bits like those of <c>Present[word]</c>.</summary>
    public void MarkChanged(ComponentStore store, i32 word, u64 entities)
    {
        entities &= Present[word];
        if (entities != 0) store.MarkPageChanged(_page, word, entities);
    }

    /// <summary>
    /// The slots of <paramref name="word"/> whose component was set, edited or removed after <paramref name="version"/>,
    /// whether or not they are in <see cref="Present"/>.
    /// </summary>
    public u64 ChangedSince(ComponentStore store, i32 word, u32 version) => store.PageChangedSince(_page, word, version);

    /// <summary>
    /// Runs <paramref name="change"/> after the pass, on the thread that started it: for creating and deleting entities
    /// and for giving or taking components. Changes run in the order of their pages, so the result doesn't depend on
    /// how threads were scheduled.
    /// </summary>
    public void Later(Action<EcsWorld> change) => _pass.Later(_page, change);
}

/// <summary>One run of a <see cref="PageJob"/> over a query. Every world has one that it reuses.</summary>
[ExcludeFromInterception]
internal sealed class PagePass
{
    /// <summary>Fewer pages than this are not worth waking other threads for.</summary>
    private const i32 MinParallelPages = 4;

    private readonly Action<i32> _runPage;
    private readonly Lock _laterLock = new();
    private readonly List<(i32 Page, i32 Order, Action<EcsWorld> Change)> _later = [];
    private EntityQuery _query;
    private PageJob _job = null!;

    public PagePass(EcsWorld world)
    {
        World = world;
        _runPage = RunPage;
    }

    public EcsWorld World { get; }

    /// <summary>Whether jobs are running, so nothing but their own pages may be changed.</summary>
    public bool IsRunning { get; private set; }

    public void Run(EntityQuery query, PageJob job, bool parallel)
    {
        World.RequireNoPass();
        (_query, _job) = (query, job);
        var pages = query.Pages;
        IsRunning = true;
        try
        {
            if (parallel && pages >= MinParallelPages)
            {
                LoopThreads.Shared.For(pages, _runPage);
            }
            else
            {
                for (var page = 0; page < pages; page++) RunPage(page);
            }
        }
        catch
        {
            _later.Clear();
            throw;
        }
        finally
        {
            IsRunning = false;
            foreach (var store in World.Stores) store.EndPass();
        }

        RunLater();
    }

    public void Later(i32 page, Action<EcsWorld> change)
    {
        using var _ = _laterLock.EnterScope();
        _later.Add((page, _later.Count, change));
    }

    private void RunPage(i32 page)
    {
        Span<u64> present = stackalloc u64[EntityPage.Words];
        var any = 0UL;
        for (var word = 0; word < present.Length; word++)
            any |= present[word] = _query.Word(page * EntityPage.Words + word);
        if (any != 0) _job(new EntityPage(this, page, present));
    }

    private void RunLater()
    {
        if (_later.Count == 0) return;
        _later.Sort(static (left, right) => (left.Page, left.Order).CompareTo((right.Page, right.Order)));
        // A change may start a pass of its own, which would add to the list.
        var changes = _later.ToArray();
        _later.Clear();
        foreach (var (_, _, change) in changes) change(World);
    }
}
