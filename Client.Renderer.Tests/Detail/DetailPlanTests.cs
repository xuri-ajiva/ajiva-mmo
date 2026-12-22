using Xunit;
using f32 = System.Single;
using i32 = System.Int32;
using u64 = System.UInt64;
using Client.Renderer.Detail;

namespace Client.Renderer.Tests.Detail;

public class DetailPlanTests
{
    private const u64 NoLimit = u64.MaxValue;

    private readonly DetailPlan _plan = new();
    private readonly List<DetailItem> _changed = [];

    [Fact]
    public void Only_steps_whose_absence_shows_are_loaded()
    {
        var near = Texture(sight: 3);
        var far = Texture(sight: 0.2f);
        var unseen = Texture(sight: 0);

        var state = Decide(NoLimit, near, far, unseen);

        // Errors without the steps: 12, 6, 3 near and 0.8 far.
        Assert.Equal((3, 0, 0), (near.Target, far.Target, unseen.Target));
        Assert.Equal([near], _changed);
        Assert.Equal((3, 0), (state.Waiting, state.Refused));
    }

    [Fact]
    public void The_largest_error_is_loaded_first_whatever_it_is_of()
    {
        var mesh = new DetailItem(10, new DetailStep(0.5f, 40)) { Sight = 10 };
        var near = Texture(sight: 2);
        var far = Texture(sight: 1.1f);

        // Room for the first of each texture, the mesh and the second of the near texture.
        Decide(30 + 1 + 40 + 1 + 4, mesh, near, far);

        Assert.Equal((1, 2, 1), (mesh.Target, near.Target, far.Target));
        Assert.Equal([near, mesh, far], _changed);
    }

    [Fact]
    public void What_does_not_fit_is_not_waited_for()
    {
        var item = new DetailItem(1, new DetailStep(0.5f, 10), new DetailStep(0.25f, 100)) { Sight = 10 };

        Decide(50, item);
        Assert.Equal((true, 0.5f), (item.IsWaiting, item.PassingError));

        item.Complete();
        Decide(50, item);
        Assert.Equal((false, 0), (item.IsWaiting, item.PassingError));

        Decide(NoLimit, item);
        Assert.Equal((true, 0.25f), (item.IsWaiting, item.PassingError));
        item.Complete();
        Assert.Equal(0, item.PassingError);
    }

    [Fact]
    public void While_nothing_may_load_all_that_is_wanted_waits()
    {
        var near = Texture(sight: 3);

        var state = _plan.Decide([near], NoLimit, 0, _changed);

        Assert.Empty(_changed);
        Assert.Equal((0, 3, 0), (near.Target, state.Waiting, state.Refused));
    }

    [Fact]
    public void Below_the_budget_nothing_is_dropped()
    {
        var left = Texture(sight: 5);
        Settle(NoLimit, left);
        left.Sight = 0;

        Settle(200, left, Texture(sight: 5));

        Assert.Equal(3, left.Loaded);
    }

    [Fact]
    public void At_the_budget_what_is_missed_least_makes_room()
    {
        var (left, stays) = (Texture(sight: 0.1f), Texture(sight: 1));
        (left.WantedWhole, stays.WantedWhole) = (1, 1);
        Settle(NoLimit, left, stays);
        (left.WantedWhole, stays.WantedWhole) = (0, 0);
        var next = Texture(sight: 5);

        var state = Settle(30 + 21 + 21, left, stays, next);

        Assert.Equal((0, 3, 3), (left.Loaded, stays.Loaded, next.Loaded));
        Assert.Equal(72ul, state.Bytes);
    }

    [Fact]
    public void Steps_missed_about_alike_dont_replace_each_other()
    {
        var (a, b) = (Texture(sight: 2), Texture(sight: 2));
        const u64 budget = 20 + 21 + 5;
        Settle(budget, a, b);
        Assert.Equal((3, 2), (a.Loaded, b.Loaded));

        for (var i = 0; i < 10; i++)
        {
            (a.Sight, b.Sight) = i % 2 == 0 ? (2f, 2.4f) : (2.4f, 2f);
            Decide(budget, a, b);
            Assert.Empty(_changed);
        }

        (a.Sight, b.Sight) = (2, 2.6f);
        Settle(budget, a, b);
        Assert.Equal((2, 3), (a.Loaded, b.Loaded));
    }

    [Fact]
    public void Nothing_is_dropped_for_a_step_that_still_would_not_fit()
    {
        var small = new DetailItem(0, new DetailStep(1, 10)) { Sight = 1.5f };
        Settle(NoLimit, small);

        var state = Settle(20, small, new DetailItem(0, new DetailStep(1, 30)) { Sight = 9 });

        Assert.Equal(1, small.Loaded);
        Assert.Equal((1, 30ul), (state.Refused, state.RefusedBytes));
    }

    [Fact]
    public void A_smaller_budget_drops_what_no_longer_fits()
    {
        var (near, far) = (Texture(sight: 9), Texture(sight: 3));
        Settle(NoLimit, near, far);

        var state = Settle(20 + 21 + 1, near, far);

        Assert.Equal((3, 1), (near.Loaded, far.Loaded));
        Assert.Equal((42ul, 2), (state.Bytes, state.Refused));
    }

    [Fact]
    public void Few_bytes_are_loaded_at_a_time_and_a_large_step_alone()
    {
        var items = Enumerable.Range(1, 5).Select(i => new DetailItem(0, new DetailStep(1, 10)) { Sight = 10 - i }).ToArray();
        var state = _plan.Decide(items, NoLimit, 25, _changed);
        Assert.Equal(items[..2], _changed);
        Assert.Equal((5, 0), (state.Waiting, state.Refused));

        _plan.Decide(items, NoLimit, 25, _changed);
        Assert.Empty(_changed);
        items[1].Complete();
        _plan.Decide(items, NoLimit, 25, _changed);
        Assert.Equal([items[2]], _changed);

        var large = new DetailItem(0, new DetailStep(1, 100)) { Sight = 2 };
        _plan.Decide([large], NoLimit, 25, _changed);
        Assert.Equal([large], _changed);
    }

    [Fact]
    public void What_is_being_loaded_is_left_alone_until_it_is_there()
    {
        var item = Texture(sight: 0.4f);
        Decide(NoLimit, item);
        Assert.Equal(1, item.Target);

        item.Sight = 5;
        var state = Decide(NoLimit, item);
        Assert.Empty(_changed);
        Assert.Equal((1, 3), (item.Target, state.Waiting));

        item.Complete();
        Decide(NoLimit, item);
        Assert.Equal(3, item.Target);
    }

    [Fact]
    public void A_step_that_failed_is_not_tried_again()
    {
        var item = Texture(sight: 5);
        Decide(1000, item);
        item.Fail();

        var state = Decide(1000, item);

        Assert.Empty(_changed);
        Assert.Equal((10ul, 0, 0), (state.Bytes, state.Waiting, item.Loaded));
    }

    /// <summary>Four times the size and half the error with every step, as mips are.</summary>
    private static DetailItem Texture(f32 sight) =>
        new(10, new DetailStep(4, 1), new DetailStep(2, 4), new DetailStep(1, 16)) { Sight = sight };

    private DetailState Decide(u64 budget, params DetailItem[] items) => _plan.Decide(items, budget, NoLimit, _changed);

    private DetailState Settle(u64 budget, params DetailItem[] items)
    {
        for (var i = 0; i < 20; i++)
        {
            var state = Decide(budget, items);
            if (_changed.Count == 0) return state;
            foreach (var item in _changed) item.Complete();
        }

        Assert.Fail("The plan never settles.");
        return default;
    }
}
