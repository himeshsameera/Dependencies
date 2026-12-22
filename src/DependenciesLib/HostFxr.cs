using System.Runtime.InteropServices;

namespace Dependencies;

// Use the analyzer's already loaded hostfxr, never a DLL from the inspected installation.
internal static class HostFxr
{
    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        internal static extern nint GetModuleHandle(string name);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Parameters
    {
        public nuint Size;
        public nint HostPath;
        public string DotnetRoot;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Results
    {
        public nuint Size, ResolvedCount;
        public nint Resolved;
        public nuint UnresolvedCount;
        public nint Unresolved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Framework
    {
        public nuint Size;
        public nint Name, RequestedVersion, ResolvedVersion;
        public string ResolvedPath;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int ResolveFrameworks(string config, in Parameters parameters, ResultCallback callback, nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ResultCallback(in Results results, nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint SetErrorWriter(nint writer);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ErrorWriter(nint message);

    private static readonly nint Library = NativeMethods.GetModuleHandle("hostfxr.dll");
    private static readonly ResolveFrameworks Resolve = Export<ResolveFrameworks>("hostfxr_resolve_frameworks_for_runtime_config");
    private static readonly SetErrorWriter SetWriter = Export<SetErrorWriter>("hostfxr_set_error_writer");
    private static readonly ErrorWriter IgnoreError = _ => { };

    private static T Export<T>(string name) where T : Delegate =>
        Library != 0 && NativeLibrary.TryGetExport(Library, name, out var address)
            ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;

    internal static string[] GetFrameworks(string config, string install)
    {
        if (Resolve == null || SetWriter == null)
            return [];

        var parameters = new Parameters { Size = (nuint)Marshal.SizeOf<Parameters>(), DotnetRoot = install };
        List<string> directories = [];
        void CopyPaths(in Results results, nint context)
        {
            // These pointers are only valid during the callback.
            var address = results.Resolved;
            for (nuint i = 0; i < results.ResolvedCount; i++)
            {
                var framework = Marshal.PtrToStructure<Framework>(address);
                directories.Add(framework.ResolvedPath);
                address += (nint)framework.Size;
            }
        }

        // A missing framework is an analysis result, not a startup error on stderr.
        // The host's error writer is thread-local.
        var previous = SetWriter(Marshal.GetFunctionPointerForDelegate(IgnoreError));
        try
        {
            return Resolve(config, parameters, CopyPaths, 0) == 0 ? directories.ToArray() : [];
        }
        finally
        {
            SetWriter(previous);
        }
    }
}
