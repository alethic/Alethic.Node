using System;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Web;

using Microsoft.Extensions.DependencyInjection;

namespace Alethic.Node.AspNet;

/// <summary>
/// Gives ASP.NET the site's container, as its <see cref="HttpRuntime.WebObjectActivator"/>: what is registered comes
/// from the container, and anything else ASP.NET asks for is made outside it.
/// </summary>
/// <remarks>
/// <code><![CDATA[
/// HttpRuntime.WebObjectActivator = new ContainerActivator(() => services);
/// ]]></code>
///
/// ASP.NET asks its activator for the pages, controls, handlers and modules it makes, and uses the answer as it is, so an
/// activator has to make those the container knows nothing of. One with a constructor that takes nothing is made with
/// that, as ASP.NET would itself; one without is given its constructor's arguments from the container. Either way the
/// container does not keep it, and it is ASP.NET's to dispose of.
///
/// ASP.NET asks for pages and controls only where the site's <c>httpRuntime</c> has a <c>targetFramework</c> of 4.7.2
/// or later. Without it, it makes those itself, and their constructors can take nothing.
///
/// The application's <see cref="NodeEnginePool"/> is the container's where it is registered, as a single instance, and
/// otherwise the default: this never makes one.
/// </remarks>
public sealed class ContainerActivator : IServiceProvider
{

    /// <summary>
    /// How each type that was not registered is made.
    /// </summary>
    static readonly ConcurrentDictionary<Type, Func<IServiceProvider?, object>> factories = new();

    readonly Func<IServiceProvider?> services;

    /// <summary>
    /// Initializes a new instance.
    /// </summary>
    /// <param name="services">The container, asked for each time something is wanted, so that it may be the scope of the
    /// request under way; <see langword="null"/> where there is none yet.</param>
    public ContainerActivator(Func<IServiceProvider?> services)
    {
        this.services = services ?? throw new ArgumentNullException(nameof(services));
    }

    /// <summary>
    /// What the container has registered, or a new instance of a class it has not; <see langword="null"/> for an
    /// interface or an abstract class that is not registered.
    /// </summary>
    /// <param name="serviceType">What is asked for.</param>
    public object? GetService(Type serviceType)
    {
        if (serviceType is null)
            throw new ArgumentNullException(nameof(serviceType));

        var container = services();
        if (container?.GetService(serviceType) is { } registered)
            return registered;

        if (serviceType.IsClass == false || serviceType.IsAbstract || serviceType.ContainsGenericParameters || serviceType == typeof(NodeEnginePool))
            return null;

        return factories.GetOrAdd(serviceType, CreateFactory)(container);
    }

    /// <summary>
    /// How to make a type: with its constructor that takes nothing, public or not, or else with arguments from the
    /// container.
    /// </summary>
    /// <param name="type">The type.</param>
    static Func<IServiceProvider?, object> CreateFactory(Type type)
    {
        if (type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) is { } constructor)
        {
            var create = Expression.Lambda<Func<object>>(Expression.New(constructor)).Compile();
            return _ => create();
        }

        var inject = ActivatorUtilities.CreateFactory(type, Type.EmptyTypes);
        return container => inject(container ?? throw new InvalidOperationException($"{type} takes constructor arguments, and there is no container yet to give them."), null);
    }

}
