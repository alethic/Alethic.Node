using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JavaScript.NodeApi;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.Tests;

/// <summary>
/// A pool that learns its limits from the work it is given. Each test adapts by hand, at the moments it chooses, rather
/// than on the pool's own interval.
/// </summary>
[TestClass]
public class NodeEnginePoolAdaptiveTests
{

    /// <summary>
    /// Work that keeps the engine's thread busy, and work that only waits.
    /// </summary>
    static readonly NodeModuleSource Work = TestModules.FromText("work.cjs", """
        module.exports.busy = ms => {
            const end = Date.now() + ms;
            while (Date.now() < end) { }
            return true;
        };
        module.exports.wait = ms => new Promise(resolve => setTimeout(() => resolve(true), ms));
        """);

    /// <summary>
    /// A pool on one engine that adapts only when told to.
    /// </summary>
    /// <param name="max">The most leases the engine may hold, and where its limit starts.</param>
    /// <param name="target">The event-loop delay to keep under, in milliseconds.</param>
    static NodeEnginePool Pool(int max, double target = 40)
    {
        return new NodeEnginePool(new NodeEnginePoolOptions()
        {
            Mode = NodeEnginePoolMode.Adaptive,
            EngineCount = 1,
            MaxConcurrencyPerEngine = max,
            TargetEventLoopDelay = TimeSpan.FromMilliseconds(target),
            AdaptInterval = Timeout.InfiniteTimeSpan,
        }, NullLoggerFactory.Instance, new NoServices());
    }

    /// <summary>
    /// Runs calls to an export side by side, for a while, as many at once as the pool lets through.
    /// </summary>
    /// <param name="pool">The pool.</param>
    /// <param name="export">The export: busy or wait.</param>
    /// <param name="ms">What each call is given.</param>
    /// <param name="callers">How many callers there are.</param>
    /// <param name="duration">How long they keep calling.</param>
    static Task LoadAsync(NodeEnginePool pool, string export, int ms, int callers, TimeSpan duration)
    {
        var until = DateTime.UtcNow + duration;

        return Task.WhenAll(Enumerable.Range(0, callers).Select(_ => Task.Run(async () =>
        {
            while (DateTime.UtcNow < until)
                await pool.RunAsync(Work, async exports =>
                {
                    var result = exports.CallMethod(export, ms);
                    return result.IsPromise() ? (bool)await ((JSPromise)result).AsTask() : (bool)result;
                });
        })));
    }

    /// <summary>
    /// The engine's limit as it stands.
    /// </summary>
    /// <param name="pool">The pool.</param>
    static int Limit(NodeEnginePool pool)
    {
        return pool.GetStatistics().Engines.Single().Limit;
    }

    /// <summary>
    /// The engine's event-loop delay as the pool last read it, in milliseconds.
    /// </summary>
    /// <param name="pool">The pool.</param>
    static double Delay(NodeEnginePool pool)
    {
        return pool.GetStatistics().Engines.Single().LoopDelay;
    }

    /// <summary>
    /// Work that keeps the engine's thread busy past the target delay brings the engine's limit down; work that only
    /// waits, with the limit what holds it back, takes it up again.
    /// </summary>
    /// <remarks>
    /// The delay is the engine's thread's, and a machine short of cores makes it late with no help from the work: the
    /// thread waits for a core, by tens of milliseconds and, with every core taken, by a hundred and more. The pool is
    /// right to lower the limit then, so the test cannot ask for the default target's forty milliseconds. Its target is
    /// set between the two kinds of work instead: the busy work keeps what is posted waiting the best part of a second,
    /// eight calls of a tenth of a second queued on one thread, while the waiting work leaves the thread all but idle,
    /// late only by what the machine adds. And each window is judged by the delay it measured: one of waiting work the
    /// loop kept up in must raise the limit, and one the machine made late must not. Waiting work has a few windows to
    /// show the loop keeping up, which on a machine with a core to spare is the first.
    /// </remarks>
    [TestMethod]
    public async Task The_limit_falls_under_busy_work_and_rises_under_waiting_work()
    {
        const double target = 250;
        await using var pool = Pool(max: 8, target);

        // The first reading starts the measuring: the limit stays where it started unless the loop was late.
        await pool.RunAsync(Work, exports => Task.FromResult((bool)exports.CallMethod("busy", 1)));
        await pool.AdaptAsync();
        var start = Limit(pool);
        Assert.IsTrue(Delay(pool) > target ? start < 8 : start == 8, $"The limit went to {start} with the event loop {Delay(pool)} ms late.");

        await LoadAsync(pool, "busy", 100, callers: 8, TimeSpan.FromMilliseconds(600));
        await pool.AdaptAsync();

        var fallen = Limit(pool);
        Assert.IsTrue(fallen < start, $"The limit stayed at {fallen} with the event loop {Delay(pool)} ms late.");
        Assert.IsTrue(Delay(pool) > target);

        var limit = fallen;
        var delays = new List<double>();
        for (var window = 0; window < 5; window++)
        {
            await LoadAsync(pool, "wait", 50, callers: 16, TimeSpan.FromMilliseconds(600));
            await pool.AdaptAsync();

            var delay = Delay(pool);
            var next = Limit(pool);
            delays.Add(delay);

            if (delay <= target)
            {
                Assert.IsTrue(next > limit, $"The limit stayed at {next} with the event loop {delay} ms late.");
                return;
            }

            Assert.IsTrue(next <= limit, $"The limit rose to {next} with the event loop {delay} ms late.");
            limit = next;
        }

        Assert.Fail($"The event loop was late in every window of waiting work: {string.Join(", ", delays.Select(d => $"{d:0} ms"))}.");
    }

    /// <summary>
    /// With the limit lowered, the engine holds no more leases than it allows; the rest wait their turn.
    /// </summary>
    [TestMethod]
    public async Task A_lowered_limit_holds_back_what_is_over_it()
    {
        await using var pool = Pool(max: 4);

        await pool.RunAsync(Work, exports => Task.FromResult((bool)exports.CallMethod("busy", 1)));
        await pool.AdaptAsync();

        await LoadAsync(pool, "busy", 100, callers: 4, TimeSpan.FromMilliseconds(500));
        await pool.AdaptAsync();
        var limit = Limit(pool);
        Assert.IsTrue(limit < 4);

        var leases = await Task.WhenAll(Enumerable.Range(0, limit).Select(_ => pool.AcquireAsync()));
        var over = pool.AcquireAsync();

        Assert.IsFalse(over.IsCompleted);
        Assert.AreEqual(1, pool.GetStatistics().Queued);

        await leases[0].DisposeAsync();
        await using var given = await over;

        foreach (var lease in leases.Skip(1))
            await lease.DisposeAsync();
    }

    /// <summary>
    /// The delay is read from the leases themselves: one posted behind busy work waits for it, and that wait is the
    /// window's delay; a window in which nothing was posted reads nothing.
    /// </summary>
    [TestMethod]
    public async Task The_delay_is_what_the_leases_waited()
    {
        await using var pool = Pool(max: 2);

        // The engine started, so the two below queue on it rather than on its starting.
        await pool.RunAsync(Work, exports => Task.FromResult((bool)exports.CallMethod("busy", 1)));
        await pool.AdaptAsync();

        // The busy work holds the engine's thread until the other has been posted behind it and has waited, however long
        // either takes on the machine at hand.
        using var running = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var clock = Stopwatch.StartNew();

        var busy = pool.RunAsync(() =>
        {
            running.Set();
            finish.Wait();
            return Task.FromResult(true);
        });
        running.Wait();

        var behind = pool.RunAsync(() => Task.FromResult(true));
        var posted = Stopwatch.StartNew();
        await Task.Delay(100);
        var waited = posted.Elapsed.TotalMilliseconds;
        finish.Set();

        await Task.WhenAll(busy, behind);
        var longest = clock.Elapsed.TotalMilliseconds;

        await pool.AdaptAsync();
        var delay = pool.GetStatistics().Engines.Single().LoopDelay;
        Assert.IsTrue(delay >= waited && delay <= longest, $"The lease behind the busy one waited {delay} ms, not {waited} to {longest}.");

        await Task.Delay(100);
        await pool.AdaptAsync();
        Assert.AreEqual(0, pool.GetStatistics().Engines.Single().LoopDelay);
    }

    /// <summary>
    /// A fixed pool keeps its limit, whatever its engine's delay, and adapts nothing when asked to.
    /// </summary>
    [TestMethod]
    public async Task A_fixed_pool_keeps_its_limit()
    {
        await using var pool = new NodeEnginePool(new NodeEnginePoolOptions() { Mode = NodeEnginePoolMode.Fixed, EngineCount = 1, MaxConcurrencyPerEngine = 3, TargetEventLoopDelay = TimeSpan.FromMilliseconds(1) }, NullLoggerFactory.Instance, new NoServices());

        await pool.RunAsync(Work, exports => Task.FromResult((bool)exports.CallMethod("busy", 1)));
        var busy = pool.RunAsync(Work, exports => Task.FromResult((bool)exports.CallMethod("busy", 100)));
        await Task.Delay(20);
        await pool.RunAsync(Work, exports => Task.FromResult((bool)exports.CallMethod("busy", 1)));
        await busy;

        await pool.AdaptAsync();
        Assert.AreEqual(3, Limit(pool));
        Assert.AreEqual(0, pool.GetStatistics().Engines.Single().LoopDelay);
    }

    /// <summary>
    /// Work still waiting when the window closes counts for what it has waited so far, and only the rest of its wait
    /// counts in the next window: an engine stuck for a whole window shows up in it.
    /// </summary>
    /// <remarks>
    /// Measured against the moments things happened rather than the moments they were meant to: on a slow machine the
    /// window may close late, and what each window should hold follows from when it did.
    /// </remarks>
    [TestMethod]
    public async Task Work_still_waiting_counts_in_the_window_it_waited_in()
    {
        await using var pool = Pool(max: 2);

        await pool.RunAsync(Work, exports => Task.FromResult((bool)exports.CallMethod("busy", 1)));
        await pool.AdaptAsync();

        var busy = pool.RunAsync(Work, exports => Task.FromResult((bool)exports.CallMethod("busy", 500)));
        await Task.Delay(50);

        // When the work behind was posted, at the latest, and when it started, from the work itself.
        long behindStarted = 0;
        var behindPosted = Stopwatch.GetTimestamp();
        var behind = pool.RunAsync(Work, exports =>
        {
            behindStarted = Stopwatch.GetTimestamp();
            return Task.FromResult((bool)exports.CallMethod("busy", 1));
        });

        // The window closes with the busy work under way and, with any luck, the other still waiting behind it.
        await Task.Delay(200);
        await pool.AdaptAsync();
        var closed = Stopwatch.GetTimestamp();
        var soFar = pool.GetStatistics().Engines.Single().LoopDelay;

        await Task.WhenAll(busy, behind);
        await pool.AdaptAsync();
        var rest = pool.GetStatistics().Engines.Single().LoopDelay;

        // What the two windows should have held: the wait up to the close, and the wait from the close to the start,
        // each no more than it could have been and no less than it must have been, within the clocks' agreement.
        var ms = 1000.0 / Stopwatch.Frequency;
        var expectedSoFar = Math.Max(0, (Math.Min(closed, behindStarted) - behindPosted) * ms);
        var expectedRest = Math.Max(0, (behindStarted - closed) * ms);

        Assert.IsTrue(Math.Abs(soFar - expectedSoFar) <= 30 + expectedSoFar * 0.1, $"The work still waiting counted {soFar:0} ms where it had waited {expectedSoFar:0} ms.");
        Assert.IsTrue(Math.Abs(rest - expectedRest) <= 30 + expectedRest * 0.1, $"The rest of the wait counted {rest:0} ms where it was {expectedRest:0} ms.");
        Assert.IsTrue(soFar + rest >= 300, $"The two windows counted {soFar:0} and {rest:0} ms of a wait of some 450.");
    }

    /// <summary>
    /// An adaptive pool prepares its fewest engines, not its most: the rest are its to learn.
    /// </summary>
    [TestMethod]
    public async Task An_adaptive_pool_prepares_its_fewest_engines()
    {
        await using var pool = new NodeEnginePool(new NodeEnginePoolOptions()
        {
            Mode = NodeEnginePoolMode.Adaptive,
            MinEngineCount = 1,
            EngineCount = 3,
            AdaptInterval = Timeout.InfiniteTimeSpan,
        }, NullLoggerFactory.Instance, new NoServices());

        await pool.PrepareAsync();
        Assert.AreEqual(1, pool.GetStatistics().Engines.Count);
    }

    /// <summary>
    /// Supplies nothing.
    /// </summary>
    sealed class NoServices : IServiceProvider
    {

        /// <summary>
        /// Supplies nothing.
        /// </summary>
        /// <param name="serviceType">What is asked for.</param>
        public object? GetService(Type serviceType) => null;

    }

}
