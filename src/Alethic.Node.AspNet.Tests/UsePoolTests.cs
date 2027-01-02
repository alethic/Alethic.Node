using System;
using System.Web;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.AspNet.Tests;

/// <summary>
/// Which pool is the application's: the one the site gave, then its activator's, then the default.
/// </summary>
/// <remarks>
/// An application has one pool for its life, so each test is an application of its own, in an AppDomain of its own.
/// </remarks>
[TestClass]
public class UsePoolTests
{

    /// <summary>
    /// A pool, which starts no engine until something uses it.
    /// </summary>
    static NodeEnginePool CreatePool() => new(new NodeEnginePoolOptions(), NullLoggerFactory.Instance, new ServiceCollection().BuildServiceProvider());

    /// <summary>
    /// Disposes of a pool.
    /// </summary>
    static void Dispose(NodeEnginePool pool) => pool.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// Runs a test in a new AppDomain, set up as this one is.
    /// </summary>
    /// <param name="test">The test, which is static, since nothing of it is carried over.</param>
    static void InApplication(CrossAppDomainDelegate test)
    {
        var domain = AppDomain.CreateDomain(nameof(UsePoolTests), null, AppDomain.CurrentDomain.SetupInformation);
        try
        {
            domain.DoCallBack(test);
        }
        finally
        {
            AppDomain.Unload(domain);
        }
    }

    /// <summary>
    /// The pool the site gave comes before the one its activator supplies, also where that was used first. The same again
    /// changes nothing; another is refused.
    /// </summary>
    [TestMethod]
    public void The_pool_given_comes_first() => InApplication(GivenFirst);

    static void GivenFirst()
    {
        var given = CreatePool();
        var supplied = CreatePool();
        HttpRuntime.WebObjectActivator = new ServiceCollection().AddSingleton(supplied).BuildServiceProvider();

        Assert.AreSame(supplied, AspNetNode.Pool);
        AspNetNode.UsePool(given);
        Assert.AreSame(given, AspNetNode.Pool);

        AspNetNode.UsePool(given);
        var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => AspNetNode.UsePool(supplied));
        Assert.AreEqual("The application has already been given a Node pool.", thrown.Message);
        Assert.AreSame(given, AspNetNode.Pool);

        Dispose(given);
        Dispose(supplied);
    }

    /// <summary>
    /// Without an activator, the pool given is used rather than the default.
    /// </summary>
    [TestMethod]
    public void The_pool_given_comes_before_the_default() => InApplication(GivenBeforeDefault);

    static void GivenBeforeDefault()
    {
        var given = CreatePool();
        AspNetNode.UsePool(given);

        Assert.AreSame(given, AspNetNode.Pool);
        Dispose(given);
    }

    /// <summary>
    /// A pool given once the default has been made is refused, rather than running beside it.
    /// </summary>
    [TestMethod]
    public void A_pool_given_after_the_default_was_made_is_refused() => InApplication(GivenLate);

    static void GivenLate()
    {
        var late = CreatePool();
        var made = AspNetNode.Pool;

        var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => AspNetNode.UsePool(late));
        StringAssert.Contains(thrown.Message, "default Node pool has already been made");
        Assert.AreSame(made, AspNetNode.Pool);

        Dispose(late);
        Dispose(made);
    }

    /// <summary>
    /// Giving a pool starts no engine.
    /// </summary>
    [TestMethod]
    public void Giving_a_pool_starts_no_engine() => InApplication(StartsNone);

    static void StartsNone()
    {
        var given = CreatePool();
        AspNetNode.UsePool(given);

        Assert.AreEqual(0, AspNetNode.Pool.GetStatistics().Engines.Count);
        Dispose(given);
    }

    /// <summary>
    /// There is no giving nothing.
    /// </summary>
    [TestMethod]
    public void A_pool_is_needed()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => AspNetNode.UsePool(null!));
    }

}
