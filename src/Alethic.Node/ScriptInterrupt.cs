using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

using Microsoft.JavaScript.NodeApi.Runtime;

namespace Alethic.Node;

/// <summary>
/// Interrupts JavaScript that is running, from another thread.
/// </summary>
/// <remarks>
/// Neither Node-API nor Node's embedding API has a way to: their calls are for the runtime's own thread, which is the
/// one that is busy. V8 has, and libnode exports V8's C++ functions, so this calls three of them by their mangled names.
/// Their signatures take and return pointers alone, which every platform's C++ passes as C does. Where a library does
/// not have them, there is no interrupting, and <see cref="IsSupported"/> says so.
/// </remarks>
static class ScriptInterrupt
{

    /// <summary>
    /// What V8 calls on the runtime's thread, between two steps of the JavaScript running there.
    /// </summary>
    /// <param name="isolate">The runtime's isolate.</param>
    /// <param name="data">The key of the action.</param>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void InterruptCallback(IntPtr isolate, IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate IntPtr GetCurrentFunction();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void RequestInterruptFunction(IntPtr isolate, IntPtr callback, IntPtr data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void TerminateExecutionFunction(IntPtr isolate);

    static readonly ConcurrentDictionary<IntPtr, Action> actions = new();

    /// <summary>
    /// Kept for as long as V8 may call it, which is for good.
    /// </summary>
    static readonly InterruptCallback callback = OnInterrupt;

    static readonly IntPtr callbackPointer = Marshal.GetFunctionPointerForDelegate(callback);
    static readonly Lazy<Functions?> functions = new(Load);

    static int lastKey;

    /// <summary>
    /// Whether the loaded library has what this needs. To be asked once a runtime has started.
    /// </summary>
    public static bool IsSupported => functions.Value is not null;

    /// <summary>
    /// The isolate of the runtime whose thread this is called on, or zero where there is no interrupting one.
    /// </summary>
    public static IntPtr GetIsolate()
    {
        return functions.Value?.GetCurrent() ?? IntPtr.Zero;
    }

    /// <summary>
    /// Has an action run on the runtime's thread, in the midst of the JavaScript running there, or, where none is, as
    /// soon as some does. The action may not run JavaScript.
    /// </summary>
    /// <param name="isolate">The runtime's isolate, from <see cref="GetIsolate"/>.</param>
    /// <param name="action">The action.</param>
    public static void Request(IntPtr isolate, Action action)
    {
        var key = new IntPtr(Interlocked.Increment(ref lastKey));
        actions[key] = action;
        functions.Value!.RequestInterrupt(isolate, callbackPointer, key);
    }

    /// <summary>
    /// Ends the JavaScript running in a runtime, as an exception it cannot catch would.
    /// </summary>
    /// <param name="isolate">The runtime's isolate, from <see cref="GetIsolate"/>.</param>
    public static void Terminate(IntPtr isolate)
    {
        functions.Value!.TerminateExecution(isolate);
    }

    static void OnInterrupt(IntPtr isolate, IntPtr data)
    {
        try
        {
            if (actions.TryRemove(data, out var action))
                action();
        }
        catch
        {
            // Nothing may be thrown through V8.
        }
    }

    /// <summary>
    /// Finds the functions in the library node-api-dotnet loaded.
    /// </summary>
    static Functions? Load()
    {
        // It keeps the library's handle to itself.
        if (typeof(NodejsRuntime).GetField("_libraryHandle", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(NodeEmbedding.JSRuntime) is not IntPtr library || library == IntPtr.Zero)
            return null;

        var windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var getCurrent = Find(library, windows ? "?TryGetCurrent@Isolate@v8@@SAPEAV12@XZ" : "_ZN2v87Isolate13TryGetCurrentEv");
        var requestInterrupt = Find(library, windows ? "?RequestInterrupt@Isolate@v8@@QEAAXP6AXPEAV12@PEAX@Z1@Z" : "_ZN2v87Isolate16RequestInterruptEPFvPS0_PvES2_");
        var terminateExecution = Find(library, windows ? "?TerminateExecution@Isolate@v8@@QEAAXXZ" : "_ZN2v87Isolate18TerminateExecutionEv");
        if (getCurrent == IntPtr.Zero || requestInterrupt == IntPtr.Zero || terminateExecution == IntPtr.Zero)
            return null;

        return new Functions(
            Marshal.GetDelegateForFunctionPointer<GetCurrentFunction>(getCurrent),
            Marshal.GetDelegateForFunctionPointer<RequestInterruptFunction>(requestInterrupt),
            Marshal.GetDelegateForFunctionPointer<TerminateExecutionFunction>(terminateExecution));
    }

    /// <summary>
    /// A function's address, or zero where the library does not export it.
    /// </summary>
    /// <param name="library">The library.</param>
    /// <param name="name">The function's mangled name.</param>
    static IntPtr Find(IntPtr library, string name)
    {
#if NETFRAMEWORK
        return GetProcAddress(library, name);
#else
        return NativeLibrary.TryGetExport(library, name, out var address) ? address : IntPtr.Zero;
#endif
    }

#if NETFRAMEWORK
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string name);
#endif

    /// <summary>
    /// V8's functions.
    /// </summary>
    sealed class Functions(GetCurrentFunction getCurrent, RequestInterruptFunction requestInterrupt, TerminateExecutionFunction terminateExecution)
    {

        public GetCurrentFunction GetCurrent { get; } = getCurrent;

        public RequestInterruptFunction RequestInterrupt { get; } = requestInterrupt;

        public TerminateExecutionFunction TerminateExecution { get; } = terminateExecution;

    }

}
