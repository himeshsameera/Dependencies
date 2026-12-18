namespace Dependencies;

public enum ModuleSearchStrategy
{
    ROOT = -1,

    SxS = 0,
    ApiSetSchema = 1,
    WellKnownDlls = 2,
    ApplicationDirectory = 3,
    System32Folder = 4,
    WindowsFolder = 5,
    WorkingDirectory = 6,
    Environment = 7,
    AppInitDLL = 8,
    Fullpath = 9,
    ClrAssembly = 10,
    ApiSetWithoutHost = 11,
    ClrRuntime = 12,
    ArchitectureMismatch = 13,
    OptionalClrImport = 14,

    UserDefined = 0xfe,
    NOT_FOUND = 0xff
}

/// <summary>
/// Dll path resolver emulator for the NT Loader.
/// </summary>
public static class FindPe
{
    private const string Clr2Directory = "v2.0.50727";
    private static readonly string FrameworkRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET");
    private static readonly Dictionary<string, string> FrameworkDirectories = new()
    {
        ["x86"] = Path.Combine(FrameworkRoot, "Framework") + Path.DirectorySeparatorChar,
        ["amd64"] = Path.Combine(FrameworkRoot, "Framework64") + Path.DirectorySeparatorChar,
        ["arm64"] = Path.Combine(FrameworkRoot, "FrameworkArm64") + Path.DirectorySeparatorChar
    };
    internal static readonly string FrameworkGac = Path.Combine(FrameworkRoot, "assembly") + Path.DirectorySeparatorChar;

    public static string GetTargetProcessor(PeSnapshot root)
    {
        if (root.IsAnyCpu)
        {
            try
            {
                var file = new FileInfo(root.Filepath);
                // Windows on ARM shares AnyCPU assemblies across runtimes, each with its own native DLLs.
                foreach (var framework in FrameworkDirectories)
                {
                    if (file.FullName.StartsWith(framework.Value, StringComparison.OrdinalIgnoreCase))
                        return framework.Key;
                }

                // Only infer a native apphost when the library has a unique host.
                var config = ManagedAssemblySearch.FindRuntimeConfigs(file, out _) is [var single] ? single : null;
                if (config != null || file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    return ManagedAssemblySearch.GetHostProcessor(file.FullName, config);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fall back to the PE header when the runtime configuration cannot be read.
            }
        }
        return root.Processor;
    }

    public static string GetSystemPath(string processor) => processor switch
    {
        "arm" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysArm32"),
        "x86" => Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        _ => Environment.SystemDirectory
    };

    internal static string GetFrameworkDirectory(string processorArch, bool useClr2)
    {
        if (!FrameworkDirectories.TryGetValue(processorArch, out var framework))
            framework = FrameworkDirectories["x86"];
        // Framework 2.0, 3.0 and 3.5 share CLR 2. Do not silently substitute CLR 4 if it is absent.
        return Path.Combine(framework, useClr2 ? Clr2Directory : "v4.0.30319");
    }

    public static string GetClrAssemblyPath(string processor, string assemblyPath)
    {
        // A Framework mscorlib can come from the GAC or a different architecture's CLR.
        if (assemblyPath.StartsWith(FrameworkRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(assemblyPath).Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase))
        {
            var runtime = Path.GetFileName(Path.GetDirectoryName(assemblyPath));
            var useClr2 = runtime.Equals(Clr2Directory, StringComparison.OrdinalIgnoreCase);
            return Path.Combine(GetFrameworkDirectory(processor, useClr2), "mscorlib.dll");
        }

        return assemblyPath;
    }

    public static bool IsExternalModuleReference(string assemblyName, string moduleName)
    {
        // Only the runtime's own core library can use these internal bindings.
        return (assemblyName, moduleName) switch
        {
            (_, null or "") => false,
            ("mscorlib" or "System.Private.CoreLib", "QCall") => false,
            ("System.Private.CoreLib", "System.Globalization.Native") => false,
            _ => true
        };
    }

    internal static string GetFrameworkProbeDirectory(PeSnapshot declaringAssembly, string moduleName, string processorArch)
    {
        if (declaringAssembly == null || Path.GetFileName(moduleName) != moduleName)
            return null;

        // Framework 3.5 assemblies can import these CLR 2 helpers from outside the runtime directory.
        if ((moduleName.Equals("mscorwks.dll", StringComparison.OrdinalIgnoreCase) ||
             moduleName.Equals("fusion.dll", StringComparison.OrdinalIgnoreCase)) &&
            declaringAssembly.MscorlibVersion?.Major == 2 &&
            ManagedAssemblySearch.FindRuntimeConfigs(new FileInfo(declaringAssembly.Filepath), out _).Length == 0)
            return GetFrameworkDirectory(processorArch, useClr2: true);

        if (!declaringAssembly.Filepath.StartsWith(FrameworkGac, StringComparison.OrdinalIgnoreCase))
            return null;

        // Only probe the runtime directory containing the corresponding framework assembly.
        var runtime = GetFrameworkDirectory(processorArch, useClr2: declaringAssembly.MscorlibVersion?.Major == 2);
        var assembly = Path.GetFileName(declaringAssembly.Filepath);
        if (!File.Exists(Path.Combine(runtime, assembly)))
        {
            runtime = Path.Combine(runtime, "WPF");
            if (!File.Exists(Path.Combine(runtime, assembly)))
                return null;
        }

        return runtime;
    }
}
