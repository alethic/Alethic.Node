using System;
using System.Configuration;
using System.IO;
using System.Threading.Tasks;
using System.Web;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.AspNet.Tests;

/// <summary>
/// The <c>alethic.node.aspnet</c> section, and the default pool made from it where no activator supplies one.
/// </summary>
[TestClass]
public class NodeSectionTests
{

    /// <summary>
    /// A section with nothing set gives every default.
    /// </summary>
    [TestMethod]
    public void An_empty_section_gives_the_defaults()
    {
        var options = new NodeSection().ToOptions();

        Assert.AreEqual(NodeEnginePoolMode.Adaptive, options.Mode);
        Assert.AreEqual(1, options.MinEngineCount);
        Assert.AreEqual(32, options.EngineCount);
        Assert.AreEqual(4, options.MaxConcurrencyPerEngine);
        Assert.AreEqual(TimeSpan.FromSeconds(10), options.AcquireTimeout);
        Assert.IsNull(options.LibNodePath);
        Assert.IsNull(options.BaseDirectory);
    }

    /// <summary>
    /// What the configuration file sets, the section reads.
    /// </summary>
    [TestMethod]
    public void The_section_reads_the_configuration_file()
    {
        var section = (NodeSection)ConfigurationManager.GetSection(NodeSection.SectionName);
        var options = section.ToOptions();

        Assert.AreEqual(3, options.EngineCount);
        Assert.AreEqual(2, options.MaxConcurrencyPerEngine);
        Assert.AreEqual(TimeSpan.FromSeconds(30), options.AcquireTimeout);
    }

    /// <summary>
    /// A section can fix the pool's size, and say to ignore the site's activator.
    /// </summary>
    [TestMethod]
    public void The_section_sets_a_fixed_pool()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                <configuration>
                  <configSections>
                    <section name="alethic.node.aspnet" type="Alethic.Node.AspNet.NodeSection, Alethic.Node.AspNet" />
                  </configSections>
                  <alethic.node.aspnet useWebObjectActivator="false" mode="Fixed" minEngineCount="2" engineCount="5" />
                </configuration>
                """);

            var configuration = ConfigurationManager.OpenMappedExeConfiguration(new ExeConfigurationFileMap() { ExeConfigFilename = file }, ConfigurationUserLevel.None);
            var section = (NodeSection)configuration.GetSection(NodeSection.SectionName);
            var options = section.ToOptions();

            Assert.IsFalse(section.UseWebObjectActivator);
            Assert.AreEqual(NodeEnginePoolMode.Fixed, options.Mode);
            Assert.AreEqual(2, options.MinEngineCount);
            Assert.AreEqual(5, options.EngineCount);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// Without an activator, or with one that supplies no pool, the application's pool is the default, made once.
    /// </summary>
    [TestMethod]
    public void Without_an_activator_the_pool_is_the_default()
    {
        var previous = HttpRuntime.WebObjectActivator;
        try
        {
            HttpRuntime.WebObjectActivator = null;
            var first = AspNetNode.Pool;

            HttpRuntime.WebObjectActivator = new SuppliesNothing();
            Assert.AreSame(first, AspNetNode.Pool);

            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            HttpRuntime.WebObjectActivator = new ContainerActivator(() => services);
            Assert.AreSame(first, AspNetNode.Pool);
        }
        finally
        {
            HttpRuntime.WebObjectActivator = previous;
        }
    }

    /// <summary>
    /// A container's pool is the application's, asked for each time.
    /// </summary>
    [TestMethod]
    public async Task A_container_supplies_its_pool()
    {
        var previous = HttpRuntime.WebObjectActivator;
        await using var pool = new NodeEnginePool(new NodeEnginePoolOptions(), NullLoggerFactory.Instance, new SuppliesNothing());

        try
        {
            using var services = new ServiceCollection().AddSingleton(pool).BuildServiceProvider();
            HttpRuntime.WebObjectActivator = new ContainerActivator(() => services);
            Assert.AreSame(pool, AspNetNode.Pool);

            HttpRuntime.WebObjectActivator = null;
            Assert.AreNotSame(pool, AspNetNode.Pool);
        }
        finally
        {
            HttpRuntime.WebObjectActivator = previous;
        }
    }

    /// <summary>
    /// The section can say to ignore the activator.
    /// </summary>
    [TestMethod]
    public void The_section_can_ignore_the_activator()
    {
        var previous = HttpRuntime.WebObjectActivator;
        try
        {
            var activator = new SuppliesNothing();
            HttpRuntime.WebObjectActivator = activator;

            Assert.AreSame(activator, AspNetNode.Activator(new NodeSection()));
            Assert.IsNull(AspNetNode.Activator(new NodeSection() { UseWebObjectActivator = false }));
        }
        finally
        {
            HttpRuntime.WebObjectActivator = previous;
        }
    }

    /// <summary>
    /// An activator that supplies nothing.
    /// </summary>
    sealed class SuppliesNothing : IServiceProvider
    {

        /// <summary>
        /// Provides nothing.
        /// </summary>
        /// <param name="serviceType">The service asked for.</param>
        public object? GetService(Type serviceType) => null;

    }

}
