using System;

namespace Alethic.Node.AspNet.Components;

/// <summary>
/// Why a component that surrounds content did not render on the server.
/// </summary>
/// <param name="exception">What failed it.</param>
public class ComponentRenderFailedEventArgs(ComponentRenderException exception) : EventArgs
{

    /// <summary>
    /// What failed it.
    /// </summary>
    public ComponentRenderException Exception { get; } = exception;

}
