#if NETFRAMEWORK
using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;

using Microsoft.JavaScript.NodeApi.Runtime;

namespace Alethic.Node;

/// <summary>
/// Shares the process's one platform between its AppDomains.
/// </summary>
/// <remarks>
/// node-api-dotnet keeps the platform in a static, which each AppDomain has its own of, and has no way to attach to the
/// one there is. This records it in the default AppDomain, which is never unloaded, and attaches to it by reflection.
/// It stands in for <c>NodeEmbeddingPlatform.GetOrCreate</c>, proposed to node-api-dotnet, and is to be removed once a
/// release has that. The record and the lock are the ones proposed there, so that the two find each other's platform.
/// </remarks>
static class SharedPlatform
{

    const string Name = "Microsoft.JavaScript.NodeApi.NodeEmbeddingPlatform";

    static readonly FieldInfo? handleField = typeof(NodeEmbeddingPlatform).GetField("_platform", BindingFlags.Instance | BindingFlags.NonPublic);
    static readonly MethodInfo? currentSetter = typeof(NodeEmbeddingPlatform).GetProperty(nameof(NodeEmbeddingPlatform.Current))?.GetSetMethod(true);
    static readonly AppDomain defaultDomain = GetDefaultDomain();

    /// <summary>
    /// Takes the lock every AppDomain in the process shares, to be released by disposing of what is returned.
    /// </summary>
    public static IDisposable Lock()
    {
        using var process = Process.GetCurrentProcess();
        var mutex = new Mutex(false, $"{Name}.{process.Id}");

        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException)
        {
            // This thread has it now.
        }

        return new Releaser(mutex);
    }

    /// <summary>
    /// Records the platform this AppDomain created, for the others. Call under <see cref="Lock"/>.
    /// </summary>
    /// <param name="platform"></param>
    /// <param name="library">The handle of the library it was created from.</param>
    public static void Record(NodeEmbeddingPlatform platform, IntPtr library)
    {
        defaultDomain.SetData(Name, new long[] { ((NodejsRuntime.node_embedding_platform)platform).Handle, library.ToInt64() });
    }

    /// <summary>
    /// Attaches this AppDomain, which has no platform, to the one another recorded; or returns <see langword="null"/>
    /// where none did. Call under <see cref="Lock"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">The platform was disposed of, or node-api-dotnet has changed.</exception>
    public static NodeEmbeddingPlatform? Attach()
    {
        if (defaultDomain.GetData(Name) is not long[] record)
            return null;

        if (record[0] == 0)
            throw new InvalidOperationException("The Node platform of this process was disposed of. Node cannot be started a second time in one process.");

        if (handleField is null || currentSetter is null)
            throw new InvalidOperationException("Node is already running in this process, and this version of node-api-dotnet is not one Alethic.Node can attach to it with.");

        // The library is loaded already: given its path, this finds the same one.
        NodeEmbedding.Initialize(GetPath(new IntPtr(record[1])));

        // The constructor is what would start Node again.
        var platform = (NodeEmbeddingPlatform)FormatterServices.GetUninitializedObject(typeof(NodeEmbeddingPlatform));
        handleField.SetValue(platform, new NodejsRuntime.node_embedding_platform((nint)record[0]));
        currentSetter.Invoke(null, new object[] { platform });
        return platform;
    }

    /// <summary>
    /// The path a loaded library was loaded from.
    /// </summary>
    /// <param name="library"></param>
    static string GetPath(IntPtr library)
    {
        var path = new StringBuilder(short.MaxValue);
        if (GetModuleFileName(library, path, path.Capacity) == 0)
            throw new System.ComponentModel.Win32Exception();

        return path.ToString();
    }

    static AppDomain GetDefaultDomain()
    {
        if (AppDomain.CurrentDomain.IsDefaultAppDomain())
            return AppDomain.CurrentDomain;

        var host = (ICorRuntimeHost)RuntimeEnvironment.GetRuntimeInterfaceAsObject(new Guid("CB2F6723-AB3A-11D2-9C40-00C04FA30A3E"), typeof(ICorRuntimeHost).GUID);
        host.GetDefaultDomain(out var domain);
        return (AppDomain)domain;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern int GetModuleFileName(IntPtr module, StringBuilder path, int size);

    /// <summary>
    /// Releases the lock.
    /// </summary>
    /// <param name="mutex"></param>
    sealed class Releaser(Mutex mutex) : IDisposable
    {

        /// <inheritdoc />
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }

    }

    /// <summary>
    /// The CLR's hosting interface. Only <see cref="GetDefaultDomain"/> is called: the others hold their places in it.
    /// </summary>
    [ComImport]
    [Guid("CB2F6722-AB3A-11D2-9C40-00C04FA30A3E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICorRuntimeHost
    {

        void CreateLogicalThreadState();
        void DeleteLogicalThreadState();
        void SwitchInLogicalThreadState();
        void SwitchOutLogicalThreadState();
        void LocksHeldByLogicalThread();
        void MapFile();
        void GetConfiguration();
        void Start();
        void Stop();
        void CreateDomain();
        void GetDefaultDomain([MarshalAs(UnmanagedType.IUnknown)] out object domain);

    }

}
#endif
