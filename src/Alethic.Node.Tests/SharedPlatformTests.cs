#if NETFRAMEWORK
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.JavaScript.NodeApi;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.Tests;

/// <summary>
/// Runs pools in AppDomains of their own, as ASP.NET does each time it restarts an application, on the one Node the
/// process has.
/// </summary>
[TestClass]
public class SharedPlatformTests
{

    [TestMethod]
    public void An_AppDomain_runs_engines_on_the_Node_another_started()
    {
        using var first = new Application();
        using var second = new Application();

        Assert.AreEqual(3, first.Add(1, 2));
        Assert.AreEqual(7, second.Add(3, 4));
        Assert.AreEqual(11, first.Add(5, 6));
    }

    [TestMethod]
    public void Node_outlives_the_AppDomains_that_used_it()
    {
        for (var i = 0; i < 5; i++)
            using (var application = new Application())
                Assert.AreEqual(i + 1, application.Add(i, 1));
    }

    [TestMethod]
    public void A_new_AppDomain_starts_while_the_old_one_works_and_unloads()
    {
        using var next = new Application();

        using (var old = new Application())
        {
            old.Add(1, 1);
            var working = Task.Run(() => Enumerable.Range(0, 200).All(i => old.Add(i, i) == i * 2));
            Assert.AreEqual(2, next.Add(1, 1));
            Assert.IsTrue(working.Result);
        }

        Assert.IsTrue(Enumerable.Range(0, 200).All(i => next.Add(i, i) == i * 2));
    }

    [TestMethod]
    public void AppDomains_starting_at_once_share_one_Node()
    {
        var applications = Enumerable.Range(0, 4).Select(_ => new Application()).ToArray();
        var results = new int[applications.Length];
        var threads = applications.Select((application, i) => new Thread(() => results[i] = application.Add(i, 1))).ToArray();

        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            thread.Join();
        foreach (var application in applications)
            application.Dispose();

        CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, results);
    }

    /// <summary>
    /// A pool in an AppDomain of its own, which is unloaded when this is disposed of.
    /// </summary>
    sealed class Application : IDisposable
    {

        readonly AppDomain domain;
        readonly Site site;

        public Application()
        {
            domain = AppDomain.CreateDomain("application", null, AppDomain.CurrentDomain.SetupInformation);
            site = (Site)domain.CreateInstanceFromAndUnwrap(new Uri(typeof(Site).Assembly.CodeBase).LocalPath, typeof(Site).FullName);
        }

        public int Add(int a, int b) => site.Add(a, b);

        /// <inheritdoc />
        public void Dispose()
        {
            site.Stop();
            AppDomain.Unload(domain);
        }

    }

    /// <summary>
    /// What runs in the other AppDomain.
    /// </summary>
    sealed class Site : MarshalByRefObject
    {

        readonly ServiceProvider services = new ServiceCollection().AddNodeEnginePool(o =>
        {
            o.Mode = NodeEnginePoolMode.Fixed;
            o.EngineCount = 1;
        }).BuildServiceProvider();

        public int Add(int a, int b) => services.GetRequiredService<NodeEnginePool>().Run(() => (int)JSValue.RunScript($"{a} + {b}"));

        public void Stop() => services.DisposeAsync().AsTask().GetAwaiter().GetResult();

    }

}
#endif
