using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Tests;

public class TaskMapTests
{
    [Fact]
    public async Task Results_keep_input_order_even_when_work_finishes_out_of_order()
    {
        var items = Enumerable.Range(0, 200).ToList();

        // Quanto maior o índice, mais cedo termina: a ordem de conclusão é o
        // inverso da ordem de entrada.
        var results = await TaskMap.All(items, 16, async (value, index) =>
        {
            await Task.Delay((200 - index) % 7, CancellationToken.None);
            return value * 2;
        }, CancellationToken.None);

        Assert.Equal(items.Select(value => value * 2), results);
    }

    [Fact]
    public async Task Index_matches_the_item_position()
    {
        var items = new[] { "a", "b", "c", "d" };

        var results = await TaskMap.All(items, 4, (value, index) => Task.FromResult($"{index}:{value}"),
            CancellationToken.None);

        Assert.Equal(new[] { "0:a", "1:b", "2:c", "3:d" }, results);
    }

    [Fact]
    public async Task Never_runs_more_than_the_limit_at_once()
    {
        const int limit = 5;
        var running = 0;
        var peak = 0;

        await TaskMap.All(Enumerable.Range(0, 120).ToList(), limit, async (_, _) =>
        {
            var now = Interlocked.Increment(ref running);
            int seen;
            do
            {
                seen = Volatile.Read(ref peak);
                if (now <= seen)
                    break;
            }
            while (Interlocked.CompareExchange(ref peak, now, seen) != seen);

            await Task.Delay(2, CancellationToken.None);
            Interlocked.Decrement(ref running);
            return 0;
        }, CancellationToken.None);

        Assert.InRange(peak, 1, limit);
    }

    [Fact]
    public async Task Empty_input_does_no_work()
    {
        var called = false;

        var results = await TaskMap.All(Array.Empty<int>(), 8, (_, _) =>
        {
            called = true;
            return Task.FromResult(0);
        }, CancellationToken.None);

        Assert.Empty(results);
        Assert.False(called);
    }

    [Fact]
    public async Task Limit_below_one_is_clamped_instead_of_throwing()
    {
        var results = await TaskMap.All(new[] { 1, 2, 3 }, 0, (value, _) => Task.FromResult(value),
            CancellationToken.None);

        Assert.Equal(new[] { 1, 2, 3 }, results);
    }
}
