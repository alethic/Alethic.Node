using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Alethic.Node;

/// <summary>
/// A pool of embedded Node engines.
/// </summary>
/// <remarks>
/// This is a concrete facility, not an abstraction: it is libnode, on purpose, and code holding a
/// lease writes ordinary node-api-dotnet against the engine's runtime. Engines exist for
/// parallelism — JavaScript runs on one thread each, so throughput past a single core needs more of
/// them — and are created as demand requires, up to the configured size. A lease claims capacity on
/// one engine rather than the engine itself; many leases share an engine concurrently, because
/// everything awaited inside it yields to its event loop.
///
/// Each engine has a limit of its own, which an acquisition must find room under. In
/// <see cref="NodeEnginePoolMode.Fixed"/> mode it is <see cref="NodeEnginePoolOptions.MaxConcurrencyPerEngine"/>; in
/// <see cref="NodeEnginePoolMode.Adaptive"/> mode the pool learns it from the engine's event-loop delay. Where no
/// engine has room and no other may be started, the acquisition waits its turn, first come first served.
/// </remarks>
public sealed class NodeEnginePool : IAsyncDisposable
{

    /// <summary>
    /// The name of the meter every pool's metrics are under: <c>Alethic.Node</c>.
    /// </summary>
    /// <remarks>
    /// Gauges, observed from <see cref="GetStatistics"/> when a collector asks: the engines running, the acquisitions
    /// waiting and whether the pool is overloaded, and for each engine, tagged <c>engine</c> with its id, its leases,
    /// limit, event-loop delay, heap in use, committed and limit, and external memory. Counters: leases returned,
    /// acquisitions refused by reason, engines started and retired. And a histogram of how long served acquisitions
    /// waited in line. With no collector listening, none of it costs anything.
    /// </remarks>
    public const string MeterName = "Alethic.Node";

    /// <summary>
    /// The last engine id given out, across every pool in the process.
    /// </summary>
    static int lastEngineId;

    readonly NodeEnginePoolOptions options;
    readonly IServiceProvider services;
    readonly ILoggerFactory loggerFactory;
    readonly ILogger logger;

    readonly object sync = new();
    readonly List<NodeEngine> engines = [];
    readonly LinkedList<Waiter> waiters = new();
    readonly List<NodeEngine> retiring = [];
    readonly EngineCountClimber climber = new();
    readonly CancellationTokenSource stopping = new();
    readonly NodeEnginePoolMetrics metrics;
    readonly Task? adapting;

    /// <summary>
    /// How many engines the pool runs: <see cref="NodeEnginePoolOptions.EngineCount"/> where it is fixed, and where it
    /// adapts, what it has learned, from <see cref="NodeEnginePoolOptions.MinEngineCount"/>. Under the lock.
    /// </summary>
    int targetEngines;

    /// <summary>
    /// The most acquisitions waiting at once since the pool last adapted. Under the lock.
    /// </summary>
    int queuedPeak;

    /// <summary>
    /// The leases returned since the pool last adapted. Under the lock.
    /// </summary>
    long completed;

    /// <summary>
    /// When the line of acquisitions was last empty, as a <see cref="Stopwatch"/> timestamp. Under the lock.
    /// </summary>
    long lastEmpty = Stopwatch.GetTimestamp();

    /// <summary>
    /// The memory load when the pool last adapted. Under the lock.
    /// </summary>
    double? memoryLoad;

    /// <summary>
    /// Engines being started, which count against the pool's size before they join it.
    /// </summary>
    int starting;

    /// <summary>
    /// Engines replaced whose script could not be ended, which still have a thread each, and so count against the most
    /// engines there may be. Under the lock.
    /// </summary>
    int lost;

    /// <summary>
    /// When the pool last adapted, which began the window the leases completed are counted in, as a
    /// <see cref="Stopwatch"/> timestamp from <see cref="ReadWindowClock"/>. Under the lock.
    /// </summary>
    long windowStarted;

    bool disposed;

    /// <summary>
    /// Initializes a new instance.
    /// </summary>
    /// <param name="options">How the pool is configured.</param>
    /// <param name="loggerFactory">Where the pool and its engines log.</param>
    /// <param name="services">What <see cref="NodeEnginePoolOptions.ConfigureEngine"/> is given.</param>
    public NodeEnginePool(IOptions<NodeEnginePoolOptions> options, ILoggerFactory loggerFactory, IServiceProvider services)
        : this(options?.Value!, loggerFactory, services)
    {

    }

    /// <summary>
    /// Initializes a new instance.
    /// </summary>
    /// <param name="options">How the pool is configured.</param>
    /// <param name="loggerFactory">Where the pool and its engines log.</param>
    /// <param name="services">What <see cref="NodeEnginePoolOptions.ConfigureEngine"/> is given.</param>
    public NodeEnginePool(NodeEnginePoolOptions options, ILoggerFactory loggerFactory, IServiceProvider services)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        this.services = services ?? throw new ArgumentNullException(nameof(services));
        windowStarted = ReadWindowClock();

        if (options.MinConcurrencyPerEngine > options.MaxConcurrencyPerEngine)
            throw new ArgumentException("The least concurrency per engine is more than the most.", nameof(options));
        if (options.Mode == NodeEnginePoolMode.Adaptive && options.MinEngineCount > options.EngineCount)
            throw new ArgumentException("The fewest engines is more than the most.", nameof(options));

        targetEngines = options.Mode == NodeEnginePoolMode.Adaptive ? options.MinEngineCount : options.EngineCount;

        logger = loggerFactory.CreateLogger<NodeEnginePool>();
        metrics = new NodeEnginePoolMetrics(GetStatistics);

        if (options.Mode == NodeEnginePoolMode.Adaptive)
            adapting = Task.Run(() => AdaptLoopAsync(stopping.Token));
    }

    /// <summary>
    /// Takes a lease on whichever engine is carrying the least work for its limit.
    /// </summary>
    /// <remarks>
    /// The lease must be disposed, whether or not anything was done with it, or its capacity never
    /// returns.
    /// </remarks>
    /// <param name="cancellationToken">Abandons the acquisition.</param>
    /// <exception cref="TimeoutException">No capacity came free within <see cref="NodeEnginePoolOptions.AcquireTimeout"/>,
    /// or, the pool being overloaded, <see cref="NodeEnginePoolOptions.OverloadAcquireTimeout"/>.</exception>
    public async Task<NodeEngineLease> AcquireAsync(CancellationToken cancellationToken = default)
    {
        if (Enter(false, out var waiter) is { } claimed)
            return new NodeEngineLease(this, claimed);

        if (waiter is null)
            return new NodeEngineLease(this, await StartAndClaimAsync(cancellationToken));

        return new NodeEngineLease(this, await WaitAsync(waiter, cancellationToken));
    }

    /// <summary>
    /// Claims room on an engine where one has it, and otherwise takes a place in line, or, where the pool has yet to
    /// reach its size, leaves the caller an engine to start.
    /// </summary>
    /// <param name="blocking">Whether the caller blocks while it waits.</param>
    /// <param name="waiter">The place in line; <see langword="null"/> where there is an engine, or one to start, which
    /// is then counted in <see cref="starting"/>.</param>
    /// <returns>The engine, where one had room.</returns>
    NodeEngine? Enter(bool blocking, out Waiter? waiter)
    {
        waiter = null;

        lock (sync)
        {
            if (disposed)
                throw new ObjectDisposedException(GetType().Name);

            if (TryClaim() is { } claimed)
                return claimed;

            // A free engine is always preferable to a new one: creating an engine costs a thread and
            // re-evaluating every module it will need, which is far more than queueing behind a
            // running one for the moment it takes to yield.
            if (CanStart())
            {
                starting++;
            }
            else
            {
                var now = Stopwatch.GetTimestamp();

                // Empty until now.
                if (waiters.Count == 0)
                    lastEmpty = now;

                waiter = new Waiter(now, Overloaded(now) ? options.OverloadAcquireTimeout : options.AcquireTimeout, blocking);
                waiter.Node = waiters.AddLast(waiter);
                queuedPeak = Math.Max(queuedPeak, waiters.Count);
            }
        }

        return null;
    }

    /// <summary>
    /// Acquires a lease, blocking while the pool grows an engine if it must.
    /// </summary>
    /// <remarks>
    /// The synchronous face of <see cref="AcquireAsync"/>: acquisition against a warm pool is
    /// immediate, and a cold one costs an engine's startup — a wait the caller has chosen to stand
    /// in rather than await.
    /// </remarks>
    public NodeEngineLease Acquire()
    {
        return Acquire(CancellationToken.None);
    }

    /// <summary>
    /// Acquires a lease, blocking while the pool grows an engine if it must.
    /// </summary>
    /// <remarks>
    /// Needs no thread but the caller's: whoever returns the room or starts the engine wakes it directly, and it times
    /// its own wait. So callers that block on every thread the thread pool has are still served. Nor does it wait on
    /// the caller's synchronization context.
    /// </remarks>
    /// <param name="cancellationToken">Abandons the acquisition.</param>
    /// <exception cref="TimeoutException">No capacity came free within <see cref="NodeEnginePoolOptions.AcquireTimeout"/>,
    /// or, the pool being overloaded, <see cref="NodeEnginePoolOptions.OverloadAcquireTimeout"/>.</exception>
    public NodeEngineLease Acquire(CancellationToken cancellationToken)
    {
        if (Enter(true, out var waiter) is { } claimed)
            return new NodeEngineLease(this, claimed);

        if (waiter is null)
            return new NodeEngineLease(this, StartAndClaimAsync(cancellationToken, blocking: true).GetAwaiter().GetResult());

        return new NodeEngineLease(this, Wait(waiter, cancellationToken));
    }

    /// <summary>
    /// Runs one piece of work against a module, on whichever engine is carrying the least, and
    /// returns the capacity when it completes.
    /// </summary>
    /// <remarks>
    /// The one-shot form: a single call needs no checkout ceremony. Take a lease instead when
    /// several steps must share one engine — successive one-shots may land on different engines,
    /// which different per-engine module state would notice — or when the claim must outlive the
    /// call, as a streamed result does.
    /// </remarks>
    /// <typeparam name="T">What the work produces.</typeparam>
    /// <param name="module">The module.</param>
    /// <param name="work">The work, on the engine's thread, given the module's exports.</param>
    /// <param name="cancellationToken">Abandons the acquisition, and is handed to the module's loading.</param>
    public async Task<T> RunAsync<T>(NodeModuleSource module, Func<Microsoft.JavaScript.NodeApi.JSValue, Task<T>> work, CancellationToken cancellationToken = default)
    {
        await using var lease = await AcquireAsync(cancellationToken);
        return await lease.RunAsync(module, work, cancellationToken);
    }

    /// <summary>
    /// Runs one piece of work on an engine's thread, module-free, and returns the capacity when it
    /// completes.
    /// </summary>
    /// <typeparam name="T">What the work produces.</typeparam>
    /// <param name="work">The work, on the engine's thread.</param>
    /// <param name="cancellationToken">Abandons the acquisition.</param>
    public async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
    {
        await using var lease = await AcquireAsync(cancellationToken);
        return await lease.RunAsync(work);
    }

    /// <summary>
    /// Runs one piece of synchronous work against a module, blocking until it returns.
    /// </summary>
    /// <remarks>
    /// The synchronous one-shot, for work whose value is produced synchronously on the engine's
    /// thread. Promise-shaped work stays on <see cref="RunAsync{T}(NodeModuleSource, Func{Microsoft.JavaScript.NodeApi.JSValue, Task{T}}, CancellationToken)"/>:
    /// a promise settles when the engine's loop turns, which no blocked thread can wait out.
    /// </remarks>
    /// <typeparam name="T">What the work produces.</typeparam>
    /// <param name="module">The module.</param>
    /// <param name="work">The work, on the engine's thread, given the module's exports.</param>
    public T Run<T>(NodeModuleSource module, Func<Microsoft.JavaScript.NodeApi.JSValue, T> work)
    {
        using var lease = Acquire();
        return lease.Run(module, work);
    }

    /// <summary>
    /// Runs one piece of synchronous work on an engine's thread, module-free, blocking until it
    /// returns.
    /// </summary>
    /// <typeparam name="T">What the work produces.</typeparam>
    /// <param name="work">The work, on the engine's thread.</param>
    public T Run<T>(Func<T> work)
    {
        using var lease = Acquire();
        return lease.Run(work);
    }

    /// <summary>
    /// Brings the pool to its size, running the given warmup against each engine: <see cref="NodeEnginePoolOptions.EngineCount"/>
    /// engines, or, adapting, <see cref="NodeEnginePoolOptions.MinEngineCount"/>, the rest being the pool's to learn.
    /// </summary>
    /// <remarks>
    /// Standing engines up and evaluating modules both stall the engine they run on, so doing it
    /// during startup keeps the cost out of whichever request happens to arrive first.
    /// </remarks>
    /// <param name="warm">Run against each engine, on a lease of its own outside the engine's limit.</param>
    /// <param name="cancellationToken">Abandons the preparation.</param>
    public async Task PrepareAsync(Func<NodeEngineLease, Task>? warm = null, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            lock (sync)
            {
                if (disposed)
                    throw new ObjectDisposedException(GetType().Name);

                if (engines.Count + starting >= targetEngines)
                    break;

                starting++;
            }

            await StartAndAddAsync(cancellationToken);
        }

        if (warm is null)
            return;

        foreach (var engine in Snapshot())
        {
            lock (sync)
                engine.InFlight++;

            await using var lease = new NodeEngineLease(this, engine);
            await warm(lease);
        }
    }

    /// <summary>
    /// The pool as it stands: each engine's limit, load, delay and heap, and the acquisitions waiting. Answered at once,
    /// from what the pool and its engines have recorded, without asking any engine's thread.
    /// </summary>
    public NodeEnginePoolStatistics GetStatistics()
    {
        lock (sync)
        {
            var statistics = new NodeEngineStatistics[engines.Count];
            for (var i = 0; i < engines.Count; i++)
            {
                var engine = engines[i];
                var heap = engine.Heap;
                statistics[i] = new NodeEngineStatistics(engine.Id, engine.InFlight, engine.Limit, engine.LoopDelay, heap.Used, heap.Total, heap.Limit, heap.External);
            }

            return new NodeEnginePoolStatistics(statistics, waiters.Count, Overloaded(Stopwatch.GetTimestamp()), memoryLoad);
        }
    }

    /// <summary>
    /// Returns a lease's capacity to the pool, and hands it to whoever is waiting.
    /// </summary>
    /// <param name="engine">The engine the lease was held against.</param>
    /// <param name="unfinished">Whether work started on the lease has yet to finish, which whoever returned it has given
    /// up on.</param>
    internal void Release(NodeEngine engine, bool unfinished)
    {
        var stop = false;
        var check = false;

        lock (sync)
        {
            engine.InFlight--;
            completed++;

            if (engine.InFlight == 0)
            {
                engine.IdleSince = Stopwatch.GetTimestamp();

                // A retired engine stops with the last lease it held.
                if (engine.Retiring && retiring.Remove(engine))
                    stop = true;
            }

            if (unfinished && disposed == false && engine.Retiring == false && engine.Suspect == false)
                check = engine.Suspect = true;
        }

        metrics.LeaseReturned();

        if (stop)
            Stop(engine);
        if (check)
            _ = CheckAsync(engine);

        Dispatch();
    }

    /// <summary>
    /// Whether the pool has yet to reach its size. Under the lock.
    /// </summary>
    bool CanStart()
    {
        return engines.Count + starting < targetEngines && engines.Count + starting + lost < options.EngineCount;
    }

    /// <summary>
    /// Asks an engine whose work was given up on whether it still answers, and replaces it where it does not.
    /// </summary>
    /// <param name="engine">The engine.</param>
    async Task CheckAsync(NodeEngine engine)
    {
        try
        {
            if (await engine.AnswersAsync(options.UnresponsiveTimeout))
            {
                lock (sync)
                    engine.Suspect = false;

                Dispatch();
                return;
            }

            NodeEngine? stop;

            lock (sync)
            {
                // Gone already, or the pool is.
                if (disposed || engines.Contains(engine) == false)
                    return;

                logger.LogWarning("Replacing a Node engine that has not answered for {Timeout}: work on it was given up on, and its JavaScript does not return.", options.UnresponsiveTimeout);
                stop = Retire(engine);
            }

            // Where others still wait for work of their own there, what was given up on is ended, and theirs goes on.
            if (stop is not null)
                Stop(stop);
            else
                _ = engine.EndAbandonedAsync();

            await StartForWaitersAsync();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not replace a Node engine that no longer answers.");
        }
    }

    /// <summary>
    /// Starts an engine where the pool has come to have room for one and there are acquisitions in line, which wait for
    /// room on an engine and start none. Whoever comes later starts one as they need it.
    /// </summary>
    async Task StartForWaitersAsync()
    {
        lock (sync)
        {
            if (disposed || waiters.Count == 0 || CanStart() == false)
                return;

            starting++;
        }

        await StartAndAddAsync(stopping.Token);
    }

    /// <summary>
    /// Reads every engine's event-loop delay, and sets each engine's limit from it. What the pool does by itself every
    /// <see cref="NodeEnginePoolOptions.AdaptInterval"/> in <see cref="NodeEnginePoolMode.Adaptive"/> mode; in any other,
    /// nothing.
    /// </summary>
    /// <remarks>
    /// An engine's delay over the window is how long the work posted to it waited before its thread ran it, measured
    /// from the leases themselves; see <see cref="NodeEngine.ReadWait"/>.
    /// </remarks>
    /// <param name="cancellationToken">Abandons the reading.</param>
    internal async Task AdaptAsync(CancellationToken cancellationToken = default)
    {
        if (options.Mode != NodeEnginePoolMode.Adaptive)
            return;

        var now = Stopwatch.GetTimestamp();
        var clock = ReadWindowClock();
        var start = false;
        NodeEngine? stop = null;

        // Read outside the lock: it asks the system.
        var load = (options.ReadMemoryLoad ?? MemoryLoad.Read)();

        lock (sync)
        {
            if (disposed)
                return;

            memoryLoad = load;

            // Scarce memory holds the pool at the engines it has: every engine is a heap.
            var room = load is { } l && l >= options.MemoryLoadLimit ? engines.Count + starting : options.EngineCount;

            var window = Milliseconds(windowStarted, clock) / 1000;
            windowStarted = clock;

            foreach (var engine in engines)
            {
                var delay = engine.ReadWait(now);

                var limit = AdaptiveConcurrency.Next(engine.Limit, delay, engine.Peak, options.MinConcurrencyPerEngine, options.MaxConcurrencyPerEngine, options.TargetEventLoopDelay.TotalMilliseconds);
                if (limit != engine.Limit)
                    logger.LogDebug("Node engine limit {From} to {To}: event-loop delay {Delay:0.0} ms, peak {Peak}.", engine.Limit, limit, delay, engine.Peak);

                engine.LoopDelay = delay;
                engine.Limit = limit;
                engine.Peak = engine.InFlight;
            }

            var throughput = window > 0 ? completed / window : 0;
            var saturated = queuedPeak > 0;
            completed = 0;
            queuedPeak = waiters.Count;

            switch (climber.Next(engines.Count + starting, room, throughput, saturated))
            {
                case EngineCountDecision.Grow:
                    logger.LogDebug("Trying another Node engine: {Throughput:0.0} leases a second with {Count}, and acquisitions waiting.", throughput, engines.Count);
                    targetEngines = Math.Min(options.EngineCount, targetEngines + 1);
                    if (CanStart())
                    {
                        starting++;
                        start = true;
                    }

                    break;

                case EngineCountDecision.Shrink:
                    logger.LogDebug("Retiring the Node engine on trial: {Throughput:0.0} leases a second with {Count} is no better.", throughput, engines.Count);
                    targetEngines = Math.Max(options.MinEngineCount, targetEngines - 1);
                    stop = RetireLeastLoaded();
                    break;

                default:
                    if (climber.OnTrial == false && Idlest(now) is { } idle)
                    {
                        logger.LogDebug("Retiring an idle Node engine.");
                        targetEngines = Math.Max(options.MinEngineCount, targetEngines - 1);
                        stop = Retire(idle);
                    }

                    break;
            }
        }

        if (stop is not null)
            Stop(stop);

        if (start)
        {
            try
            {
                await StartAndAddAsync(cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Could not start another Node engine.");
            }
        }

        // A limit that rose, or an engine that started, has room for whoever is waiting.
        Dispatch();
    }

    /// <summary>
    /// The engine longest idle past <see cref="NodeEnginePoolOptions.EngineIdleTimeout"/>, where the pool runs more
    /// than its fewest; nothing otherwise. Under the lock.
    /// </summary>
    /// <param name="now">The time, as a <see cref="Stopwatch"/> timestamp.</param>
    NodeEngine? Idlest(long now)
    {
        if (engines.Count <= options.MinEngineCount)
            return null;

        NodeEngine? idlest = null;

        foreach (var engine in engines)
            if (engine.InFlight == 0 && Milliseconds(engine.IdleSince, now) >= options.EngineIdleTimeout.TotalMilliseconds)
                if (idlest is null || engine.IdleSince < idlest.IdleSince)
                    idlest = engine;

        return idlest;
    }

    /// <summary>
    /// Retires the engine carrying the least, the newest of those carrying as little, where the pool runs more than its
    /// fewest. Under the lock.
    /// </summary>
    /// <returns>The engine, where it holds no lease and may be stopped now.</returns>
    NodeEngine? RetireLeastLoaded()
    {
        if (engines.Count <= options.MinEngineCount)
            return null;

        var least = engines[engines.Count - 1];
        for (var i = engines.Count - 2; i >= 0; i--)
            if (engines[i].InFlight < least.InFlight)
                least = engines[i];

        return Retire(least);
    }

    /// <summary>
    /// Takes an engine out of the pool: it takes no more leases, and stops once the last it holds is returned. Under the
    /// lock.
    /// </summary>
    /// <param name="engine">The engine.</param>
    /// <returns>The engine, where it holds no lease and may be stopped now.</returns>
    NodeEngine? Retire(NodeEngine engine)
    {
        engines.Remove(engine);
        engine.Retiring = true;
        metrics.EngineRetired();

        if (engine.InFlight == 0)
            return engine;

        retiring.Add(engine);
        return null;
    }

    /// <summary>
    /// Stops a retired engine, in the background.
    /// </summary>
    /// <param name="engine">The engine.</param>
    void Stop(NodeEngine engine)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (await engine.StopAsync())
                    return;

                lock (sync)
                    lost++;

                await engine.CloseAsync();

                lock (sync)
                    lost--;

                await StartForWaitersAsync();
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not stop a retired Node engine.");
            }
        });
    }

    /// <summary>
    /// The time between two <see cref="Stopwatch"/> timestamps, in milliseconds.
    /// </summary>
    /// <param name="from">The earlier.</param>
    /// <param name="to">The later.</param>
    static double Milliseconds(long from, long to)
    {
        return Math.Max(0, to - from) * 1000.0 / Stopwatch.Frequency;
    }

    /// <summary>
    /// The time the throughput window is measured by, as a <see cref="Stopwatch"/> timestamp: the stopwatch's, or a test's
    /// clock.
    /// </summary>
    long ReadWindowClock()
    {
        return (options.ReadWindowClock ?? Stopwatch.GetTimestamp)();
    }

    /// <summary>
    /// Adapts the limits every interval until the pool is disposed.
    /// </summary>
    /// <param name="cancellationToken">Stops it.</param>
    async Task AdaptLoopAsync(CancellationToken cancellationToken)
    {
        while (cancellationToken.IsCancellationRequested == false)
        {
            try
            {
                await Task.Delay(options.AdaptInterval, cancellationToken);
                await AdaptAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not adapt the Node engine pool's limits.");
            }
        }
    }

    /// <summary>
    /// Claims room on the engine carrying the least for its limit, and never on one being asked whether it still answers;
    /// nothing, where none has room. Under the lock.
    /// </summary>
    NodeEngine? TryClaim()
    {
        NodeEngine? best = null;
        var load = double.MaxValue;

        foreach (var engine in engines)
        {
            if (engine.Suspect || engine.InFlight >= engine.Limit)
                continue;

            var current = engine.InFlight / (double)engine.Limit;
            if (current < load)
            {
                best = engine;
                load = current;
            }
        }

        if (best is not null)
        {
            best.InFlight++;
            best.Peak = Math.Max(best.Peak, best.InFlight);
        }

        return best;
    }

    /// <summary>
    /// Hands whatever room the engines have to whoever is waiting, in turn.
    /// </summary>
    /// <remarks>
    /// Overloaded, an acquisition that has already waited longer than
    /// <see cref="NodeEnginePoolOptions.OverloadAcquireTimeout"/> is refused rather than served late, and the room goes
    /// to the next.
    /// </remarks>
    void Dispatch()
    {
        lock (sync)
        {
            var now = Stopwatch.GetTimestamp();

            while (waiters.First is { } first)
            {
                var waiter = first.Value;

                if (Overloaded(now) && Milliseconds(waiter.Enqueued, now) > options.OverloadAcquireTimeout.TotalMilliseconds)
                {
                    waiters.RemoveFirst();
                    waiter.Node = null;
                    waiter.Completion.TrySetException(Overload());
                    metrics.AcquisitionRefused("overload");
                    continue;
                }

                if (TryClaim() is not { } engine)
                    break;

                waiters.RemoveFirst();
                waiter.Node = null;
                metrics.AcquisitionServed(Milliseconds(waiter.Enqueued, now));

                // Its continuation runs elsewhere, or is a blocked thread's waking, so completing it here does not run
                // anything under the lock.
                waiter.Completion.TrySetResult(engine);
            }

            if (waiters.Count == 0)
                lastEmpty = now;
        }
    }

    /// <summary>
    /// Whether acquisitions have gone on waiting, with none served in between, for longer than
    /// <see cref="NodeEnginePoolOptions.OverloadInterval"/>. Under the lock.
    /// </summary>
    /// <param name="now">The time, as a <see cref="Stopwatch"/> timestamp.</param>
    bool Overloaded(long now)
    {
        return options.OverloadInterval is { } interval && waiters.Count > 0 && Milliseconds(lastEmpty, now) > interval.TotalMilliseconds;
    }

    /// <summary>
    /// What an acquisition refused for overload fails with.
    /// </summary>
    TimeoutException Overload()
    {
        return new TimeoutException($"The Node engine pool is overloaded: no capacity within {options.OverloadAcquireTimeout}.");
    }

    /// <summary>
    /// Waits for room on an engine, until the acquisition times out or is cancelled.
    /// </summary>
    /// <param name="waiter">The waiting acquisition, already in line.</param>
    /// <param name="cancellationToken">Abandons it.</param>
    async Task<NodeEngine> WaitAsync(Waiter waiter, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(waiter.Timeout);
        using var registration = timeout.Token.Register(() => TimeOut(waiter));
        using var cancellation = cancellationToken.Register(() => Abandon(waiter, new OperationCanceledException(cancellationToken), "cancelled"));

        return await waiter.Completion.Task;
    }

    /// <summary>
    /// Waits for room on an engine, as <see cref="WaitAsync"/> does, blocking.
    /// </summary>
    /// <param name="waiter">The waiting acquisition, already in line, and made to be blocked for.</param>
    /// <param name="cancellationToken">Abandons it.</param>
    NodeEngine Wait(Waiter waiter, CancellationToken cancellationToken)
    {
        var task = waiter.Completion.Task;

        try
        {
            if (task.Wait((int)waiter.Timeout.TotalMilliseconds, cancellationToken) == false)
                TimeOut(waiter);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Abandon(waiter, new OperationCanceledException(cancellationToken), "cancelled");
        }
        catch (AggregateException)
        {
            // Thrown below, as itself.
        }

        // Abandoned, or given room before it could be.
        return task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Takes an acquisition out of line because its time has run out.
    /// </summary>
    /// <param name="waiter">The waiting acquisition.</param>
    void TimeOut(Waiter waiter)
    {
        if (waiter.Timeout != options.AcquireTimeout)
            Abandon(waiter, Overload(), "overload");
        else
            Abandon(waiter, new TimeoutException($"No capacity in the Node engine pool within {options.AcquireTimeout}."), "timeout");
    }

    /// <summary>
    /// Takes an acquisition out of line and fails it, unless it has already been given room.
    /// </summary>
    /// <param name="waiter">The waiting acquisition.</param>
    /// <param name="exception">Why it fails.</param>
    /// <param name="reason">Why, for the metrics: timeout, overload or cancelled.</param>
    void Abandon(Waiter waiter, Exception exception, string reason)
    {
        lock (sync)
        {
            if (waiter.Node is not { } node)
                return;

            waiters.Remove(node);
            waiter.Node = null;
            waiter.Completion.TrySetException(exception);

            if (waiters.Count == 0)
                lastEmpty = Stopwatch.GetTimestamp();
        }

        metrics.AcquisitionRefused(reason);
    }

    /// <summary>
    /// Starts an engine for an acquisition, adds it to the pool and claims room on it.
    /// </summary>
    /// <param name="cancellationToken">Abandons the start.</param>
    /// <param name="blocking">Whether the caller blocks for it.</param>
    Task<NodeEngine> StartAndClaimAsync(CancellationToken cancellationToken, bool blocking = false)
    {
        return EngineStart.RunAsync(() => StartAndAddCoreAsync(cancellationToken, true), blocking);
    }

    /// <summary>
    /// Starts an engine, counted in <see cref="starting"/> by the caller, and adds it to the pool.
    /// </summary>
    /// <param name="cancellationToken">Abandons the start.</param>
    Task<NodeEngine> StartAndAddAsync(CancellationToken cancellationToken)
    {
        return EngineStart.RunAsync(() => StartAndAddCoreAsync(cancellationToken, false), false);
    }

    /// <summary>
    /// What <see cref="StartAndAddAsync"/> and <see cref="StartAndClaimAsync"/> do, on the thread made for it.
    /// </summary>
    /// <param name="cancellationToken">Abandons the start.</param>
    /// <param name="claim">Whether the starter claims room on it, as it joins, before anyone waiting is given any.</param>
    async Task<NodeEngine> StartAndAddCoreAsync(CancellationToken cancellationToken, bool claim)
    {
        NodeEngine engine;

        try
        {
            engine = await StartAsync(cancellationToken);
        }
        catch
        {
            lock (sync)
                starting--;

            // Its place is free again: an acquisition waiting on the pool's size may start one itself.
            Dispatch();
            throw;
        }

        var late = false;

        lock (sync)
        {
            starting--;

            if (disposed)
            {
                late = true;
            }
            else
            {
                engines.Add(engine);

                if (claim)
                {
                    engine.InFlight++;
                    engine.Peak = Math.Max(engine.Peak, engine.InFlight);
                }
            }
        }

        if (late)
        {
            await engine.DisposeAsync();
            throw new ObjectDisposedException(GetType().Name);
        }

        metrics.EngineStarted();

        // Whatever room the new engine has beyond what its starter takes goes to whoever is waiting.
        Dispatch();
        return engine;
    }

    /// <summary>
    /// Starts an engine and configures it, before it joins the pool.
    /// </summary>
    /// <param name="cancellationToken">Abandons the start.</param>
    async Task<NodeEngine> StartAsync(CancellationToken cancellationToken)
    {
        var engineLogger = loggerFactory.CreateLogger<NodeEngine>();
        engineLogger.LogDebug("Starting a Node engine.");

        var platform = NodeRuntimeHost.GetOrCreate(LibNodeLocator.Locate(options.LibNodePath));

        cancellationToken.ThrowIfCancellationRequested();

        // Standing a runtime up is synchronous and takes a couple of hundred milliseconds, so it
        // is kept off whichever thread happened to ask for it: see EngineStart.
        var engine = new NodeEngine(platform, options.BaseDirectory ?? AppContext.BaseDirectory, engineLogger, options.UnresponsiveTimeout);
        engine.Id = Interlocked.Increment(ref lastEngineId);
        engine.Limit = StartingLimit();
        engine.IdleSince = Stopwatch.GetTimestamp();

        // Before it joins the pool, so nothing can be handed an engine whose setup has not run.
        // A failure disposes it rather than leaving a live runtime nothing owns.
        if (options.ConfigureEngine is { } configure)
        {
            try
            {
                lock (sync)
                    engine.InFlight++;

                await using var lease = new NodeEngineLease(this, engine);
                await configure(services, lease);
            }
            catch
            {
                await engine.DisposeAsync();
                throw;
            }
        }

        return engine;
    }

    /// <summary>
    /// The limit a new engine starts at: what the engines running have learned, where there are any, and otherwise the
    /// most.
    /// </summary>
    /// <remarks>
    /// An engine is started when the others are saturated, and one that started at the most would take all the
    /// acquisitions waiting at once and run late for as many windows as it took its limit to fall to where the others'
    /// already were. What the others have learned about the work is the best guess for it.
    /// </remarks>
    int StartingLimit()
    {
        lock (sync)
        {
            if (engines.Count == 0)
                return options.MaxConcurrencyPerEngine;

            var total = 0;
            foreach (var engine in engines)
                total += engine.Limit;

            return Math.Max(options.MinConcurrencyPerEngine, (int)Math.Round(total / (double)engines.Count));
        }
    }

    /// <summary>
    /// Returns a stable copy of the current engines.
    /// </summary>
    NodeEngine[] Snapshot()
    {
        lock (sync)
            return [.. engines];
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Waiter[] abandoned;

        lock (sync)
        {
            if (disposed)
                return;

            disposed = true;
            abandoned = [.. waiters];
            waiters.Clear();

            // Out of line, so none that times out meanwhile tries to leave it.
            foreach (var waiter in abandoned)
                waiter.Node = null;
        }

        foreach (var waiter in abandoned)
            waiter.Completion.TrySetException(new ObjectDisposedException(GetType().Name));

        stopping.Cancel();
        if (adapting is not null)
            await adapting;

        NodeEngine[] retired;
        lock (sync)
        {
            retired = [.. retiring];
            retiring.Clear();
        }

        foreach (var engine in Snapshot().Concat(retired))
            await engine.DisposeAsync();

        stopping.Dispose();
        metrics.Dispose();
    }

    /// <summary>
    /// An acquisition waiting for room on an engine.
    /// </summary>
    sealed class Waiter
    {

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="enqueued">When it began waiting, as a <see cref="Stopwatch"/> timestamp.</param>
        /// <param name="timeout">How long it may wait.</param>
        /// <param name="blocking">Whether a thread blocks for it.</param>
        public Waiter(long enqueued, TimeSpan timeout, bool blocking)
        {
            Enqueued = enqueued;
            Timeout = timeout;

            // On .NET Framework, running continuations asynchronously has even a blocked thread woken by way of the
            // thread pool, which may have no thread to do it.
            Completion = new(blocking ? TaskCreationOptions.None : TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// When it began waiting, as a <see cref="Stopwatch"/> timestamp.
        /// </summary>
        public long Enqueued { get; }

        /// <summary>
        /// How long it may wait: <see cref="NodeEnginePoolOptions.AcquireTimeout"/>, or, where the pool was overloaded
        /// when it began, <see cref="NodeEnginePoolOptions.OverloadAcquireTimeout"/>.
        /// </summary>
        public TimeSpan Timeout { get; }

        /// <summary>
        /// Completed with the engine it is given room on, or failed.
        /// </summary>
        public TaskCompletionSource<NodeEngine> Completion { get; }

        /// <summary>
        /// Its place in line; <see langword="null"/> once it has left it. Under the pool's lock.
        /// </summary>
        public LinkedListNode<Waiter>? Node { get; set; }

    }

}
