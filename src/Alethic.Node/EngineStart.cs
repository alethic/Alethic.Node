using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Alethic.Node;

/// <summary>
/// Starts an engine on a thread made for it, so that starting one never waits for a thread of the thread pool.
/// </summary>
/// <remarks>
/// Callers blocked waiting for an engine may hold every thread the thread pool has. What the start awaits, an engine's
/// configuration included, comes back to this context, which offers it both to the start's own thread and to the thread
/// pool: whichever is free first goes on with it. Were it the start's thread alone, configuration that blocks on
/// something asynchronous would wait for the thread it was blocking.
/// </remarks>
sealed class EngineStart : SynchronizationContext
{

    /// <summary>
    /// Starts an engine.
    /// </summary>
    /// <typeparam name="T">What the start produces.</typeparam>
    /// <param name="start">The start.</param>
    /// <param name="blocking">Whether the caller blocks for the task, and does nothing else with it: it is then released
    /// by the start's thread. Otherwise what follows the task runs on the thread pool.</param>
    public static Task<T> RunAsync<T>(Func<Task<T>> start, bool blocking)
    {
        var completion = new TaskCompletionSource<T>(blocking ? TaskCreationOptions.None : TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() => new EngineStart().Run(start, completion)) { IsBackground = true, Name = "Alethic.Node engine start" }.Start();
        return completion.Task;
    }

    readonly BlockingCollection<Continuation> continuations = new();

    /// <summary>
    /// Runs the start to its end, on this thread.
    /// </summary>
    /// <typeparam name="T">What the start produces.</typeparam>
    /// <param name="start">The start.</param>
    /// <param name="completion">Given what it produced.</param>
    void Run<T>(Func<Task<T>> start, TaskCompletionSource<T> completion)
    {
        SetSynchronizationContext(this);

        try
        {
            var started = start();
            started.ContinueWith(_ => continuations.CompleteAdding(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            foreach (var continuation in continuations.GetConsumingEnumerable())
                continuation.Run();

            completion.TrySetResult(started.GetAwaiter().GetResult());
        }
        catch (OperationCanceledException e)
        {
            completion.TrySetCanceled(e.CancellationToken);
        }
        catch (Exception e)
        {
            completion.TrySetException(e);
        }
    }

    /// <summary>
    /// Offers a continuation to the start's thread and to the thread pool.
    /// </summary>
    /// <param name="d">The continuation.</param>
    /// <param name="state">Its state.</param>
    public override void Post(SendOrPostCallback d, object? state)
    {
        var continuation = new Continuation(this, d, state);
        ThreadPool.QueueUserWorkItem(static c => ((Continuation)c!).Run(), continuation);

        try
        {
            continuations.Add(continuation);
        }
        catch (InvalidOperationException)
        {
            // The start is over, and its thread gone: the thread pool has it.
        }
    }

    /// <summary>
    /// Something to go on with, run once by whoever comes to it first.
    /// </summary>
    /// <param name="context">The context it was posted to, and runs under.</param>
    /// <param name="callback">What to run.</param>
    /// <param name="state">Its state.</param>
    sealed class Continuation(EngineStart context, SendOrPostCallback callback, object? state)
    {

        int taken;

        /// <summary>
        /// Runs it, unless it has been.
        /// </summary>
        public void Run()
        {
            if (Interlocked.Exchange(ref taken, 1) != 0)
                return;

            var current = Current;
            SetSynchronizationContext(context);

            try
            {
                callback(state);
            }
            finally
            {
                SetSynchronizationContext(current);
            }
        }

    }

}
