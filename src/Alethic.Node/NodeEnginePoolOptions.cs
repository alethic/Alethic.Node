using System;
using System.Threading.Tasks;

namespace Alethic.Node;

/// <summary>
/// Configures one pool of embedded Node engines.
/// </summary>
public class NodeEnginePoolOptions
{

    int engineCount = 32;
    int minEngineCount = 1;
    TimeSpan engineIdleTimeout = TimeSpan.FromSeconds(30);
    int minConcurrencyPerEngine = 1;
    int maxConcurrencyPerEngine = 4;
    TimeSpan targetEventLoopDelay = TimeSpan.FromMilliseconds(40);
    double memoryLoadLimit = 0.9;
    TimeSpan adaptInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How the pool sets its limits. <see cref="NodeEnginePoolMode.Adaptive"/> unless set.
    /// </summary>
    public NodeEnginePoolMode Mode { get; set; } = NodeEnginePoolMode.Adaptive;

    /// <summary>
    /// The most engines the pool may run. Defaults to 32, which an adaptive pool
    /// reaches only where each engine on the way raises its throughput. In <see cref="NodeEnginePoolMode.Fixed"/> mode,
    /// the number it runs, so set it there.
    /// </summary>
    /// <remarks>
    /// This must track the CPU the process is actually entitled to, and its default is deliberately not
    /// derived: the processor count reports the host's cores rather than a container's quota, so
    /// deriving one misleads badly under orchestration. Spare CPU with too few engines goes unused,
    /// and engines beyond the available CPU only contend with each other.
    ///
    /// An adaptive pool finds out for itself how many of them are worth running, but never more than this, for the
    /// same reason.
    /// </remarks>
    public int EngineCount
    {
        get => engineCount;
        set => engineCount = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "Engine count must be greater than zero.");
    }

    /// <summary>
    /// In <see cref="NodeEnginePoolMode.Adaptive"/> mode, the fewest engines the pool runs once it has started them.
    /// Defaults to one.
    /// </summary>
    /// <remarks>
    /// The pool starts this many as it needs them, as a fixed pool does. Above it, it adds an engine only where
    /// acquisitions have had to wait for capacity, and keeps it only where it raised how many leases the pool
    /// completes; it retires engines idle for <see cref="EngineIdleTimeout"/> back down to this.
    /// </remarks>
    public int MinEngineCount
    {
        get => minEngineCount;
        set => minEngineCount = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "Engine count must be greater than zero.");
    }

    /// <summary>
    /// In <see cref="NodeEnginePoolMode.Adaptive"/> mode, how long an engine holds no lease before the pool retires it,
    /// where it runs more than <see cref="MinEngineCount"/>. Defaults to thirty seconds.
    /// </summary>
    public TimeSpan EngineIdleTimeout
    {
        get => engineIdleTimeout;
        set => engineIdleTimeout = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(value), "The idle timeout must be greater than zero.");
    }

    /// <summary>
    /// Number of leases that may be held against one engine at a time. Defaults to four. In
    /// <see cref="NodeEnginePoolMode.Adaptive"/> mode, the most an engine's limit may rise to, and where it starts.
    /// </summary>
    /// <remarks>
    /// This is backpressure, not mutual exclusion. An engine overlaps many concurrent calls, since
    /// everything awaited inside it yields to its event loop; the gain flattens once concurrency
    /// covers the time spent waiting, and leaving it unbounded merely lets a slow dependency pile up
    /// work until memory runs out.
    /// </remarks>
    public int MaxConcurrencyPerEngine
    {
        get => maxConcurrencyPerEngine;
        set => maxConcurrencyPerEngine = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "Concurrency must be greater than zero.");
    }

    /// <summary>
    /// In <see cref="NodeEnginePoolMode.Adaptive"/> mode, the least an engine's limit may fall to. Defaults to one.
    /// </summary>
    public int MinConcurrencyPerEngine
    {
        get => minConcurrencyPerEngine;
        set => minConcurrencyPerEngine = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "Concurrency must be greater than zero.");
    }

    /// <summary>
    /// In <see cref="NodeEnginePoolMode.Adaptive"/> mode, the event-loop delay an engine is kept under: the 99th
    /// percentile over each <see cref="AdaptInterval"/>. Defaults to 40 milliseconds.
    /// </summary>
    /// <remarks>
    /// The delay is how late the engine's thread runs what is due on it, so it is what each request waits on top of
    /// its own work. Over the target, the engine's limit falls in proportion; under it, the limit may rise.
    /// </remarks>
    public TimeSpan TargetEventLoopDelay
    {
        get => targetEventLoopDelay;
        set => targetEventLoopDelay = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(value), "The target delay must be greater than zero.");
    }

    /// <summary>
    /// In <see cref="NodeEnginePoolMode.Adaptive"/> mode, the memory load above which the pool starts no engine of its
    /// own: the fraction of the memory the process may use that is in use, by everything. Defaults to 0.9.
    /// </summary>
    /// <remarks>
    /// Every engine is a heap, which the .NET garbage collector neither manages nor sees, so a pool that grows on its
    /// own judgment must not grow the process into the limit of its machine or container. The load is what the
    /// collector itself goes by: the physical memory in use against what is available, the whole machine's or the
    /// container's. On .NET Framework, which has no such figure, it is what Windows or Linux says, and on any other
    /// system nothing, which is no brake. What else runs there counts too, and on some systems so do the file pages
    /// cached in memory, which read as use though they would be given up on demand. The collector lives with that
    /// imprecision, and so does this: above the limit the pool holds at the engines it has, and a reading that is high
    /// for the wrong reason costs it growth, never an engine. It retires none for it.
    /// </remarks>
    public double MemoryLoadLimit
    {
        get => memoryLoadLimit;
        set => memoryLoadLimit = value > 0 && value <= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), "The memory load limit is a fraction from 0 to 1.");
    }

    /// <summary>
    /// Reads the memory load, for tests: the machine's, where unset.
    /// </summary>
    internal Func<double?>? ReadMemoryLoad { get; set; }

    /// <summary>
    /// Reads the clock the pool times its throughput windows by, for tests, as <see cref="System.Diagnostics.Stopwatch"/>
    /// timestamps: the stopwatch, where unset.
    /// </summary>
    internal Func<long>? ReadWindowClock { get; set; }

    /// <summary>
    /// In <see cref="NodeEnginePoolMode.Adaptive"/> mode, how often the pool reads its engines and adapts its limits.
    /// Defaults to one second. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> stops it adapting by itself.
    /// </summary>
    public TimeSpan AdaptInterval
    {
        get => adaptInterval;
        set => adaptInterval = value > TimeSpan.Zero || value == System.Threading.Timeout.InfiniteTimeSpan ? value : throw new ArgumentOutOfRangeException(nameof(value), "The interval must be greater than zero.");
    }

    /// <summary>
    /// How long an acquisition may wait for capacity before it is abandoned. Defaults to ten seconds.
    /// </summary>
    public TimeSpan AcquireTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long acquisitions may go on waiting, with none of them served in between, before the pool counts itself
    /// overloaded; unset, as by default, it never does.
    /// </summary>
    /// <remarks>
    /// A line that empties now and then is a burst, which waiting rides out. One that has not emptied for this long
    /// is a standing queue: the pool is not keeping up, and every acquisition waiting out
    /// <see cref="AcquireTimeout"/> only makes each later than the one before. Overloaded, the pool waits
    /// <see cref="OverloadAcquireTimeout"/> instead, and refuses acquisitions that have waited longer than that rather
    /// than serving them late: so it fails fast what it cannot do, and does what it can for those still on time.
    ///
    /// Controlled delay, as networks manage their queues, in the form services use for their request queues. It works
    /// in either <see cref="Mode"/>.
    /// </remarks>
    public TimeSpan? OverloadInterval { get; set; }

    /// <summary>
    /// How long an acquisition may wait for capacity while the pool is overloaded. Defaults to a hundred milliseconds.
    /// </summary>
    /// <remarks>
    /// Only where <see cref="OverloadInterval"/> is set.
    /// </remarks>
    public TimeSpan OverloadAcquireTimeout { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long an engine may go without answering, once a caller has given up on work it runs, before the pool
    /// replaces it. Defaults to two seconds; infinite, it never does.
    /// </summary>
    /// <remarks>
    /// JavaScript that does not return, as in a loop that never ends, holds its engine's one thread: nothing else on the
    /// engine runs again, and nothing in it can time the script out. An engine is asked only after a lease on it was
    /// returned with its work unfinished, as one whose caller's own timeout ran out is, so work that is long but wanted
    /// is left alone. The engine takes no more leases, and another is started as one is needed; those who hold a lease
    /// on it still may wait for it. Once none does, its script is ended, and its thread and memory are let go of.
    ///
    /// Where the script cannot be ended, being .NET's and JavaScript's calls into each other, its thread runs on, and the
    /// engine counts against <see cref="EngineCount"/> for as long as the process lasts.
    /// </remarks>
    public TimeSpan UnresponsiveTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Runs once against each engine as it starts, before anything else is given it.
    /// </summary>
    /// <remarks>
    /// Whatever an engine needs to be true before it answers anything: a global installed, a module
    /// warmed, a polyfill applied. It is handed a lease, which is the ordinary way to be on an
    /// engine's thread — inside it you are writing node-api-dotnet against that runtime, exactly as
    /// you would against a lease taken from the pool.
    ///
    /// Per engine, not per acquisition, and the engine does not join the pool until this returns. A
    /// throw fails the engine and disposes it rather than publishing one whose setup did not
    /// complete, on the same reasoning that a handler which cannot prepare fails the deployment: an
    /// engine that could not be configured is broken, and serving from it is worse than not having
    /// it.
    ///
    /// The provider comes with it because engines are allocated lazily, over the life of the
    /// process: one may stand up long after this was configured, and it should be configured against
    /// the container as it is then rather than against whatever was resolved and captured earlier.
    /// It is the root, engines being singletons — anything scoped is the delegate's own to scope.
    /// </remarks>
    public Func<IServiceProvider, NodeEngineLease, Task>? ConfigureEngine { get; set; }

    /// <summary>
    /// Path to the native Node library. Unset, it is found where the Microsoft.JavaScript.LibNode packages put it: under
    /// the application's <c>runtimes/&lt;rid&gt;/native</c>, beside a published application, or, for ASP.NET on .NET
    /// Framework, under the site's <c>bin</c>.
    /// </summary>
    public string? LibNodePath { get; set; }

    /// <summary>
    /// Root for Node's package resolution. Defaults to the application's base directory.
    /// </summary>
    /// <remarks>
    /// A module loaded by absolute path does not need this, and a self-contained bundle resolves
    /// nothing outward, so it matters only where a module reaches a <c>node_modules</c> directory.
    /// Node looks here and in parent directories, as it would for any program rooted at this path.
    /// </remarks>
    public string? BaseDirectory { get; set; }

}
