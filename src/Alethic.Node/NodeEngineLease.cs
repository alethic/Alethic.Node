using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.JavaScript.NodeApi;

namespace Alethic.Node;

/// <summary>
/// A claim on one engine's capacity, and the way onto its thread.
/// </summary>
/// <remarks>
/// Code inside <see cref="RunAsync{T}(Func{Task{T}})"/> executes on the engine's JavaScript thread
/// and writes ordinary node-api-dotnet — <see cref="JSValue"/>, <see cref="JSPromise"/>,
/// <see cref="JSReference"/> — under that library's own rules. The two that matter most: a
/// <see cref="JSValue"/> is valid only within the scope that produced it, and awaiting ends that
/// scope even without leaving the thread, so anything held across an await goes through a
/// <see cref="JSReference"/>; and nothing produced inside may escape except as plain .NET data.
///
/// Every promise-shaped member has an async form only: a promise settles when the engine's loop
/// turns, and a thread blocked inside a synchronous callback is exactly what stops it turning. The
/// synchronous twins — <see cref="Run{T}(Func{T})"/> and friends — exist for work whose value is
/// produced synchronously on the engine's thread, where they save a task's ceremony.
///
/// Disposal returns the capacity, nothing more. Work already posted to the engine runs to
/// completion regardless, which is what lets a caller start something long-lived and release its
/// claim by another route. The exception is JavaScript that does not return: where the lease is
/// returned with work unfinished and the engine no longer answers, the pool replaces the engine, and
/// ends its script once no other lease is held against it.
/// </remarks>
public sealed class NodeEngineLease : IDisposable, IAsyncDisposable
{

    readonly NodeEnginePool pool;
    readonly NodeEngine engine;

    /// <summary>
    /// The work started on the lease, which may be unfinished when it is returned. Under its own lock.
    /// </summary>
    readonly List<Task> started = [];

    /// <summary>
    /// Whether the lease has been returned, and with it whoever wanted its work gone.
    /// </summary>
    readonly Func<bool> abandoned;

    int released;

    /// <summary>
    /// Initializes a new instance.
    /// </summary>
    /// <param name="pool"></param>
    /// <param name="engine"></param>
    internal NodeEngineLease(NodeEnginePool pool, NodeEngine engine)
    {
        this.pool = pool;
        this.engine = engine;
        abandoned = () => Volatile.Read(ref released) != 0;
    }

    /// <summary>
    /// The engine this lease is held against, for per-engine bookkeeping within the package.
    /// </summary>
    internal NodeEngine Engine => engine;

    /// <summary>
    /// Runs work on the engine's JavaScript thread.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="work"></param>
    public Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        if (work is null)
            throw new ArgumentNullException(nameof(work));

        return Track(engine.RunAsync(work, abandoned));
    }

    /// <summary>
    /// Runs work on the engine's JavaScript thread against a module's exports, evaluating the module
    /// on this engine first if it has not been already.
    /// </summary>
    /// <remarks>
    /// The exports value handed to the callback is valid for the callback's initial scope; as ever,
    /// holding it across an await means taking a <see cref="JSReference"/> to it first.
    /// </remarks>
    /// <typeparam name="T"></typeparam>
    /// <param name="module"></param>
    /// <param name="work"></param>
    /// <param name="cancellationToken"></param>
    public Task<T> RunAsync<T>(NodeModuleSource module, Func<JSValue, Task<T>> work, CancellationToken cancellationToken = default)
    {
        if (module is null)
            throw new ArgumentNullException(nameof(module));
        if (work is null)
            throw new ArgumentNullException(nameof(work));

        return Track(engine.RunAsync(module, work, cancellationToken, abandoned));
    }

    /// <summary>
    /// Remembers work that has yet to finish.
    /// </summary>
    /// <typeparam name="T">What the work produces.</typeparam>
    /// <param name="task">The work.</param>
    Task<T> Track<T>(Task<T> task)
    {
        if (task.IsCompleted == false)
        {
            lock (started)
            {
                started.RemoveAll(i => i.IsCompleted);
                started.Add(task);
            }
        }

        return task;
    }

    /// <summary>
    /// Whether any work started on the lease has yet to finish.
    /// </summary>
    bool IsUnfinished()
    {
        lock (started)
            return started.Exists(i => i.IsCompleted == false);
    }

    /// <summary>
    /// Runs synchronous work on the engine's JavaScript thread, blocking until it returns.
    /// </summary>
    /// <remarks>
    /// For work whose value exists before the callback returns. A promise made inside still settles
    /// afterward — the loop resumes the moment the callback is done — but its result is not
    /// available here; work that must observe one belongs on <see cref="RunAsync{T}(Func{Task{T}})"/>.
    /// </remarks>
    /// <typeparam name="T"></typeparam>
    /// <param name="work"></param>
    public T Run<T>(Func<T> work)
    {
        if (work is null)
            throw new ArgumentNullException(nameof(work));

        return engine.Run(work);
    }

    /// <summary>
    /// Runs synchronous work on the engine's JavaScript thread against a module's exports,
    /// evaluating the module on this engine first if it has not been already.
    /// </summary>
    /// <remarks>
    /// CommonJS evaluation is itself synchronous, so the whole call is a real synchronous dispatch —
    /// only a source still being read from disk makes it wait on anything else.
    /// </remarks>
    /// <typeparam name="T"></typeparam>
    /// <param name="module"></param>
    /// <param name="work"></param>
    public T Run<T>(NodeModuleSource module, Func<JSValue, T> work)
    {
        if (module is null)
            throw new ArgumentNullException(nameof(module));
        if (work is null)
            throw new ArgumentNullException(nameof(work));

        return engine.Run(module, work);
    }

    /// <summary>
    /// Evaluates a module on this engine ahead of use.
    /// </summary>
    /// <param name="module"></param>
    /// <param name="cancellationToken"></param>
    public Task ImportAsync(NodeModuleSource module, CancellationToken cancellationToken = default)
    {
        if (module is null)
            throw new ArgumentNullException(nameof(module));

        return engine.ImportAsync(module, cancellationToken);
    }

    /// <summary>
    /// Evaluates a module on this engine ahead of use, blocking until its exports exist.
    /// </summary>
    /// <param name="module"></param>
    public void Import(NodeModuleSource module)
    {
        if (module is null)
            throw new ArgumentNullException(nameof(module));

        engine.ImportAsync(module, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Posts fire-and-forget work to the engine's thread, quietly dropping it if the engine is gone.
    /// </summary>
    /// <param name="action"></param>
    public void TryPost(Action action)
    {
        if (action is null)
            throw new ArgumentNullException(nameof(action));

        engine.TryPost(action);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Idempotent: disposal may arrive from more than one owner, and the pool must not gain
        // capacity it never lost.
        if (Interlocked.Exchange(ref released, 1) == 0)
            pool.Release(engine, IsUnfinished());
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }

}
