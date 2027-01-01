using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

using Alethic.Node.Tests;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JavaScript.NodeApi;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.AspNet.Tests;

/// <summary>
/// More requests blocked in <see cref="NodeRequest.Run{T}(NodeEnginePool, NodeModuleSource, Func{JSValue, Task{T}},
/// CancellationToken)"/> at once than the thread pool has threads: each must finish on the thread it holds.
/// </summary>
/// <remarks>
/// The thread pool is held at one thread per processor, its most as well as its least, so a request that needed a
/// second thread would never be given one, however long the test waited.
/// </remarks>
[TestClass]
[DoNotParallelize]
public class NodeRequestBurstTests
{

    /// <summary>
    /// How long a burst may take: far longer than it does, for a machine that is slow or busy.
    /// </summary>
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>
    /// What the requests call.
    /// </summary>
    static readonly NodeModuleSource Module = TestModules.FromText("burst.cjs", """
        module.exports = {
            async render(name) {
                await new Promise(resolve => setImmediate(resolve));
                return name;
            },
            async get(path) {
                return await (await fetch(path)).text();
            },
        };
        """);

    /// <summary>
    /// A pool of one engine with four places, far fewer than the requests.
    /// </summary>
    /// <param name="configure">Configures the engine.</param>
    static NodeEnginePool CreatePool(Func<IServiceProvider, NodeEngineLease, Task>? configure = null)
    {
        return new NodeEnginePool(new NodeEnginePoolOptions() { EngineCount = 1, MaxConcurrencyPerEngine = 4, AcquireTimeout = TimeSpan.FromMinutes(5), ConfigureEngine = configure }, NullLoggerFactory.Instance, new NoServices());
    }

    /// <summary>
    /// Calls an export as the request, and awaits the string it promises.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="exports">The module's exports.</param>
    /// <param name="name">The export.</param>
    /// <param name="arg">Its argument.</param>
    static async Task<string> CallAsync(NodeRequest request, JSValue exports, string name, string arg)
    {
        return (string)await ((JSPromise)request.Call(exports[name], exports, arg)).AsTask();
    }

    /// <summary>
    /// Makes four requests for each thread the thread pool may have, all at once and on its threads, each holding its
    /// context as a page that is not asynchronous does, and requires every one to answer with its own name.
    /// </summary>
    /// <param name="run">Does a request's work, given its name.</param>
    static void Burst(Func<NodeRequest, string, string> run)
    {
        ThreadPool.GetMinThreads(out var minWorkers, out var minPorts);
        ThreadPool.GetMaxThreads(out var maxWorkers, out var maxPorts);

        var threads = Environment.ProcessorCount;
        var callers = threads * 4;
        var failures = new ConcurrentQueue<string>();
        using var done = new CountdownEvent(callers);

        try
        {
            Assert.IsTrue(ThreadPool.SetMinThreads(threads, minPorts));
            Assert.IsTrue(ThreadPool.SetMaxThreads(threads, maxPorts));

            for (var i = 0; i < callers; i++)
            {
                var name = $"visitor{i}";
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        var request = new HttpRequest("", "http://site.test/page.aspx", "");
                        request.Cookies.Add(new HttpCookie("visitor", name));
                        HttpContext.Current = new HttpContext(request, new HttpResponse(TextWriter.Null));
                        SynchronizationContext.SetSynchronizationContext(new HeldContext());

                        var answer = run(new NodeRequest(HttpContext.Current), name);
                        if (answer != name)
                            failures.Enqueue($"{name} was answered {answer}.");
                    }
                    catch (Exception e)
                    {
                        failures.Enqueue($"{name}: {e}");
                    }
                    finally
                    {
                        SynchronizationContext.SetSynchronizationContext(null);
                        HttpContext.Current = null;
                        done.Signal();
                    }
                });
            }

            var finished = done.Wait(Deadline);
            var left = done.CurrentCount;

            if (finished == false)
            {
                // Enough threads for those that are stuck to finish, so they do not outlive the test.
                ThreadPool.SetMaxThreads(maxWorkers, maxPorts);
                ThreadPool.SetMinThreads(callers * 3, minPorts);
                done.Wait(Deadline);
            }

            Assert.IsTrue(finished, $"{left} of {callers} requests were still waiting after {Deadline}, with {threads} threads.");
            Assert.IsTrue(failures.IsEmpty, string.Join(Environment.NewLine, failures.Take(3)));
        }
        finally
        {
            ThreadPool.SetMaxThreads(maxWorkers, maxPorts);
            ThreadPool.SetMinThreads(minWorkers, minPorts);
        }
    }

    /// <summary>
    /// Requests on a running engine.
    /// </summary>
    [TestMethod]
    public async Task A_burst_of_requests_finishes()
    {
        await using var pool = CreatePool();
        await pool.PrepareAsync();

        Burst((request, name) => request.Run(pool, Module, exports => CallAsync(request, exports, "render", name)));
    }

    /// <summary>
    /// Requests whose work hands something back, done on the request's own thread and as the request.
    /// </summary>
    [TestMethod]
    public async Task A_burst_of_requests_with_invocations_finishes()
    {
        await using var pool = CreatePool();
        await pool.PrepareAsync();

        Burst((request, name) =>
        {
            var thread = Environment.CurrentManagedThreadId;
            return request.Run(pool, Module, async exports =>
            {
                await request.InvokeAsync(() => 0);
                return await request.InvokeAsync(() => thread == Environment.CurrentManagedThreadId && HttpContext.Current == request.Context ? name : "another thread");
            });
        });
    }

    /// <summary>
    /// Requests whose JavaScript fetches from the site, answered in process as each request's visitor.
    /// </summary>
    [TestMethod]
    public async Task A_burst_of_requests_that_fetch_finishes()
    {
        await using var pool = CreatePool();
        await pool.PrepareAsync();

        Burst((request, name) =>
        {
            request.Handlers = (context, path) => new Visitor();
            return request.Run(pool, Module, exports => CallAsync(request, exports, "get", "/who"));
        });
    }

    /// <summary>
    /// Requests that find no engine running: one starts it, configuration that awaits included, and the rest wait for
    /// it.
    /// </summary>
    [TestMethod]
    public async Task A_burst_of_requests_on_a_cold_pool_finishes()
    {
        await using var pool = CreatePool(async (_, lease) =>
        {
            await NodeRequest.InstallAsync(lease);
            await lease.ImportAsync(Module);
        });

        Burst((request, name) => request.Run(pool, Module, exports => CallAsync(request, exports, "render", name)));
    }

    /// <summary>
    /// Requests that wait for an engine something asynchronous is starting, which has no thread to go on with.
    /// </summary>
    [TestMethod]
    public async Task A_burst_of_requests_on_a_pool_being_prepared_finishes()
    {
        await using var pool = CreatePool((_, lease) => NodeRequest.InstallAsync(lease));
        var preparing = pool.PrepareAsync();

        Burst((request, name) => request.Run(pool, Module, exports => CallAsync(request, exports, "render", name)));
        await preparing;
    }

    /// <summary>
    /// A request whose time runs out stops waiting for its work, and the engine goes on to serve others.
    /// </summary>
    [TestMethod]
    public async Task A_cancelled_run_stops_waiting()
    {
        await using var pool = CreatePool();
        var never = TestModules.FromText("never.cjs", "module.exports.render = () => new Promise(() => { });");
        var request = new NodeRequest(new HttpContext(new HttpRequest("", "http://site.test/page.aspx", ""), new HttpResponse(TextWriter.Null)));

        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            Assert.ThrowsExactly<OperationCanceledException>(() => request.Run(pool, never, exports => CallAsync(request, exports, "render", ""), cancel.Token));

        Assert.AreEqual("next", request.Run(pool, Module, exports => CallAsync(request, exports, "render", "next")));
    }

    /// <summary>
    /// A module whose path takes awaiting is waited for without the context the request's thread holds.
    /// </summary>
    [TestMethod]
    public async Task Run_waits_for_a_module_that_resolves_asynchronously()
    {
        await using var pool = CreatePool();
        string? answer = null;

        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new HeldContext());
            var request = new NodeRequest(new HttpContext(new HttpRequest("", "http://site.test/page.aspx", ""), new HttpResponse(TextWriter.Null)));
            answer = request.Run(pool, new LateSource(Module), exports => CallAsync(request, exports, "render", "late"));
        }) { IsBackground = true };

        thread.Start();
        Assert.IsTrue(thread.Join(Deadline), "Run waited on the context its thread holds.");
        Assert.AreEqual("late", answer);
    }

    /// <summary>
    /// Answers with the visitor the request is for.
    /// </summary>
    sealed class Visitor : IHttpHandler
    {

        /// <summary>
        /// Whether one instance can serve several requests.
        /// </summary>
        public bool IsReusable => false;

        /// <summary>
        /// Answers.
        /// </summary>
        /// <param name="context">The request.</param>
        public void ProcessRequest(HttpContext context) => context.Response.Write(context.Request.Cookies["visitor"]!.Value);

    }

    /// <summary>
    /// A module whose path is known only after a while.
    /// </summary>
    /// <param name="source">The module.</param>
    sealed class LateSource(NodeModuleSource source) : NodeModuleSource
    {

        /// <summary>
        /// The module's name.
        /// </summary>
        public override string Name => source.Name;

        /// <summary>
        /// Resolves the module, after a while.
        /// </summary>
        /// <param name="cancellationToken">Abandons it.</param>
        public override async ValueTask<string> ResolveAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken);
            return await source.ResolveAsync(cancellationToken);
        }

    }

    /// <summary>
    /// A synchronization context whose thread is always busy: what is posted to it never runs.
    /// </summary>
    sealed class HeldContext : SynchronizationContext
    {

        /// <summary>
        /// Drops the callback, as a context held by a blocked thread would never get to it.
        /// </summary>
        /// <param name="d">The callback.</param>
        /// <param name="state">Its state.</param>
        public override void Post(SendOrPostCallback d, object? state)
        {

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
