using System;
using System.Configuration;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Web;
using System.Web.Configuration;
using System.Web.Hosting;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Alethic.Node.AspNet;

/// <summary>
/// The application's pool of Node engines.
/// </summary>
/// <remarks>
/// The first of these the site has:
/// <list type="number">
/// <item>The pool it gave with <see cref="UsePool"/>.</item>
/// <item>The one <see cref="HttpRuntime.WebObjectActivator"/> supplies, where the site has set one that supplies a
/// <see cref="NodeEnginePool"/>, as <see cref="ContainerActivator"/> does from a container, unless the section says to
/// ignore it (<see cref="NodeSection.UseWebObjectActivator"/>).</item>
/// <item>A default, made the first time it is wanted from the <c>alethic.node.aspnet</c> section of <c>web.config</c>
/// (<see cref="NodeSection"/>) and disposed of when the application shuts down.</item>
/// </list>
/// A pool the site gave or its activator supplies is the site's to dispose of.
///
/// Node starts once per process. ASP.NET restarts an application in a new AppDomain of the same process, and the new
/// one's pool starts its engines on the Node already running. The old one's has to be disposed of before its AppDomain
/// unloads, which the default pool is.
/// </remarks>
public static class AspNetNode
{

    /// <summary>
    /// How long disposing of the default pool may hold up the application's shutdown.
    /// </summary>
    static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    static readonly object sync = new();

    static NodeSection? section;
    static volatile NodeEnginePool? given;
    static NodeEnginePool? fallback;

    /// <summary>
    /// The application's pool: the one the site gave, the one <see cref="HttpRuntime.WebObjectActivator"/> supplies, or
    /// the default.
    /// </summary>
    public static NodeEnginePool Pool => given ?? Activator(Section)?.GetService(typeof(NodeEnginePool)) as NodeEnginePool ?? Fallback;

    /// <summary>
    /// Gives the application its pool, ahead of any its activator supplies and of the <c>alethic.node.aspnet</c> section.
    /// Call it as the application starts, before anything uses Node. It starts no engine.
    /// </summary>
    /// <remarks>
    /// For a site that has a pool, in its container or otherwise, and no wish for an activator, which ASP.NET would ask for
    /// everything else it makes as well.
    /// </remarks>
    /// <param name="pool">The pool, which stays the site's to dispose of.</param>
    /// <exception cref="InvalidOperationException">The application has been given another pool, or has made its
    /// default.</exception>
    public static void UsePool(NodeEnginePool pool)
    {
        if (pool is null)
            throw new ArgumentNullException(nameof(pool));

        lock (sync)
        {
            if (fallback is not null)
                throw new InvalidOperationException("The application's default Node pool has already been made: give it one before anything uses it, as the application starts.");
            if (given is not null && given != pool)
                throw new InvalidOperationException("The application has already been given a Node pool.");

            given = pool;
        }
    }

    /// <summary>
    /// The default pool, made the first time it is wanted, unless the site gave one meanwhile.
    /// </summary>
    static NodeEnginePool Fallback
    {
        get
        {
            lock (sync)
                return given ?? (fallback ??= Create());
        }
    }

    /// <summary>
    /// The application's <c>alethic.node.aspnet</c> section.
    /// </summary>
    static NodeSection Section => section ??= ReadSection();

    /// <summary>
    /// The site's activator, if it has set one, unless the section says to ignore it.
    /// </summary>
    /// <param name="section">The section.</param>
    internal static IServiceProvider? Activator(NodeSection section) => section.UseWebObjectActivator ? HttpRuntime.WebObjectActivator : null;

    /// <summary>
    /// Reads the <c>alethic.node.aspnet</c> section; a site without one gets every default.
    /// </summary>
    static NodeSection ReadSection()
    {
        return (HostingEnvironment.IsHosted
            ? WebConfigurationManager.GetSection(NodeSection.SectionName, HostingEnvironment.ApplicationVirtualPath)
            : ConfigurationManager.GetSection(NodeSection.SectionName)) as NodeSection ?? new NodeSection();
    }

    /// <summary>
    /// Makes the default pool from the <c>alethic.node.aspnet</c> section, and has it disposed of when the application
    /// shuts down.
    /// </summary>
    static NodeEnginePool Create()
    {
        // What the site's activator supplies, where it has one, for what the pool logs and what its engines are
        // configured with.
        var services = Activator(Section) ?? NoServices.Instance;
        var loggerFactory = services.GetService(typeof(ILoggerFactory)) as ILoggerFactory ?? NullLoggerFactory.Instance;

        var created = new NodeEnginePool(Section.ToOptions(), loggerFactory, services);
        if (HostingEnvironment.IsHosted)
            HostingEnvironment.RegisterObject(new Stopper(created));

        return created;
    }

    /// <summary>
    /// Disposes of the default pool when the application shuts down, so no engine's thread calls into the AppDomain as
    /// it unloads.
    /// </summary>
    /// <param name="stopping">The pool.</param>
    sealed class Stopper(NodeEnginePool stopping) : IRegisteredObject
    {

        /// <summary>
        /// Disposes of the pool, for no longer than <see cref="StopTimeout"/>, which keeps IIS from ending the whole
        /// process over a shutdown that will not finish.
        /// </summary>
        /// <param name="immediate">Whether this is the final call.</param>
        public void Stop(bool immediate)
        {
            try
            {
                if (Task.Run(() => stopping.DisposeAsync().AsTask()).Wait(StopTimeout) == false)
                    Trace.TraceWarning("Alethic.Node.AspNet: the Node pool did not stop within {0}; shutting down without it.", StopTimeout);
            }
            catch (Exception e)
            {
                Trace.TraceWarning("Alethic.Node.AspNet: the Node pool did not stop cleanly: {0}", e);
            }
            finally
            {
                HostingEnvironment.UnregisterObject(this);
            }
        }

    }

    /// <summary>
    /// A provider of no services, for a site without an activator.
    /// </summary>
    sealed class NoServices : IServiceProvider
    {

        /// <summary>
        /// The one instance.
        /// </summary>
        public static readonly NoServices Instance = new();

        /// <summary>
        /// Provides nothing.
        /// </summary>
        /// <param name="serviceType">The service asked for.</param>
        public object? GetService(Type serviceType) => null;

    }

}
