using System;
using System.Threading.Tasks;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.AspNet.Tests;

/// <summary>
/// Which pool is the application's: the one the site gave, then its activator's, then the default.
/// </summary>
[TestClass]
public class ApplicationPoolTests
{

    /// <summary>
    /// A pool, which starts no engine until something uses it.
    /// </summary>
    static NodeEnginePool CreatePool() => new(new NodeEnginePoolOptions(), NullLoggerFactory.Instance, new ServiceCollection().BuildServiceProvider());

    /// <summary>
    /// The application's pool, with a section and an activator, and a default that is a pool of its own.
    /// </summary>
    /// <param name="activator">The activator.</param>
    /// <param name="section">The section.</param>
    static ApplicationPool Application(IServiceProvider? activator = null, NodeSection? section = null)
    {
        return new ApplicationPool(() => section ?? new NodeSection(), () => activator, (_, _) => CreatePool());
    }

    /// <summary>
    /// The pool the site gave comes before the one its activator supplies.
    /// </summary>
    [TestMethod]
    public async Task The_pool_given_comes_first()
    {
        await using var given = CreatePool();
        await using var supplied = CreatePool();
        var application = Application(new ServiceCollection().AddSingleton(supplied).BuildServiceProvider());

        Assert.AreSame(supplied, application.Pool);
        application.Use(given);
        Assert.AreSame(given, application.Pool);

        // The same again changes nothing; another is refused.
        application.Use(given);
        Assert.ThrowsExactly<InvalidOperationException>(() => application.Use(supplied));
    }

    /// <summary>
    /// A pool given once the default has been made is refused, rather than running beside it.
    /// </summary>
    [TestMethod]
    public async Task A_pool_given_after_the_default_was_made_is_refused()
    {
        await using var late = CreatePool();
        var application = Application();
        await using var made = application.Pool;

        Assert.ThrowsExactly<InvalidOperationException>(() => application.Use(late));
        Assert.AreSame(made, application.Pool);
    }

    /// <summary>
    /// Told to ignore the activator, the application does not ask it for a pool, nor give it to the default.
    /// </summary>
    [TestMethod]
    public async Task The_section_can_ignore_the_activator()
    {
        await using var supplied = CreatePool();
        var activator = new ServiceCollection().AddSingleton(supplied).BuildServiceProvider();
        IServiceProvider? used = activator;

        var application = new ApplicationPool(() => new NodeSection() { UseWebObjectActivator = false }, () => activator, (_, services) =>
        {
            used = services;
            return CreatePool();
        });

        await using var pool = application.Pool;
        Assert.AreNotSame(supplied, pool);
        Assert.IsNull(used);
    }

    /// <summary>
    /// A container that has no pool registered leaves the application its default.
    /// </summary>
    [TestMethod]
    public async Task A_container_without_a_pool_leaves_the_default()
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var activator = new ContainerActivator(() => services);
        var made = 0;

        var application = new ApplicationPool(() => new NodeSection(), () => activator, (_, _) =>
        {
            made++;
            return CreatePool();
        });

        await using var pool = application.Pool;
        Assert.AreSame(pool, application.Pool);
        Assert.AreEqual(1, made);
    }

}
