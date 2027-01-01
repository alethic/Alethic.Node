using System;
using System.IO;
using System.Web;
using System.Web.Hosting;
using System.Web.UI;
using System.Web.UI.WebControls;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Alethic.Node.AspNet.Tests;

/// <summary>
/// <see cref="ContainerActivator"/>: what is registered comes from the container, and the rest is made outside it.
/// </summary>
[TestClass]
public class ContainerActivatorTests
{

    /// <summary>
    /// What is registered is the container's, from the scope under way.
    /// </summary>
    [TestMethod]
    public void What_is_registered_comes_from_the_current_scope()
    {
        using var root = new ServiceCollection().AddScoped<Greeting>().BuildServiceProvider();
        using var first = root.CreateScope();
        using var second = root.CreateScope();
        var current = first;
        var activator = new ContainerActivator(() => current.ServiceProvider);

        var greeting = activator.GetService(typeof(Greeting));
        Assert.AreSame(greeting, activator.GetService(typeof(Greeting)));

        current = second;
        Assert.AreNotSame(greeting, activator.GetService(typeof(Greeting)));
    }

    /// <summary>
    /// A class that is not registered is made, each time, and the container does not dispose of it.
    /// </summary>
    [TestMethod]
    public void What_is_not_registered_is_made_outside_the_container()
    {
        var services = new ServiceCollection().AddSingleton<Greeting>().BuildServiceProvider();
        var activator = new ContainerActivator(() => services);

        Assert.IsInstanceOfType<Label>(activator.GetService(typeof(Label)));
        Assert.AreNotSame(activator.GetService(typeof(Label)), activator.GetService(typeof(Label)));
        Assert.IsInstanceOfType<Hidden>(activator.GetService(typeof(Hidden)));

        var injected = (Injected)activator.GetService(typeof(Injected))!;
        Assert.AreSame(services.GetService<Greeting>(), injected.Greeting);

        services.Dispose();
        Assert.IsFalse(injected.Disposed);
    }

    /// <summary>
    /// A class with a constructor that takes nothing is made with that, whatever other it has.
    /// </summary>
    [TestMethod]
    public void A_constructor_that_takes_nothing_is_preferred()
    {
        using var services = new ServiceCollection().AddSingleton<Greeting>().BuildServiceProvider();
        Assert.IsNull(((Either)new ContainerActivator(() => services).GetService(typeof(Either))!).Greeting);
    }

    /// <summary>
    /// A service nothing registered is not there, and neither is a pool: this never makes one.
    /// </summary>
    [TestMethod]
    public void A_service_that_is_not_registered_is_not_made()
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var activator = new ContainerActivator(() => services);

        Assert.IsNull(activator.GetService(typeof(IDisposable)));
        Assert.IsNull(activator.GetService(typeof(Control).Assembly.GetType("System.Web.HttpContextBase")!));
        Assert.IsNull(activator.GetService(typeof(NodeEnginePool)));
    }

    /// <summary>
    /// Before there is a container, what needs nothing from one is made all the same.
    /// </summary>
    [TestMethod]
    public void Without_a_container_yet_plain_classes_are_made()
    {
        var activator = new ContainerActivator(() => null);

        Assert.IsInstanceOfType<Label>(activator.GetService(typeof(Label)));
        Assert.ThrowsExactly<InvalidOperationException>(() => activator.GetService(typeof(Injected)));
    }

    /// <summary>
    /// ASP.NET serves a page whose constructor takes a service, with controls and a user control that take none.
    /// </summary>
    [TestMethod]
    public void AspNet_serves_a_page_that_takes_a_service()
    {
        Serve("4.7.2", typeof(GreetingPage), "<%= Greeting.Text %>", "hello");
    }

    /// <summary>
    /// A site whose <c>httpRuntime</c> names no <c>targetFramework</c> goes on serving the pages it has, which
    /// ASP.NET then makes itself.
    /// </summary>
    [TestMethod]
    public void AspNet_serves_plain_pages_without_a_target_framework()
    {
        Serve(null, typeof(Page), "plain", "plain");
    }

    /// <summary>
    /// Serves a page, with a label and a user control, from a site of its own that has a container.
    /// </summary>
    /// <param name="targetFramework">What the site's <c>httpRuntime</c> names.</param>
    /// <param name="inherits">The page's class.</param>
    /// <param name="content">What the page begins with.</param>
    /// <param name="expected">What that should come to.</param>
    static void Serve(string? targetFramework, Type inherits, string content, string expected)
    {
        var httpRuntime = targetFramework is null ? "<httpRuntime />" : $"<httpRuntime targetFramework=\"{targetFramework}\" />";
        var site = Path.Combine(Path.GetTempPath(), "alethic-node-" + Guid.NewGuid().ToString("N"));
        var bin = Directory.CreateDirectory(Path.Combine(site, "bin")).FullName;

        try
        {
            // The package and what it needs, without the test platform's own: ASP.NET loads everything in bin.
            foreach (var pattern in new[] { "Alethic.*.dll", "Microsoft.Extensions.*.dll", "Microsoft.Bcl.*.dll", "Microsoft.JavaScript.*.dll", "System.*.dll" })
                foreach (var file in Directory.GetFiles(AppDomain.CurrentDomain.BaseDirectory, pattern))
                    File.Copy(file, Path.Combine(bin, Path.GetFileName(file)), true);

            // The suite is an executable, and ASP.NET looks for libraries.
            var suiteAssembly = typeof(ContainerActivatorTests).Assembly;
            File.Copy(suiteAssembly.Location, Path.Combine(bin, suiteAssembly.GetName().Name + ".dll"), true);

            // The suite's binding redirects, which the site's assemblies need as it does.
            var suite = File.ReadAllText(AppDomain.CurrentDomain.SetupInformation.ConfigurationFile);
            var start = suite.IndexOf("<runtime>", StringComparison.Ordinal);
            var runtime = start < 0 ? "" : suite.Substring(start, suite.IndexOf("</runtime>", StringComparison.Ordinal) + "</runtime>".Length - start);
            File.WriteAllText(Path.Combine(site, "web.config"), $"""<configuration><system.web><compilation targetFramework="4.7.2" />{httpRuntime}<customErrors mode="Off" /></system.web>{runtime}</configuration>""");

            File.WriteAllText(Path.Combine(site, "part.ascx"), """<%@ Control Language="C#" %><asp:Literal runat="server" Text="part" />""");
            File.WriteAllText(Path.Combine(site, "page.aspx"), $"""<%@ Page Language="C#" Inherits="{inherits.FullName}" %><%@ Register TagPrefix="t" TagName="Part" Src="~/part.ascx" %>{content}|<asp:Label runat="server" Text="label" />|<t:Part runat="server" />""");

            var host = (Host)ApplicationHost.CreateApplicationHost(typeof(Host), "/", site + Path.DirectorySeparatorChar);
            try
            {
                Assert.AreEqual($"{expected}|<span>label</span>|part", host.Get("page.aspx"));
            }
            finally
            {
                host.Stop();
            }
        }
        finally
        {
            // The site's AppDomain lets go of its files as it unloads, which goes on after it is told to.
            for (var i = 0; i < 20 && Directory.Exists(site); i++)
            {
                try
                {
                    Directory.Delete(site, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    System.Threading.Thread.Sleep(100);
                }
            }
        }
    }

    /// <summary>
    /// Serves requests in the site's own AppDomain.
    /// </summary>
    public sealed class Host : MarshalByRefObject
    {

        /// <summary>
        /// Gives the site its container.
        /// </summary>
        public Host()
        {
            var services = new ServiceCollection().AddSingleton<Greeting>().BuildServiceProvider();
            HttpRuntime.WebObjectActivator = new ContainerActivator(() => services);
        }

        /// <summary>
        /// Gets a page.
        /// </summary>
        /// <param name="page">The page.</param>
        /// <returns>What it answered.</returns>
        public string Get(string page)
        {
            using var output = new StringWriter();
            HttpRuntime.ProcessRequest(new SimpleWorkerRequest(page, "", output));
            return output.ToString();
        }

        /// <summary>
        /// Stops the site.
        /// </summary>
        public void Stop() => HttpRuntime.UnloadAppDomain();

        /// <summary>
        /// Keeps the host for as long as the site runs.
        /// </summary>
        public override object? InitializeLifetimeService() => null;

    }

    /// <summary>
    /// A service.
    /// </summary>
    public sealed class Greeting
    {

        /// <summary>
        /// What it says.
        /// </summary>
        public string Text => "hello";

    }

    /// <summary>
    /// A page that takes a service.
    /// </summary>
    /// <param name="greeting">The service.</param>
    public class GreetingPage(Greeting greeting) : Page
    {

        /// <summary>
        /// The service.
        /// </summary>
        public Greeting Greeting => greeting;

    }

    /// <summary>
    /// A class that takes a service.
    /// </summary>
    /// <param name="greeting">The service.</param>
    sealed class Injected(Greeting greeting) : IDisposable
    {

        /// <summary>
        /// The service.
        /// </summary>
        public Greeting Greeting => greeting;

        /// <summary>
        /// Whether it has been disposed of.
        /// </summary>
        public bool Disposed { get; private set; }

        /// <summary>
        /// Disposes of it.
        /// </summary>
        public void Dispose() => Disposed = true;

    }

    /// <summary>
    /// A class that may take a service.
    /// </summary>
    /// <param name="greeting">The service.</param>
    sealed class Either(Greeting? greeting)
    {

        /// <summary>
        /// Initializes a new instance without one.
        /// </summary>
        public Either() : this(null)
        {

        }

        /// <summary>
        /// The service.
        /// </summary>
        public Greeting? Greeting => greeting;

    }

    /// <summary>
    /// A class whose constructor is not public.
    /// </summary>
    sealed class Hidden
    {

        Hidden()
        {

        }

    }

}
