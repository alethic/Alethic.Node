using System;
using System.Threading;

namespace Alethic.Node.AspNet;

/// <summary>
/// Chooses the application's pool: the one the site gave, the one its activator supplies, or the default.
/// </summary>
/// <param name="readSection">Reads the <c>alethic.node</c> section.</param>
/// <param name="readActivator">The activator the site has set, if any.</param>
/// <param name="create">Makes the default pool, from the section and the activator.</param>
sealed class ApplicationPool(Func<NodeSection> readSection, Func<IServiceProvider?> readActivator, Func<NodeSection, IServiceProvider?, NodeEnginePool> create)
{

    readonly object sync = new();
    readonly Lazy<NodeSection> section = new(readSection, LazyThreadSafetyMode.PublicationOnly);

    volatile NodeEnginePool? given;
    NodeEnginePool? fallback;

    /// <summary>
    /// The activator, unless the section says to ignore it.
    /// </summary>
    IServiceProvider? Activator => section.Value.UseWebObjectActivator ? readActivator() : null;

    /// <summary>
    /// The pool.
    /// </summary>
    public NodeEnginePool Pool
    {
        get
        {
            if (given is { } pool)
                return pool;

            if (Activator?.GetService(typeof(NodeEnginePool)) is NodeEnginePool supplied)
                return supplied;

            lock (sync)
                return given ?? (fallback ??= create(section.Value, Activator));
        }
    }

    /// <summary>
    /// Gives the pool.
    /// </summary>
    /// <param name="pool">The pool.</param>
    /// <exception cref="InvalidOperationException">Another was given, or the default has been made.</exception>
    public void Use(NodeEnginePool pool)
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

}
