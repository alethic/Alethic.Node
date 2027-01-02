using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JavaScript.NodeApi;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.Tests;

/// <summary>
/// Engines whose JavaScript does not return: replaced once whoever wanted it has given up, and ended.
/// </summary>
[TestClass]
[DoNotParallelize]
public class NodeEnginePoolStuckTests
{

    /// <summary>
    /// How long anything here may take: far longer than it does, for a machine that is slow or busy.
    /// </summary>
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>
    /// JavaScript that holds its thread for three seconds.
    /// </summary>
    const string Busy = "{ const end = Date.now() + 3000; while (Date.now() < end); }";

    /// <summary>
    /// A pool that soon finds an engine stuck.
    /// </summary>
    /// <param name="engineCount">How many engines.</param>
    /// <param name="acquireTimeout">How long an acquisition waits; <see cref="Deadline"/> unless given.</param>
    static NodeEnginePool CreatePool(int engineCount, TimeSpan? acquireTimeout = null)
    {
        return new NodeEnginePool(new NodeEnginePoolOptions()
        {
            Mode = NodeEnginePoolMode.Fixed,
            EngineCount = engineCount,
            AcquireTimeout = acquireTimeout ?? Deadline,
            UnresponsiveTimeout = TimeSpan.FromMilliseconds(300),
        }, NullLoggerFactory.Instance, new NoServices());
    }

    /// <summary>
    /// Runs a script on an engine.
    /// </summary>
    static Task<int> RunAsync(NodeEngineLease lease, string script)
    {
        return lease.RunAsync(async () =>
        {
            // What goes on after an await is beneath the script in another way.
            if (script.StartsWith("await ", StringComparison.Ordinal))
            {
                await Task.Yield();
                script = script.Substring(6);
            }

            JSValue.RunScript(script);

            // Until the lease is returned, whatever the script left to run later.
            await Task.Delay(200);
            return 1;
        });
    }

    /// <summary>
    /// Runs a script, and gives up on it.
    /// </summary>
    static async Task AbandonAsync(NodeEnginePool pool, string script)
    {
        using var lease = await pool.AcquireAsync();
        _ = RunAsync(lease, script).ContinueWith(i => i.Exception, TaskContinuationOptions.OnlyOnFaulted);
        await Task.Delay(50);
    }

    /// <summary>
    /// Completes as a task does, or fails where that takes too long.
    /// </summary>
    static async Task<T> InTime<T>(Task<T> task)
    {
        Assert.AreSame(task, await Task.WhenAny(task, Task.Delay(Deadline)), "It took too long.");
        return await task;
    }

    /// <summary>
    /// A pool of one engine goes on after a script that never returns, whatever started it, and after the next: each engine
    /// stuck is stopped, or it would count against the one there may be.
    /// </summary>
    /// <param name="script">The script.</param>
    [TestMethod]
    [DataRow("for (;;);")]
    [DataRow("try { for (;;); } catch { } finally { for (;;); }")]
    [DataRow("Promise.resolve().then(() => { for (;;); });")]
    [DataRow("setTimeout(() => { for (;;); }, 1);")]
    [DataRow("setImmediate(() => { for (;;); });")]
    [DataRow("process.nextTick(() => { for (;;); });")]
    [DataRow("setInterval(() => { for (;;); }, 1);")]
    [DataRow("await for (;;);")]
    public async Task A_stuck_engine_is_replaced(string script)
    {
        await using var pool = CreatePool(1);

        for (var i = 0; i < 3; i++)
        {
            await AbandonAsync(pool, script);
            Assert.AreEqual("alive", await InTime(pool.RunAsync(() => Task.FromResult((string)JSValue.RunScript("'alive'")))));
        }

        Assert.AreEqual(1, pool.GetStatistics().Engines.Count);
    }

    /// <summary>
    /// Several pieces of work stuck on one engine are all ended, so that its thread is.
    /// </summary>
    [TestMethod]
    public async Task Work_queued_behind_a_stuck_script_is_ended_too()
    {
        await using var pool = CreatePool(1);

        using (var first = await pool.AcquireAsync())
        using (var second = await pool.AcquireAsync())
        {
            foreach (var lease in new[] { first, second })
                _ = RunAsync(lease, "for (;;);").ContinueWith(i => i.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        Assert.AreEqual(1, await InTime(pool.RunAsync(() => Task.FromResult(1))));
    }

    /// <summary>
    /// While an engine may be stuck, work goes to another that has room.
    /// </summary>
    [TestMethod]
    public async Task Work_goes_to_another_engine_meanwhile()
    {
        await using var pool = CreatePool(2);
        await pool.PrepareAsync();
        await AbandonAsync(pool, "for (;;);");

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 4; i++)
            await InTime(pool.RunAsync(() => Task.FromResult(1)));

        // Behind the stuck script, none of them would have been answered.
        Assert.IsTrue(watch.Elapsed < Deadline);
    }

    /// <summary>
    /// Work that is long, and waited for, is left alone.
    /// </summary>
    [TestMethod]
    public async Task Long_work_that_is_wanted_is_left_alone()
    {
        await using var pool = CreatePool(1);
        await pool.PrepareAsync();
        var engine = pool.GetStatistics().Engines.Single().Id;

        Assert.AreEqual(1, await InTime(pool.RunAsync(() =>
        {
            JSValue.RunScript(Busy);
            return Task.FromResult(1);
        })));

        Assert.AreEqual(engine, pool.GetStatistics().Engines.Single().Id);
    }

    /// <summary>
    /// Work given up on that only waits, as for a <c>fetch</c>, does not cost the engine it waits on.
    /// </summary>
    [TestMethod]
    public async Task An_engine_that_answers_is_kept()
    {
        await using var pool = CreatePool(1);
        await pool.PrepareAsync();
        var engine = pool.GetStatistics().Engines.Single().Id;

        using (var lease = await pool.AcquireAsync())
            _ = lease.RunAsync(async () =>
            {
                await Task.Delay(2000);
                return 1;
            });

        await Task.Delay(1000);
        Assert.AreEqual(engine, pool.GetStatistics().Engines.Single().Id);
        Assert.AreEqual(1, await InTime(pool.RunAsync(() => Task.FromResult(1))));
    }

    /// <summary>
    /// An engine replaced while someone still waits for work on it finishes that first.
    /// </summary>
    [TestMethod]
    public async Task Whoever_still_waits_on_a_replaced_engine_is_answered()
    {
        await using var pool = CreatePool(1);
        using var waiting = await pool.AcquireAsync();
        var wanted = waiting.RunAsync(() =>
        {
            JSValue.RunScript(Busy);
            return Task.FromResult("done");
        });

        // Given up on, behind it.
        using (var lease = await pool.AcquireAsync())
            _ = lease.RunAsync(() => Task.FromResult(1));

        Assert.AreEqual(1, await InTime(pool.RunAsync(() => Task.FromResult(1))));
        Assert.AreEqual("done", await InTime(wanted));
    }

    /// <summary>
    /// JavaScript that .NET runs at JavaScript's call cannot be ended: its engine is left, and counts against the most there
    /// may be, until it returns.
    /// </summary>
    [TestMethod]
    public async Task A_script_that_cannot_be_ended_keeps_its_place()
    {
        await using var pool = CreatePool(1, TimeSpan.FromMilliseconds(500));

        using (var lease = await pool.AcquireAsync())
        {
            lease.Run(() =>
            {
                var global = JSValue.Global;
                global["busy"] = JSValue.CreateFunction("busy", _ =>
                {
                    JSValue.RunScript(Busy);
                    return default;
                });
                return true;
            });
        }

        await AbandonAsync(pool, "setTimeout(() => busy(), 1);");
        await Task.Delay(1000);

        await Assert.ThrowsExactlyAsync<TimeoutException>(async () => await pool.RunAsync(() => Task.FromResult(1)));
        Assert.AreEqual(0, pool.GetStatistics().Engines.Count);

        // Once it has returned, its place is free again.
        await Task.Delay(3000);
        Assert.AreEqual(1, await InTime(pool.RunAsync(() => Task.FromResult(1))));
    }

    /// <summary>
    /// A script the event loop started cannot be ended either where there are async hooks, which has Node exit: the process
    /// lives.
    /// </summary>
    [TestMethod]
    public async Task A_script_under_async_hooks_is_left()
    {
        await using var pool = CreatePool(1, TimeSpan.FromMilliseconds(500));
        await AbandonAsync(pool, "require('async_hooks').createHook({ init() { } }).enable(); setTimeout(() => " + Busy + ", 1);");
        await Task.Delay(1000);

        await Assert.ThrowsExactlyAsync<TimeoutException>(async () => await pool.RunAsync(() => Task.FromResult(1)));

        // Once it has returned, its place is free again.
        await Task.Delay(3000);
        Assert.AreEqual(1, await InTime(pool.RunAsync(() => Task.FromResult(1))));
    }

    /// <summary>
    /// Disposing of a pool does not wait for a script that never returns.
    /// </summary>
    [TestMethod]
    public async Task A_pool_with_a_stuck_engine_is_disposed()
    {
        var pool = CreatePool(1);
        await AbandonAsync(pool, "for (;;);");

        await InTime(Task.Run(async () =>
        {
            await pool.DisposeAsync();
            return true;
        }));
    }

    /// <summary>
    /// A provider of no services.
    /// </summary>
    sealed class NoServices : IServiceProvider
    {

        /// <summary>
        /// Provides nothing.
        /// </summary>
        /// <param name="serviceType">The service asked for.</param>
        public object? GetService(Type serviceType) => null;

    }

}
