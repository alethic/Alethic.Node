using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.Tests;

/// <summary>
/// <see cref="NodeEnginePool.Acquire(CancellationToken)"/>: acquiring while blocked, which takes no thread but the
/// caller's.
/// </summary>
[TestClass]
[DoNotParallelize]
public class NodeEnginePoolAcquireTests
{

    /// <summary>
    /// How long anything here may take: far longer than it does, for a machine that is slow or busy.
    /// </summary>
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A pool of one engine with one place.
    /// </summary>
    /// <param name="timeout">How long an acquisition waits.</param>
    static NodeEnginePool CreatePool(TimeSpan timeout)
    {
        return new NodeEnginePool(new NodeEnginePoolOptions() { EngineCount = 1, MaxConcurrencyPerEngine = 1, AcquireTimeout = timeout }, NullLoggerFactory.Instance, new NoServices());
    }

    /// <summary>
    /// An acquisition that is never given room times out, leaves the line, and leaves the pool working.
    /// </summary>
    [TestMethod]
    public async Task A_blocked_acquisition_times_out()
    {
        await using var pool = CreatePool(TimeSpan.FromMilliseconds(100));

        using (pool.Acquire())
        {
            Assert.ThrowsExactly<TimeoutException>(() => pool.Acquire());
            Assert.AreEqual(0, pool.GetStatistics().Queued);
        }

        using var lease = pool.Acquire();
        Assert.AreEqual(1, lease.Run(() => 1));
    }

    /// <summary>
    /// An acquisition that is cancelled stops waiting and leaves the line.
    /// </summary>
    [TestMethod]
    public async Task A_blocked_acquisition_is_cancelled()
    {
        await using var pool = CreatePool(Timeout.InfiniteTimeSpan);
        using var held = pool.Acquire();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var thrown = Assert.ThrowsExactly<OperationCanceledException>(() => pool.Acquire(cancel.Token));
        Assert.AreEqual(cancel.Token, thrown.CancellationToken);
        Assert.AreEqual(0, pool.GetStatistics().Queued);
    }

    /// <summary>
    /// An acquisition still waiting when the pool is disposed of fails.
    /// </summary>
    [TestMethod]
    public async Task A_blocked_acquisition_fails_when_the_pool_is_disposed()
    {
        var pool = CreatePool(Timeout.InfiniteTimeSpan);
        var held = pool.Acquire();
        Exception? failed = null;

        var thread = new Thread(() =>
        {
            try
            {
                pool.Acquire();
            }
            catch (Exception e)
            {
                failed = e;
            }
        }) { IsBackground = true };

        thread.Start();
        Assert.IsTrue(SpinWait.SpinUntil(() => pool.GetStatistics().Queued == 1, Deadline));

        await pool.DisposeAsync();
        Assert.IsTrue(thread.Join(Deadline));
        Assert.IsInstanceOfType<ObjectDisposedException>(failed);
        held.Dispose();
    }

    /// <summary>
    /// An engine whose configuration blocks on something asynchronous starts, for a caller that blocks for it.
    /// </summary>
    [TestMethod]
    public async Task Configuration_may_block_on_something_asynchronous()
    {
        static async Task ConfigureAsync(NodeEngineLease lease)
        {
            await Task.Delay(10);
            await lease.RunAsync(() => Task.FromResult(true));
        }

        await using var pool = new NodeEnginePool(new NodeEnginePoolOptions()
        {
            ConfigureEngine = (_, lease) =>
            {
                Assert.IsTrue(ConfigureAsync(lease).Wait(Deadline), "Configuration waited on the thread it blocked.");
                return Task.CompletedTask;
            },
        }, NullLoggerFactory.Instance, new NoServices());

        using var lease = pool.Acquire();
        Assert.AreEqual(1, lease.Run(() => 1));
    }

    /// <summary>
    /// Blocked callers holding every thread the thread pool may have are all served, in turn, from a pool with no engine
    /// running.
    /// </summary>
    [TestMethod]
    public async Task Callers_that_hold_every_thread_are_served()
    {
        ThreadPool.GetMinThreads(out var minWorkers, out var minPorts);
        ThreadPool.GetMaxThreads(out var maxWorkers, out var maxPorts);

        var threads = Environment.ProcessorCount;
        var callers = threads * 4;
        var failed = 0;

        await using var pool = CreatePool(TimeSpan.FromMinutes(5));
        using var done = new CountdownEvent(callers);

        try
        {
            Assert.IsTrue(ThreadPool.SetMinThreads(threads, minPorts));
            Assert.IsTrue(ThreadPool.SetMaxThreads(threads, maxPorts));

            for (var i = 0; i < callers; i++)
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        using var lease = pool.Acquire();
                        lease.Run(() => 1);
                    }
                    catch
                    {
                        Interlocked.Increment(ref failed);
                    }
                    finally
                    {
                        done.Signal();
                    }
                });

            var finished = done.Wait(Deadline);
            var left = done.CurrentCount;

            if (finished == false)
            {
                // Enough threads for those that are stuck to finish, so they do not outlive the test.
                ThreadPool.SetMaxThreads(maxWorkers, maxPorts);
                ThreadPool.SetMinThreads(callers * 3, minPorts);
                done.Wait(Deadline);
            }

            Assert.IsTrue(finished, $"{left} of {callers} callers were still waiting after {Deadline}, with {threads} threads.");
            Assert.AreEqual(0, failed);
        }
        finally
        {
            ThreadPool.SetMaxThreads(maxWorkers, maxPorts);
            ThreadPool.SetMinThreads(minWorkers, minPorts);
        }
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
